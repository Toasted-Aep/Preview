<#
.SYNOPSIS
    Downloads the official QPDF Windows release, verifies its SHA-256 and installs the runtime DLLs for Preview Clone.

.DESCRIPTION
    QPDF (Apache-2.0) is an optional native dependency used only for AES-256 encryption/decryption and linearization
    (see native/qpdf/README.md). This script is opt-in: the build never runs it.

    Steps:
      1. Looks up the GitHub release v<Version> of https://github.com/qpdf/qpdf through the GitHub REST API.
      2. Downloads the official 'qpdf-<Version>-<Flavor>.zip' asset and the SHA-256 checksum file published with the
         same release (only https URLs under github.com/qpdf/qpdf/releases/download/v<Version>/ are accepted).
      3. Verifies the archive's SHA-256 against the checksum file and aborts on any mismatch or missing entry.
      4. Copies the DLLs of the archive's bin/ folder (qpdfNN.dll and the runtime DLLs next to it) plus the licence
         files into -Destination, and writes qpdf-version.txt recording the version and verified hash.

    Nothing is executed from the downloaded archive.

.PARAMETER Version
    The QPDF release version, e.g. 12.4.4 (the release tag is v<Version>). Required.

.PARAMETER Destination
    The folder that receives the DLLs. Defaults to native/qpdf/win-x64 in the repository, or native/qpdf/win-arm64
    for -Flavor msvc-arm64. An x64 DLL cannot be loaded into an ARM64 process.

.PARAMETER Flavor
    The release build flavour: msvc64 (default, x64), msvc-arm64 (native ARM64, published since QPDF 12.4.2) or mingw64.

.PARAMETER Force
    Replace QPDF DLLs that already exist in -Destination.

.EXAMPLE
    ./scripts/Fetch-Qpdf.ps1 -Version 12.4.4

.EXAMPLE
    ./scripts/Fetch-Qpdf.ps1 -Version 12.4.4 -Flavor msvc-arm64 -Force -WhatIf
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version,

    [string] $Destination,

    [ValidateSet('msvc64', 'msvc-arm64', 'mingw64')]
    [string] $Flavor = 'msvc64',

    [switch] $Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# Windows PowerShell 5.1 defaults to older TLS versions that GitHub rejects.
if ($PSVersionTable.PSEdition -ne 'Core') {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
}

if ([string]::IsNullOrWhiteSpace($Destination)) {
    $rid = if ($Flavor -eq 'msvc-arm64') { 'win-arm64' } else { 'win-x64' }
    $Destination = Join-Path (Join-Path (Join-Path (Join-Path $PSScriptRoot '..') 'native') 'qpdf') $rid
}

$tag = "v$Version"
$downloadPrefix = "https://github.com/qpdf/qpdf/releases/download/$tag/"
$headers = @{ 'User-Agent' = 'PreviewClone-Fetch-Qpdf'; 'Accept' = 'application/vnd.github+json' }
$zipName = "qpdf-$Version-$Flavor.zip"

function Get-ReleaseAsset {
    param([object[]] $Assets, [scriptblock] $Predicate, [string] $What)
    $match = @($Assets | Where-Object $Predicate | Select-Object -First 1)
    if ($match.Count -eq 0) {
        $names = ($Assets | ForEach-Object { $_.name }) -join ', '
        throw "QPDF release $tag has no $What. Assets: $names"
    }

    $url = [string] $match[0].browser_download_url
    if (-not $url.StartsWith($downloadPrefix, [StringComparison]::Ordinal)) {
        throw "Refusing to download '$url': it is not an official QPDF release URL under $downloadPrefix"
    }

    return $match[0]
}

function Get-ExpectedHash {
    param([string] $ChecksumFile, [string] $FileName)
    foreach ($line in Get-Content -LiteralPath $ChecksumFile) {
        $trimmed = $line.Trim()
        # GNU coreutils format: "<hash>  <name>" or "<hash> *<name>".
        if ($trimmed -match '^(?<hash>[0-9a-fA-F]{64})\s+\*?(?<name>\S+)$' -and $Matches['name'] -eq $FileName) {
            return $Matches['hash'].ToUpperInvariant()
        }

        # BSD format: "SHA256 (<name>) = <hash>".
        if ($trimmed -match '^SHA256 \((?<name>[^)]+)\) = (?<hash>[0-9a-fA-F]{64})$' -and $Matches['name'] -eq $FileName) {
            return $Matches['hash'].ToUpperInvariant()
        }
    }

    throw "The checksum file published with QPDF $tag has no SHA-256 entry for '$FileName'."
}

