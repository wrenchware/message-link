# Closes Message Link and its helpers before a build, a release or an install (the repository guide's standing permission).
# A running MessageLink.exe is first asked to quit as the tray's Quit does (MessageLink.exe --quit): its drafts
# are saved and the next launch does not take the stop for a crash and show "Message Link closed unexpectedly". While a
# send is still going, a dialog is open or a draft could not be saved it refuses, and says why in app.log
# (`quit command refused reason=`), so it is asked again every 3 s: a send then finishes before anything is stopped.
# Whatever is still running after -WaitSeconds is stopped as before.
# A running MessageLinkServer.exe (the Message Link Server) is asked next, once the app has gone, with its
# own --quit: exit 0 it ended, 1 none answers for this data root, 2 it is still running (a mutation is in
# flight, so it is asked again every 3 s, as the app is). Only then is whatever is left stopped, and the script fails
# (exit 1) when anything is still running after that, so nothing builds or installs over files still in use.
#
# Only development copies are stopped unless -Installed is given: a build, the harness and a release's own build never
# touch an installed copy's files, and stopping the owner's installed Message Link before every build closed it many
# times a day. -Installed adds the installed copies (a Store package's, the per-user installer's) for an install over them.
#
#   powershell -NoProfile -File tools\Stop-MessageLink.ps1
#   powershell -NoProfile -File tools\Stop-MessageLink.ps1 -Installed    # before Add-AppxPackage
param([int]$WaitSeconds = 30, [switch]$Installed)
# Before the Message Link name the programs were Messages.exe and MessagesServer.exe, which take the same --quit, so an
# installed copy from before the rename is asked as one after it.
$apps = 'MessageLink', 'Messages'
$servers = 'MessageLinkServer', 'MessagesServer'
# mlink (the chat console in a terminal) loads the install folder's files too. It keeps nothing to save: a send it started
# is the server's from then on, and the server's journal answers for it, so it is simply stopped with whatever is left.
$terminals = @('mlink')
$companies = 'natv labs', 'wrenchware'
$names = $apps + $servers + $terminals + @('gmessages-helper', 'messenger-helper', 'gvoice-helper', 'instagram-helper', 'messages-tailnet', 'tailnet-helper')
# The app's, server's and terminal's names are common enough process names that only this app's own (its file names natv labs, or wrenchware before the rename) counts.
function Running { @(Get-Process -Name $names -ErrorAction SilentlyContinue | Where-Object { ($_.ProcessName -notin $apps -and $_.ProcessName -notin $servers -and $_.ProcessName -notin $terminals) -or $_.Company -in $companies } | Where-Object { $Installed -or -not (IsInstalledCopy $_) }) }
# An installed copy runs from a Store package's folder or the per-user installer's; one whose path can't be read is
# counted as installed, since a development copy runs as the same user and its path can always be read.
$installRoots = @('Message Link', 'Messages') | ForEach-Object { Join-Path $env:LOCALAPPDATA "Programs\$_\" }
function IsInstalledCopy($process) {
    $path = $process.Path
    if (-not $path) { return $true }
    if ($path -like '*\WindowsApps\*') { return $true }
    foreach ($root in $installRoots) { if ($path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { return $true } }
    $false
}

# A Store package's copy (installer\Build-StorePackage.ps1) runs from its package folder, and a program there started by its path runs without the package's
# identity, so its --quit would ask the unpackaged copy's app or server instead. It is reached through the package's execution alias, which starts the app
# as the package: the alias under the package family's own folder, since the test and Store packages both declare MessageLink.exe and the bare alias starts
# whichever Windows chose. Null for a folder with no manifest or alias.
function Get-PackageAlias([string]$folder) {
    $manifest = Join-Path $folder 'AppxManifest.xml'
    if (-not (Test-Path -LiteralPath $manifest)) { return $null }
    $xml = [xml](Get-Content -LiteralPath $manifest -Raw)
    $alias = $xml.GetElementsByTagName('desktop:ExecutionAlias') | Select-Object -First 1 | ForEach-Object { $_.Alias }
    if (-not $alias) { return $null }
    $family = $null
    try { $family = Get-AppxPackage -ErrorAction Stop | Where-Object { $_.InstallLocation -eq $folder } | Select-Object -First 1 | ForEach-Object { $_.PackageFamilyName } } catch { }
    $own = if ($family) { Join-Path $env:LOCALAPPDATA "Microsoft\WindowsApps\$family\$alias" }
    $exact = [bool]($own -and (Test-Path -LiteralPath $own))
    $command = if ($exact) { $own } else { Join-Path $env:LOCALAPPDATA "Microsoft\WindowsApps\$alias" }
    if (-not (Test-Path -LiteralPath $command)) { return $null }
    # Exact: the alias is this package's own. The bare one may start another package's app, which for --quit-server could be one too old to know it.
    [pscustomobject]@{ Command = $command; Exact = $exact; Version = [version]$xml.Package.Identity.Version }
}

$running = Running
if (-not $running) {
    $kept = if (-not $Installed) { @(Get-Process -Name ($apps + $servers) -ErrorAction SilentlyContinue | Where-Object { $_.Company -in $companies -and (IsInstalledCopy $_) }) }
    Write-Host $(if ($kept) { 'Nothing running but the installed copy, which is left running (-Installed stops it).' } else { 'Nothing running.' })
    exit 0
}
# The installed copy's key is the one a plain launch reaches; a development copy with its own data folder has its own key
# and is simply stopped below.
# A build shell can carry a scratch data root. Remove it only for the installed --quit request, then restore it so the
# build and every subsequent development launch remain isolated.
# A new install's folder is Programs\Message Link; one upgraded from before the name keeps Programs\Messages.
$installerCopy = @('Message Link\MessageLink.exe', 'Messages\MessageLink.exe', 'Messages\Messages.exe') | ForEach-Object { Join-Path $env:LOCALAPPDATA "Programs\$_" } |
    Where-Object { $path = $_; (Test-Path -LiteralPath $path) -and ($running | Where-Object { $_.ProcessName -in $apps -and $_.Path -eq $path }) } | Select-Object -First 1
$asked = $false
if ($installerCopy) {
    $asked = $true
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    $next = Get-Date
    while ((Running | Where-Object { $_.Path -eq $installerCopy }) -and (Get-Date) -lt $deadline) {
        if ((Get-Date) -ge $next) {
            $buildDataRoot = $env:MESSAGELINK_DATA_ROOT
            try {
                $env:MESSAGELINK_DATA_ROOT = $null
                Start-Process -FilePath $installerCopy -ArgumentList '--quit' -Wait -WindowStyle Hidden
            } finally {
                $env:MESSAGELINK_DATA_ROOT = $buildDataRoot
            }
            $next = (Get-Date).AddSeconds(3)
        }
        Start-Sleep -Milliseconds 250
    }
}
# A Store package's app is asked through its alias (Get-PackageAlias); one started on a scratch data root has its own key and is simply stopped below, as a
# development copy is.
$packaged = @($running | Where-Object { $_.ProcessName -in $apps -and $_.Path -like '*\WindowsApps\*' } | ForEach-Object { Split-Path -Parent $_.Path } | Select-Object -Unique)
foreach ($folder in $packaged) {
    $package = Get-PackageAlias $folder
    if (-not $package) { continue }
    $asked = $true
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    $next = Get-Date
    while ((Running | Where-Object { $_.ProcessName -in $apps -and $_.Path -and (Split-Path -Parent $_.Path) -eq $folder }) -and (Get-Date) -lt $deadline) {
        if ((Get-Date) -ge $next) {
            $buildDataRoot = $env:MESSAGELINK_DATA_ROOT
            try {
                $env:MESSAGELINK_DATA_ROOT = $null
                Start-Process -FilePath $package.Command -ArgumentList '--quit' -Wait -WindowStyle Hidden
            } finally {
                $env:MESSAGELINK_DATA_ROOT = $buildDataRoot
            }
            $next = (Get-Date).AddSeconds(3)
        }
        Start-Sleep -Milliseconds 250
    }
}
# Each server is asked from its own path, except a Store package's, which is asked through its app's alias: MessageLink.exe --quit-server starts the
# server's --quit beside it with the package's identity and hands back its exit code. A package from before 0.1.506 has no --quit-server, and its app
# would take the argument for a launch and open its window, so its server is not asked and is stopped with whatever is left (so is one in a package built
# from main without -Bump, which still says the version before).
$quitServerSince = [version]'0.1.506'
$serverAsks = @()
foreach ($serverPath in @(Running | Where-Object { $_.ProcessName -in $servers -and $_.Path } | ForEach-Object { $_.Path } | Select-Object -Unique)) {
    if ($serverPath -notlike '*\WindowsApps\*') { $serverAsks += [pscustomobject]@{ Path = $serverPath; Command = $serverPath; Argument = '--quit' }; continue }
    $package = Get-PackageAlias (Split-Path -Parent $serverPath)
    if (-not $package -or -not $package.Exact) { Write-Host "A packaged server has no alias of its own package to be asked through: it is stopped."; continue }
    if ($package.Version -lt $quitServerSince) { Write-Host "The packaged server $($package.Version) is older than --quit-server ($quitServerSince): it is stopped."; continue }
    $serverAsks += [pscustomobject]@{ Path = $serverPath; Command = $package.Command; Argument = '--quit-server' }
}
# A server's stop has bounds of its own that add up to 45 s at worst (ServerStopBounds.WorstCase: the restore, the clients' drain, the providers' close), and
# its --quit waits that long for it to end, so a server that is still inside them is not stopped by force before they are spent. -WaitSeconds applies as it
# does to the app when it is longer.
$serverWait = [Math]::Max($WaitSeconds, 50)
foreach ($ask in $serverAsks) {
    $asked = $true
    $deadline = (Get-Date).AddSeconds($serverWait)
    $next = Get-Date
    while ((Running | Where-Object { $_.ProcessName -in $servers -and $_.Path -eq $ask.Path }) -and (Get-Date) -lt $deadline) {
        if ((Get-Date) -ge $next) {
            $buildDataRoot = $env:MESSAGELINK_DATA_ROOT
            $quit = $null
            try {
                $env:MESSAGELINK_DATA_ROOT = $null
                $quit = Start-Process -FilePath $ask.Command -ArgumentList $ask.Argument -Wait -PassThru -WindowStyle Hidden
            } finally {
                $env:MESSAGELINK_DATA_ROOT = $buildDataRoot
            }
            $next = (Get-Date).AddSeconds(3)
            # 1: none answers for the installed data folder (a development copy's server has its own); it is stopped below.
            if ($quit -and $quit.ExitCode -eq 1) { break }
        }
        Start-Sleep -Milliseconds 250
    }
}
$left = Running
if (-not $left) { Write-Host 'Message Link quit.'; exit 0 }
Write-Host "Stopping $($left.Count) process(es)$(if ($asked) { ' still running after --quit' })."
# One that ended since it was listed is not an error; whatever could not be stopped is found below.
$left | Stop-Process -Force -ErrorAction SilentlyContinue
# A force stop returns before the process has gone. Anything still running after 10 s fails the stop, and Release.ps1 with it: a build, a package or an
# install would go on over files still in use.
$deadline = (Get-Date).AddSeconds(10)
while (($left = Running) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 250 }
if ($left) {
    Write-Host "Still running after the force stop: $(($left | ForEach-Object { '{0} ({1})' -f $_.ProcessName, $_.Id }) -join ', ')." -ForegroundColor Red
    exit 1
}
Write-Host 'Stopped.'
exit 0
