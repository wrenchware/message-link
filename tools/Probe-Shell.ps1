# Native probe for the background launch and the first show from the tray (lane s1-shell-core).
#
# Runs ONLY the Debug build of this repository against a fresh, empty data root in %TEMP%, so it has no saved session,
# connects to no account and cannot send, read or mark anything. Never the installed Message Link, never MessageLink-Dev.
#
#   Pass A  --background: the window is never visible and never foreground for 10 s; app.log shows, in order,
#           "launch kind=background", "launch step=reveal ... first_show=False foreground=False" and
#           "launch step=notifications ... origin=background".
#   Pass B  A tray click (the tray window's callback, NIN_SELECT or WM_LBUTTONUP) on a never-shown window: the window stays hidden
#           until "window first_show origin=tray" has been written, and that line says frames=2. SKIP when the tray
#           still opens the window the old way (lane s1-tray not yet merged). The click goes only to a MessageLink.Tray
#           window the launched copy owns (tools\ProbeWindow.cs): the installed app registers the same class, and a
#           click on its window would open the real app. FAIL, with nothing posted, when the launched copy owns none.
#   Pass C  A second --background launch while the first runs: "launch redirect background ignored", window still hidden.
#   Pass D  --restored (an update's restart with the window open), in a data root of its own: the window becomes visible but
#           is never foreground, and app.log says it was shown without activating.
#
# Usage (after dotnet build MessageLink.slnx -p:Platform=x64):
#   powershell -NoProfile -File tools\Probe-Shell.ps1
# The launched exe is a client of the solution-built MessageLinkServer.exe (MESSAGELINK_PROTOCOL=local), which it starts
# in the scratch root; the probe ends it afterwards (tools\ProbeProtocol.ps1).
# Exit code 0 when no pass FAILed.
param([string]$Exe, [ValidateSet('local')][string]$Protocol = 'local')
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

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class ShellProbeNative
{
    delegate bool EnumProc(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr window, StringBuilder name, int size);

    public static List<IntPtr> Windows(int pid)
    {
        var found = new List<IntPtr>();
        EnumWindows((window, data) => { uint owner; GetWindowThreadProcessId(window, out owner); if (owner == (uint)pid) found.Add(window); return true; }, IntPtr.Zero);
        return found;
    }
    public static string ClassOf(IntPtr window) { var name = new StringBuilder(256); GetClassNameW(window, name, name.Capacity); return name.ToString(); }
    public static IntPtr MainWindowOf(int pid)
    {
        foreach (var window in Windows(pid)) if (ClassOf(window) == "WinUIDesktopWin32WindowClass") return window;
        return IntPtr.Zero;
    }
    public static bool AnyVisible(int pid)
    {
        foreach (var window in Windows(pid)) if (IsWindowVisible(window)) return true;
        return false;
    }
    public static bool Foreground(int pid)
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero) return false;
        uint owner; GetWindowThreadProcessId(window, out owner);
        return owner == (uint)pid;
    }
}
'@
Add-Type -Path (Join-Path $PSScriptRoot 'ProbeWindow.cs')

$protocolState = Enter-ProbeProtocol $Protocol $repo
$dataRoot = Join-Path $env:TEMP ('messagelink-shellprobe-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $dataRoot | Out-Null
$savedRoot = $env:MESSAGELINK_DATA_ROOT
$savedMessengerLog = $env:MESSAGELINK_MESSENGER_LOG
$env:MESSAGELINK_DATA_ROOT = $dataRoot
$env:MESSAGELINK_MESSENGER_LOG = (Join-Path $dataRoot 'Messenger\helper.log')
$log = Join-Path $dataRoot 'app.log'
$results = [ordered]@{}
$process = $null

function Read-Log {
    if (-not (Test-Path -LiteralPath $log)) { return @() }
    $stream = [IO.File]::Open($log, 'Open', 'Read', 'ReadWrite')
    try { $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8); return ($reader.ReadToEnd() -split "`n") }
    finally { $stream.Dispose() }
}
function Find-Line([string[]]$lines, [string]$pattern, [int]$from = 0) {
    for ($i = $from; $i -lt $lines.Count; $i++) { if ($lines[$i] -match $pattern) { return $i } }
    return -1
}
function Time-Of([string]$line) {
    # app.log lines begin HH:mm:ss.fff in local time.
    return [datetime]::ParseExact($line.Substring(0, 12), 'HH:mm:ss.fff', [Globalization.CultureInfo]::InvariantCulture)
}
function Stop-Probe {
    if ($null -eq $process) { return }
    # Only this probe's own processes: the app and any helper it started, each still the one the snapshot found (ProbeProtocol.ps1). Nothing else is touched.
    Get-CimInstance Win32_Process -Filter "ParentProcessId=$($process.Id)" -ErrorAction SilentlyContinue |
        ForEach-Object { Stop-SnapshotProcess $_ @($repo, $dataRoot) }
    Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
    $process.WaitForExit(5000) | Out-Null
}

