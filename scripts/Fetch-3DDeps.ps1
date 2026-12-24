<#
.SYNOPSIS
    Downloads the six pinned source archives of the Milestone 4 native 3D stack and verifies their SHA-256.

.DESCRIPTION
    Implements docs/M4-DESIGN.md section 2 ("Scripts"). Exactly six source archives may be fetched, and only over
    HTTPS from github.com (GitHub serves tag archives through its codeload.github.com host):

        OpenUSD v26.11.1, OpenSubdiv v3_8_0, oneTBB v2023.2.0, OpenVDB v14.0.0, zlib v1.3.2, c-blosc v1.21.7

    Each archive is downloaded into its own new, empty folder native/thirdparty/src/<name>-<version>/ and extracted
    into the 'source' sub-folder next to it. Nothing from the archives is executed by this script.

    native/thirdparty/deps.lock.json records the URL, size and SHA-256 of every archive. The first fetch of an archive
    records it; every later fetch (or -VerifyOnly run) refuses an archive whose URL, size or hash differs from the lock.

    Any name or URL outside the pinned table is refused. The script never fetches anything else (no Boost, Imath,
    OpenEXR, MaterialX, OpenImageIO, Embree, Python packages, models or binaries).

.PARAMETER Only
    Restricts the run to these dependency names (OpenUSD, OpenSubdiv, oneTBB, OpenVDB, zlib, c-blosc).

.PARAMETER VerifyOnly
    Does not download: re-hashes the archives already present and compares them with the lock file.

.PARAMETER Force
    Deletes and re-creates the folder of each selected dependency before fetching it again. The lock file still
    applies, so the new archive must match the recorded hash.

.EXAMPLE
    ./scripts/Fetch-3DDeps.ps1

.EXAMPLE
    ./scripts/Fetch-3DDeps.ps1 -VerifyOnly
