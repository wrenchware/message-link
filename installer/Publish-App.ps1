# Publishes the app, the Message Link Server and mlink (Release, x64) into artifacts\publish and checks it: the folder the Store package
# (Build-StorePackage.ps1) is made from, the only Windows form since the per-user installer was retired.
# Requires the four helper binaries, each built by its Build.ps1 (helpers\GoogleMessages, helpers\Messenger, helpers\GoogleVoice,
# helpers\Instagram). The app is self-contained: .NET 10 and the Windows App Runtime ship inside it, so a clean Windows 11 PC needs
# nothing installed first. Framework-dependent, a clean PC showed "You must install .NET Desktop Runtime" and, with .NET
# but no Windows App Runtime 2.4, quit at launch with no message (Windows Sandbox).
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
# Present is not enough: a helper whose Go source changed after its last Build.ps1 would ship silently. Each Build.ps1
# records the source it built from, and this refuses a helper whose record no longer matches (tools\HelperStamp.ps1).
# Every stale helper is named in one failure, so one run shows all the Build.ps1 scripts to rerun.
$stale = @(foreach ($provider in 'GoogleMessages', 'Messenger', 'GoogleVoice', 'Instagram') {
    try { & (Join-Path $root 'tools\HelperStamp.ps1') -Provider $provider } catch { $_.Exception.Message }
})
if ($stale.Count -gt 0) { throw ($stale -join [Environment]::NewLine) }
# THIRD_PARTY_NOTICES.md lists what actually ships: the Go modules recorded in the helper binaries just checked and the
# NuGet packages in the lock files the publish below restores from. It is regenerated here, before publish copies it
# into the output, so a helper or package change cannot ship with a stale list. It takes a second or two, reads only
# local caches, and rewrites the file only when the listing changed; commit the change it makes.
& (Join-Path $root 'tools\New-ThirdPartyNotices.ps1') -RepoRoot $root

