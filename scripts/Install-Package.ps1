<#
.SYNOPSIS
  Installs Preview for the current user, or removes it.
.DESCRIPTION
  The package is signed with a certificate that Windows does not know yet. Trusting it needs an administrator and is done once:
  from then on this PC accepts packages signed with this certificate. Compare the thumbprint with the one of the author.
.PARAMETER Remove
  Removes the App and the trust. Settings, signatures and earlier versions of documents stay in the AppData folders.
#>
param([switch]$Remove)
$ErrorActionPreference = 'Stop'
$file = Join-Path $PSScriptRoot 'Preview.cer'
$certificate = New-Object Security.Cryptography.X509Certificates.X509Certificate2 $file
$trusted = @(Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object Thumbprint -EQ $certificate.Thumbprint).Count -gt 0

function Invoke-AsAdministrator([string]$Command) {
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes("`$ErrorActionPreference = 'Stop'; try { $Command; exit 0 } catch { exit 1 }"))
    $process = Start-Process powershell -Verb RunAs -Wait -PassThru -WindowStyle Hidden -ArgumentList '-NoProfile', '-EncodedCommand', $encoded
    if ($process.ExitCode -ne 0) { throw 'The administrator step failed.' }
}

if ($Remove) {
    Get-AppxPackage PreviewClone | Remove-AppxPackage
    if ($trusted) { Invoke-AsAdministrator "Remove-Item 'Cert:\LocalMachine\TrustedPeople\$($certificate.Thumbprint)'" }
    Write-Output 'Preview is removed.'
    return
}

$architecture = $(if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'ARM64' } else { 'x64' })
$package = Get-ChildItem $PSScriptRoot -Filter "Preview-*-$architecture.msix" | Sort-Object LastWriteTime | Select-Object -Last 1
if (-not $package) { throw "There is no package for $architecture in $PSScriptRoot." }
if ((Get-AuthenticodeSignature -LiteralPath $package.FullName).SignerCertificate.Thumbprint -ne $certificate.Thumbprint) { throw "$($package.Name) is not signed with the certificate next to it." }
$installed = Get-AppxPackage PreviewClone
if ($installed -and (Get-Process | Where-Object { $_.Path -like "$($installed.InstallLocation)\*" })) {
    throw 'Preview is running, maybe without a window, for Quick Look. Open it, press the "..." button, choose File, then Quit, and run this again.'
}

if (-not $trusted) {
    Write-Output "Windows asks for an administrator now, to trust the certificate of Preview, $($certificate.Thumbprint)."
    Invoke-AsAdministrator "Import-Certificate -FilePath '$($file.Replace("'", "''"))' -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null"
}

Add-AppxPackage -Path $package.FullName
Write-Output "Preview $((Get-AppxPackage PreviewClone).Version) is installed: see the Start menu."
