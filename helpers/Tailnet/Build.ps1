# The server's tailnet door for Windows (messages-tailnet.exe): door\bin\windows-amd64\messages-tailnet.exe, which
# src\MessageLink.Server.Windows copies beside MessageLinkServer.exe and the installer ships. Tailscale's tsnet in userspace: no driver, no service,
# no administrator; its node's keys are sealed to the user (store_windows.go). Its tests run first, here on Windows.
#
# Then Message Link for Windows' own Tailscale node (tailnet-helper.exe): pc\bin\windows-amd64\tailnet-helper.exe, which the app ships and
# starts when it reaches its server away from home. It runs the Android app's tailnet package (android\tailnet), whose tests run here too.
#
# Go is found as the helpers' Build.ps1 finds it: .local\toolchains\go in this checkout, or on PATH. A worktree has no .local of its own, so
# -Go names a toolchain elsewhere and -GoRoot the checkout whose .local holds the Go caches; its module cache is read with downloads off
# (-ModCache), so nothing is written outside that checkout's caches.
param([string]$Go, [string]$ModCache, [string]$GoRoot)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$caches = if ($GoRoot) { [IO.Path]::GetFullPath($GoRoot) } else { $root }
$portable = Join-Path $caches '.local\toolchains\go\bin\go.exe'
if (-not $Go) { $Go = if (Test-Path -LiteralPath $portable) { $portable } else { (Get-Command go -ErrorAction Stop).Source } }
$env:GOPATH = Join-Path $caches '.local\go-work'
$env:GOCACHE = Join-Path $caches '.local\go-cache'
if ($ModCache) { $env:GOMODCACHE = $ModCache; $env:GOPROXY = 'off'; $env:GOFLAGS = '-mod=readonly' }

# Verifies, tests, vets and (when $Output is given) builds the module in $Folder for Windows x64.
function Build-Module([string]$Folder, [string]$Name, [string]$Output) {
    Push-Location $Folder
    try {
        & $Go mod verify
        if ($LASTEXITCODE -ne 0) { throw "$Name dependency verification failed." }
        & $Go test -count=1 .
        if ($LASTEXITCODE -ne 0) { throw "$Name tests failed." }
        $env:GOOS = 'windows'
        $env:GOARCH = 'amd64'
        $env:CGO_ENABLED = '0'
        & $Go vet .
        if ($LASTEXITCODE -ne 0) { throw "$Name vet failed." }
        if ($Output) {
            & $Go build -trimpath -ldflags='-s -w' -o $Output .
            if ($LASTEXITCODE -ne 0) { throw "$Name build failed." }
        }
    } finally {
        Pop-Location
        $env:GOOS = $null; $env:GOARCH = $null; $env:CGO_ENABLED = $null
    }
}

Build-Module (Join-Path $PSScriptRoot 'door') 'Door' 'bin/windows-amd64/messages-tailnet.exe'
Build-Module (Join-Path $root 'android\tailnet') 'Tailnet package' $null
# The helper's version resource (pc\versioninfo, its own module, so none of it is linked in): Windows Firewall's prompt, Task Manager and
# the file's Details then say Message Link (Tailscale), not the file name. The version is the app's, read from its project.
$appVersion = [regex]::Match((Get-Content -Raw (Join-Path $root 'src\MessageLink.App\MessageLink.App.csproj')), '<Version>([^<]+)</Version>').Groups[1].Value
if (-not $appVersion) { throw 'The app version was not found.' }
Push-Location (Join-Path $PSScriptRoot 'pc\versioninfo')
try {
    & $Go mod verify
    if ($LASTEXITCODE -ne 0) { throw 'Version resource dependency verification failed.' }
    & $Go run . -out ../rsrc_windows_amd64.syso -version $appVersion
    if ($LASTEXITCODE -ne 0) { throw 'Version resource failed.' }
} finally { Pop-Location }
Build-Module (Join-Path $PSScriptRoot 'pc') 'Tailnet helper' 'bin/windows-amd64/tailnet-helper.exe'
