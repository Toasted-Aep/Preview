<#
.SYNOPSIS
    Builds the Milestone 4 native 3D stack (zlib, c-blosc, oneTBB, OpenSubdiv, OpenVDB, OpenUSD) Release x64 with MSVC.

.DESCRIPTION
    Implements docs/M4-DESIGN.md section 2. Sources must first be fetched with scripts/Fetch-3DDeps.ps1; this script
    never downloads anything (FetchContent and CPM are forced offline, and OpenUSD is configured with plain CMake, not
    build_usd.py).

    Every project is configured with the "Visual Studio 17 2022" generator (x64 host and target, Windows SDK
    10.0.26100) inside a vcvarsall x64 environment, built Release with MSBuild's MultiToolTask (one global cap of -Jobs
    single-file compiler processes, CL_MPCount=1), installed into native/thirdparty/install/ and, unless -KeepBuildTrees,
    its build tree under native/thirdparty/build/ is deleted after a successful install. The process runs at BelowNormal priority (inherited
    by the compilers) so the PC stays usable. Logs go to native/thirdparty/logs/.

    Steps, in order: zlib, c-blosc, oneTBB, OpenSubdiv, OpenVDB, OpenUSD, smoke, notices. A completed step writes
    install/.stamps/<step>.json and is skipped next time unless -Rebuild. A failed or interrupted step keeps its build
    tree so a rerun continues incrementally: an already generated build tree is not reconfigured (unless -Reconfigure),
    MSBuild just compiles what is still missing.

    Free disk space is checked before every step (MinFreeGB plus the step's estimate, minus what an existing build tree
    already holds) and every 30 s while a tool runs; if it drops below -MinFreeGB the tool is stopped and the script
    fails. Precompiled headers (about 100 MB each, the bulk of the OpenUSD tree) are NTFS-compressed in place (compact,
    timestamps unchanged, so nothing is rebuilt) when a step resumes and whenever free space gets within 1.5 GB of the
    limit; this happens only inside native/thirdparty/build.

.PARAMETER Steps
    The steps to run (default: all, in dependency order).

.PARAMETER Jobs
    Maximum concurrent compiler processes (default: logical processors minus 4, at least 2, at most 6). The cap keeps
    memory and page-file growth down (a 12-process OpenUSD build grew the system-managed page file by several GB).

.PARAMETER Detached
    Relaunches this script hidden in the background with the same arguments, writing
    logs/build-3ddeps.out.log and logs/build-3ddeps.pid, and returns immediately.

.PARAMETER KeepBuildTrees
    Keeps native/thirdparty/build/<step> after a successful install.

.PARAMETER Rebuild
    Ignores completion stamps of the selected steps.

.PARAMETER Reconfigure
    Re-runs CMake configure even when the step's build tree is already generated (it still reuses the cache).

.PARAMETER MinFreeGB
    Never let free space on the build drive fall below this many GB (default 4).

.EXAMPLE
    ./scripts/Build-3DDeps.ps1 -Detached

.EXAMPLE
    & ./scripts/Build-3DDeps.ps1 -Detached -Steps OpenUSD,smoke -Jobs 6
