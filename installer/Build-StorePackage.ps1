# Builds the Microsoft Store package, the only Windows form: artifacts\store\MessageLink-Store-<version>.msix, x64, from
# artifacts\publish (Publish-App.ps1 makes and checks it) and installer\Package.appxmanifest.
# The Store signs what it publishes, so the upload package is unsigned and needs no certificate. Nothing here talks to
# Partner Center or submits anything: upload the .msix by hand in the submission's Packages page.
#
#   powershell -NoProfile -File installer\Build-StorePackage.ps1
#
# The identity defaults are the Partner Center reservation's. -SkipPublish packs the artifacts\publish already there.
#
# -LocalTest makes artifacts\store\MessageLink-StoreTest-<version>.msix to install on a test PC instead: its own identity (so it
# never takes the Store copy's place or data), "Message Link (Store test)" in Start, and the same alias, MessageLink.exe. Windows
# installs no unsigned package that holds a program ("an unsigned package cannot include Executable activations", 0x80073D2B),
# so it is signed with a throwaway certificate made for the purpose (30 days, its private key deleted after
# signing) and the certificate is left beside it as MessageLink-StoreTest-<version>.cer. Installing it needs that certificate
# trusted, which changes the PC's security settings and is done by hand, in an elevated PowerShell, or done inside Windows
# Sandbox (which is elevated and thrown away):
#   Import-Certificate -FilePath artifacts\store\MessageLink-StoreTest-<version>.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
#   Add-AppxPackage -Path artifacts\store\MessageLink-StoreTest-<version>.msix
# It goes with Remove-AppxPackage (Get-AppxPackage wrenchware.MessagesStoreTest).PackageFullName, which removes its LocalState
# with it; remove the certificate from Trusted People afterwards. Never start it without MESSAGELINK_DATA_ROOT (a plain start opens the real data):
# through the alias, which keeps the caller's environment: $env:MESSAGELINK_DATA_ROOT = '<scratch>'; MessageLink.exe.
# Without the variable it would use its own empty LocalState, not the real data, but it would still be a real launch.
param(
    # The Partner Center reservation (Product identity page): Store ID 9MZ2X0ZWHD9H, package family
    # Wrenchware.Switchboard-MessagesforWindows_6fydrza726ev4. Public values, not secrets.
    [string]$IdentityName = 'Wrenchware.Switchboard-MessagesforWindows',
    [string]$Publisher = 'CN=2FF27026-D288-4721-AF75-758FA73DF3A2',
    [string]$PublisherDisplayName = 'Wrenchware',
    # Package/Properties/DisplayName: the Store title, and the Store listing's product name must be the same. Must be a
    # name reserved for the app.
    [string]$DisplayName = 'Message Link',
    # VisualElements/DisplayName: the name in Start, the taskbar and Windows' notification settings. Partner Center checks it
    # against the reserved names too; "Messages" could not be reserved. The identity name above keeps
    # "Switchboard": it is fixed at the reservation and shows only in package folder names.
    [string]$TileName = 'Message Link',
    [switch]$LocalTest,
    # Also a copy of the Store package itself, identity and publisher unchanged, signed with the build PC's one test certificate, whose
    # subject is the Store publisher's: MessageLink-StoreSigned-<version>.msix, the copy test PCs install, and the one
    # tools\Test-StorePackage.ps1 checks. The upload file stays unsigned.
    [switch]$StoreIdentityTest,
    [switch]$SkipPublish
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
# The alias is the program's own name: a launch through it arrives at a running copy with the alias's path at the head of its
# command line, and App knows that head by the file name MessageLink.exe (a test alias named otherwise was read as a shared
# file, and its --quit ignored). The test and Store packages cannot both own it; Windows asks which one.
$alias = 'MessageLink.exe'
if ($LocalTest) {
    $IdentityName = 'wrenchware.MessagesStoreTest'
    $Publisher = 'CN=wrenchware Message Link local test'
    $PublisherDisplayName = 'wrenchware'
    $DisplayName = 'Message Link (Store test)'
    $TileName = 'Message Link (Store test)'
}

$kit = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\makeappx.exe" -ErrorAction SilentlyContinue |
    Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (-not $kit) { throw 'makeappx.exe was not found: install the Windows SDK (winget install Microsoft.WindowsSDK.10.0.26100).' }

$publish = Join-Path $root 'artifacts\publish'
if (-not $SkipPublish) { & (Join-Path $PSScriptRoot 'Publish-App.ps1') | Out-Null }
if (-not (Test-Path -LiteralPath (Join-Path $publish 'MessageLink.exe'))) { throw 'artifacts\publish has no MessageLink.exe; run without -SkipPublish.' }
# The native probes are test code only Debug builds carry (MessageLink.App.csproj); checked here, on the folder packaged, so a
# -SkipPublish package of an older publish is held to it too.
& (Join-Path $root 'tools\Test-NoProbes.ps1') -Assembly (Join-Path $publish 'MessageLink.dll')

# The Store wants four parts with the last 0 (it keeps that one for itself).
$product = (Get-Item (Join-Path $publish 'MessageLink.exe')).VersionInfo.ProductVersion -replace '\+.*$', ''
$parts = @($product.Split('.') | ForEach-Object { [int]$_ })
while ($parts.Count -lt 3) { $parts += 0 }
$version = "$($parts[0]).$($parts[1]).$($parts[2]).0"

$store = Join-Path $root 'artifacts\store'
$layout = Join-Path $store 'layout'
if (Test-Path $layout) { Remove-Item $layout -Recurse -Force }
New-Item -ItemType Directory -Force $layout | Out-Null
Copy-Item (Join-Path $publish '*') $layout -Recurse -Force

# Message Link in Windows Terminal (Package.appxmanifest, windows.appExtension): Terminal reads a packaged app's profile fragments from
# Public\Fragments, not from LOCALAPPDATA. The fragment is mlink's own, printed for a package: its profile runs mlink through the package's alias
# (mlink.exe), and its icon is the picture beside it, which Terminal 1.24 and later look for there. It reads and writes nothing else.
$fragments = Join-Path $layout 'Public\Fragments'
New-Item -ItemType Directory -Force $fragments | Out-Null
$fragment = & (Join-Path $layout 'mlink.exe') terminal-profile --print --packaged
if ($LASTEXITCODE -ne 0 -or -not $fragment) { throw 'mlink terminal-profile --print --packaged failed.' }
[IO.File]::WriteAllText((Join-Path $fragments 'message-link.json'), (($fragment -join "`r`n") + "`r`n"), (New-Object System.Text.UTF8Encoding $false))
Copy-Item (Join-Path $root 'src\MessageLink.App\Assets\AppIcon.png') (Join-Path $fragments 'AppIcon.png')

# The Start, taskbar and Store pictures, from the artwork as AppIcon.ico has it, cropped to a small margin (installer\New-AppIcon.ps1):
# assets\app-icon.png, with its wide margin, drew 70% of the slot where the installed copy's icon draws 95%. One plain file per slot.
# The taskbar and Start's list also take a picture per size marked unplated (light and dark): with only the plain one, Windows set
# the icon on a square of the accent colour (seen on a PC and in Windows Sandbox).
Add-Type -AssemblyName System.Drawing
$source = [System.Drawing.Image]::FromFile((Join-Path $root 'src\MessageLink.App\Assets\AppIcon.png'))
try {
    $assets = Join-Path $layout 'Assets\Store'
    New-Item -ItemType Directory -Force $assets | Out-Null
    # Name, width, height, and how much of the shorter side the icon fills (Microsoft's tile guidance pads the larger tiles).
    $slots = @(@('StoreLogo', 50, 50, 1.0), @('Square44x44Logo', 44, 44, 1.0), @('Square71x71Logo', 71, 71, 0.75),
        @('Square150x150Logo', 150, 150, 0.66), @('Wide310x150Logo', 310, 150, 0.66), @('Square310x310Logo', 310, 310, 0.66))
    foreach ($size in 16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256) {
        foreach ($form in 'unplated', 'lightunplated') { $slots += , @("Square44x44Logo.targetsize-${size}_altform-$form", $size, $size, 1.0) }
    }
    foreach ($slot in $slots) {
        $name, $width, $height, $fill = $slot
        $bitmap = New-Object System.Drawing.Bitmap $width, $height
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
            $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $graphics.Clear([System.Drawing.Color]::Transparent)
            $side = [int][Math]::Round([Math]::Min($width, $height) * $fill)
            $graphics.DrawImage($source, [int](($width - $side) / 2), [int](($height - $side) / 2), $side, $side)
        } finally { $graphics.Dispose() }
        $bitmap.Save((Join-Path $assets "$name.png"), [System.Drawing.Imaging.ImageFormat]::Png)
        $bitmap.Dispose()
    }
} finally { $source.Dispose() }

