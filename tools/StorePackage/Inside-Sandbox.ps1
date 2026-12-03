# Runs inside Windows Sandbox for tools\Test-StorePackage.ps1: trusts the test package's throwaway certificate (in this
# sandbox only), installs the package, starts it three times (on a scratch data root through its alias, as Start does, and
# as a standard user), asks it to quit each time, collects the logs and runs the certification kit when it was mapped in.
$ErrorActionPreference = 'Continue'
$results = 'C:\results'
$steps = Join-Path $results 'steps.txt'
$failures = New-Object System.Collections.Generic.List[string]
function Step([string]$text) { "$(Get-Date -Format 'HH:mm:ss') $text" | Add-Content -LiteralPath $steps -Encoding utf8 }
function Fail([string]$text) { $failures.Add($text); Step "FAIL $text" }
function Wait-Until([scriptblock]$condition, [int]$seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) { if (& $condition) { return $true }; Start-Sleep -Milliseconds 500 }
    return [bool](& $condition)
}
function Ours($location) { @(Get-Process -Name MessageLink -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($location, [StringComparison]::OrdinalIgnoreCase) }) }
function Logs($folder) { if (Test-Path -LiteralPath $folder) { @(Get-ChildItem -LiteralPath $folder -Recurse -File -Filter *.log -ErrorAction SilentlyContinue) } else { @() } }
# Every run must have decided about notifications (WindowsNotifications logs one outcome); a run that never got that far
# has crashed.
function Check-NotificationSetup($collected, [string]$run) {
    $line = Get-ChildItem -LiteralPath $collected -Filter '*app.log' -ErrorAction SilentlyContinue | Where-Object { $_.Name -notmatch '^(GoogleMessages|GoogleVoice|Instagram|Messenger)-' } |
        Select-String -Pattern 'notifications setup outcome=\S+.*' | Select-Object -Last 1
    if ($line) { Step "$run $($line.Matches[0].Value)" } else { Fail "$run logged no notification setup outcome" }
}

# What Windows recorded about a crash since a run began: the faulting module, exception and stack, nothing of the user's.
function Save-Crashes([datetime]$since, [string]$file, [string]$run) {
    $crashes = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $since } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -in 'Application Error', '.NET Runtime', 'Windows Error Reporting' -and $_.Message -match 'Messages\.exe' })
    if ($crashes.Count -gt 0) {
        $crashes | ForEach-Object { "[$($_.TimeCreated.ToString('HH:mm:ss')) $($_.ProviderName) $($_.Id)]`r`n$($_.Message)`r`n" } |
            Set-Content -LiteralPath (Join-Path $results $file) -Encoding utf8
        Fail "${run}: Windows recorded $($crashes.Count) crash event(s) ($file)"
    } else { Step "${run}: no crash events" }
}

