# Runs the native layout probes on the solution-built Debug app, each run in a fresh scratch data root, and prints one
# verdict per run. Build first:  dotnet build MessageLink.slnx -p:Platform=x64
#
#   powershell -NoProfile -File tools\Run-Probes.ps1                      # history, merged, message and navigation
#   powershell -NoProfile -File tools\Run-Probes.ps1 history -From photo  # one part of the history probe
#   powershell -NoProfile -File tools\Run-Probes.ps1 history -Repeat 5    # an intermittent failure's rate
#   powershell -NoProfile -File tools\Run-Probes.ps1 merged -Only labels  # named parts of the merged probe
#
# Probes run only src\MessageLink.App\bin\Debug\...\win-x64: the bin\x64\Debug copy a project-only build writes is stale
# and runs old probes that pass quietly. Each opens a window on this desktop and uses only generated conversations; none
# connects to an account or reads the real data folder. The photo-transition probe waits until its window is closed by
# hand, so it runs only when named. Exit code 0 when every run passed.
param(
    [ValidateSet('history', 'merged', 'message', 'window', 'photo-transition', 'navigation')]
    [string[]]$Probe = @('history', 'merged', 'message', 'navigation'),
    # History parts (MESSAGELINK_PROBE_FROM). window runs search-result history AND reopened windows;
    # restore runs only reopened windows, history-window only search-result history. Never a release check.
    [ValidateSet('photo', 'quote', 'cold', 'tall', 'stale', 'leak', 'pixel', 'incoming', 'lock', 'details', 'restore', 'private', 'window', 'history-window', 'gif', 'scheduled', 'short', 'drag', 'switch')]
    [string]$From,
    # Parts of the merged probe alone (MESSAGELINK_PROBE_ONLY), comma-separated: merged, instagram, pindrop, labels, switcher,
    # startup, saved, search, links, cards, colours, stream, hovertime, rows, loading. Never a release check.
    [string]$Only,
    [int]$Repeat = 1,
    # Holds each launched probe to this share of one processor core, in percent, with a job object's CPU rate cap: a
    # slower PC's processor, for the switch benchmark (history -From switch). The GPU is not slowed.
    [ValidateRange(1, 100)][int]$CpuShare,
    # Keeps each run's scratch data root (its app.log holds the layout watch lines) instead of removing a passing one.
    [switch]$KeepData,
    # Each probe's launched exe is a client of the solution-built MessageLinkServer.exe (MESSAGELINK_PROTOCOL=local), which it
    # starts in the run's scratch root; the run ends it afterwards (tools\ProbeProtocol.ps1). The layout probes have no server.
    [ValidateSet('local')][string]$Protocol = 'local'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ProbeProtocol.ps1')
$repo = Split-Path -Parent $PSScriptRoot
$bin = Join-Path $repo 'src\MessageLink.App\bin\Debug\net10.0-windows10.0.22621.0\win-x64'
$exe = Join-Path $bin 'MessageLink.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "Build the solution first; $exe was not found." }

# A code-only change leaves the exe's timestamp alone; the assembly is what a build rewrites.
$built = (Get-Item (Join-Path $bin 'MessageLink.dll')).LastWriteTimeUtc
$newer = Get-ChildItem (Join-Path $repo 'src') -Recurse -File -Include *.cs, *.xaml |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and $_.LastWriteTimeUtc -gt $built } | Select-Object -First 3
if ($newer) {
    throw "The Debug build is older than $($newer[0].FullName.Substring($repo.Length + 1)); run dotnet build MessageLink.slnx -p:Platform=x64 first."
}

$probes = @{
    'history'          = @('--history-layout-probe', 'history-layout-probe-result.txt')
    'merged'           = @('--merged-layout-probe', 'merged-layout-probe-result.txt')
    'message'          = @('--message-layout-probe', 'message-layout-probe-result.txt')
    'window'           = @('--window-activation-probe', 'window-activation-probe-result.txt')
    'navigation'       = @('--shell-navigation-probe', 'shell-navigation-probe-result.txt')
    'photo-transition' = @('--photo-transition-probe', 'photo-probe-result.txt')
}
if ($From -and $Probe -notcontains 'history') { throw '-From chooses a part of the history probe; name history.' }
if ($Only -and $Probe -notcontains 'merged') { throw '-Only chooses parts of the merged probe; name merged.' }
if ($Probe -contains 'photo-transition') { Write-Host 'The photo-transition probe waits for its window to be closed by hand.' }

