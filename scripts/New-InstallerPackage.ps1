<#
.SYNOPSIS
  Builds the installer package (MSIX) of Preview and signs it.
.DESCRIPTION
  Without parameters it signs with a certificate of its own ("CN=Preview Clone"), which it creates once in the personal
  certificate store of the user. Such a package installs only on PCs that trust this certificate: Install.ps1, written next to
  the package, asks for that. The name of the package and of the certificate stay as they were in 0.1.0, so that a new version
  installs over the old one. A package signed by a certificate authority or by the Microsoft Store needs no such step.
.PARAMETER Platform
  x64, ARM64 or both.
.PARAMETER CertificateThumbprint
  Signs with this certificate from the personal store of the user or of the PC, for example one from a certificate authority.
.PARAMETER NoSign
  Does not sign. For the Microsoft Store, which signs packages itself: give -Name, -Publisher and -PublisherDisplayName as
  Partner Center shows them.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\New-InstallerPackage.ps1
#>
param(
    [ValidateSet('x64', 'ARM64')][string[]]$Platform = @('x64'),
    [string]$Name = 'PreviewClone',
    [string]$Publisher = 'CN=Preview Clone',
    [string]$PublisherDisplayName = 'Preview',
    [string]$CertificateThumbprint = '',
    [switch]$NoSign,
    [string]$Output = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Output) { $Output = Join-Path $root 'artifacts\package' }
New-Item -ItemType Directory -Force $Output | Out-Null
$app = Join-Path $root 'src\PreviewClone.App'
$codeSigning = '1.3.6.1.5.5.7.3.3'

# 1. The certificate. Its subject has to be the publisher in the manifest, letter for letter.
$certificate = $null
if (-not $NoSign) {
    if ($CertificateThumbprint) {
        $certificate = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My | Where-Object { $_.Thumbprint -eq $CertificateThumbprint -and $_.HasPrivateKey } | Select-Object -First 1
        if (-not $certificate) { throw "There is no certificate $CertificateThumbprint with a private key in the personal store." }
        $Publisher = $certificate.Subject
    } else {
        $certificate = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $Publisher -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(30) -and $_.EnhancedKeyUsageList.ObjectId -contains $codeSigning } | Sort-Object NotAfter | Select-Object -Last 1
        if (-not $certificate) {
            # The key cannot be exported, and the certificate can only sign code: it is no authority for other certificates.
            $certificate = New-SelfSignedCertificate -Type Custom -Subject $Publisher -FriendlyName 'Preview installer (self-signed)' -KeyUsage DigitalSignature -KeyExportPolicy NonExportable -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears(3) -TextExtension @("2.5.29.37={text}$codeSigning", '2.5.29.19={text}')
            Write-Output "Created the certificate $($certificate.Subject), $($certificate.Thumbprint), valid until $($certificate.NotAfter.ToString('yyyy-MM-dd'))."
        }
    }
}

# 2. The manifest with this publisher.
$version = ([xml](Get-Content -Raw (Join-Path $root 'Directory.Build.props'))).SelectSingleNode('//Version').InnerText
$manifest = New-Object Xml.XmlDocument
$manifest.PreserveWhitespace = $true
$manifest.Load((Join-Path $app 'Package\Package.appxmanifest'))
$manifest.Package.Identity.SetAttribute('Name', $Name)
$manifest.Package.Identity.SetAttribute('Publisher', $Publisher)
$manifest.Package.Identity.SetAttribute('Version', "$version.0")
$manifest.Package.Properties.PublisherDisplayName = $PublisherDisplayName
$work = Join-Path $app 'obj\package'
New-Item -ItemType Directory -Force $work | Out-Null
$manifestCopy = Join-Path $work 'Package.appxmanifest'
$manifest.Save($manifestCopy)

# 3. Build and sign.
$tools = ([xml](Get-Content -Raw (Join-Path $root 'Directory.Packages.props'))).SelectSingleNode("//PackageVersion[@Include='Microsoft.Windows.SDK.BuildTools']").Version
$packages = $(if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' })
foreach ($one in $Platform) {
    $built = Join-Path $work "msix-$one"
    & dotnet build (Join-Path $app 'PreviewClone.App.csproj') -c Release "-p:Platform=$one" -p:PreviewClonePackage=true "-p:PreviewClonePackageManifest=$manifestCopy" "-p:AppxPackageDir=$built\" -v:q -nologo
    if ($LASTEXITCODE -ne 0) { throw "The build for $one failed." }
    $source = Get-ChildItem $built -Recurse -Filter "*_$($version).0_$one.msix" | Sort-Object LastWriteTime | Select-Object -Last 1
    if (-not $source) { throw "The build for $one made no package." }
    $target = Join-Path $Output "Preview-$version-$one.msix"
    Copy-Item -Force -LiteralPath $source.FullName $target
    if ($certificate) {
        $signtool = Get-ChildItem (Join-Path $packages "microsoft.windows.sdk.buildtools\$tools\bin") -Recurse -Filter signtool.exe | Where-Object { $_.Directory.Name -eq 'x64' } | Select-Object -First 1
        $store = $(if ($certificate.PSParentPath -like '*LocalMachine*') { @('/sm') } else { @() })
        & $signtool.FullName sign /q /fd SHA256 /sha1 $certificate.Thumbprint @store $target
        if ($LASTEXITCODE -ne 0) { throw "Signing $target failed." }
        $signature = Get-AuthenticodeSignature -LiteralPath $target
        if ($signature.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) { throw "$target is not signed with $($certificate.Thumbprint)." }
    }

    Write-Output "$target ($([math]::Round((Get-Item $target).Length / 1MB)) MB$(if ($certificate) { ', signed' } else { ', not signed' }))"
}

if ($certificate) {
    Export-Certificate -Cert $certificate -FilePath (Join-Path $Output 'Preview.cer') | Out-Null
    Copy-Item -Force (Join-Path $PSScriptRoot 'Install-Package.ps1') (Join-Path $Output 'Install.ps1')
}
