# Native probe for Windows ending the session (lane s1-session-end): a restart, a sign-out, or the installer's
# Restart Manager close must end Message Link cleanly within a few seconds, with no dialog and nothing resent.
#
# Runs ONLY the Debug build of this repository, started with --background (no window appears), against a fresh, empty
# data root in %TEMP% for each pass, so it has no saved session, connects to no account and cannot send, read or mark
# anything. Never the installed Message Link, never MessageLink-Dev.
#
#   Pass 1  Restart Manager (what the installer's CloseApplications=yes does): RmRegisterResources with the dev exe,
#           RmShutdown. The process exits within 5 s; app.log has "session end query reason=close_app",
#           "session end drafts saved=" and "shutdown done reason=session_end ... helpers_left=0"; run.marker is gone;
#           and the next launch, read from its own fresh app.log, logs "launch previous_exit=clean".
#   Pass 2  A sign-out: WM_QUERYENDSESSION(0, ENDSESSION_LOGOFF) answered 1, then WM_ENDSESSION(1, ENDSESSION_LOGOFF),
#           sent to the dev main window. Same expectations, with reason=logoff. This is also the pass that shows the
#           flush and the close finishing under the window's own message pump inside WM_ENDSESSION.
#   Pass 3  A cancelled session end: WM_QUERYENDSESSION then WM_ENDSESSION(0). The process keeps running and app.log
#           has "session end cancelled"; run.marker says "running" again; the probe then stops it.
#
# Usage (after dotnet build MessageLink.slnx -p:Platform=x64):
#   powershell -NoProfile -File tools\Probe-SessionEnd.ps1
# The launched exe is a client of the solution-built MessageLinkServer.exe (MESSAGELINK_PROTOCOL=local), which it starts
# in each pass's scratch root; the probe ends it afterwards (tools\ProbeProtocol.ps1).
# Exit code 0 when every pass PASSed.
param([string]$Exe, [switch]$KeepData, [ValidateSet('local')][string]$Protocol = 'local')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ProbeProtocol.ps1')

