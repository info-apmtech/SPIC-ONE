<#
.SYNOPSIS
    Writes SPICONE.appinstaller for a built SPIC ONE .msix (Windows auto-update feed).

.DESCRIPTION
    docs/app-updates.md and docs/store-publishing.md section 3.1. Windows App Installer reads this
    file from BaseUrl every time SPIC ONE starts; when it names a newer .msix, Windows installs it.
    The package name, publisher and version are read from the .msix itself, so they always match.

    Upload BOTH files to BaseUrl after every release:
        <BaseUrl>SPICONE.appinstaller          (same name every release: users' PCs check this URL)
        <BaseUrl><the .msix file name>

    Users install once by opening <BaseUrl>SPICONE.appinstaller in a browser.

.EXAMPLE
    .\deploy\windows\New-AppInstaller.ps1 -MsixPath .\SPIC.MauiBlazorApp\SPIC.MauiBlazorApp\AppPackages\SPIC.MauiBlazorApp_1.6.0.9_Test\SPIC.MauiBlazorApp_1.6.0.9_x64.msix -BaseUrl https://spiconeapp.z29.web.core.windows.net/windows/
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $MsixPath,
    # HTTPS folder the files are served from, ending in /.
    [Parameter(Mandatory = $true)] [string] $BaseUrl,
    # Where to write SPICONE.appinstaller. Default: next to the .msix.
    [string] $OutDir,
    # Default: Windows checks on every start and makes the user wait for a newer version (a few
    # seconds) so everyone is on the latest build. With -NoBlock the update installs in the
    # background and applies on the next start instead.
    [switch] $NoBlock
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $MsixPath)) { throw "MSIX not found: $MsixPath" }
if (-not $BaseUrl.StartsWith('https://')) { throw 'BaseUrl must be https:// (App Installer refuses plain http).' }
if (-not $BaseUrl.EndsWith('/')) { $BaseUrl = "$BaseUrl/" }

$msix = (Resolve-Path -LiteralPath $MsixPath).Path
if (-not $OutDir) { $OutDir = Split-Path -Parent $msix }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# Read <Identity> from AppxManifest.xml inside the package (an .msix is a zip file).
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($msix)
try {
    $entry = $zip.Entries | Where-Object { $_.FullName -eq 'AppxManifest.xml' } | Select-Object -First 1
    if (-not $entry) { throw 'AppxManifest.xml not found inside the .msix.' }
    $reader = New-Object System.IO.StreamReader($entry.Open())
    try { [xml] $manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
}
finally { $zip.Dispose() }

$identity = $manifest.Package.Identity
$name = $identity.Name
$publisher = $identity.Publisher
$version = $identity.Version
$arch = $identity.ProcessorArchitecture
if (-not $arch) { $arch = 'x64' }

if ($publisher -eq 'CN=User Name') {
    Write-Warning ('Publisher is still the template placeholder "CN=User Name". Set Publisher in ' +
        'Platforms/Windows/Package.appxmanifest to the signing certificate subject before a real release.')
}

$msixFile = Split-Path -Leaf $msix
$feedUrl = "${BaseUrl}SPICONE.appinstaller"
$packageUrl = "$BaseUrl$([Uri]::EscapeDataString($msixFile))"
$block = if ($NoBlock) { 'false' } else { 'true' }

$settings = New-Object System.Xml.XmlWriterSettings
$settings.Indent = $true
$settings.Encoding = New-Object System.Text.UTF8Encoding($false)
$outPath = Join-Path $OutDir 'SPICONE.appinstaller'
$w = [System.Xml.XmlWriter]::Create($outPath, $settings)
try {
    $ns = 'http://schemas.microsoft.com/appx/appinstaller/2018'
    $w.WriteStartDocument()
    $w.WriteStartElement('AppInstaller', $ns)
    $w.WriteAttributeString('Uri', $feedUrl)
    $w.WriteAttributeString('Version', $version)

    $w.WriteStartElement('MainPackage', $ns)
    $w.WriteAttributeString('Name', $name)
    $w.WriteAttributeString('Publisher', $publisher)
    $w.WriteAttributeString('Version', $version)
    $w.WriteAttributeString('ProcessorArchitecture', $arch)
    $w.WriteAttributeString('Uri', $packageUrl)
    $w.WriteEndElement()

    $w.WriteStartElement('UpdateSettings', $ns)
    $w.WriteStartElement('OnLaunch', $ns)
    $w.WriteAttributeString('HoursBetweenUpdateChecks', '0')
    $w.WriteAttributeString('ShowPrompt', $block)
    $w.WriteAttributeString('UpdateBlocksActivation', $block)
    $w.WriteEndElement()
    # Also check every 8 hours in the background, even while SPIC ONE is closed.
    $w.WriteElementString('AutomaticBackgroundTask', $ns, '')
    $w.WriteEndElement()

    $w.WriteEndElement()
    $w.WriteEndDocument()
}
finally { $w.Dispose() }

Write-Host "Wrote $outPath"
Write-Host "  package  $name $version ($arch)"
Write-Host "  upload   $outPath  ->  $feedUrl"
Write-Host "  upload   $msix  ->  $packageUrl"
Write-Host "Then set AppUpdates__Windows__LatestVersion=$($version -replace '\.\d+$','') and AppUpdates__Windows__UpdateUrl=$feedUrl on the API."