# Frame timing fails against sleeping displays, and a run started remotely can find screens that sleep after
# 10 minutes. Only input wakes a display, so nudge the mouse a pixel and back once; then hold the displays on for this
# run's lifetime without moving the mouse again (the merged probe's tooltip checks fail when it moves).
Add-Type -Namespace ProbeDisplays -Name Native -MemberDefinition @"
[DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, System.UIntPtr extra);
[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);
"@
[ProbeDisplays.Native]::mouse_event(1, 1, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 50
[ProbeDisplays.Native]::mouse_event(1, -1, 0, 0, [UIntPtr]::Zero)
# ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED; Windows drops it when this process ends.
[void][ProbeDisplays.Native]::SetThreadExecutionState([Convert]::ToUInt32('80000003', 16))
Start-Sleep -Seconds 1

$failed = 0
foreach ($name in $Probe) {
    $flag, $resultName = $probes[$name]
    $result = Join-Path $bin $resultName
    for ($run = 1; $run -le $Repeat; $run++) {
        $data = Join-Path ([IO.Path]::GetTempPath()) ("messagelink-probe-" + [Guid]::NewGuid().ToString('N').Substring(0, 12))
        $protocolState = Enter-ProbeProtocol $Protocol $repo
        New-Item -ItemType Directory -Force $data | Out-Null
        $saved = @{ Root = $env:MESSAGELINK_DATA_ROOT; From = $env:MESSAGELINK_PROBE_FROM; Only = $env:MESSAGELINK_PROBE_ONLY; Cpu = $env:MESSAGELINK_PROBE_CPU_SHARE }
        $env:MESSAGELINK_DATA_ROOT = $data
        $env:MESSAGELINK_PROBE_FROM = $(if ($name -eq 'history' -and $From) { $From } else { $null })
        $env:MESSAGELINK_PROBE_ONLY = $(if ($name -eq 'merged' -and $Only) { $Only } else { $null })
        $env:MESSAGELINK_PROBE_CPU_SHARE = $(if ($CpuShare) { "$CpuShare" } else { $null })
        $started = Get-Date
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $process = $null
        try { $process =Start-Process -FilePath $exe -ArgumentList $flag -PassThru -Wait }
        finally {
            # The probe ends its own app; a server it started is asked to quit while the scratch root is still set.
            Stop-ProbeServer $protocolState.Server $data @($(if ($process) { $process.Id }))
            Exit-ProbeProtocol $protocolState
            $env:MESSAGELINK_DATA_ROOT = $saved.Root; $env:MESSAGELINK_PROBE_FROM = $saved.From; $env:MESSAGELINK_PROBE_ONLY = $saved.Only; $env:MESSAGELINK_PROBE_CPU_SHARE = $saved.Cpu }
        $label = if ($Repeat -gt 1) { "$name $run/$Repeat" } else { $name }
        if ($From -and $name -eq 'history') { $label += " (from $From)" }
        if ($Only -and $name -eq 'merged') { $label += " (only $Only)" }
        if ($CpuShare) { $label += " (CPU $CpuShare% of one core)" }
        $lines = if ((Test-Path -LiteralPath $result) -and (Get-Item -LiteralPath $result).LastWriteTime -ge $started) { @(Get-Content -LiteralPath $result) } else { @() }
        $passes = @($lines | Where-Object { $_ -match '^PASS' }).Count
        $failures = @($lines | Where-Object { $_ -match '^FAIL' -or $_ -match '^RUNNING ' })
        $ok = $process.ExitCode -eq 0 -and $lines.Count -gt 0 -and $failures.Count -eq 0
        $seconds = [Math]::Round($clock.Elapsed.TotalSeconds)
        if ($ok) { Write-Host "PASS $label`: $passes checks, $seconds s" }
        else {
            $failed++
            $why = if ($lines.Count -eq 0) { 'wrote no result' } else { "exit $($process.ExitCode)" }
            Write-Host "FAIL $label`: $why, $passes checks passed, $seconds s"
            # The failure line and the exception message under it; a reversal's frame trace can run long.
            $at = if ($lines.Count -gt 0) { [Array]::FindIndex([string[]]$lines, [Predicate[string]]{ param($line) $line -match '^FAIL' -or $line -match '^RUNNING ' }) } else { -1 }
            if ($at -ge 0) { $lines[$at..([Math]::Min($at + 1, $lines.Count - 1))] | ForEach-Object { '    ' + ($_.Substring(0, [Math]::Min(600, $_.Length))) } }
            Write-Host "    result: $result"
        }
        if ($ok -and -not $KeepData) { Remove-Item -LiteralPath $data -Recurse -Force -ErrorAction SilentlyContinue }
        else { Write-Host "    data root: $data" }
    }
}
if ($failed -gt 0) { Write-Host "$failed run(s) failed."; exit 1 }
exit 0