try {
    $package = Get-ChildItem C:\package -Filter *.msix | Select-Object -First 1
    $certificate = Get-ChildItem C:\package -Filter *.cer | Select-Object -First 1
    Step "package $($package.Name)"
    Import-Certificate -FilePath $certificate.FullName -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
    Step 'certificate trusted (sandbox only)'
    try { Add-AppxPackage -Path $package.FullName -ErrorAction Stop; Step 'installed' }
    catch { Fail "install: $($_.Exception.Message)"; throw }
    # The test package, or the Store package itself signed for testing (Build-StorePackage.ps1 -StoreIdentityTest).
    $installed = Get-AppxPackage | Where-Object Name -in 'wrenchware.MessagesStoreTest', 'Wrenchware.Switchboard-MessagesforWindows' | Select-Object -First 1
    $family = $installed.PackageFamilyName
    $location = $installed.InstallLocation
    Step "family $family signature=$($installed.SignatureKind)"
    $alias = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\MessageLink.exe'
    if (Test-Path -LiteralPath $alias) { Step 'alias present' } else { Fail 'alias missing' }
    # mlink's alias (Package.appxmanifest): it answers in this console, which a console program does and a windowed one doesn't.
    $mlink = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\mlink.exe'
    $answer = if (Test-Path -LiteralPath $mlink) { (& $mlink --version 2>&1 | Out-String).Trim() } else { '' }
    if ($answer -like 'Message Link *') { Step "mlink alias answered: $answer" } else { Fail "mlink alias did not answer ('$answer')" }
    $localState = Join-Path $env:LOCALAPPDATA "Packages\$family\LocalState"
    $unpackaged = @('Message Link') | ForEach-Object { Join-Path $env:LOCALAPPDATA $_ }
    $virtualized = @('Message Link') | ForEach-Object { Join-Path $env:LOCALAPPDATA "Packages\$family\LocalCache\Local\$_" }

    # 1. A scratch data root, through the alias, which keeps this shell's environment.
    $scratch = 'C:\scratch'
    $env:MESSAGELINK_DATA_ROOT = $scratch
    Start-Process -FilePath $alias
    if (Wait-Until { (Ours $location).Count -gt 0 } 60) { Step "scratch run started from the package folder" } else { Fail 'scratch run: no Messages process from the package folder' }
    if (Wait-Until { (Logs $scratch).Count -gt 0 } 90) { Step "scratch run logs: $((Logs $scratch | ForEach-Object Name) -join ', ')" } else { Fail 'scratch run wrote no log under the scratch root' }
    Start-Sleep -Seconds 15
    Start-Process -FilePath $alias -ArgumentList '--quit' -Wait
    if (Wait-Until { (Ours $location).Count -eq 0 } 40) { Step 'scratch run quit when asked' } else { Fail 'scratch run still running 40 s after --quit'; Ours $location | Stop-Process -Force }
    # Stop the scratch root's server too so run 2 counts only the LocalState server.
    Get-Process -Name MessageLinkServer -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($location, [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force (Join-Path $results 'scratch') | Out-Null
    Logs $scratch | ForEach-Object { Copy-Item -LiteralPath $_.FullName (Join-Path $results ('scratch\' + $_.Directory.Name + '-' + $_.Name)) }
    Remove-Item Env:MESSAGELINK_DATA_ROOT

    # 2. As Start launches it: no data root, so the package's own folder. This sandbox holds no other data.
    Start-Process explorer.exe "shell:AppsFolder\$family!App"
    if (Wait-Until { (Ours $location).Count -gt 0 } 60) { Step 'Start-menu run started' } else { Fail 'Start-menu run: no Messages process' }
    if (Wait-Until { (Logs $localState).Count -gt 0 } 90) { Step "Start-menu run logs in LocalState: $((Logs $localState | ForEach-Object Name) -join ', ')" } else { Fail 'Start-menu run wrote no log in the package LocalState' }
    Start-Sleep -Seconds 15
    if ($unpackaged | Where-Object { Test-Path -LiteralPath $_ }) { Fail 'an unpackaged data folder was created' } else { Step 'no unpackaged data folder' }
    if ($virtualized | Where-Object { Test-Path -LiteralPath $_ }) { Fail 'a virtualized data folder was created' } else { Step 'no virtualized data folder' }
    # The copy runs its own server: marked so at this first launch, started from the package folder, keeping its data in the package's, and outliving the window's Quit.
    function Servers { @(Get-Process -Name MessageLinkServer -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($location, [StringComparison]::OrdinalIgnoreCase) }) }
    function Logged([string]$words) { @(Logs $localState | Select-String -SimpleMatch -Pattern $words -List -ErrorAction SilentlyContinue).Count -gt 0 }
    if (Wait-Until { Logged 'protocol local_server mode=local first=yes' } 60) { Step 'runs its own server from the first launch' } else { Fail 'the first launch did not choose its own server' }
    if (Wait-Until { (Servers).Count -gt 0 } 60) { Step 'server running from the package folder' } else { Fail 'no MessageLinkServer process from the package folder' }
    if (Wait-Until { Logged 'server started version=' } 60) { Step 'server log in LocalState' } else { Fail 'the server wrote no start line in the package LocalState' }
    if (Wait-Until { Logged 'protocol connected' } 60) { Step 'window connected to its server' } else { Fail 'the window never connected to its server' }
    # A new copy's first screen, server or no server, and what the Store's reviewer sees first.
    if (Logged 'welcome shown reason=first_run') { Step 'welcome shown' } else { Fail 'the first run did not show the welcome' }
    if (Logged 'welcome done') { Fail 'the welcome ended with no account' } else { Step 'welcome still up with no account' }
    Start-Process -FilePath $alias -ArgumentList '--quit' -Wait
    if (Wait-Until { (Ours $location).Count -eq 0 } 40) { Step 'Start-menu run quit when asked' } else { Fail 'Start-menu run still running 40 s after --quit'; Ours $location | Stop-Process -Force }
    if ((Servers).Count -gt 0) { Step 'server still running after Quit' } else { Fail 'the server stopped with the window' }
    # Opened again it is that server's client, and never a second server.
    Start-Process explorer.exe "shell:AppsFolder\$family!App"
    if (Wait-Until { (Ours $location).Count -gt 0 } 60) { Step 'second run started' } else { Fail 'second run: no Messages process' }
    Start-Sleep -Seconds 15
    if ((Servers).Count -eq 1) { Step 'one server on the second run' } else { Fail "second run: $((Servers).Count) servers" }
    Start-Process -FilePath $alias -ArgumentList '--quit' -Wait
    if (Wait-Until { (Ours $location).Count -eq 0 } 40) { Step 'second run quit when asked' } else { Fail 'second run still running 40 s after --quit'; Ours $location | Stop-Process -Force }
    Servers | Stop-Process -Force
    New-Item -ItemType Directory -Force (Join-Path $results 'localstate') | Out-Null
    Logs $localState | ForEach-Object { Copy-Item -LiteralPath $_.FullName (Join-Path $results ('localstate\' + $_.Directory.Name + '-' + $_.Name)) }
    Get-ChildItem -LiteralPath $localState -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName.Substring($localState.Length) } |
        Set-Content -LiteralPath (Join-Path $results 'localstate-files.txt') -Encoding utf8

    Check-NotificationSetup (Join-Path $results 'scratch') 'scratch run'
    Check-NotificationSetup (Join-Path $results 'localstate') 'Start-menu run'

    # 3. Without administrator rights, as the Store's certification PC runs it. This sandbox's account is an administrator
    # with UAC off, where Windows turns notifications off altogether, so runs 1 and 2 never reach notification setup; the
    # Store package crashed at launch on a clean PC while both passed here. MediumToken.cs gives the same user,
    # in its own logon session, the token UAC gives a standard user (runas /trustlevel stays high here). A second account started
    # with credentials is no substitute: it has no logon session of its own, and the app ends at its first line
    # (AppInstance.GetActivatedEventArgs, 0x80070520). LocalState is emptied first, as on a PC that never ran it.
    Get-ChildItem -LiteralPath $localState -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    Add-Type -Path (Join-Path $PSScriptRoot 'MediumToken.cs')
    $shared = $env:TEMP
    $since = Get-Date
    [void][MediumToken]::Start("`"$alias`"", $shared)
    if (Wait-Until { (Ours $location).Count -gt 0 } 60) { Step 'standard run started' } else { Fail 'standard run: no Messages process' }
    # Read off the app's own process: the alias hands the launch on, so the launcher's token proves nothing by itself.
    $levels = @(Ours $location | ForEach-Object { [MediumToken]::IntegrityOf($_.Id) })
    Step "standard run integrity: $($levels -join ',') (8192 medium, 12288 high)"
    if ($levels.Count -eq 0 -or ($levels | Where-Object { $_ -ne 8192 })) { Fail "standard run is not at medium integrity ($($levels -join ','))" }
    if (Wait-Until { (Logs $localState).Count -gt 0 } 90) { Step 'standard run logs in LocalState' } else { Fail 'standard run wrote no log in LocalState' }
    # Past the window, the notification setup and the first-run tour, where the crash was.
    Start-Sleep -Seconds 30
    if ((Ours $location).Count -gt 0) { Step 'standard run still running after 30 s' } else { Fail 'standard run ended by itself within 30 s (crashed)' }
    Start-Process -FilePath $alias -ArgumentList '--quit' -Wait
    if (Wait-Until { (Ours $location).Count -eq 0 } 40) { Step 'standard run quit when asked' } else { Fail 'standard run still running 40 s after --quit'; Ours $location | Stop-Process -Force }
    New-Item -ItemType Directory -Force (Join-Path $results 'standard') | Out-Null
    Logs $localState | ForEach-Object { Copy-Item -LiteralPath $_.FullName (Join-Path $results ('standard\' + $_.Directory.Name + '-' + $_.Name)) }
    Check-NotificationSetup (Join-Path $results 'standard') 'standard run'
    Save-Crashes $since 'standard-crashes.txt' 'standard run'

    # 4. Started for another account with its credentials, as a test tool might: that account has no logon session of its
    # own here, and an app can end at its first line there (AppInstance.GetActivatedEventArgs, 0x80070520) with no
    # window and no log, a crash at launch. It must start and stay up. The
    # account is made for this run, its password never leaves this script, and the sandbox is thrown away afterwards.
    $user = 'StoreTester'
    $secret = ConvertTo-SecureString ('Aa1!' + [guid]::NewGuid().ToString('N')) -AsPlainText -Force
    New-LocalUser -Name $user -Password $secret -PasswordNeverExpires -AccountNeverExpires | Out-Null
    Add-LocalGroupMember -Group Users -Member $user -ErrorAction SilentlyContinue
    $credential = New-Object System.Management.Automation.PSCredential(".\$user", $secret)
    # The mapped folders may not be readable by another account: the package goes through a public folder.
    $shared = 'C:\Users\Public\storetest'
    New-Item -ItemType Directory -Force $shared | Out-Null
    Copy-Item -LiteralPath $package.FullName (Join-Path $shared 'package.msix')
    $accountScript = Join-Path $shared 'install.ps1'
    @"
try { Add-AppxPackage -Path '$shared\package.msix' -ErrorAction Stop; 'installed' | Set-Content '$shared\install.txt' }
catch { "failed `$(`$_.Exception.Message)" | Set-Content '$shared\install.txt' }
"@ | Set-Content -LiteralPath $accountScript -Encoding utf8
    Start-Process powershell.exe -Credential $credential -LoadUserProfile -WorkingDirectory $shared -WindowStyle Hidden -Wait `
        -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $accountScript
    $installedAs = (Get-Content (Join-Path $shared 'install.txt') -ErrorAction SilentlyContinue) -join ' '
    if ($installedAs -ne 'installed') { Fail "other account install: $installedAs" }
    else {
        $profile = (Get-CimInstance Win32_UserProfile | Where-Object { $_.LocalPath -like "*\$user" } | Select-Object -First 1).LocalPath
        $accountAlias = Join-Path $profile 'AppData\Local\Microsoft\WindowsApps\MessageLink.exe'
        $accountState = Join-Path $profile "AppData\Local\Packages\$family\LocalState"
        $since = Get-Date
        Start-Process -FilePath $accountAlias -Credential $credential -WorkingDirectory $shared
        if (Wait-Until { (Ours $location).Count -gt 0 } 60) { Step 'other account run started' } else { Fail 'other account run: no Messages process' }
        Start-Sleep -Seconds 30
        if ((Ours $location).Count -gt 0) { Step 'other account run still running after 30 s' } else { Fail 'other account run ended by itself within 30 s (crashed)' }
        Start-Process -FilePath $accountAlias -ArgumentList '--quit' -Credential $credential -WorkingDirectory $shared -Wait
        if (Wait-Until { (Ours $location).Count -eq 0 } 40) { Step 'other account run quit when asked' } else { Step 'other account run still running 40 s after --quit; ended'; Ours $location | Stop-Process -Force }
        New-Item -ItemType Directory -Force (Join-Path $results 'account') | Out-Null
        Logs $accountState | ForEach-Object { Copy-Item -LiteralPath $_.FullName (Join-Path $results ('account\' + $_.Directory.Name + '-' + $_.Name)) }
        $unread = Get-ChildItem -LiteralPath (Join-Path $results 'account') -Filter 'LocalState-app.log' -ErrorAction SilentlyContinue |
            Select-String -Pattern 'launch activation unreadable.*|launch redirects unavailable.*' | ForEach-Object { $_.Matches[0].Value }
        if ($unread) { Step "other account run: $($unread -join '; ')" }
        Check-NotificationSetup (Join-Path $results 'account') 'other account run'
        Save-Crashes $since 'account-crashes.txt' 'other account run'
    }
    # Recorded because it is a suspect when notifications fail: an app can register notifications and run with none installed.
    $singletons = @(Get-AppxPackage -AllUsers -Name 'MicrosoftCorporationII.WinAppRuntime.Singleton*' | ForEach-Object { "$($_.Name) $($_.Version)" })
    Step "Windows App Runtime Singleton: $(if ($singletons.Count) { $singletons -join ', ' } else { 'none' })"

    # 4b. Uninstall while both Message Link and its server are running (current user, clean slate, no signed-in accounts, Tailscale off --
    # provider helpers and tailnet binaries are not exercised in this sandbox run). Stop leftover servers from runs 1, 3 and 4 first so
    # earlier scratch or StoreTester processes and relay folders cannot mask or falsify this check.
    Get-Process -Name MessageLink, MessageLinkServer -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
    Get-ChildItem -LiteralPath $localState -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    Get-ChildItem -LiteralPath $env:TEMP -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like 'messages-tailnet-*' -or $_.Name -eq 'NativeMessagesFacebookSignIn' -or $_.Name -like 'Message Link Server Page*' } |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class PackageIdentityProbe {
    const uint QueryLimited = 0x1000;
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetPackageFullName(IntPtr process, ref uint length, StringBuilder name);
    public static string FullName(int pid) {
        var h = OpenProcess(QueryLimited, false, (uint)pid);
        if (h == IntPtr.Zero) return "open_failed_" + Marshal.GetLastWin32Error();
        try {
            uint len = 0;
            var rc = GetPackageFullName(h, ref len, null);
            if (rc != 122 || len == 0) return rc == 15700 ? "none" : "err_" + rc;
            var sb = new StringBuilder((int)len);
            rc = GetPackageFullName(h, ref len, sb);
            return rc == 0 ? sb.ToString() : "err_" + rc;
        } finally { CloseHandle(h); }
    }
}
'@
    $currentUser = $env:USERNAME
    function IsCurrentUserOrUnresolved($proc) {
        $owner = Invoke-CimMethod -InputObject $proc -MethodName GetOwner -ErrorAction SilentlyContinue
        if ($owner -and $owner.ReturnValue -eq 0 -and $owner.User) { return $owner.User -eq $currentUser }
        # If the process already exited before GetOwner ran, ignore it; if it is still alive and its owner could not be resolved,
        # count it so an owner-lookup failure never masks a surviving process.
        return [bool](Get-Process -Id $proc.ProcessId -ErrorAction SilentlyContinue)
    }
    function UserPackageProcesses {
        $all = @(Get-CimInstance Win32_Process -ErrorAction Stop)
        $matched = New-Object System.Collections.ArrayList
        foreach ($proc in $all) {
            if (-not $proc.ExecutablePath -or -not $proc.ExecutablePath.StartsWith($location, [StringComparison]::OrdinalIgnoreCase)) { continue }
            if (IsCurrentUserOrUnresolved $proc) { [void]$matched.Add($proc) }
        }
        return ,$matched.ToArray()
    }
    function UserPackageWebViews {
        $all = @(Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'" -ErrorAction Stop)
        $matched = New-Object System.Collections.ArrayList
        foreach ($proc in $all) {
            if (-not $proc.CommandLine -or $proc.CommandLine.IndexOf("Packages\$family", [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
            if (IsCurrentUserOrUnresolved $proc) { [void]$matched.Add($proc) }
        }
        return ,$matched.ToArray()
    }
    function RelayTempFolders {
        @(Get-ChildItem -LiteralPath $env:TEMP -Directory -ErrorAction Stop |
            Where-Object { $_.Name -like 'messages-tailnet-*' -or $_.Name -eq 'NativeMessagesFacebookSignIn' -or $_.Name -like 'Message Link Server Page*' })
    }

    function Remove-WithLogCapture([string]$pkgFullName, [string]$label, [string]$logDir) {
        New-Item -ItemType Directory -Force $logDir | Out-Null
        Logs $localState | ForEach-Object { Copy-Item -LiteralPath $_.FullName (Join-Path $logDir ('before-' + $_.Directory.Name + '-' + $_.Name)) -Force -ErrorAction SilentlyContinue }
        $stopEvent = New-Object System.Threading.ManualResetEventSlim $false
        $readyEvent = New-Object System.Threading.ManualResetEventSlim $false
        $ps = [powershell]::Create()
        [void]$ps.AddScript({
            param($src, $dst, $readyEvt, $stopEvt)
            $readyEvt.Set()
            while (-not $stopEvt.IsSet) {
                if (Test-Path -LiteralPath $src) {
                    foreach ($f in @(Get-ChildItem -LiteralPath $src -Recurse -File -Filter *.log -ErrorAction SilentlyContinue)) {
                        try { Copy-Item -LiteralPath $f.FullName (Join-Path $dst ($f.Directory.Name + '-' + $f.Name)) -Force -ErrorAction SilentlyContinue } catch {}
                    }
                }
                Start-Sleep -Milliseconds 100
            }
        }).AddArgument($localState).AddArgument($logDir).AddArgument($readyEvent).AddArgument($stopEvent)
        $async = $ps.BeginInvoke()
        [void]$readyEvent.Wait(5000)
        try { Remove-AppxPackage $pkgFullName -ErrorAction Stop; Step "${label}: Remove-AppxPackage completed" }
        catch { Fail "${label}: Remove-AppxPackage failed: $($_.Exception.Message)" }
        finally {
            $stopEvent.Set()
            try { [void]$ps.EndInvoke($async) } catch {}
            $ps.Dispose()
            $stopEvent.Dispose()
            $readyEvent.Dispose()
            Logs $localState | ForEach-Object { Copy-Item -LiteralPath $_.FullName (Join-Path $logDir ('after-' + $_.Directory.Name + '-' + $_.Name)) -Force -ErrorAction SilentlyContinue }
        }
    }

    function Verify-CleanUninstall([string]$pkgName, [string]$label) {
        if (Get-AppxPackage -Name $pkgName -ErrorAction SilentlyContinue) { Fail "${label}: current-user package registration still present" }
        else { Step "${label}: current-user package registration removed" }
        if (Wait-Until { (UserPackageProcesses).Count -eq 0 -and (UserPackageWebViews).Count -eq 0 } 15) {
            Step "${label}: no current-user package or WebView2 processes remain"
        } else {
            $survivors = @((UserPackageProcesses) + (UserPackageWebViews) | ForEach-Object { "$($_.Name)($($_.ProcessId))" }) -join ', '
            Fail "${label}: current-user processes still running after uninstall: $survivors"
            foreach ($p in (UserPackageProcesses)) { Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue }
        }
        if (Wait-Until { -not (Test-Path -LiteralPath $localState) } 10) { Step "${label}: LocalState removed" }
        else { Fail "${label}: LocalState remained after uninstall" }
        $leftTemp = @(RelayTempFolders)
        if ($leftTemp.Count -gt 0) { Fail "${label}: temp leftovers remained: $(($leftTemp | ForEach-Object Name) -join ', ')" }
        else { Step "${label}: no temp leftovers (relay folder removed)" }
    }

    Start-Process explorer.exe "shell:AppsFolder\$family!App"
    $ready = Wait-Until {
        $procs = UserPackageProcesses
        $hasApp = @($procs | Where-Object Name -eq 'MessageLink.exe').Count -gt 0
        $hasSrv = @($procs | Where-Object Name -eq 'MessageLinkServer.exe').Count -gt 0
        $hasApp -and $hasSrv -and (Logged 'protocol connected') -and (Logged 'server listening transport=network')
    } 60
    $beforeProcs = UserPackageProcesses
    $appProc = $beforeProcs | Where-Object Name -eq 'MessageLink.exe' | Select-Object -First 1
    $srvProc = $beforeProcs | Where-Object Name -eq 'MessageLinkServer.exe' | Select-Object -First 1
    if ($ready -and $appProc -and $srvProc) {
        $appPkg = [PackageIdentityProbe]::FullName([int]$appProc.ProcessId)
        $srvPkg = [PackageIdentityProbe]::FullName([int]$srvProc.ProcessId)
        Step "uninstall check: app pid=$($appProc.ProcessId) pkg=$appPkg; server pid=$($srvProc.ProcessId) pkg=$srvPkg (no accounts, Tailscale off)"
        if ($appPkg -ne $installed.PackageFullName) { Fail "uninstall check: app package identity mismatch ($appPkg)" }
        if ($srvPkg -ne $installed.PackageFullName) { Fail "uninstall check: server package identity mismatch ($srvPkg)" }
    } else {
        Fail "uninstall check: app/server did not connect cleanly before uninstall (procs=$(($beforeProcs | ForEach-Object Name) -join ','))"
    }
    $relayBefore = @(RelayTempFolders | Where-Object { $_.Name -like 'messages-tailnet-*' })
    if ($relayBefore.Count -gt 0) { Step "uninstall check: relay temp folder present before uninstall: $(($relayBefore | ForEach-Object Name) -join ', ')" }
    else { Fail 'uninstall check: expected messages-tailnet-* relay folder in TEMP before uninstall' }

    Remove-WithLogCapture $installed.PackageFullName 'uninstall check' (Join-Path $results 'uninstall-logs')
    Verify-CleanUninstall $installed.Name 'uninstall check'

    # 4c. Uninstall while only MessageLinkServer.exe is running (user closed Message Link, tray server stayed behind).
    Get-ChildItem -LiteralPath $env:TEMP -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like 'messages-tailnet-*' -or $_.Name -eq 'NativeMessagesFacebookSignIn' -or $_.Name -like 'Message Link Server Page*' } |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    try { Add-AppxPackage -Path $package.FullName -ErrorAction Stop; Step 'server-only uninstall: reinstalled' }
    catch { Fail "server-only uninstall: reinstall failed: $($_.Exception.Message)" }
    $reinstalled = Get-AppxPackage -Name $installed.Name -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($reinstalled) {
        $location = $reinstalled.InstallLocation
        Start-Process explorer.exe "shell:AppsFolder\$family!App"
        $ready2 = Wait-Until {
            $procs = UserPackageProcesses
            $hasApp = @($procs | Where-Object Name -eq 'MessageLink.exe').Count -gt 0
            $hasSrv = @($procs | Where-Object Name -eq 'MessageLinkServer.exe').Count -gt 0
            $hasApp -and $hasSrv -and (Logged 'protocol connected') -and (Logged 'server listening transport=network')
        } 60
        if ($ready2) {
            Start-Process -FilePath $alias -ArgumentList '--quit' -Wait
            if (Wait-Until { @((UserPackageProcesses) | Where-Object Name -eq 'MessageLink.exe').Count -eq 0 } 40) {
                $srvOnly = @((UserPackageProcesses) | Where-Object Name -eq 'MessageLinkServer.exe')
                if ($srvOnly.Count -eq 1) { Step "server-only uninstall: server running alone pid=$($srvOnly[0].ProcessId)" }
                else { Fail "server-only uninstall: expected 1 server after app quit, found $($srvOnly.Count)" }
            } else { Fail 'server-only uninstall: app did not quit when asked' }
        } else { Fail 'server-only uninstall: app/server did not connect cleanly before app quit' }
        $relayBefore2 = @(RelayTempFolders | Where-Object { $_.Name -like 'messages-tailnet-*' })
        if ($relayBefore2.Count -gt 0) { Step "server-only uninstall: relay temp folder present before uninstall: $(($relayBefore2 | ForEach-Object Name) -join ', ')" }
        else { Fail 'server-only uninstall: expected messages-tailnet-* relay folder in TEMP before uninstall' }
        Remove-WithLogCapture $reinstalled.PackageFullName 'server-only uninstall' (Join-Path $results 'uninstall-server-only-logs')
        Verify-CleanUninstall $reinstalled.Name 'server-only uninstall'
    }

    # 5. The Windows App Certification Kit, when the host's was mapped in. It installs the package itself.
    if (Test-Path 'C:\Program Files (x86)\Windows Kits\10\App Certification Kit\appcert.exe') {
        if (Get-AppxPackage -Name $installed.Name -ErrorAction SilentlyContinue) { Remove-AppxPackage $installed.PackageFullName }
        Step 'certification kit started'
        & 'C:\Program Files (x86)\Windows Kits\10\App Certification Kit\appcert.exe' reset *>&1 | Out-Null
        & 'C:\Program Files (x86)\Windows Kits\10\App Certification Kit\appcert.exe' test -appxpackagepath $package.FullName -reportoutputpath (Join-Path $results 'wack-report.xml') *>&1 |
            Set-Content -LiteralPath (Join-Path $results 'wack-output.txt') -Encoding utf8
        if (Test-Path (Join-Path $results 'wack-report.xml')) {
            $report = [xml](Get-Content (Join-Path $results 'wack-report.xml') -Raw)
            Step "certification kit overall=$($report.REPORT.OVERALL_RESULT)"
        } else { Step 'certification kit wrote no report (see wack-output.txt)' }
    } else { Step 'certification kit not mapped; skipped' }
}
catch { Fail "script: $($_.Exception.Message)" }
finally {
    $verdict = if ($failures.Count -eq 0) { 'PASS the test package installed, ran on a scratch root, in its LocalState, as a standard user and for another account, and quit when asked' } else { "FAIL $($failures -join '; ')" }
    Set-Content -LiteralPath (Join-Path $results 'verdict.txt') -Value $verdict -Encoding utf8
    Set-Content -LiteralPath (Join-Path $results 'done.txt') -Value 'done' -Encoding utf8
}