$destinationPath = [IO.Path]::GetFullPath($Destination)
$existing = @(Get-ChildItem -LiteralPath $destinationPath -Filter 'qpdf*.dll' -File -ErrorAction SilentlyContinue)
if ($existing.Count -gt 0 -and -not $Force) {
    throw "QPDF is already installed in '$destinationPath' ($($existing.Name -join ', ')). Use -Force to replace it."
}

$work = Join-Path ([IO.Path]::GetTempPath()) ("PreviewClone-qpdf-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    Write-Host "Looking up QPDF release $tag..."
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/qpdf/qpdf/releases/tags/$tag" -Headers $headers
    $assets = @($release.assets)

    $zipAsset = Get-ReleaseAsset -Assets $assets -Predicate { $_.name -eq $zipName } -What "asset '$zipName'"
    # Releases publish 'qpdf-<version>.sha256' (plus a '.sha256.sigstore' signature bundle, which is not a checksum list).
    $checksumAsset = Get-ReleaseAsset -Assets $assets -What 'SHA-256 checksum file' -Predicate { $_.name -eq "qpdf-$Version.sha256" }

    $zipPath = Join-Path $work $zipAsset.name
    $checksumPath = Join-Path $work $checksumAsset.name
    Write-Host "Downloading $($zipAsset.name) ($([Math]::Round($zipAsset.size / 1MB, 1)) MB)..."
    Invoke-WebRequest -Uri $zipAsset.browser_download_url -Headers @{ 'User-Agent' = $headers['User-Agent'] } -OutFile $zipPath -UseBasicParsing
    Invoke-WebRequest -Uri $checksumAsset.browser_download_url -Headers @{ 'User-Agent' = $headers['User-Agent'] } -OutFile $checksumPath -UseBasicParsing

    $expected = Get-ExpectedHash -ChecksumFile $checksumPath -FileName $zipAsset.name
    $actual = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actual -ne $expected) {
        throw "SHA-256 mismatch for $($zipAsset.name): expected $expected, got $actual. The download was discarded."
    }

    Write-Host "SHA-256 verified: $actual"

    $extract = Join-Path $work 'extract'
    Expand-Archive -LiteralPath $zipPath -DestinationPath $extract
    $bin = Get-ChildItem -LiteralPath $extract -Recurse -Directory -Filter 'bin' |
        Where-Object { @(Get-ChildItem -LiteralPath $_.FullName -Filter 'qpdf*.dll' -File).Count -gt 0 } |
        Select-Object -First 1
    if ($null -eq $bin) {
        throw "The archive $($zipAsset.name) has no bin folder containing a qpdf DLL."
    }

    $dlls = @(Get-ChildItem -LiteralPath $bin.FullName -Filter '*.dll' -File)
    $mainDll = @($dlls | Where-Object { $_.Name -match '^qpdf\d+\.dll$' })
    if ($mainDll.Count -eq 0) {
        throw "The archive's bin folder has no qpdfNN.dll (found: $($dlls.Name -join ', '))."
    }

    $root = Split-Path -Parent $bin.FullName
    $licences = @(Get-ChildItem -LiteralPath $root -File | Where-Object { $_.Name -match '^(LICENSE|NOTICE|Artistic|README-windows)' })

    if ($PSCmdlet.ShouldProcess($destinationPath, "Install QPDF $Version ($($mainDll[0].Name) + $($dlls.Count - 1) runtime DLLs)")) {
        New-Item -ItemType Directory -Path $destinationPath -Force | Out-Null
        foreach ($old in $existing) {
            Remove-Item -LiteralPath $old.FullName -Force
        }

        foreach ($file in $dlls + $licences) {
            Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $destinationPath $file.Name) -Force
        }

        $marker = @(
            "QPDF $Version ($Flavor)",
            "Source: $($zipAsset.browser_download_url)",
            "SHA-256: $actual",
            "Installed: $([DateTime]::UtcNow.ToString('u'))"
        )
        Set-Content -LiteralPath (Join-Path $destinationPath 'qpdf-version.txt') -Value $marker -Encoding UTF8
        Write-Host "Installed $($mainDll[0].Name) and $($dlls.Count - 1) other DLL(s) into $destinationPath. Rebuild Preview Clone to copy them to the output folder."
    }
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