$escape = { param($text) [System.Security.SecurityElement]::Escape($text) }
$manifest = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Package.appxmanifest'))
foreach ($token in @{ IdentityName = $IdentityName; Publisher = $Publisher; Version = $version; DisplayName = $DisplayName
        PublisherDisplayName = $PublisherDisplayName; TileName = $TileName; Alias = $alias }.GetEnumerator()) {
    $manifest = $manifest.Replace('$' + $token.Key + '$', (& $escape $token.Value))
}
if ($manifest -match '\$[A-Za-z]+\$') { throw "Package.appxmanifest still holds $($Matches[0])." }
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest, (New-Object System.Text.UTF8Encoding $false))

# A packaged WinUI app looks its XAML resources up in resources.pri at the package root, an unpackaged one in <exe>.pri, and
# a package's index must be named after its identity: a copy of MessageLink.pri under another name ran, but the certification kit
# failed it ("must contain a resource map with a name that matches the package name"). MessageLink.pri is merged
# whole into one named for the package (installer\StorePackage.priconfig.xml), with the pictures. Its names run from the folder
# it is given, and they have to be the manifest's (Assets\Store\...), so it is given a folder holding only those two: from the
# layout itself it would index every program as a resource.
$makepri = Join-Path $kit.DirectoryName 'makepri.exe'
$indexed = Join-Path $store 'indexed'
if (Test-Path $indexed) { Remove-Item $indexed -Recurse -Force }
New-Item -ItemType Directory -Force (Join-Path $indexed 'Assets') | Out-Null
Copy-Item (Join-Path $layout 'MessageLink.pri') $indexed
Copy-Item $assets (Join-Path $indexed 'Assets\Store') -Recurse
& $makepri new /pr $indexed /cf (Join-Path $PSScriptRoot 'StorePackage.priconfig.xml') /mn (Join-Path $layout 'AppxManifest.xml') `
    /of (Join-Path $layout 'resources.pri') /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'makepri new failed.' }
Remove-Item $indexed -Recurse -Force

$package = Join-Path $store ("MessageLink-$(if ($LocalTest) { 'StoreTest' } else { 'Store' })-$version.msix")
& $kit.FullName pack /d $layout /p $package /o | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'makeappx pack failed.' }
# The package to sign, if any: the test package, or a copy of the Store one (the Store signs what it publishes itself).
$signed = if ($LocalTest) { $package } elseif ($StoreIdentityTest) { Join-Path $store "MessageLink-StoreSigned-$version.msix" }
if ($StoreIdentityTest -and -not $LocalTest) { Copy-Item -LiteralPath $package $signed -Force }
if ($signed) {
    $signtool = Join-Path $kit.DirectoryName 'signtool.exe'
    # Code signing only, no CA: it is good for nothing but packages with this publisher, and only where someone trusts it.
    $extensions = @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
    if ($LocalTest) {
        # The local test package: a throwaway, a month at most, its private key deleted once the package is signed.
        $certificate = New-SelfSignedCertificate -Type Custom -Subject $Publisher -KeyUsage DigitalSignature -FriendlyName 'Message Link Store test package (throwaway)' `
            -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddDays(30) -TextExtension $extensions
    } else {
        # The StoreSigned copy test PCs install: one test certificate, kept on this build PC in CurrentUser\My with a
        # private key that cannot be exported, so a PC trusts it once rather than piling up a certificate per release in LocalMachine\TrustedPeople. The key never
        # leaves this PC: only the public .cer goes beside the package. Made here the first time, and again only when the one kept has under 60 days left, which
        # every PC then has to trust once more (said below).
        $friendly = 'Message Link test signing'
        $certificate = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
            Where-Object { $_.FriendlyName -eq $friendly -and $_.Subject -eq $Publisher -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(60) } |
            Sort-Object NotAfter -Descending | Select-Object -First 1
        if (-not $certificate) {
            $certificate = New-SelfSignedCertificate -Type Custom -Subject $Publisher -KeyUsage DigitalSignature -FriendlyName $friendly -KeyExportPolicy NonExportable `
                -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears(5) -TextExtension $extensions
            Write-Warning "A new test signing certificate ($($certificate.Thumbprint), until $($certificate.NotAfter.ToString('yyyy-MM-dd'))): every PC that installs this package must trust its .cer once more."
        }
    }
    try {
        & $signtool sign /q /fd SHA256 /sha1 $certificate.Thumbprint $signed | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'signtool sign failed.' }
        Export-Certificate -Cert $certificate -FilePath ([IO.Path]::ChangeExtension($signed, '.cer')) | Out-Null
    } finally {
        # A throwaway's private key goes as soon as the package is signed: nothing else can ever be signed with it.
        if ($LocalTest) { Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($certificate.Thumbprint)" -DeleteKey }
    }
}
Get-Item $package | ForEach-Object FullName
if ($signed -and $signed -ne $package) { $signed }
