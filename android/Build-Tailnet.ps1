# Builds app\libs\tailnet.aar, the app's own Tailscale node (tailnet\), with gomobile, when its Go
# source changed since the last build: a content hash of the source and of this script's bind settings is kept beside the
# .aar. Build.ps1 and Test-Protocol.ps1 run it first. Go, gomobile and the JDK come from the main checkout's .local, also in
# a worktree (by full path, never a junction: the repository guide), and the NDK from %LOCALAPPDATA%\MessagesBuild.
param([switch]$Force)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$common = & git -C $here rev-parse --path-format=absolute --git-common-dir
if ($LASTEXITCODE -ne 0) { throw 'Not inside the repository.' }
$local = Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($common))) '.local'
$tools = Join-Path $local 'toolchains'
$source = Join-Path $here 'tailnet'
$libs = Join-Path $here 'app\libs'
$aar = Join-Path $libs 'tailnet.aar'
$stamp = "$aar.source-sha256"

# The phone (arm64) and the emulator on this PC (amd64). Android 12, the app's minimum. The Java classes go under the app's
# own package rather than a bare "tailnet".
$bind = @('-target=android/arm64,android/amd64', '-androidapi', '31', '-javapkg', 'com.natvlabs.messagelink.gobind', '-trimpath', '-ldflags=-s -w')

$sha = [Security.Cryptography.SHA256]::Create()
function Hex([byte[]]$bytes) { [BitConverter]::ToString($bytes).Replace('-', '') }
$listing = New-Object Text.StringBuilder
[void]$listing.Append(($bind -join ' ') + "`n")
[string[]]$files = @([IO.Directory]::GetFiles($source) | Where-Object { [IO.Path]::GetExtension($_) -eq '.go' -or [IO.Path]::GetFileName($_) -in 'go.mod', 'go.sum' } |
    ForEach-Object { [IO.Path]::GetFileName($_) })
[Array]::Sort($files, [StringComparer]::Ordinal)
foreach ($file in $files) { [void]$listing.Append("$file`n$(Hex $sha.ComputeHash([IO.File]::ReadAllBytes((Join-Path $source $file))))`n") }
# The compiler counts: a security release of Go changes nothing listed above, so without it the old build reads as up to date and stays.
[void]$listing.Append("go`n$((& (Join-Path $tools 'go\bin\go.exe') version) -join ' ')`n")
$current = Hex $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($listing.ToString()))
if (-not $Force -and (Test-Path -LiteralPath $aar) -and (Test-Path -LiteralPath $stamp) -and ([IO.File]::ReadAllText($stamp)).Trim() -eq $current) {
    'tailnet.aar is up to date'
    return
}

$env:JAVA_HOME = Join-Path $tools 'jdk-21.0.12.1+1'
$env:ANDROID_HOME = Join-Path $tools 'android-sdk'
# gomobile hands cgo the NDK's clang path unquoted, so the NDK cannot sit under a path with a space, as a checkout's folder can.
$env:ANDROID_NDK_HOME = Join-Path $env:LOCALAPPDATA 'MessagesBuild\android-ndk-28.2.13676358'
$env:GOPATH = Join-Path $local 'go-work'
$env:GOCACHE = Join-Path $local 'go-cache'
$env:GOTOOLCHAIN = 'local'
# Every module is pinned in go.sum and already in the module cache; nothing is fetched while building.
$env:GOPROXY = 'off'
$env:GOFLAGS = '-mod=readonly'
$env:PATH = @((Join-Path $tools 'go\bin'), (Join-Path $tools 'gomobile\bin'), (Join-Path $env:JAVA_HOME 'bin'), $env:PATH) -join ';'
foreach ($path in $env:JAVA_HOME, $env:ANDROID_HOME, $env:ANDROID_NDK_HOME, (Join-Path $tools 'gomobile\bin')) {
    if (-not (Test-Path -LiteralPath $path)) { throw "Missing $path; docs/android.md lists the tools." }
}
if ($env:ANDROID_NDK_HOME.Contains(' ')) { throw "The NDK path has a space, which gomobile cannot use: $env:ANDROID_NDK_HOME" }

New-Item -ItemType Directory -Force -Path $libs | Out-Null
Push-Location $source
try {
    & go mod verify
    if ($LASTEXITCODE -ne 0) { throw 'Dependency verification failed.' }
    $started = Get-Date
    & gomobile bind @bind -o $aar .
    if ($LASTEXITCODE -ne 0) { throw 'gomobile bind failed.' }
} finally { Pop-Location }
[IO.File]::WriteAllText($stamp, $current, (New-Object Text.UTF8Encoding $false))
"tailnet.aar {0:N1} MB in {1:N0} s" -f ((Get-Item $aar).Length / 1MB), ((Get-Date) - $started).TotalSeconds
