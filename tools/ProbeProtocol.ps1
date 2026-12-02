# Dot-sourced by Probe-Shell.ps1, Probe-Tray.ps1, Probe-SessionEnd.ps1 and Run-Probes.ps1 for their -Protocol parameter (every launched
# copy is a client of a server). It sets MESSAGELINK_PROTOCOL and MESSAGELINK_SERVER_EXE around the launch of the Debug exe only, and
# restores both afterwards.
#
# 'own' (Probe-Tray.ps1) is an installed copy's form: the variable unset, so the scratch root runs its own server, started headless by the app
# and outliving it, with the tray's Close Message Link and the server's own icon. The same solution-built server, ended the same way.
#
# 'local' starts the solution-built MessageLinkServer.exe as the Debug app's child, in the probe's scratch data root. The
# probe asks it to quit at the end (MessageLinkServer.exe --quit finds the server by the data root in its environment, so
# it is asked with the scratch root set) and stops it only when it is still there and is that probe's own child: the
# solution-built exe, started by a process id the probe recorded. The installed server and any other are never touched.

function Get-ProbeServerExe([string]$Repo) {
    $exe = Join-Path $Repo 'src\MessageLink.Server.Windows\bin\Debug\net10.0-windows10.0.22621.0\win-x64\MessageLinkServer.exe'
    if (-not (Test-Path -LiteralPath $exe)) { throw "Build the solution first; $exe was not found." }
    return (Resolve-Path -LiteralPath $exe).Path
}

# Sets the variables for -Protocol and returns what Exit-ProbeProtocol restores plus the server exe.
function Enter-ProbeProtocol([string]$Protocol, [string]$Repo) {
    $state = @{ Touched = $false; Protocol = $env:MESSAGELINK_PROTOCOL; ServerExe = $env:MESSAGELINK_SERVER_EXE; Server = '' }
    if (-not $Protocol) { $Protocol = 'local' }
    if ($Protocol -in 'local', 'own') { $state.Server = Get-ProbeServerExe $Repo }
    $state.Touched = $true
    $env:MESSAGELINK_PROTOCOL = $(if ($Protocol -eq 'own') { $null } else { $Protocol })
    if ($Protocol -in 'local', 'own') { $env:MESSAGELINK_SERVER_EXE = $state.Server }
    return $state
}

function Exit-ProbeProtocol($State) {
    if (-not $State.Touched) { return }
    $env:MESSAGELINK_PROTOCOL = $State.Protocol
    $env:MESSAGELINK_SERVER_EXE = $State.ServerExe
}

# Stops a process found in a Win32_Process snapshot only while its id is still that process. By the time a probe cleans up,
# what it found may have ended and its id gone to another process, the installed app among them. So the id is opened
# (the open handle keeps it from being reused for the checks and the stop), and it is stopped only when its start time is
# the snapshot's CreationDate (within 1 ms, as Probe-Tray pins) and its image is inside one of -Under (the repository's
# build, the scratch data root). Anything else is left running, and the skip is said.
function Stop-SnapshotProcess($Found, [string[]]$Under) {
    $id = [int]$Found.ProcessId
    try { $p = [Diagnostics.Process]::GetProcessById($id) } catch { return } # Already gone.
    try {
        $null = $p.Handle
        $same = $null -ne $Found.CreationDate -and [Math]::Abs(($p.StartTime - [datetime]$Found.CreationDate).TotalMilliseconds) -lt 1
        $image = $p.MainModule.FileName
        $inside = @($Under | Where-Object { $_ -and $image.StartsWith($_.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0
        if ($same -and $inside) { $p.Kill(); $p.WaitForExit(5000) | Out-Null }
        elseif (-not $p.HasExited) { Write-Host "Not stopped: process $id is no longer the one found (same start: $same, inside the build: $inside)." }
    } catch {
        if (-not $p.HasExited) { Write-Host "Not stopped: process $id could not be checked." }
    } finally { $p.Dispose() }
}

# Ends the probe's own server, if any. -ParentId are the process ids of the Debug exe(s) the probe started.
function Stop-ProbeServer([string]$ServerExe, [string]$DataRoot, [int[]]$ParentId) {
    if (-not $ServerExe) { return }
    $name = [IO.Path]::GetFileNameWithoutExtension($ServerExe)
    $ours = { @(Get-CimInstance Win32_Process -Filter "Name='$name.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.ExecutablePath -eq $ServerExe }) }
    if (-not (& $ours)) { return }
    # --quit finds its server by the data root in its environment, and with none it takes the default root: the installed copy's own folder, whose
    # server (if one ran) is not this probe's to ask. So it is asked only with a scratch root that exists and is not the real data. Without one, the
    # probe's own child (matched by path and parent below) is still ended, and nothing else.
    $real = @("$env:LOCALAPPDATA\Message Link") | ForEach-Object { $_.TrimEnd('\') }
    $scratch = $DataRoot -and (Test-Path -LiteralPath $DataRoot -PathType Container) -and ($real -notcontains $DataRoot.TrimEnd('\'))
    if ($scratch) {
        $savedRoot = $env:MESSAGELINK_DATA_ROOT
        try {
            $env:MESSAGELINK_DATA_ROOT = $DataRoot
            Start-Process -FilePath $ServerExe -ArgumentList '--quit' -Wait -WindowStyle Hidden
        } finally { $env:MESSAGELINK_DATA_ROOT = $savedRoot }
    } else { Write-Host 'Probe server not asked to quit: no scratch data root to ask for.' }
    & $ours | Where-Object { $ParentId -contains [int]$_.ParentProcessId } |
        ForEach-Object { Stop-SnapshotProcess $_ @(Split-Path -Parent $ServerExe) }
}