try {
    # Pass A: background launch.
    $process = Start-Process -FilePath $resolved -ArgumentList '--background' -WorkingDirectory (Split-Path -Parent $resolved) -PassThru
    $visible = $false; $foreground = $false
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.ElapsedMilliseconds -lt 10000) {
        if ($process.HasExited) { break }
        if ([ShellProbeNative]::AnyVisible($process.Id)) { $visible = $true }
        if ([ShellProbeNative]::Foreground($process.Id)) { $foreground = $true }
        Start-Sleep -Milliseconds 50
    }
    $lines = Read-Log
    $kind = Find-Line $lines 'launch kind=background'
    $reveal = if ($kind -ge 0) { Find-Line $lines 'launch step=reveal .*first_show=False foreground=False' $kind } else { -1 }
    $notify = if ($reveal -ge 0) { Find-Line $lines 'launch step=notifications .*origin=background' $reveal } else { -1 }
    if ($process.HasExited) { $results['A'] = 'FAIL process exited' }
    elseif ($visible -or $foreground) { $results['A'] = "FAIL visible=$visible foreground=$foreground" }
    elseif ($kind -lt 0 -or $reveal -lt 0 -or $notify -lt 0) { $results['A'] = "FAIL log order kind=$kind reveal=$reveal notifications=$notify" }
    else { $results['A'] = 'PASS' }

    # Pass B: first show from the tray.
    $main = [ShellProbeNative]::MainWindowOf($process.Id)
    $tray = if ($process.HasExited) { [IntPtr]::Zero } else { [ProbeWindow]::TrayOf($process.Id, 'MessageLink.Tray') }
    if ($process.HasExited -or $main -eq [IntPtr]::Zero -or $tray -eq [IntPtr]::Zero) {
        $results['B'] = "FAIL main=$main tray=$tray"
    } else {
        # NOTIFYICON_VERSION_4 reports a click as NIN_SELECT (0x0400) and ignores the button-up; version 0 is the other way
        # round. Posting both opens exactly once whichever version the shell accepted.
        # Each click goes only while the window is still the launched copy's tray window (ProbeWindow.cs).
        $posted = [ProbeWindow]::Post($tray, $process.Id, 'MessageLink.Tray', 0x8001, [IntPtr]::Zero, [IntPtr]0x0400) -and
            [ProbeWindow]::Post($tray, $process.Id, 'MessageLink.Tray', 0x8001, [IntPtr]::Zero, [IntPtr]0x0202)
        $shownAt = $null
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while ($posted -and $clock.ElapsedMilliseconds -lt 5000) {
            if ([ShellProbeNative]::IsWindowVisible($main)) { $shownAt = Get-Date; break }
            Start-Sleep -Milliseconds 16
        }
        Start-Sleep -Milliseconds 500 # Let the log drain.
        $lines = Read-Log
        $first = Find-Line $lines 'window first_show origin=tray'
        if (-not $posted) { $results['B'] = 'FAIL the tray window was no longer the launched copy''s; nothing more posted' }
        elseif ($null -eq $shownAt) { $results['B'] = 'FAIL window never became visible' }
        elseif ($first -lt 0) { $results['B'] = 'SKIP tray opened the window the old way (no first_show line)' }
        else {
            $line = $lines[$first].Trim()
            $loggedAt = Time-Of $line
            # The line is written just before the show; seen visible earlier than that means it was shown unprepared.
            $early = ($loggedAt - $shownAt).TotalMilliseconds
            if ($early -gt 5) { $results['B'] = "FAIL visible $([int]$early) ms before first_show was logged: $line" }
            elseif ($line -notmatch 'frames=2') { $results['B'] = "FAIL $line" }
            else { $results['B'] = "PASS $line" }
        }
    }

    # Pass C: a second background launch while the first runs.
    if (-not $process.HasExited -and $main -ne [IntPtr]::Zero -and [ShellProbeNative]::IsWindowVisible($main)) {
        # "Keep running in the system tray" is on by default, so closing hides it.
        [ProbeWindow]::Post($main, $process.Id, 'WinUIDesktopWin32WindowClass', 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while ($clock.ElapsedMilliseconds -lt 3000 -and [ShellProbeNative]::IsWindowVisible($main)) { Start-Sleep -Milliseconds 50 }
    }
    if ($process.HasExited) { $results['C'] = 'FAIL first process exited' }
    elseif ([ShellProbeNative]::IsWindowVisible($main)) { $results['C'] = 'FAIL could not hide the window first' }
    else {
        $second = Start-Process -FilePath $resolved -ArgumentList '--background' -WorkingDirectory (Split-Path -Parent $resolved) -PassThru
        $second.WaitForExit(10000) | Out-Null
        $shown = $false
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while ($clock.ElapsedMilliseconds -lt 2000) {
            if ([ShellProbeNative]::IsWindowVisible($main) -or [ShellProbeNative]::Foreground($process.Id)) { $shown = $true }
            Start-Sleep -Milliseconds 50
        }
        $lines = Read-Log
        if (-not $second.HasExited) { Stop-Process -Id $second.Id -Force -ErrorAction SilentlyContinue; $results['C'] = 'FAIL second launch did not exit' }
        elseif ((Find-Line $lines 'launch redirect background ignored') -lt 0) { $results['C'] = 'FAIL no "launch redirect background ignored"' }
        elseif ($shown) { $results['C'] = 'FAIL window shown by a background launch' }
        else { $results['C'] = 'PASS' }
    }
}
finally {
    if ($null -ne $process) { Stop-ProbeServer $protocolState.Server $dataRoot @($process.Id) }
    Stop-Probe
    Exit-ProbeProtocol $protocolState
    $env:MESSAGELINK_DATA_ROOT = $savedRoot
    $env:MESSAGELINK_MESSENGER_LOG = $savedMessengerLog
    Start-Sleep -Milliseconds 500
    Remove-Item -LiteralPath $dataRoot -Recurse -Force -ErrorAction SilentlyContinue
}