#>
[CmdletBinding()]
param(
    [ValidateSet('zlib', 'c-blosc', 'oneTBB', 'OpenSubdiv', 'OpenVDB', 'OpenUSD', 'smoke', 'notices')]
    [string[]] $Steps = @('zlib', 'c-blosc', 'oneTBB', 'OpenSubdiv', 'OpenVDB', 'OpenUSD', 'smoke', 'notices'),
    [ValidateRange(1, 64)]
    [int] $Jobs = [Math]::Min(6, [Math]::Max(2, [Environment]::ProcessorCount - 4)),
    [switch] $Detached,
    [switch] $KeepBuildTrees,
    [switch] $Rebuild,
    [switch] $Reconfigure,
    [ValidateRange(1, 100)]
    [double] $MinFreeGB = 4
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$repoRoot = Split-Path -Parent $PSScriptRoot
$thirdParty = Join-Path $repoRoot 'native\thirdparty'
$srcRoot = Join-Path $thirdParty 'src'
$buildRoot = Join-Path $thirdParty 'build'
$install = Join-Path $thirdParty 'install'
$logDir = Join-Path $thirdParty 'logs'
$stampDir = Join-Path $install '.stamps'
$mainLog = Join-Path $logDir 'build-3ddeps.log'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null

if ($Detached) {
    $quotedSteps = ($Steps | ForEach-Object { "'$_'" }) -join ','
    $command = "& '$PSCommandPath' -Steps $quotedSteps -Jobs $Jobs -MinFreeGB $MinFreeGB"
    if ($KeepBuildTrees) { $command += ' -KeepBuildTrees' }
    if ($Rebuild) { $command += ' -Rebuild' }
    if ($Reconfigure) { $command += ' -Reconfigure' }
    $out = Join-Path $logDir 'build-3ddeps.out.log'
    $err = Join-Path $logDir 'build-3ddeps.err.log'
    $proc = Start-Process -FilePath 'powershell.exe' -WindowStyle Hidden -PassThru `
        -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', $command) `
        -RedirectStandardOutput $out -RedirectStandardError $err
    Set-Content -LiteralPath (Join-Path $logDir 'build-3ddeps.pid') -Value $proc.Id -Encoding ASCII
    Write-Host "Started detached build (PID $($proc.Id)). Progress: $mainLog"
    return
}

# Versions must match scripts/Fetch-3DDeps.ps1 (and native/thirdparty/deps.lock.json).
$Versions = [ordered]@{
    'zlib' = '1.3.2'; 'c-blosc' = '1.21.7'; 'oneTBB' = '2023.2.0'; 'OpenSubdiv' = '3_8_0'; 'OpenVDB' = '14.0.0'; 'OpenUSD' = '26.11.1'
}
# Rough peak disk use of each step's build tree, in GB (checked on top of MinFreeGB).
$NeedGB = @{ 'zlib' = 0.2; 'c-blosc' = 0.3; 'oneTBB' = 0.6; 'OpenSubdiv' = 1.0; 'OpenVDB' = 3.0; 'OpenUSD' = 9.0; 'smoke' = 0.3; 'notices' = 0 }

function Write-Log([string] $Message) {
    # Appends with shared read/write access and retries: a reader tailing the log must never break the build.
    $line = '[{0}] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
    $bytes = [Text.Encoding]::UTF8.GetBytes($line + [Environment]::NewLine)
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        try {
            $stream = [IO.File]::Open($mainLog, [IO.FileMode]::Append, [IO.FileAccess]::Write,
                [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
            try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
            break
        } catch [IO.IOException] {
            [Threading.Thread]::Sleep(250)
        }
    }
    Write-Host $line
}

function Get-FreeGB {
    $drive = (Get-Item -LiteralPath $thirdParty).PSDrive.Name
    return [Math]::Round((Get-PSDrive -Name $drive).Free / 1GB, 2)
}

function Get-TreeGB([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return 0 }
    return [Math]::Round(((Get-ChildItem -LiteralPath $Path -Recurse -File -Force | Measure-Object Length -Sum).Sum) / 1GB, 2)
}

function Compress-Pch([string] $Dir) {
    # NTFS-compresses finished precompiled headers in a build tree (about 3:1). compact keeps LastWriteTime, so MSBuild's
    # up-to-date checks are unaffected; files written in the last 2 minutes (possibly still open) are left alone.
    if (-not $Dir -or -not (Test-Path -LiteralPath $Dir)) { return }
    $cutoff = (Get-Date).AddMinutes(-2)
    $files = @(Get-ChildItem -LiteralPath $Dir -Recurse -Filter '*.pch' -File -Force |
        Where-Object { -not ($_.Attributes -band [IO.FileAttributes]::Compressed) -and $_.LastWriteTime -lt $cutoff })
    if ($files.Count -eq 0) { return }
    $before = Get-FreeGB
    foreach ($f in $files) { & cmd.exe /d /c "compact.exe /c /q /i `"$($f.FullName)`" >nul 2>&1" }
    Write-Log ("NTFS-compressed {0} precompiled header(s) under {1}: free {2} -> {3} GB." -f $files.Count, $Dir, $before, (Get-FreeGB))
}

function ConvertTo-CmakePath([string] $Path) { return $Path.Replace('\', '/') }

function ConvertTo-ArgString([string] $Value) {
    if ($Value -eq '') { return '""' }
    if ($Value -notmatch '[\s"]') { return $Value }
    return '"' + ($Value -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
}

function Import-VcVars {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $candidates = @('C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools')
    if (Test-Path -LiteralPath $vswhere) {
        $candidates += @(& $vswhere -version '[17.0,18.0)' -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
    }
    $vcvars = $candidates | ForEach-Object { Join-Path $_ 'VC\Auxiliary\Build\vcvarsall.bat' } |
        Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $vcvars) { throw 'vcvarsall.bat (Visual Studio 2022 Build Tools, MSVC x64) not found.' }
    $env:VSCMD_SKIP_SENDTELEMETRY = '1'
    $lines = & cmd.exe /d /c "`"$vcvars`" x64 >nul 2>&1 && set"
    if ($LASTEXITCODE -ne 0) { throw "vcvarsall.bat x64 failed ($LASTEXITCODE)." }
    foreach ($line in $lines) {
        if ($line -match '^([^=]+)=(.*)$') { [Environment]::SetEnvironmentVariable($Matches[1], $Matches[2], 'Process') }
    }
    # Drop MSYS2/MinGW/Cygwin/Conda/vcpkg folders from PATH so CMake cannot pick up foreign headers or libraries
    # through PATH-derived prefixes; only native/thirdparty/install and the MSVC/Windows SDK environment are searched.
    $env:PATH = (($env:PATH -split ';') | Where-Object { $_ -and $_ -notmatch '(?i)msys|mingw|cygwin|conda|vcpkg|strawberry|\\Git\\usr' }) -join ';'
    if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) { throw 'cl.exe is not on PATH after vcvarsall x64.' }
    Write-Log "MSVC environment: $vcvars (VCToolsVersion $env:VCToolsVersion, WindowsSDKVersion $env:WindowsSDKVersion)"
}

function Invoke-Tool([string] $Exe, [string[]] $Arguments, [string] $LogName, [string] $WorkDir = $repoRoot, [string] $CompressDir = '') {
    $log = Join-Path $logDir "$LogName.log"
    $err = Join-Path $logDir "$LogName.err.log"
    $argLine = ($Arguments | ForEach-Object { ConvertTo-ArgString $_ }) -join ' '
    Write-Log "$LogName> $Exe $argLine"
    # Own hidden console: the tool does not depend on the lifetime of the caller's console.
    $proc = Start-Process -FilePath $Exe -ArgumentList $argLine -WorkingDirectory $WorkDir -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput $log -RedirectStandardError $err
    $null = $proc.Handle   # keeps the handle so ExitCode is available after exit (Windows PowerShell 5.1)
    $lastCompress = [DateTime]::MinValue
    while (-not $proc.WaitForExit(30000)) {
        $free = Get-FreeGB
        if ($CompressDir -and $free -lt ($MinFreeGB + 1.5) -and ((Get-Date) - $lastCompress).TotalMinutes -ge 5) {
            Compress-Pch $CompressDir
            $lastCompress = Get-Date
            $free = Get-FreeGB
        }
        if ($free -lt $MinFreeGB) {
            & taskkill.exe /T /F /PID $proc.Id | Out-Null
            throw "Free space fell to $free GB (< $MinFreeGB GB) during $LogName; stopped."
        }
    }
    $proc.WaitForExit()
    if ($proc.ExitCode -ne 0) {
        $tail = @()
        if (Test-Path -LiteralPath $log) { $tail += Get-Content -LiteralPath $log -Tail 15 }
        if (Test-Path -LiteralPath $err) { $tail += Get-Content -LiteralPath $err -Tail 15 }
        throw "$LogName failed (exit $($proc.ExitCode)); see $log`n$($tail -join "`n")"
    }
}

function Test-Stamp([string] $Step) { return (-not $Rebuild) -and (Test-Path -LiteralPath (Join-Path $stampDir "$Step.json")) }

function Write-Stamp([string] $Step, [double] $Minutes, [hashtable] $Extra = @{}) {
    New-Item -ItemType Directory -Force -Path $stampDir | Out-Null
    $data = [ordered]@{ step = $Step; version = $Versions[$Step]; minutes = [Math]::Round($Minutes, 1)
        completedUtc = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ') }
    foreach ($k in $Extra.Keys) { $data[$k] = $Extra[$k] }
    $data | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stampDir "$Step.json") -Encoding UTF8
}

function Assert-FreeSpace([string] $Step, [double] $ExistingGB = 0) {
    # A resumed step already holds part of its estimate in the existing build tree (at least 1 GB is still required).
    $free = Get-FreeGB
    $estimate = $NeedGB[$Step]
    if ($ExistingGB -gt 0) { $estimate = [Math]::Max([Math]::Min(1, $estimate), $estimate - $ExistingGB) }
    $need = [Math]::Round($MinFreeGB + $estimate, 2)
    if ($free -lt $need) { throw "$Step needs about $need GB free (MinFreeGB $MinFreeGB + estimate $estimate); only $free GB free." }
    Write-Log "${Step}: $free GB free (need ~$need GB)."
}

function Get-SourceDir([string] $Step) {
    $dir = Join-Path $srcRoot ("{0}-{1}\source" -f $Step, $Versions[$Step])
    if (-not (Test-Path -LiteralPath (Join-Path $dir 'CMakeLists.txt'))) { throw "$Step sources missing at $dir; run scripts/Fetch-3DDeps.ps1 first." }
    return $dir
}

$CommonArgs = @(
    '-G', 'Visual Studio 17 2022', '-A', 'x64', '-T', 'host=x64',
    '-DCMAKE_SYSTEM_VERSION=10.0.26100.0',
    '-DCMAKE_CONFIGURATION_TYPES=Release', '-DCMAKE_BUILD_TYPE=Release',
    "-DCMAKE_INSTALL_PREFIX=$(ConvertTo-CmakePath $install)",
    "-DCMAKE_PREFIX_PATH=$(ConvertTo-CmakePath $install)",
    '-DCMAKE_POLICY_VERSION_MINIMUM=3.5',
    '-DCMAKE_INSTALL_MESSAGE=NEVER',
    '-DCMAKE_FIND_USE_PACKAGE_REGISTRY=OFF', '-DCMAKE_FIND_USE_SYSTEM_PACKAGE_REGISTRY=OFF',
    '-DCMAKE_IGNORE_PREFIX_PATH=C:/msys64;C:/msys64/ucrt64;C:/msys64/mingw64;C:/msys64/clang64;C:/msys64/usr;C:/Program Files/Git/mingw64;C:/Program Files/Git/usr',
    '-DFETCHCONTENT_FULLY_DISCONNECTED=ON', '-DCPM_LOCAL_PACKAGES_ONLY=ON', '-DCPM_DOWNLOAD_ALL=OFF',
    '--no-warn-unused-cli'
)

function Invoke-CMakeProject([string] $Step, [string[]] $ConfigureArgs, [int] $MaxJobs = $Jobs) {
    if (Test-Stamp $Step) { Write-Log "${Step}: already installed (stamp present), skipping."; return }
    $source = Get-SourceDir $Step
    $build = Join-Path $buildRoot $Step
    $generated = (Test-Path -LiteralPath (Join-Path $build 'CMakeCache.txt')) -and (Test-Path -LiteralPath (Join-Path $build 'ALL_BUILD.vcxproj'))
    $existingGB = 0
    if ($generated) {
        Compress-Pch $build
        $existingGB = Get-TreeGB $build
        Write-Log "${Step}: resuming the existing build tree ($existingGB GB)."
    }
    Assert-FreeSpace $Step $existingGB
    $jobsHere = [Math]::Min($Jobs, $MaxJobs)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    if ($generated -and -not $Reconfigure) {
        Write-Log "${Step}: build tree already generated; configure skipped (use -Reconfigure to force)."
    } else {
        Invoke-Tool 'cmake.exe' (@('-S', $source, '-B', $build) + $CommonArgs + $ConfigureArgs) "$Step-configure"
    }
    # The previous build log is kept (one generation) so an interrupted run's output survives the resume.
    $buildLog = Join-Path $logDir "$Step-build.log"
    if ($generated -and (Test-Path -LiteralPath $buildLog)) { Copy-Item -LiteralPath $buildLog -Destination (Join-Path $logDir "$Step-build.previous.log") -Force }
    Invoke-Tool 'cmake.exe' @('--build', $build, '--config', 'Release', '--parallel', "$jobsHere", '--',
        '/nologo', '/v:minimal', '/nr:false', '/p:UseMultiToolTask=true', '/p:EnforceProcessCountAcrossBuilds=true',
        "/p:MultiProcMaxCount=$jobsHere", '/p:CL_MPCount=1') "$Step-build" $repoRoot $build
    Invoke-Tool 'cmake.exe' @('--install', $build, '--config', 'Release') "$Step-install"
    $sw.Stop()
    $treeGB = Get-TreeGB $build
    Write-Stamp $Step $sw.Elapsed.TotalMinutes @{ buildTreeGB = $treeGB; jobs = $jobsHere }
    Write-Log ("{0}: installed in {1:N1} min (build tree {2} GB)." -f $Step, $sw.Elapsed.TotalMinutes, $treeGB)
    if (-not $KeepBuildTrees) { Remove-Item -LiteralPath $build -Recurse -Force; Write-Log "${Step}: build tree deleted." }
}

$zlibInclude = ConvertTo-CmakePath (Join-Path $install 'include')
$zlibLibrary = ConvertTo-CmakePath (Join-Path $install 'lib\zs.lib')
$zlibArgs = @("-DZLIB_ROOT=$(ConvertTo-CmakePath $install)", "-DZLIB_INCLUDE_DIR=$zlibInclude", "-DZLIB_LIBRARY=$zlibLibrary",
    "-DZLIB_LIBRARY_RELEASE=$zlibLibrary", '-DZLIB_USE_STATIC_LIBS=ON')

function Invoke-Smoke {
    if (Test-Stamp 'smoke') { Write-Log 'smoke: already passed (stamp present), skipping.'; return }
    Assert-FreeSpace 'smoke'
    $source = Join-Path $thirdParty 'smoke'
    $build = Join-Path $buildRoot 'smoke'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Invoke-Tool 'cmake.exe' (@('-S', $source, '-B', $build) + $CommonArgs + @("-DPV3D_THIRDPARTY_ROOT=$(ConvertTo-CmakePath $install)")) 'smoke-configure'
    Invoke-Tool 'cmake.exe' @('--build', $build, '--config', 'Release', '--', '/nologo', '/v:minimal', '/nr:false') 'smoke-build'
    $exe = Join-Path $build 'Release\pv3d_thirdparty_smoke.exe'
    $work = Join-Path $build 'run'
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $work | Out-Null
    $savedPath = $env:PATH
    try {
        # Only the files staged next to the exe (pv3d_stage_thirdparty_runtime) may supply third-party DLLs: proves the
        # runtime list in native/thirdparty/cmake/Pv3dThirdParty.cmake is complete.
        $env:PATH = $env:SystemRoot + '\System32;' + $env:SystemRoot
        Invoke-Tool $exe @($work) 'smoke-run' $work
    } finally { $env:PATH = $savedPath }
    $output = Get-Content -LiteralPath (Join-Path $logDir 'smoke-run.log')
    if (($output | Select-Object -Last 1) -ne 'OK') { throw "Smoke program did not print OK; see logs/smoke-run.log." }
    $sw.Stop()
    Write-Stamp 'smoke' $sw.Elapsed.TotalMinutes
    Write-Log ('smoke: OK ({0:N1} min).' -f $sw.Elapsed.TotalMinutes)
    if (-not $KeepBuildTrees) { Remove-Item -LiteralPath $build -Recurse -Force }
}

function Write-Notices {
    # Every licence/notice text shipped in the six source archives, except components that are not built here.
    $exclude = '\\(usdviewq|openvdb_houdini|openvdb_maya|openvdb_wolfram|testenv|unittest|tests?)\\'
    $sb = New-Object Text.StringBuilder
    [void] $sb.AppendLine('THIRD-PARTY NOTICES - Preview Clone native 3D stack (native/thirdparty/install)')
    [void] $sb.AppendLine('Generated by scripts/Build-3DDeps.ps1 from the licence files inside the source archives recorded in')
    [void] $sb.AppendLine('native/thirdparty/deps.lock.json. Each section reproduces the files verbatim.')
    foreach ($name in $Versions.Keys) {
        $root = Join-Path $srcRoot ("{0}-{1}\source" -f $name, $Versions[$name])
        if (-not (Test-Path -LiteralPath $root)) { throw "notices: $root missing." }
        $files = Get-ChildItem -LiteralPath $root -Recurse -File |
            Where-Object {
                ($_.Name -match '^(LICEN[CS]E|COPYING|NOTICE|third-party([._-]\w+)?)([._-].*)?$' -or $_.Directory.Name -eq 'LICENSES') -and
                $_.Name -notmatch '\.(h|cpp|cc|c|hpp|cmake)$' -and $_.FullName -notmatch $exclude
            } |
            Sort-Object FullName
        [void] $sb.AppendLine()
        [void] $sb.AppendLine(('=' * 100))
        [void] $sb.AppendLine("$name $($Versions[$name])")
        [void] $sb.AppendLine(('=' * 100))
        foreach ($f in $files) {
            $rel = $f.FullName.Substring($root.Length + 1).Replace('\', '/')
            [void] $sb.AppendLine()
            [void] $sb.AppendLine("----- $name/$rel -----")
            [void] $sb.AppendLine((Get-Content -LiteralPath $f.FullName -Raw).TrimEnd())
        }
    }
    # Components vendored inside the archives whose licences ask for a notice. A new source version that moves or renames
    # a licence file must not silently drop it.
    $text = $sb.ToString()
    $expected = 'FastLZ', 'LZ4', 'Bitshuffle', 'Imath', 'stb', 'RapidJSON', 'PEGTL', 'double-conversion', 'Khronos', 'oneTBB', 'OpenSubdiv', 'OpenVDB', 'zlib'
    $missing = @($expected | Where-Object { $text.IndexOf($_, [StringComparison]::OrdinalIgnoreCase) -lt 0 })
    if ($missing.Count -gt 0) { throw "notices: no licence text mentions $($missing -join ', '). Check the licence file filter in Write-Notices." }
    $target = Join-Path $thirdParty 'THIRD-PARTY-NOTICES.txt'
    [IO.File]::WriteAllText($target, $text, (New-Object Text.UTF8Encoding $false))
    Write-Log "notices: wrote $target"
}

# ---------------------------------------------------------------------------------------------------------------------
$total = [Diagnostics.Stopwatch]::StartNew()
$scriptStart = Get-Date
(Get-Process -Id $PID).PriorityClass = 'BelowNormal'
$env:MSBUILDDISABLENODEREUSE = '1'
# Control Flow Guard for every DLL in the stack (Preview3DEngine.dll is built with /guard:cf too).
$env:CFLAGS = '/guard:cf'
$env:CXXFLAGS = '/guard:cf'
$env:LDFLAGS = '/guard:cf'
Write-Log "Build-3DDeps start: steps=$($Steps -join ','), jobs=$Jobs, minFreeGB=$MinFreeGB, free=$(Get-FreeGB) GB"
try {
    Import-VcVars
    foreach ($step in $Steps) {
        switch ($step) {
            'zlib' {
                Invoke-CMakeProject 'zlib' @('-DZLIB_BUILD_TESTING=OFF', '-DZLIB_BUILD_SHARED=OFF', '-DZLIB_BUILD_STATIC=ON', '-DZLIB_INSTALL=ON')
            }
            'c-blosc' {
                Invoke-CMakeProject 'c-blosc' (@('-DBUILD_SHARED=ON', '-DBUILD_STATIC=OFF', '-DBUILD_TESTS=OFF', '-DBUILD_FUZZERS=OFF',
                    '-DBUILD_BENCHMARKS=OFF', '-DPREFER_EXTERNAL_ZLIB=ON', '-DDEACTIVATE_ZLIB=OFF') + $zlibArgs)
            }
            'oneTBB' {
                Invoke-CMakeProject 'oneTBB' @('-DTBB_TEST=OFF', '-DTBB_EXAMPLES=OFF', '-DTBB_STRICT=OFF', '-DTBB4PY_BUILD=OFF',
                    '-DTBBMALLOC_BUILD=ON', '-DTBBMALLOC_PROXY_BUILD=OFF', '-DTBB_CONTROL_FLOW_GUARD=ON',
                    '-DTBB_VERIFY_DEPENDENCY_SIGNATURE=ON', '-DTBB_DISABLE_HWLOC_AUTOMATIC_SEARCH=ON', '-DBUILD_SHARED_LIBS=ON',
                    # TCM needs hwloc (not on the allowed list). Explicit OFF: a cached ON makes hwloc REQUIRED on reconfigure.
                    '-DTCM_BUILD=OFF')
            }
            'OpenSubdiv' {
                # OpenGL stays on: OpenUSD Storm links OpenSubdiv::osdGPU (GLSL evaluators). DirectX/CUDA/OpenCL/Metal are off.
                Invoke-CMakeProject 'OpenSubdiv' @('-DNO_EXAMPLES=ON', '-DNO_TUTORIALS=ON', '-DNO_REGRESSION=ON', '-DNO_PTEX=ON',
                    '-DNO_DOC=ON', '-DNO_OMP=ON', '-DNO_TBB=ON', '-DNO_CUDA=ON', '-DNO_OPENCL=ON', '-DNO_CLEW=ON', '-DNO_METAL=ON',
                    '-DNO_DX=ON', '-DNO_TESTS=ON', '-DNO_GLTESTS=ON', '-DNO_GLEW=ON', '-DNO_GLFW=ON', '-DNO_GLFW_X11=ON',
                    '-DNO_OPENGL=OFF', '-DNO_MACOS_FRAMEWORK=ON', '-DOSD_PATCH_SHADER_SOURCE_HLSL=OFF', '-DOSD_PATCH_SHADER_SOURCE_MSL=OFF')
            }
            'OpenVDB' {
                # v14 vendors the Blosc+LZ4 subset it needs (USE_BLOSC is a deprecated no-op) and has no delayed-loading option.
                Invoke-CMakeProject 'OpenVDB' (@('-DOPENVDB_BUILD_CORE=ON', '-DOPENVDB_CORE_SHARED=ON', '-DOPENVDB_CORE_STATIC=OFF',
                    '-DOPENVDB_BUILD_BINARIES=OFF', '-DOPENVDB_BUILD_PYTHON_MODULE=OFF', '-DOPENVDB_BUILD_UNITTESTS=OFF',
                    '-DOPENVDB_BUILD_DOCS=OFF', '-DOPENVDB_BUILD_AX=OFF', '-DUSE_AX=OFF', '-DOPENVDB_BUILD_NANOVDB=OFF', '-DUSE_NANOVDB=OFF',
                    '-DOPENVDB_BUILD_HOUDINI_PLUGIN=OFF', '-DOPENVDB_BUILD_MAYA_PLUGIN=OFF', '-DUSE_BLOSC=OFF', '-DUSE_ZLIB=ON',
                    '-DUSE_ZSTD=OFF', '-DUSE_EXR=OFF', '-DUSE_IMATH_HALF=OFF', '-DUSE_PNG=OFF', '-DUSE_VCL=OFF', '-DUSE_CCACHE=OFF',
                    '-DOPENVDB_ENABLE_UNINSTALL=OFF', '-DOPENVDB_FUTURE_DEPRECATION=OFF', "-DTBB_ROOT=$(ConvertTo-CmakePath $install)",
                    '-DDISABLE_CMAKE_SEARCH_PATHS=OFF') + $zlibArgs) 6
            }
            'OpenUSD' {
                $shim = ConvertTo-CmakePath (Join-Path $thirdParty 'cmake\boost-shim')
                Invoke-CMakeProject 'OpenUSD' @('-DPXR_BUILD_MONOLITHIC=ON', '-DBUILD_SHARED_LIBS=ON', '-DPXR_ENABLE_PYTHON_SUPPORT=OFF',
                    '-DPXR_BUILD_IMAGING=ON', '-DPXR_BUILD_USD_IMAGING=ON', '-DPXR_ENABLE_GL_SUPPORT=ON', '-DPXR_BUILD_USDVIEW=OFF',
                    '-DPXR_ENABLE_OPENVDB_SUPPORT=ON', "-DOPENVDB_LOCATION=$(ConvertTo-CmakePath $install)", "-DBoost_DIR=$shim",
                    '-DPXR_ENABLE_MATERIALX_SUPPORT=OFF', '-DPXR_ENABLE_PTEX_SUPPORT=OFF', '-DPXR_BUILD_EMBREE_PLUGIN=OFF',
                    '-DPXR_BUILD_TESTS=OFF', '-DPXR_BUILD_EXAMPLES=OFF', '-DPXR_BUILD_TUTORIALS=OFF', '-DPXR_BUILD_DOCUMENTATION=OFF',
                    '-DPXR_BUILD_HTML_DOCUMENTATION=OFF', '-DPXR_BUILD_PYTHON_DOCUMENTATION=OFF', '-DPXR_BUILD_USD_TOOLS=OFF',
                    '-DPXR_BUILD_EXEC=OFF', '-DPXR_BUILD_OPENIMAGEIO_PLUGIN=OFF', '-DPXR_BUILD_OPENCOLORIO_PLUGIN=OFF',
                    '-DPXR_BUILD_ALEMBIC_PLUGIN=OFF', '-DPXR_BUILD_DRACO_PLUGIN=OFF', '-DPXR_BUILD_PRMAN_PLUGIN=OFF',
                    '-DPXR_ENABLE_VULKAN_SUPPORT=OFF', '-DPXR_ENABLE_OSL_SUPPORT=OFF', '-DPXR_ENABLE_HDF5_SUPPORT=OFF',
                    '-DPXR_ENABLE_METAL_SUPPORT=OFF', '-DPXR_STRICT_BUILD_MODE=OFF', '-DPXR_FIND_TBB_IN_CONFIG=ON')
            }
            'smoke' { Invoke-Smoke }
            'notices' { Write-Notices }
        }
    }
    if ((Test-Path -LiteralPath $buildRoot) -and -not (Get-ChildItem -LiteralPath $buildRoot -Force | Select-Object -First 1)) {
        Remove-Item -LiteralPath $buildRoot -Force
    }
    $installGB = 0
    if (Test-Path -LiteralPath $install) {
        $installGB = Get-TreeGB $install
    }
    Write-Log ("Build-3DDeps done in {0:N1} min. install = {1} GB, free = {2} GB." -f $total.Elapsed.TotalMinutes, $installGB, (Get-FreeGB))
    Write-Log 'RESULT: SUCCESS'
} catch {
    Write-Log "ERROR: $($_.Exception.Message)"
    Write-Log 'RESULT: FAILED'
    exit 1
} finally {
    # The MSVC tools leave VCTIP.EXE (compiler telemetry) running after a build; stop the ones this run started.
    Get-CimInstance Win32_Process -Filter "Name='vctip.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CreationDate -ge $scriptStart } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
}