$repo = Split-Path -Parent $PSScriptRoot
$expected = Join-Path $repo 'src\MessageLink.App\bin\Debug\net10.0-windows10.0.22621.0\win-x64\MessageLink.exe'
if (-not $Exe) { $Exe = $expected }
if (-not (Test-Path -LiteralPath $expected)) { throw "Build the solution first; $expected was not found." }
$resolved = (Resolve-Path -LiteralPath $Exe).Path
if ($resolved -ne (Resolve-Path -LiteralPath $expected).Path) {
    throw "Refusing to run: this probe runs only $expected, not $resolved."
}
# Restart Manager closes every process that has this file open. Only ever this probe's own.
$others = @(Get-CimInstance Win32_Process -Filter "Name='MessageLink.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.ExecutablePath -and ((Resolve-Path -LiteralPath $_.ExecutablePath -ErrorAction SilentlyContinue).Path -eq $resolved) })
if ($others.Count -gt 0) { throw "Refusing to run: $($others.Count) copy(ies) of $resolved already running. Close them first." }

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class SessionEndProbeNative
{
    delegate bool EnumProc(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr window, StringBuilder name, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr window, StringBuilder text, int size);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmStartSession(out uint handle, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmRegisterResources(uint handle, uint files, string[] names, uint applications, IntPtr apps, uint services, string[] serviceNames);
    [DllImport("rstrtmgr.dll")] static extern int RmShutdown(uint handle, uint flags, IntPtr callback);
    [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint handle);

    public static IntPtr MainWindowOf(int pid, string title)
    {
        var found = IntPtr.Zero;
        EnumWindows((window, data) =>
        {
            uint owner; GetWindowThreadProcessId(window, out owner);
            if (owner != (uint)pid) return true;
            var name = new StringBuilder(256); GetClassNameW(window, name, name.Capacity);
            var text = new StringBuilder(256); GetWindowTextW(window, text, text.Capacity);
            if (name.ToString() == "WinUIDesktopWin32WindowClass" && text.ToString() == title) { found = window; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // The Win32 error code: 0 when every registered process was shut down.
    public static int RestartManagerShutdown(string path)
    {
        uint handle;
        var key = new StringBuilder(64);
        var started = RmStartSession(out handle, 0, key);
        if (started != 0) return started;
        try
        {
            var registered = RmRegisterResources(handle, 1, new[] { path }, 0, IntPtr.Zero, 0, null);
            if (registered != 0) return registered;
            return RmShutdown(handle, 0, IntPtr.Zero);
        }
        finally { RmEndSession(handle); }
    }
}
'@
# Every message goes through ProbeWindow.Send: only to a main window still the launched copy's, checked right before it goes.
Add-Type -Path (Join-Path $PSScriptRoot 'ProbeWindow.cs')
# The answer, or null when the window did not answer within the timeout or is no longer the launched copy's main window
# (nothing sent).
function Send-Main([IntPtr]$window, [uint32]$message, [long]$wParam, [long]$lParam, [uint32]$timeout) {
    return [ProbeWindow]::Send($window, $script:process.Id, 'WinUIDesktopWin32WindowClass', $message, $wParam, $lParam, $timeout)
}

$WM_QUERYENDSESSION = [uint32]0x0011
$WM_ENDSESSION = [uint32]0x0016
$ENDSESSION_LOGOFF = [long]2147483648
# Built from the code point so this file reads the same in every PowerShell, BOM or none.
# The dev copy's main window is titled as the installed one.
$title = 'Message Link'
$protocolState = Enter-ProbeProtocol $Protocol $repo
$script:pids = @()
$tempRoot = Join-Path $env:TEMP ('messagelink-sessionprobe-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot | Out-Null
$savedRoot = $env:MESSAGELINK_DATA_ROOT
$savedMessengerLog = $env:MESSAGELINK_MESSENGER_LOG
$results = [ordered]@{}
$script:process = $null
$script:dataRoot = $null

function Use-DataRoot([string]$name) {
    $script:dataRoot = Join-Path $tempRoot $name
    New-Item -ItemType Directory -Path $script:dataRoot | Out-Null
    $env:MESSAGELINK_DATA_ROOT = $script:dataRoot
    $env:MESSAGELINK_MESSENGER_LOG = (Join-Path $script:dataRoot 'Messenger\helper.log')
}
function Read-Log {
    $log = Join-Path $script:dataRoot 'app.log'
    if (-not (Test-Path -LiteralPath $log)) { return @() }
    $stream = [IO.File]::Open($log, 'Open', 'Read', 'ReadWrite')
    try { $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8); return ($reader.ReadToEnd() -split "`n") }
    finally { $stream.Dispose() }
}
function Find-Line([string[]]$lines, [string]$pattern) {
    foreach ($line in $lines) { if ($line -match $pattern) { return $line.Trim() } }
    return $null
}
function Wait-Line([string]$pattern, [int]$milliseconds) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.ElapsedMilliseconds -lt $milliseconds) {
        $line = Find-Line (Read-Log) $pattern
        if ($null -ne $line) { return $line }
        if ($null -ne $script:process -and $script:process.HasExited) { break }
        Start-Sleep -Milliseconds 100
    }
    return Find-Line (Read-Log) $pattern
}
function Start-Dev {
    $script:process = Start-Process -FilePath $resolved -ArgumentList '--background' -WorkingDirectory (Split-Path -Parent $resolved) -PassThru
    $script:pids += $script:process.Id
    return Wait-Line 'launch step=notifications' 30000
}
function Stop-Dev {
    # The probe's own server for this pass's root, asked to quit first; a no-op unless -Protocol local.
    Stop-ProbeServer $protocolState.Server $script:dataRoot $script:pids
    if ($null -eq $script:process) { return }
    # Only this probe's own processes: the app and any helper it started, each still the one the snapshot found (ProbeProtocol.ps1). Nothing else is touched.
    Get-CimInstance Win32_Process -Filter "ParentProcessId=$($script:process.Id)" -ErrorAction SilentlyContinue |
        ForEach-Object { Stop-SnapshotProcess $_ @($repo, $tempRoot) }
    Stop-Process -Id $script:process.Id -Force -ErrorAction SilentlyContinue
    $script:process.WaitForExit(5000) | Out-Null
    $script:process = $null
}
function Wait-Exit([int]$milliseconds) {
    if ($script:process.WaitForExit($milliseconds)) { return $true }
    return $false
}
# The session-ended run's own lines, then a following launch that must find a clean previous exit.
function Test-CleanEnd([string]$reason, [string]$sent) {
    Start-Sleep -Milliseconds 300
    $lines = Read-Log
    $query = Find-Line $lines "session end query reason=$reason"
    $drafts = Find-Line $lines 'session end drafts saved='
    $done = Find-Line $lines 'shutdown done reason=session_end ms=\d+ helpers_left=0\b'
    $unfinished = Find-Line $lines 'session end unfinished'
    if ($null -eq $query) { return "FAIL $sent; no 'session end query reason=$reason'" }
    if ($null -eq $drafts) { return "FAIL $sent; no 'session end drafts saved='" }
    if ($null -eq $done) { return "FAIL $sent; no 'shutdown done reason=session_end ... helpers_left=0'" + $(if ($unfinished) { "; $unfinished" } else { '' }) }
    # A window's Closed that looks an app service up after the services have ended throws there (the
    # conversation view's close did, when an installer closed the app), and the process then outlives Restart
    # Manager's wait, so the installer gives up. Nothing may be unhandled, and no close step may fail.
    $thrown = Find-Line $lines 'unhandled exception|conversation close step failed'
    if ($null -ne $thrown) { return "FAIL $sent; $thrown" }
    # The direct evidence: a clean end deletes run.marker. Left behind ("session" or "running"), the next launch would
    # report session_unfinished or unclean.
    $marker = Join-Path $script:dataRoot 'run.marker'
    if (Test-Path -LiteralPath $marker) {
        $left = ([IO.File]::ReadAllText($marker)).Trim()
        return "FAIL $sent; run.marker left behind saying '$left'"
    }
    # The following launch must be read from its own log. The ended run's app.log is still there until the new process
    # rotates it a few hundred ms in, and it holds that run's own "launch step=notifications" and
    # "launch previous_exit=clean" (each pass starts from an empty root), so waiting on it would pass at once whatever
    # the marker said. Move it aside first, so every line read below was written by the following launch.
    $log = Join-Path $script:dataRoot 'app.log'
    if (Test-Path -LiteralPath $log) { Move-Item -LiteralPath $log -Destination (Join-Path $script:dataRoot 'app.ended.log') -Force }
    Stop-ProbeServer $protocolState.Server $script:dataRoot $script:pids
    $script:process = $null
    if ($null -eq (Start-Dev)) { Stop-Dev; return "FAIL following launch never reached notifications" }
    $previous = Wait-Line 'launch previous_exit=' 5000
    Stop-Dev
    if ($previous -notmatch 'launch previous_exit=clean') { return "FAIL following launch: $previous" }
    return "PASS $sent; $drafts; $done; no run.marker; following $previous"
}

try {
    # Pass 1: Restart Manager, as the installer closes Message Link.
    Use-DataRoot 'pass1'
    if ($null -eq (Start-Dev)) { $results['1'] = 'FAIL never reached launch step=notifications' }
    else {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $code = [SessionEndProbeNative]::RestartManagerShutdown($resolved)
        $exited = Wait-Exit ([Math]::Max(0, 5000 - [int]$clock.ElapsedMilliseconds))
        if (-not $exited) { $results['1'] = "FAIL still running 5 s after RmShutdown (code=$code)" }
        else { $results['1'] = Test-CleanEnd 'close_app' "rm_code=$code exit_ms=$($clock.ElapsedMilliseconds)" }
    }
    Stop-Dev

    # Pass 2: a sign-out, sent to the main window.
    Use-DataRoot 'pass2'
    if ($null -eq (Start-Dev)) { $results['2'] = 'FAIL never reached launch step=notifications' }
    else {
        $main = [SessionEndProbeNative]::MainWindowOf($script:process.Id, $title)
        if ($main -eq [IntPtr]::Zero) { $results['2'] = 'FAIL main window not found' }
        else {
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $agreed = Send-Main $main $WM_QUERYENDSESSION 0 $ENDSESSION_LOGOFF 5000
            $ended = Send-Main $main $WM_ENDSESSION 1 $ENDSESSION_LOGOFF 10000
            $endMs = $clock.ElapsedMilliseconds
            $exited = Wait-Exit ([Math]::Max(0, 5000 - [int]$clock.ElapsedMilliseconds))
            if ($agreed -ne 1) { $results['2'] = "FAIL WM_QUERYENDSESSION answered '$agreed'" }
            elseif ($null -eq $ended) { $results['2'] = 'FAIL WM_ENDSESSION did not return within 10 s' }
            elseif (-not $exited) { $results['2'] = "FAIL still running 5 s after the query (endsession_ms=$endMs)" }
            else { $results['2'] = Test-CleanEnd 'logoff' "endsession_ms=$endMs exit_ms=$($clock.ElapsedMilliseconds)" }
        }
    }
    Stop-Dev

    # Pass 3: another application refused the session end.
    Use-DataRoot 'pass3'
    if ($null -eq (Start-Dev)) { $results['3'] = 'FAIL never reached launch step=notifications' }
    else {
        $main = [SessionEndProbeNative]::MainWindowOf($script:process.Id, $title)
        if ($main -eq [IntPtr]::Zero) { $results['3'] = 'FAIL main window not found' }
        else {
            $agreed = Send-Main $main $WM_QUERYENDSESSION 0 $ENDSESSION_LOGOFF 5000
            $cancelled = Send-Main $main $WM_ENDSESSION 0 $ENDSESSION_LOGOFF 5000
            $exited = Wait-Exit 3000
            $line = Wait-Line 'session end cancelled' 2000
            $done = Find-Line (Read-Log) 'shutdown done'
            # A cancelled end puts the marker back to "running", so a later crash still reads as unclean.
            $markerPath = Join-Path $script:dataRoot 'run.marker'
            $marker = if (Test-Path -LiteralPath $markerPath) { ([IO.File]::ReadAllText($markerPath)).Trim() } else { '(missing)' }
            if ($agreed -ne 1 -or $null -eq $cancelled) { $results['3'] = "FAIL query answered '$agreed', end answered '$cancelled'" }
            elseif ($exited) { $results['3'] = 'FAIL the process exited after a cancelled session end' }
            elseif ($null -eq $line) { $results['3'] = "FAIL no 'session end cancelled'" }
            elseif ($null -ne $done) { $results['3'] = "FAIL a shutdown ran: $done" }
            elseif ($marker -ne 'running') { $results['3'] = "FAIL run.marker says '$marker' after the cancel, not 'running'" }
            else { $results['3'] = "PASS still running; $line; run.marker=running" }
        }
    }
    # With the tray on, WM_CLOSE only hides the window, so the probe ends its own process.
    Stop-Dev
}
finally {
    Stop-Dev
    Exit-ProbeProtocol $protocolState
    $env:MESSAGELINK_DATA_ROOT = $savedRoot
    $env:MESSAGELINK_MESSENGER_LOG = $savedMessengerLog
    Start-Sleep -Milliseconds 500
    if ($KeepData) { Write-Host "data kept: $tempRoot" } else { Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue }
}

$failed = $false
foreach ($pass in $results.Keys) {
    "Pass $pass : $($results[$pass])"
    if ($results[$pass] -notlike 'PASS*') { $failed = $true }
}
if ($results.Count -lt 3) { $failed = $true }
if ($failed) { exit 1 }
exit 0
