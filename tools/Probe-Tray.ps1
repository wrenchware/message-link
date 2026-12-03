# Native probe for the tray menu (lane s1-tray).
#
# Runs ONLY the Debug build of this repository against a fresh, empty data root in %TEMP%, so it has no saved session,
# connects to no account and cannot send, read or mark anything. Never the installed Message Link, never MessageLink-Dev.
# The menu is opened by posting the tray window's own callback message, so nothing else on the desktop is clicked.
#
#   Step 1  Started with --background; "launch step=notifications" is written and "tray icon version=4|0" names the
#           callback version the shell accepted.
#   Step 2  The context menu (WM_CONTEXTMENU for version 4, WM_RBUTTONUP for version 0) opens a #32768 popup whose items,
#           read through MN_GETHMENU, are exactly Open Message Link, New chat, Pause notifications, Settings, Manage server, Close Message Link,
#           Quit Message Link and server (with -Protocol local, a developer's server: Settings, then Quit Message Link) (no accounts, so no unread
#           section; no Open console, as the Debug build has no mlink beside it). The popup is captured to tray-menu.png. Esc closes it.
#   Step 3  Pause notifications > For 1 hour, chosen with the arrow keys, writes
#           "notifications paused minutes=60 from=tray".
#   Step 4  The menu opened again shows a disabled "Notifications paused until ..." and "Resume notifications", and no
#           "Pause notifications".
#   Step 5  Resume notifications writes "notifications resumed from=tray".
#   Step 6  Close Message Link (Quit Message Link with -Protocol local), on a window that was never shown: the process exits with
#           "shutdown done reason=close", and its own server keeps running.
#   Step 7  While the window ran, its server left the icon to it ("server tray owner=app"); once the window has gone, the server shows the
#           same icon ("server tray owner=server reason=app_ended added=True"), and its menu is exactly Open Message Link, Manage server,
#           Quit Message Link Server. Windows 11's own record of the server's icon (HKCU\Control Panel\NotifyIconSettings, read only, never
#           written) is printed: whether it sits in the overflow (IsPromoted).
#   Step 8  Quit Message Link Server: the server ends with "server stopped".
#   Steps 7 and 8 need the scratch root's own server (the default, -Protocol own); a developer's server (-Protocol local) ends with its window.
#
# Usage (after dotnet build MessageLink.slnx -p:Platform=x64), from Windows PowerShell:
#   powershell -NoProfile -File tools\Probe-Tray.ps1 [-OutDir <folder for tray-menu.png>]
# The launched exe is a client of the solution-built MessageLinkServer.exe, which it starts in the scratch root as that root's own server
# (as an installed copy does); the probe ends it afterwards (tools\ProbeProtocol.ps1).
# Exit code 0 when no step FAILed.
param([string]$Exe, [string]$OutDir, [ValidateSet('own', 'local')][string]$Protocol = 'own')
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
if (-not $OutDir) { $OutDir = Join-Path $repo 'artifacts\probe-tray' }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
public static class TrayProbeNative
{
    delegate bool EnumProc(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr window, StringBuilder name, int size);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern int GetMenuItemCount(IntPtr menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetMenuStringW(IntPtr menu, uint item, StringBuilder text, int max, uint flags);
    [DllImport("user32.dll")] static extern uint GetMenuState(IntPtr menu, uint item, uint flags);

    // A popup menu's items read through Win32 from its HMENU (the menu window's MN_GETHMENU, asked through
    // ProbeWindow.Send), which works for a menu owned by another process; UI Automation returned no items from a tray menu
    // opened by a process that is not in the foreground.
    public sealed class Item { public string Name; public bool Enabled; public bool Separator; public bool Highlighted; }
    public static List<Item> Items(IntPtr menu)
    {
        var list = new List<Item>();
        if (menu == IntPtr.Zero) return list;
        var count = GetMenuItemCount(menu);
        for (var index = 0; index < count; index++)
        {
            var state = GetMenuState(menu, (uint)index, 0x400); // MF_BYPOSITION
            var text = new StringBuilder(256);
            GetMenuStringW(menu, (uint)index, text, text.Capacity, 0x400);
            var name = text.ToString();
            var tab = name.IndexOf('\t');
            if (tab >= 0) name = name.Substring(0, tab);
            var marker = ((char)1).ToString();
            name = name.Replace("&&", marker).Replace("&", "").Replace(marker, "&");
            list.Add(new Item { Name = name, Enabled = (state & 0x3) == 0, Separator = (state & 0x800) != 0, Highlighted = (state & 0x80) != 0 });
        }
        return list;
    }

    static string ClassOf(IntPtr window) { var name = new StringBuilder(256); GetClassNameW(window, name, name.Capacity); return name.ToString(); }

    // Visible popup menus (#32768) belonging to the process, in z-order (a submenu comes before its parent).
    public static List<IntPtr> Menus(int pid)
    {
        var found = new List<IntPtr>();
        EnumWindows((window, data) =>
        {
            uint owner; GetWindowThreadProcessId(window, out owner);
            if (owner == (uint)pid && IsWindowVisible(window) && ClassOf(window) == "#32768") found.Add(window);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr window, StringBuilder text, int size);
    // Visible top-level windows of the process with this exact title.
    public static List<IntPtr> Titled(int pid, string title)
    {
        var found = new List<IntPtr>();
        EnumWindows((window, data) =>
        {
            uint owner; GetWindowThreadProcessId(window, out owner);
            if (owner != (uint)pid || !IsWindowVisible(window)) return true;
            var text = new StringBuilder(256); GetWindowTextW(window, text, text.Capacity);
            if (text.ToString() == title) found.Add(window);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // PrintWindow sends the window WM_PRINT, so stillOwned (ProbeWindow.StillOwnedBy, from the caller) is asked right
    // before it, as ProbeWindow asks before a post or a send; false captures nothing.
    public static bool Capture(IntPtr window, string path, Func<bool> stillOwned)
    {
        Rect rect;
        if (!GetWindowRect(window, out rect)) return false;
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return false;
        using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
        {
            bool ok;
            using (var graphics = Graphics.FromImage(bitmap))
            {
                var dc = graphics.GetHdc();
                try { ok = stillOwned() && PrintWindow(window, dc, 2); } // PW_RENDERFULLCONTENT
                finally { graphics.ReleaseHdc(dc); }
            }
            if (ok) bitmap.Save(path, ImageFormat.Png);
            return ok;
        }
    }
}
'@ -ReferencedAssemblies System.Drawing
# The tray windows by class and owner: the installed app registers the same classes, and its windows are never touched.
Add-Type -Path (Join-Path $PSScriptRoot 'ProbeWindow.cs')

$protocolState = Enter-ProbeProtocol $Protocol $repo
$dataRoot = Join-Path $env:TEMP ('messagelink-trayprobe-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $dataRoot | Out-Null
$savedRoot = $env:MESSAGELINK_DATA_ROOT
$savedMessengerLog = $env:MESSAGELINK_MESSENGER_LOG
$env:MESSAGELINK_DATA_ROOT = $dataRoot
$env:MESSAGELINK_MESSENGER_LOG = (Join-Path $dataRoot 'Messenger\helper.log')
$log = Join-Path $dataRoot 'app.log'
$results = [ordered]@{}
$process = $null
# What the probe talks to: $process, pinned in $pin, and the class of its tray window. Steps 7 and 8 swap all three for the server's.
$pin = $null
$trayClass = 'MessageLink.Tray'
$MenuClass = '#32768'
$Callback = 0x8001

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
function Wait-Line([string]$pattern, [int]$milliseconds, [int]$from = 0) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.ElapsedMilliseconds -lt $milliseconds) {
        $lines = Read-Log
        $found = Find-Line $lines $pattern $from
        if ($found -ge 0) { return @{ Index = $found; Line = $lines[$found].Trim() } }
        Start-Sleep -Milliseconds 100
    }
    return $null
}
function Stop-Probe {
    if ($null -eq $process) { return }
    # Only this probe's own processes: the app and any helper it started, each still the one the snapshot found (ProbeProtocol.ps1). Nothing else is touched.
    Get-CimInstance Win32_Process -Filter "ParentProcessId=$($process.Id)" -ErrorAction SilentlyContinue |
        ForEach-Object { Stop-SnapshotProcess $_ @($repo, $dataRoot) }
    Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
    $process.WaitForExit(5000) | Out-Null
}
# Posts the tray callback that opens the context menu and waits for the popup. Returns its window, or zero.
function Open-Menu([IntPtr]$tray, [int]$version) {
    if ($version -eq 4) {
        # LOWORD(lParam) = WM_CONTEXTMENU, HIWORD = icon id 1; wParam carries the anchor point (x = 200, y = 200).
        $lParam = [IntPtr](0x10000 -bor 0x007B)
        $wParam = [IntPtr]((200 -shl 16) -bor 200)
    } else {
        $lParam = [IntPtr]0x0205
        $wParam = [IntPtr]::Zero
    }
    if (-not (Send-Post $tray $trayClass $Callback $wParam $lParam)) { return [IntPtr]::Zero }
    Start-Sleep -Milliseconds 500
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.ElapsedMilliseconds -lt 3000) {
        $menus = [TrayProbeNative]::Menus($process.Id)
        if ($menus.Count -gt 0) { return $menus[$menus.Count - 1] }
        Start-Sleep -Milliseconds 100
    }
    return [IntPtr]::Zero
}
# A process this probe talks to, pinned: the open handle keeps its id from being given to another process while the probe
# holds it, and the start time it had when found (from the same snapshot as its id, when there is one) and its image must
# still be its own. $null when they are not, and the probe then talks to it no further.
function New-Pin([Diagnostics.Process]$found, [string]$path, $created) {
    try {
        $null = $found.Handle
        $start = $found.StartTime
        if ($null -ne $created -and [Math]::Abs(($start - [datetime]$created).TotalMilliseconds) -ge 1) { return $null }
        $made = @{ Process = $found; Start = $start; Path = $path }
        if (Test-Pin $made) { return $made }
    } catch { }
    return $null
}
function Test-Pin($candidate) {
    if ($null -eq $candidate) { return $false }
    try {
        $p = $candidate.Process
        return (-not $p.HasExited) -and $p.StartTime -eq $candidate.Start -and $p.MainModule.FileName -eq $candidate.Path
    } catch { return $false }
}
# Every message this probe posts goes through here: only while $process is still the pinned one, and only to a window
# that is still its own, of the class expected (tools\ProbeWindow.cs). Anything else gets nothing, and the step then
# fails on what did not happen.
function Send-Post([IntPtr]$window, [string]$class, [uint32]$message, [IntPtr]$wParam, [IntPtr]$lParam) {
    if ((Test-Pin $pin) -and $pin.Process.Id -eq $process.Id -and [ProbeWindow]::Post($window, $process.Id, $class, $message, $wParam, $lParam)) { return $true }
    Write-Host "Not posted: window $window is no longer a $class window of the probe's process $($process.Id)."
    return $false
}
function Menu-Items([IntPtr]$menu) {
    if (-not (Test-Pin $pin) -or $pin.Process.Id -ne $process.Id) { return @() }
    $handle = [ProbeWindow]::Send($menu, $process.Id, $MenuClass, 0x01E1, 0, 0, 1000) # MN_GETHMENU
    if ($null -eq $handle) { return @() }
    return @([TrayProbeNative]::Items([IntPtr]$handle) | Where-Object { -not $_.Separator })
}
# PrintWindow sends the menu WM_PRINT, so it too goes only to a menu window still the pinned process's: Capture asks
# StillOwnedBy right before it. The script block runs inside this call, so it sees this function's $menu.
function Save-Menu([IntPtr]$menu, [string]$path) {
    if (-not (Test-Pin $pin) -or $pin.Process.Id -ne $process.Id) { return $false }
    return [TrayProbeNative]::Capture($menu, $path, [Func[bool]] { [ProbeWindow]::StillOwnedBy($menu, $process.Id, $MenuClass) })
}
function Item-Named($items, [string]$prefix) {
    foreach ($item in $items) { if ($item.Name.StartsWith($prefix)) { return $item } }
    return $null
}
function Press([IntPtr]$menu, [int]$key) {
    if (Send-Post $menu $MenuClass 0x0100 ([IntPtr]$key) ([IntPtr]0x00000001)) { # WM_KEYDOWN
        Send-Post $menu $MenuClass 0x0101 ([IntPtr]$key) ([IntPtr]0xC0000001) | Out-Null # WM_KEYUP
    }
    Start-Sleep -Milliseconds 150
}
# Moves the menu's highlight down until the item is highlighted, however the menu treats separators and disabled items.
function Select-Item([IntPtr]$menu, [string]$prefix) {
    for ($step = 0; $step -lt 12; $step++) {
        Press $menu 0x28 # VK_DOWN
        $item = Item-Named (Menu-Items $menu) $prefix
        if ($null -ne $item -and $item.Highlighted) { return $true }
    }
    return $false
}
function Close-Menus([IntPtr]$tray) {
    foreach ($menu in [TrayProbeNative]::Menus($process.Id)) {
        Send-Post $menu $MenuClass 0x0100 ([IntPtr]0x1B) ([IntPtr]0x00010001) | Out-Null # WM_KEYDOWN VK_ESCAPE
    }
    Start-Sleep -Milliseconds 500
    if ([TrayProbeNative]::Menus($process.Id).Count -gt 0) {
        # WM_CANCELMODE to the menu's owner ends the menu loop.
        Send-Post $tray $trayClass 0x001F ([IntPtr]::Zero) ([IntPtr]::Zero) | Out-Null
        Start-Sleep -Milliseconds 500
    }
    return [TrayProbeNative]::Menus($process.Id).Count -eq 0
}

try {
    # Step 1: background launch, notifications registered, the tray icon's callback version.
    $process = Start-Process -FilePath $resolved -ArgumentList '--background' -WorkingDirectory (Split-Path -Parent $resolved) -PassThru
    $notified = Wait-Line 'launch step=notifications' 20000
    $versionLine = Wait-Line 'tray icon version=(\d)' 3000
    # Pinned once it is up: a process's modules are not readable in its first moments.
    $pin = New-Pin $process $resolved $null
    $tray = [ProbeWindow]::TrayOf($process.Id, $trayClass)
    $version = -1
    if ($null -ne $versionLine -and $versionLine.Line -match 'tray icon version=(\d)') { $version = [int]$Matches[1] }
    if ($process.HasExited) { $results['1'] = 'FAIL process exited' }
    elseif ($null -eq $notified) { $results['1'] = 'FAIL no "launch step=notifications"' }
    elseif ($null -eq $pin) { $results['1'] = 'FAIL the launched process could not be pinned' }
    elseif ($tray -eq [IntPtr]::Zero) { $results['1'] = 'FAIL no tray window' }
    elseif ($version -lt 0) { $results['1'] = 'FAIL no "tray icon version=" (icon not added?)' }
    else { $results['1'] = "PASS version=$version" }

    if ($results['1'] -like 'PASS*') {
        # Step 2: the menu's items, a capture of it, and Esc.
        $menu = Open-Menu $tray $version
        if ($menu -eq [IntPtr]::Zero) { $results['2'] = 'FAIL no popup menu appeared' }
        else {
            $names = @(Menu-Items $menu | ForEach-Object { $_.Name })
            $png = Join-Path $OutDir 'tray-menu.png'
            $captured = Save-Menu $menu $png
            $expectedNames = if ($Protocol -eq 'own') { @('Open Message Link', 'New chat', 'Pause notifications', 'Settings', 'Manage server', 'Close Message Link', 'Quit Message Link and server') }
                else { @('Open Message Link', 'New chat', 'Pause notifications', 'Settings', 'Quit Message Link') }
            $closed = Close-Menus $tray
            $opened = Wait-Line 'tray menu opened unread=0 more=0 paused=False console=False' 2000
            if (($names -join '|') -ne ($expectedNames -join '|')) { $results['2'] = "FAIL items: $($names -join ' | ')" }
            elseif ($null -eq $opened) { $results['2'] = 'FAIL no "tray menu opened unread=0 more=0 paused=False console=False"' }
            elseif (-not $closed) { $results['2'] = 'FAIL Esc did not close the menu' }
            else { $results['2'] = "PASS captured=$captured $png" }
        }

        # Step 3: Pause notifications > For 1 hour.
        $menu = Open-Menu $tray $version
        if ($menu -eq [IntPtr]::Zero) { $results['3'] = 'FAIL no popup menu appeared' }
        else {
            $pause = Item-Named (Menu-Items $menu) 'Pause notifications'
            if ($null -eq $pause) { Close-Menus $tray | Out-Null; $results['3'] = 'FAIL no Pause notifications item' }
            else {
                if (Select-Item $menu 'Pause notifications') { Press $menu 0x27 } # VK_RIGHT opens the submenu
                Start-Sleep -Milliseconds 500
                $hour = $null; $submenu = [IntPtr]::Zero
                foreach ($popup in [TrayProbeNative]::Menus($process.Id)) {
                    $hour = Item-Named (Menu-Items $popup) 'For 1 hour'
                    if ($null -ne $hour) { $submenu = $popup; break }
                }
                if ($null -eq $hour -or -not (Select-Item $submenu 'For 1 hour')) { Close-Menus $tray | Out-Null; $results['3'] = 'FAIL no For 1 hour item in the submenu' }
                else {
                    Press $submenu 0x0D # VK_RETURN
                    $paused = Wait-Line 'notifications paused minutes=60 from=tray' 3000
                    $command = Wait-Line 'tray command=pause_hour' 1000
                    if ($null -eq $paused -or $null -eq $command) { $results['3'] = 'FAIL no "tray command=pause_hour" / "notifications paused minutes=60 from=tray"' }
                    else { $results['3'] = 'PASS' }
                }
            }
        }

        # Step 4: the paused menu.
        $menu = Open-Menu $tray $version
        if ($menu -eq [IntPtr]::Zero) { $results['4'] = 'FAIL no popup menu appeared' }
        else {
            $items = Menu-Items $menu
            $until = Item-Named $items 'Notifications paused until'
            $resume = Item-Named $items 'Resume notifications'
            $stillPause = Item-Named $items 'Pause notifications'
            if ($null -eq $until -or $null -eq $resume) { Close-Menus $tray | Out-Null; $results['4'] = "FAIL items: $((@($items | ForEach-Object { $_.Name })) -join ' | ')" }
            elseif ($until.Enabled) { Close-Menus $tray | Out-Null; $results['4'] = 'FAIL the until-line is enabled' }
            elseif ($null -ne $stillPause) { Close-Menus $tray | Out-Null; $results['4'] = 'FAIL Pause notifications still offered while paused' }
            else {
                $results['4'] = 'PASS'
                # Step 5: Resume.
                if (Select-Item $menu 'Resume notifications') { Press $menu 0x0D }
                $resumed = Wait-Line 'notifications resumed from=tray' 3000
                if ($null -eq $resumed) { $results['5'] = 'FAIL no "notifications resumed from=tray"' }
                else { $results['5'] = "PASS $($resumed.Line)" }
            }
        }
        if (-not $results.Contains('5')) { $results['5'] = 'FAIL not reached' }

        # The server this window started, found by its parent while the window still runs; its own tray window is looked for
        # in steps 7 and 8. It is pinned at once against the snapshot's creation time: by step 8 it may have ended and its id
        # gone to another process, the installed server's among them, which must never be sent Quit.
        $server = $null; $serverPin = $null
        if ($protocolState.Server) {
            $serverName = [IO.Path]::GetFileName($protocolState.Server)
            $server = Get-CimInstance Win32_Process -Filter "Name='$serverName'" -ErrorAction SilentlyContinue |
                Where-Object { $_.ExecutablePath -eq $protocolState.Server -and [int]$_.ParentProcessId -eq $process.Id } | Select-Object -First 1
            if ($null -ne $server) {
                try { $serverPin = New-Pin ([Diagnostics.Process]::GetProcessById([int]$server.ProcessId)) $protocolState.Server $server.CreationDate } catch { $serverPin = $null }
            }
        }
        $serverLog = Join-Path $dataRoot 'server.log'

        $quitName = if ($Protocol -eq 'own') { 'Close Message Link' } else { 'Quit Message Link' }
        # Step 6: Close (or Quit) Message Link from the tray, on a window that was never shown or activated. The run ends only in
        # Shutdown's Exit(), reached from the window's Closed, so this proves Closed arrives for a never-shown window.
        $menu = Open-Menu $tray $version
        if ($menu -eq [IntPtr]::Zero) { $results['6'] = 'FAIL no popup menu appeared' }
        elseif (-not (Select-Item $menu $quitName)) { Close-Menus $tray | Out-Null; $results['6'] = "FAIL no $quitName item" }
        else {
            Press $menu 0x0D # VK_RETURN
            $exited = $process.WaitForExit(20000)
            $done = Wait-Line 'shutdown done reason=close' 1000
            if (-not $exited) { $results['6'] = 'FAIL still running 20 s after Quit' }
            elseif ($null -eq $done) { $results['6'] = 'FAIL exited without "shutdown done reason=close"' }
            else { $results['6'] = "PASS $($done.Line)" }
        }

        # Step 7: the server's own icon once no window is open.
        if ($Protocol -ne 'own') { $results['7'] = 'SKIP a developer''s server ends with its window'; $results['8'] = 'SKIP' }
        elseif ($null -eq $server) { $results['7'] = 'FAIL no server started by the window' }
        elseif ($null -eq $serverPin) { $results['7'] = 'FAIL the server could not be pinned' }
        elseif (-not $process.HasExited) { $results['7'] = 'FAIL not reached (the window still runs)' }
        else {
            $log = $serverLog
            $hadApp = Wait-Line 'server tray owner=app' 1000
            $shown = Wait-Line 'server tray owner=server reason=app_ended added=(True|False)' 5000
            $serverTray = if (Test-Pin $serverPin) { [ProbeWindow]::TrayOf($serverPin.Process.Id, 'MessageLinkServer.Tray') } else { [IntPtr]::Zero }
            # Windows 11 files each icon it has seen under NotifyIconSettings with the program's path; IsPromoted 1 is on the taskbar, absent or 0 in the overflow.
            $record = Get-ChildItem 'HKCU:\Control Panel\NotifyIconSettings' -ErrorAction SilentlyContinue | ForEach-Object { Get-ItemProperty $_.PSPath } |
                Where-Object { $_.ExecutablePath -eq $server.ExecutablePath } | Select-Object -First 1
            $promoted = if ($null -eq $record) { 'no_record' } elseif ($record.IsPromoted -eq 1) { 'promoted' } else { 'overflow' }
            if ($null -eq $hadApp) { $results['7'] = 'FAIL no "server tray owner=app" while the window ran' }
            elseif ($null -eq $shown) { $results['7'] = 'FAIL no "server tray owner=server reason=app_ended"' }
            elseif ($shown.Line -notmatch 'added=True') { $results['7'] = "FAIL the shell refused the icon: $($shown.Line)" }
            elseif ($serverTray -eq [IntPtr]::Zero) { $results['7'] = 'FAIL no MessageLinkServer.Tray window of the pinned server' }
            else {
                $saved = $process; $savedPin = $pin
                $process = $serverPin.Process; $pin = $serverPin; $trayClass = 'MessageLinkServer.Tray'
                try {
                    $menu = Open-Menu $serverTray 4
                    if ($menu -eq [IntPtr]::Zero) { $results['7'] = 'FAIL no popup menu appeared' }
                    else {
                        $names = @(Menu-Items $menu | ForEach-Object { $_.Name })
                        $captured = Save-Menu $menu (Join-Path $OutDir 'server-tray-menu.png')
                        Close-Menus $serverTray | Out-Null
                        if (($names -join '|') -ne 'Open Message Link|Manage server|Quit Message Link Server') { $results['7'] = "FAIL items: $($names -join ' | ')" }
                        else { $results['7'] = "PASS captured=$captured windows11=$promoted" }
                    }
                    # Step 8: Quit Message Link Server.
                    $menu = Open-Menu $serverTray 4
                    if ($menu -eq [IntPtr]::Zero) { $results['8'] = 'FAIL no popup menu appeared' }
                    elseif (-not (Select-Item $menu 'Quit Message Link Server')) { Close-Menus $serverTray | Out-Null; $results['8'] = 'FAIL no Quit Message Link Server item' }
                    else {
                        Press $menu 0x0D # VK_RETURN
                        $ended = $process.WaitForExit(20000)
                        $stopped = Wait-Line 'server stopped' 1000
                        if (-not $ended) { $results['8'] = 'FAIL still running 20 s after Quit Message Link Server' }
                        elseif ($null -eq $stopped) { $results['8'] = 'FAIL exited without "server stopped"' }
                        else { $results['8'] = 'PASS' }
                    }
                } finally { $process = $saved; $pin = $savedPin; $trayClass = 'MessageLink.Tray'; $log = Join-Path $dataRoot 'app.log' }
            }
        }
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

$failed = $false
foreach ($step in $results.Keys) {
    "Step $step : $($results[$step])"
    if ($results[$step] -like 'FAIL*') { $failed = $true }
}
if ($results.Count -eq 0) { $failed = $true }
if ($failed) { exit 1 }
exit 0