$publish = Join-Path $root 'artifacts\publish'
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
# RestoreLockedMode fails the publish if any dependency would differ from the committed packages.lock.json files
# instead of silently rewriting them. The project file already targets win-x64; passing -r here as well would apply
# the runtime to the shared libraries too and give their lock files a section the solution build does not. NuGet audit
# stays on: a known vulnerability fails the publish, while an unreachable advisory service is only a warning
# (Directory.Build.props).
dotnet publish (Join-Path $root 'src\MessageLink.App\MessageLink.App.csproj') -c Release -p:Platform=x64 -p:RestoreLockedMode=true --self-contained true -o $publish
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
# MessageLinkServer.exe goes into the same folder: one runtime, one set of MessageLink.*.dll, one
# copy of each helper, and the two programs find each other's files beside them. It is published to a staging folder first
# so that nothing the app's publish made can be overwritten: every file both publishes make must be byte-identical
# (SHA-256), and a file that is not fails this script, naming it. Only the files the app did not make are then copied in.
# Each program keeps its own .dll, .deps.json and .runtimeconfig.json (MessageLink.* and MessageLinkServer.*), which have
# different names and never meet. The server compiles ahead of time (PublishReadyToRun in its project) as the app does;
# without that, the same MessageLink.*.dll would differ between the two.
$serverStage = Join-Path $root 'artifacts\publish-server'
if (Test-Path $serverStage) { Remove-Item $serverStage -Recurse -Force }
dotnet publish (Join-Path $root 'src\MessageLink.Server.Windows\MessageLink.Server.Windows.csproj') -c Release -p:Platform=x64 -p:RestoreLockedMode=true --self-contained true -o $serverStage
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of the server failed.' }
$differing = New-Object System.Collections.Generic.List[string]
$serverOnly = New-Object System.Collections.Generic.List[string]
$sameBuild = New-Object System.Collections.Generic.List[string]
$sharedCount = 0
# The one exception: the server's network door brings ASP.NET Core's runtime pack, which carries the two dependency-injection assemblies
# the app takes from NuGet. Both are the same release (the same assembly and file version), but the runtime pack's copy was compiled ahead of time by
# Microsoft and the app's by its own publish, so their bytes differ. Named here, and only these, and only at the same assembly and file version: the app's
# copy is kept for both programs (nothing is overwritten), and the line below says so. Any other difference still stops the build.
$sameBuildAllowed = 'Microsoft.Extensions.DependencyInjection.dll', 'Microsoft.Extensions.DependencyInjection.Abstractions.dll'
foreach ($file in @(Get-ChildItem $serverStage -Recurse -File | Sort-Object FullName)) {
    $relative = $file.FullName.Substring($serverStage.Length + 1)
    $existing = Join-Path $publish $relative
    if (-not (Test-Path -LiteralPath $existing)) { $serverOnly.Add($relative); continue }
    $sharedCount++
    if ((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $existing -Algorithm SHA256).Hash) {
        if ($sameBuildAllowed -contains $relative -and
            [Reflection.AssemblyName]::GetAssemblyName($file.FullName).Version -eq [Reflection.AssemblyName]::GetAssemblyName($existing).Version -and
            $file.VersionInfo.FileVersion -eq (Get-Item -LiteralPath $existing).VersionInfo.FileVersion) { $sameBuild.Add($relative) }
        else { $differing.Add($relative) }
    }
}
if ($differing.Count -gt 0) {
    throw "The app and the server publish $($differing.Count) file(s) of the same name with different contents; the first is $($differing[0]) (all: $($differing -join ', ')). Nothing was overwritten."
}
foreach ($relative in $serverOnly) {
    $target = Join-Path $publish $relative
    New-Item -ItemType Directory -Force (Split-Path -Parent $target) | Out-Null
    Copy-Item -LiteralPath (Join-Path $serverStage $relative) $target
}
Remove-Item $serverStage -Recurse -Force
Write-Host "Server published: $($sharedCount - $sameBuild.Count) file(s) shared with the app are byte-identical, $($serverOnly.Count) are the server's own."
if ($sameBuild.Count -gt 0) { Write-Host "Both programs use the app's copy of the same release of: $($sameBuild -join ', ')." }
# mlink.exe, Message Link in a terminal, goes in the same way: a staging folder, every file it shares with what is already here
# byte-identical (SHA-256) or the script stops naming it, and only its own files (mlink.exe, .dll, .deps.json, .runtimeconfig.json, .pdb) copied in.
# Two things make the shared files match. Its Windows build targets the app's Windows framework (its project also targets plain net10.0, for Linux), so
# its packages resolve to the same Windows builds the app ships: plain net10.0 got CommunityToolkit.Mvvm and SQLitePCLRaw's provider of the same version
# but other contents, and that Mvvm needs WinRT.Runtime. And it is compiled ahead of time as the app is. Its project names two runtimes, so it is
# restored on its own, locked and given none (a publish given -r would restore every referenced library for that runtime and rewrite their lock files),
# and the publish, which needs the runtime, does not restore again.
$mlinkStage = Join-Path $root 'artifacts\publish-mlink'
if (Test-Path $mlinkStage) { Remove-Item $mlinkStage -Recurse -Force }
$mlinkProject = Join-Path $root 'src\MessageLink.Terminal\MessageLink.Terminal.csproj'
& dotnet restore $mlinkProject -p:Platform=x64 -p:RestoreLockedMode=true -p:SelfContained=true -p:PublishReadyToRun=true
if ($LASTEXITCODE -ne 0) { throw 'dotnet restore of mlink failed (locked mode refuses a dependency graph that differs from its lock file).' }
& dotnet publish $mlinkProject -c Release -f net10.0-windows10.0.22621.0 -p:Platform=x64 --no-restore -r win-x64 --self-contained true -p:PublishReadyToRun=true -o $mlinkStage
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of mlink failed.' }
$mlinkDiffering = New-Object System.Collections.Generic.List[string]
$mlinkOnly = New-Object System.Collections.Generic.List[string]
$mlinkShared = 0
foreach ($file in @(Get-ChildItem $mlinkStage -Recurse -File | Sort-Object FullName)) {
    $relative = $file.FullName.Substring($mlinkStage.Length + 1)
    $existing = Join-Path $publish $relative
    if (-not (Test-Path -LiteralPath $existing)) { $mlinkOnly.Add($relative); continue }
    $mlinkShared++
    if ((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $existing -Algorithm SHA256).Hash) { $mlinkDiffering.Add($relative) }
}
if ($mlinkDiffering.Count -gt 0) {
    throw "mlink and the app publish $($mlinkDiffering.Count) file(s) of the same name with different contents; the first is $($mlinkDiffering[0]) (all: $($mlinkDiffering -join ', ')). Nothing was overwritten."
}
$mlinkStray = @($mlinkOnly | Where-Object { $_ -notlike 'mlink.*' })
if ($mlinkStray.Count -gt 0) { throw "mlink's publish holds files the app's does not, beyond its own: $($mlinkStray -join ', ')." }
foreach ($relative in $mlinkOnly) { Copy-Item -LiteralPath (Join-Path $mlinkStage $relative) (Join-Path $publish $relative) }
Remove-Item $mlinkStage -Recurse -Force
Write-Host "mlink published: $mlinkShared file(s) shared with the app are byte-identical, $($mlinkOnly.Count) are its own."
# Publish omits the unpackaged app's compiled XAML (.xbf) and resource index (.pri); without them the app cannot start.
# The .xbf set is the project's own XAML files, not whatever the build folder holds: one missing (a conversation's view,
# the message bubble) fails the moment it is first shown, and one left behind by a deleted XAML file is dead weight.
$build = Join-Path $root 'src\MessageLink.App\bin\x64\Release\net10.0-windows10.0.22621.0\win-x64'
$project = Join-Path $root 'src\MessageLink.App'
$xbf = @(Get-ChildItem $project -Recurse -Filter *.xaml -File |
    Where-Object { $_.FullName.Substring($project.Length) -notmatch '^\\(bin|obj)\\' } |
    ForEach-Object { [IO.Path]::ChangeExtension($_.FullName.Substring($project.Length + 1), '.xbf') })
