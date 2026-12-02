# Publishes an isolated development copy. Does not install or start it.
param()
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$bundleRoot = Join-Path $repoRoot 'artifacts\merged-conversations'
$appRoot = Join-Path $bundleRoot 'app'
# Each helper present and built from its current source, as the installer requires (HelperStamp.ps1).
$stale = @(foreach ($provider in 'GoogleMessages', 'Messenger', 'GoogleVoice', 'Instagram') {
    try { & (Join-Path $PSScriptRoot 'HelperStamp.ps1') -Provider $provider } catch { $_.Exception.Message }
})
if ($stale.Count -gt 0) { throw ($stale -join [Environment]::NewLine) }
New-Item -ItemType Directory -Force -Path $bundleRoot | Out-Null
if (Test-Path -LiteralPath $appRoot) {
    $resolvedAppRoot = (Resolve-Path -LiteralPath $appRoot).ProviderPath
    $expectedAppRoot = [System.IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts\merged-conversations\app'))
    if (-not $resolvedAppRoot.Equals($expectedAppRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
        ((Get-Item -LiteralPath $appRoot).Attributes -band [System.IO.FileAttributes]::ReparsePoint) -or
        @(Get-ChildItem -LiteralPath $appRoot -Recurse -Force | Where-Object { $_.Attributes -band [System.IO.FileAttributes]::ReparsePoint }).Count -gt 0) {
        throw 'Refusing to replace a development output folder outside the expected workspace path or containing links.'
    }
    Remove-Item -LiteralPath $resolvedAppRoot -Recurse -Force
}
& dotnet publish (Join-Path $repoRoot 'src\MessageLink.App\MessageLink.App.csproj') -c Debug -p:Platform=x64 -p:RestoreLockedMode=true -p:MergedDevelopmentBuild=true -o $appRoot
if ($LASTEXITCODE -ne 0) { throw 'Development publish failed.' }
# As in the installer: unpackaged WinUI publish omits compiled XAML and its resource index, and the .xbf set is the
# project's own XAML files rather than whatever the build folder holds.
$buildRoot = Join-Path $repoRoot 'src\MessageLink.App\bin\x64\Debug\net10.0-windows10.0.22621.0\win-x64'
$project = Join-Path $repoRoot 'src\MessageLink.App'
$xbf = @(Get-ChildItem -LiteralPath $project -Recurse -Filter *.xaml -File |
    Where-Object { $_.FullName.Substring($project.Length) -notmatch '^\\(bin|obj)\\' } |
    ForEach-Object { [IO.Path]::ChangeExtension($_.FullName.Substring($project.Length + 1), '.xbf') })
if ($xbf.Count -eq 0) { throw 'No XAML files found under src\MessageLink.App.' }
# Only the resource indexes the installer takes (installer\Publish-App.ps1), never one a build under an earlier program name left behind.
$priNames = 'MessageLink.pri', 'Microsoft.UI.pri', 'Microsoft.UI.Xaml.Controls.pri', 'Microsoft.Windows.Workloads.pri', 'Microsoft.WindowsAppRuntime.pri'
$otherPri = @(Get-ChildItem -LiteralPath $buildRoot -Recurse -Filter *.pri -File | Where-Object Name -notin $priNames | ForEach-Object { $_.FullName.Substring($buildRoot.Length + 1) })
if ($otherPri.Count -gt 0) { Write-Warning "Not copied, not a resource index this app ships: $($otherPri -join ', ')." }
$resources = @($priNames) + $xbf
foreach ($relative in $resources) {
    $source = Join-Path $buildRoot $relative
    if (-not (Test-Path -LiteralPath $source)) { throw "The Debug build is missing $relative." }
    $target = Join-Path $appRoot $relative
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
    Copy-Item -LiteralPath $source -Destination $target -Force
}
foreach ($required in @('MessageLink.exe', 'MessageLink.pri') + $xbf) {
    if (-not (Test-Path -LiteralPath (Join-Path $appRoot $required))) { throw "Development publish is missing $required." }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Start-MergedDev.ps1') -Destination (Join-Path $bundleRoot 'Start-MergedDev.ps1') -Force
$manifest = Get-ChildItem -LiteralPath $appRoot -File -Recurse | Sort-Object FullName | ForEach-Object {
    [pscustomobject]@{ File = $_.FullName.Substring($appRoot.Length + 1); SHA256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
}
$manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $bundleRoot 'SHA256.json') -Encoding utf8
Write-Output "Development build prepared in $bundleRoot. Installed Messages was not changed."