#>
[CmdletBinding()]
param(
    [ValidateSet('OpenUSD', 'OpenSubdiv', 'oneTBB', 'OpenVDB', 'zlib', 'c-blosc')]
    [string[]] $Only,
    [switch] $VerifyOnly,
    [switch] $Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# The only archives this script may ever download (docs/M4-DESIGN.md section 0).
$Pinned = @(
    [pscustomobject]@{ Name = 'zlib';       Version = '1.3.2';    Url = 'https://github.com/madler/zlib/archive/refs/tags/v1.3.2.tar.gz' }
    [pscustomobject]@{ Name = 'c-blosc';    Version = '1.21.7';   Url = 'https://github.com/Blosc/c-blosc/archive/refs/tags/v1.21.7.tar.gz' }
    [pscustomobject]@{ Name = 'oneTBB';     Version = '2023.2.0'; Url = 'https://github.com/uxlfoundation/oneTBB/archive/refs/tags/v2023.2.0.tar.gz' }
    [pscustomobject]@{ Name = 'OpenSubdiv'; Version = '3_8_0';    Url = 'https://github.com/PixarAnimationStudios/OpenSubdiv/archive/refs/tags/v3_8_0.tar.gz' }
    [pscustomobject]@{ Name = 'OpenVDB';    Version = '14.0.0';   Url = 'https://github.com/AcademySoftwareFoundation/openvdb/archive/refs/tags/v14.0.0.tar.gz' }
    [pscustomobject]@{ Name = 'OpenUSD';    Version = '26.11.1';  Url = 'https://github.com/PixarAnimationStudios/OpenUSD/archive/refs/tags/v26.11.1.tar.gz' }
)
$AllowedHosts = @('github.com', 'codeload.github.com')

$repoRoot = Split-Path -Parent $PSScriptRoot
$thirdParty = Join-Path $repoRoot 'native\thirdparty'
$srcRoot = Join-Path $thirdParty 'src'
$lockPath = Join-Path $thirdParty 'deps.lock.json'
$tarExe = Join-Path $env:SystemRoot 'System32\tar.exe'
$curlExe = Join-Path $env:SystemRoot 'System32\curl.exe'

function Assert-AllowedUrl([string] $Url) {
    $uri = [Uri] $Url
    if ($uri.Scheme -ne 'https' -or $AllowedHosts -notcontains $uri.Host.ToLowerInvariant()) {
        throw "Refusing URL outside https://github.com: $Url"
    }
    if (-not ($Pinned | Where-Object { $_.Url -eq $Url }) -and $uri.Host -ne 'codeload.github.com') {
        throw "Refusing URL that is not pinned: $Url"
    }
}

function Read-Lock {
    if (-not (Test-Path -LiteralPath $lockPath)) {
        return [pscustomobject]@{ schema = 1; note = 'Recorded by scripts/Fetch-3DDeps.ps1 on first fetch; later fetches must match.'; archives = @() }
    }
    $lock = Get-Content -LiteralPath $lockPath -Raw | ConvertFrom-Json
    if ($null -eq $lock.archives) { $lock | Add-Member -NotePropertyName archives -NotePropertyValue @() -Force }
    return $lock
}

function Write-Lock($Lock) {
    $Lock.archives = @($Lock.archives | Sort-Object name)
    $json = $Lock | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText($lockPath, $json + [Environment]::NewLine, (New-Object Text.UTF8Encoding $false))
}

function Get-ArchiveFileName($Dep) { return ('{0}-{1}.tar.gz' -f $Dep.Name, $Dep.Version) }

function Test-AgainstLock($Dep, $Entry, [string] $ArchivePath) {
    $info = Get-Item -LiteralPath $ArchivePath
    $hash = (Get-FileHash -LiteralPath $ArchivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($Entry.url -ne $Dep.Url) { throw "$($Dep.Name): lock URL '$($Entry.url)' differs from the pinned URL '$($Dep.Url)'." }
    if ([int64] $Entry.sizeBytes -ne $info.Length) { throw "$($Dep.Name): size $($info.Length) differs from the locked size $($Entry.sizeBytes)." }
    if ($Entry.sha256 -ne $hash) { throw "$($Dep.Name): SHA-256 $hash differs from the locked $($Entry.sha256). Refusing the archive." }
    return $hash
}

if (-not (Test-Path -LiteralPath $tarExe)) { throw "tar.exe not found at $tarExe" }
if (-not (Test-Path -LiteralPath $curlExe)) { throw "curl.exe not found at $curlExe" }
New-Item -ItemType Directory -Force -Path $srcRoot | Out-Null

$lock = Read-Lock
$selected = if ($Only) { $Pinned | Where-Object { $Only -contains $_.Name } } else { $Pinned }

foreach ($dep in $selected) {
    Assert-AllowedUrl $dep.Url
    $folder = Join-Path $srcRoot ('{0}-{1}' -f $dep.Name, $dep.Version)
    $archive = Join-Path $folder (Get-ArchiveFileName $dep)
    $sourceDir = Join-Path $folder 'source'
    $marker = Join-Path $folder '.fetched'
    $entry = $lock.archives | Where-Object { $_.name -eq $dep.Name -and $_.version -eq $dep.Version } | Select-Object -First 1

    if ($VerifyOnly) {
        if (-not $entry) { throw "$($dep.Name) $($dep.Version): no lock entry." }
        if (-not (Test-Path -LiteralPath $archive)) { throw "$($dep.Name) $($dep.Version): archive missing at $archive." }
        $null = Test-AgainstLock $dep $entry $archive
        Write-Host ("verified  {0,-10} {1,-9} {2}" -f $dep.Name, $dep.Version, $entry.sha256)
        continue
    }

    if ($Force -and (Test-Path -LiteralPath $folder)) { Remove-Item -LiteralPath $folder -Recurse -Force }

    if (Test-Path -LiteralPath $marker) {
        if ($entry -and (Test-Path -LiteralPath $archive)) { $null = Test-AgainstLock $dep $entry $archive }
        Write-Host ("present   {0,-10} {1}" -f $dep.Name, $dep.Version)
        continue
    }
    if ((Test-Path -LiteralPath $folder) -and (Get-ChildItem -LiteralPath $folder -Force | Select-Object -First 1)) {
        throw "$folder exists and is not empty (no completed fetch). Delete it or rerun with -Force."
    }
    New-Item -ItemType Directory -Force -Path $folder | Out-Null

    Write-Host "download  $($dep.Name) $($dep.Version) <- $($dep.Url)"
    $effective = & $curlExe --silent --show-error --fail --location --max-redirs 5 --proto '=https' --proto-redir '=https' `
        --retry 3 --connect-timeout 30 --output $archive --write-out '%{url_effective}' $dep.Url
    if ($LASTEXITCODE -ne 0) { throw "$($dep.Name): download failed (curl exit $LASTEXITCODE)." }
    Assert-AllowedUrl $effective

    if ($entry) {
        $hash = Test-AgainstLock $dep $entry $archive
    } else {
        $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
        $entry = [pscustomobject]@{
            name = $dep.Name; version = $dep.Version; url = $dep.Url
            sizeBytes = (Get-Item -LiteralPath $archive).Length; sha256 = $hash
            recordedUtc = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        }
        $lock.archives = @($lock.archives) + $entry
        Write-Lock $lock
        Write-Host "recorded  $($dep.Name) sha256=$hash"
    }

    New-Item -ItemType Directory -Force -Path $sourceDir | Out-Null
    & $tarExe -xzf $archive -C $sourceDir --strip-components=1
    if ($LASTEXITCODE -ne 0) { throw "$($dep.Name): extraction failed (tar exit $LASTEXITCODE)." }
    Set-Content -LiteralPath $marker -Value ("{0} {1} {2}" -f $dep.Name, $dep.Version, $hash) -Encoding ASCII
    Write-Host ("extracted {0,-10} {1,-9} {2}" -f $dep.Name, $dep.Version, $sourceDir)
}