if ($xbf.Count -eq 0) { throw 'No XAML files found under src\MessageLink.App.' }
# The program's resource index is MessageLink.pri and the rest are the Windows App SDK's. Only these names are taken: a build made under
# an earlier program name leaves that name's index in the build folder, which must never ship beside it, and an index a new SDK adds is
# named here on purpose rather than picked up. Tools\Build-MergedDev.ps1 takes the same list.
$priNames = 'MessageLink.pri', 'Microsoft.UI.pri', 'Microsoft.UI.Xaml.Controls.pri', 'Microsoft.Windows.Workloads.pri', 'Microsoft.WindowsAppRuntime.pri'
$otherPri = @(Get-ChildItem $build -Recurse -Filter *.pri -File | Where-Object Name -notin $priNames | ForEach-Object { $_.FullName.Substring($build.Length + 1) })
if ($otherPri.Count -gt 0) { Write-Warning "Not published, not a resource index this app ships: $($otherPri -join ', ')." }
$resources = @($priNames) + $xbf
foreach ($relative in $resources) {
    $source = Join-Path $build $relative
    if (-not (Test-Path -LiteralPath $source)) { throw "The Release build is missing $relative." }
    $target = Join-Path $publish $relative
    New-Item -ItemType Directory -Force (Split-Path -Parent $target) | Out-Null
    Copy-Item -LiteralPath $source $target -Force
}
# The license files ship beside the helpers they cover (THIRD_PARTY_NOTICES.md).
$licenses = 'THIRD_PARTY_NOTICES.md', 'GOOGLE_MESSAGES_LICENSE.txt', 'MESSENGER_LICENSE.txt', 'MAUTRIX_META_LICENSE_EXCEPTIONS.txt',
    'GOOGLE_VOICE_LICENSE.txt', 'GOOGLE_VOICE_LICENSE_EXCEPTIONS.txt',
    'licenses\SMBLibrary\NOTICE.txt', 'licenses\SMBLibrary\LGPL-3.0.txt', 'licenses\SMBLibrary\GPL-3.0.txt', 'licenses\SMBLibrary\source-1.5.8.1.zip'
# Without the runtime's Insights resource DLL, Windows notifications fail to register (MessageLink.App.csproj).
foreach ($required in @('MessageLink.exe', 'MessageLink.pri', 'Microsoft.WindowsAppRuntime.Insights.Resource.dll', 'gmessages-helper.exe', 'messenger-helper.exe', 'gvoice-helper.exe', 'instagram-helper.exe', 'messages-tailnet.exe', 'tailnet-helper.exe',
        'MessageLinkServer.exe', 'MessageLinkServer.dll', 'MessageLinkServer.deps.json', 'MessageLinkServer.runtimeconfig.json', 'SMBLibrary.dll',
        'mlink.exe', 'mlink.dll', 'mlink.deps.json', 'mlink.runtimeconfig.json', 'Assets\AppIcon.ico') + $xbf + $licenses) {
    if (-not (Test-Path -LiteralPath (Join-Path $publish $required))) { throw "Published app is missing $required." }
}
# Nothing under the programs' project names: Task Manager, Restart Manager and the install folder show MessageLink,
# MessageLinkServer and mlink (the server's assembly is MessageLinkServer, so a MessageLink.Server.Windows* file would be a build that ignored that).
$earlier = @('MessageLink.App*', 'MessageLink.Server.Windows*', 'MessageLink.Terminal*' | ForEach-Object { Get-ChildItem $publish -Recurse -File -Filter $_ } |
    ForEach-Object { $_.FullName.Substring($publish.Length + 1) })
if ($earlier.Count -gt 0) { throw "Published app still holds a program's project name: $($earlier -join ', ')." }

return $publish