# Pass D: --restored, an update's restart whose window was open, in a fresh data root of its own so the
# forced stop above is no crash to it. The window comes back visible but never takes the foreground, so nothing is read.
$dataRoot = Join-Path $env:TEMP ('messagelink-shellprobe-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $dataRoot | Out-Null
$env:MESSAGELINK_DATA_ROOT = $dataRoot
$protocolState = Enter-ProbeProtocol $Protocol $repo
$env:MESSAGELINK_MESSENGER_LOG = (Join-Path $dataRoot 'Messenger\helper.log')
$log = Join-Path $dataRoot 'app.log'
$process = $null
try {
    $process = Start-Process -FilePath $resolved -ArgumentList '--restored' -WorkingDirectory (Split-Path -Parent $resolved) -PassThru
    $visible = $false; $foreground = $false
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.ElapsedMilliseconds -lt 10000) {
        if ($process.HasExited) { break }
        $main = [ShellProbeNative]::MainWindowOf($process.Id)
        if ($main -ne [IntPtr]::Zero -and [ShellProbeNative]::IsWindowVisible($main)) { $visible = $true }
        if ([ShellProbeNative]::Foreground($process.Id)) { $foreground = $true }
        Start-Sleep -Milliseconds 50
    }
    $lines = Read-Log
    $kind = Find-Line $lines 'launch kind=background'
    $inactive = Find-Line $lines 'window shown without activating reason=(restored|after_launch)'
    if ($process.HasExited) { $results['D'] = 'FAIL process exited' }
    elseif (-not $visible -or $foreground) { $results['D'] = "FAIL visible=$visible foreground=$foreground" }
    elseif ($kind -lt 0 -or $inactive -lt 0) { $results['D'] = "FAIL log kind=$kind inactive=$inactive" }
    else { $results['D'] = "PASS $($lines[$inactive].Trim())" }
}
finally {
    # Pass D's own server, as passes A-C end theirs: asked to quit while the scratch root is still set, then the environment put back.
    if ($null -ne $process) { Stop-ProbeServer $protocolState.Server $dataRoot @($process.Id) }
    Stop-Probe
    Exit-ProbeProtocol $protocolState
    $env:MESSAGELINK_DATA_ROOT = $savedRoot
    $env:MESSAGELINK_MESSENGER_LOG = $savedMessengerLog
    Start-Sleep -Milliseconds 500
    Remove-Item -LiteralPath $dataRoot -Recurse -Force -ErrorAction SilentlyContinue
}

$failed = $false
foreach ($pass in $results.Keys) {
    "Pass $pass : $($results[$pass])"
    if ($results[$pass] -like 'FAIL*') { $failed = $true }
}
if ($failed) { exit 1 }
exit 0
