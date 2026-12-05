# The release workflow in docs/release.md, steps 1-4 and 7, as one command. Docs (step 5) and the commit (step 6) stay by hand,
# because they need judgement; the run ends by printing what is left.
#
#   powershell -NoProfile -File tools\Release.ps1 -Bump -Probes console   # next patch version, the probes its changes touch, the packages
#   powershell -NoProfile -File tools\Release.ps1 -Bump -KnownProbeFailure "photo send confirmation"   # past a known one
#   powershell -NoProfile -File tools\Release.ps1 -Version 0.1.360   # a chosen version
#   powershell -NoProfile -File tools\Release.ps1 -Probes merged,message -NoPackage   # a quick check, no package
#   powershell -NoProfile -File tools\Release.ps1 -Bump -Suites Bubble   # a change to the Windows app's look only: the
#                                                                     harness suites it touches instead of the full run (the repository guide)
#
# Order: stop Message Link and its helpers; set the version; rebuild only the helpers whose source stamp is stale
# (tools\HelperStamp.ps1); build the solution; run the offline contract harness, unless a full run with Python already
# passed on this commit and only the version changed since (a release right after a landing); run the native probes
# (tools\Run-Probes.ps1, only those named by -Probes); build the Store packages (installer\Build-StorePackage.ps1 -StoreIdentityTest:
# the upload file and the StoreSigned copy, the only Windows form). Each step stops the run on failure and says which step
# it was. Installing the StoreSigned copy and tagging the pushed release commit stay by hand (docs/release.md).
# -KnownProbeFailure names failures already known, as text from their FAIL line (e.g. 'photo send
# confirmation' for the captioned-photo bounce). A failing run continues only when every FAIL line matches one of them;
# any other failure stops the release, so a new failure is never waved through.
param(
    [string]$Version,
    [switch]$Bump,
    # None by default: a release runs only the probes its changes touch, named here, and only once agreed; nothing runs
    # on a schedule.
    [string[]]$Probes = @(),
    [switch]$NoProbes,
    [string[]]$KnownProbeFailure = @(),
    [Alias('NoInstall')][switch]$NoPackage,
    # Harness suites to run instead of the full harness (its --only), for a release whose changes touch only the Windows
    # app's look (a colour change does not need the full run). Anything else keeps the full run.
    [string[]]$Suites = @()
)
$ErrorActionPreference = 'Stop'
# powershell -File passes "a,b" as one string; both lists accept that form too.
$Probes = @($Probes | ForEach-Object { $_ -split ',' } | Where-Object { $_ });
$KnownProbeFailure = @($KnownProbeFailure | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$Suites = @($Suites | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$repo = Split-Path -Parent $PSScriptRoot
$started = Get-Date
$notes = New-Object System.Collections.Generic.List[string]
function Step([string]$name, [scriptblock]$body) {
    $t = Get-Date
    Write-Host ""
    Write-Host "=== $name" -ForegroundColor Cyan
    try { & $body } catch { Write-Host "FAILED at: $name" -ForegroundColor Red; throw }
    Write-Host ("--- {0} done in {1:n0} s" -f $name, ((Get-Date) - $t).TotalSeconds)
}
function Native([string]$what) { if ($LASTEXITCODE -ne 0) { throw "$what exited with code $LASTEXITCODE." } }

# What a release speaks is held, so a nightly server can't break it unnoticed: the fixture is made from this commit (ProtocolSupportWindowChecks.cs). InstalledRelease goes up with it.
$speaks = [regex]::Match([IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\src\MessageLink.Core\Protocol\ProtocolVersion.cs')), 'const int Current = (\d+);').Groups[1].Value
if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot "..\tests\MessageLink.ContractTests\Fixtures\protocol-wire-$speaks.json"))) {
    throw "This release speaks protocol $speaks, and nothing holds its wire. With MESSAGELINK_WRITE_WIRE=1 run the harness's ProtocolSupportWindow checks, keep the fixture and raise InstalledRelease."
}

Step 'Stop Message Link and helpers' {
    # Closing the window only hides it in the tray. The repository guide's standing permission covers this stop. Message Link is asked
    # to quit first, so the next launch does not show the crash notice; what is left is stopped (tools\Stop-MessageLink.ps1).
    & powershell -NoProfile -File (Join-Path $PSScriptRoot 'Stop-MessageLink.ps1')
    # Non-zero: something is still running after the force stop, and the build and the package would go on over its files.
    Native 'Stop-MessageLink.ps1'
}

$csproj = Join-Path $repo 'src\MessageLink.App\MessageLink.App.csproj'
$text = [IO.File]::ReadAllText($csproj)
$current = [regex]::Match($text, '<Version>([^<]+)</Version>').Groups[1].Value
if ($Bump -and $Version) { throw 'Pass -Bump or -Version, not both.' }
if ($Bump) { $parts = $current.Split('.'); $parts[-1] = [string]([int]$parts[-1] + 1); $Version = $parts -join '.' }
if ($Version -and $Version -ne $current) {
    Step "Set version $current -> $Version" {
        $updated = $text -replace '<Version>[^<]+</Version>', "<Version>$Version</Version>"
        [IO.File]::WriteAllText($csproj, $updated, (New-Object Text.UTF8Encoding $false))
    }
} else { $Version = $current }

Step 'Rebuild stale helpers' {
    $rebuilt = @()
    foreach ($provider in 'GoogleMessages', 'Messenger', 'GoogleVoice', 'Instagram') {
        $stale = $false
        try { & (Join-Path $repo 'tools\HelperStamp.ps1') -Provider $provider } catch { $stale = $true }
        if ($stale) {
            Write-Host "$provider helper is stale; building."
            powershell -NoProfile -File (Join-Path $repo "helpers\$provider\Build.ps1"); Native "$provider Build.ps1"
            $rebuilt += $provider
        }
    }
    # The tailnet door and the app's tailnet helper have no source stamp; one Build.ps1 builds both, when either is missing or older
    # than any file of its source (the helper's own, and the Android app's tailnet package it runs).
    function Test-TailnetStale([string]$Exe, [string[]]$Folders) {
        if (-not (Test-Path -LiteralPath $Exe)) { return $true }
        $newest = $Folders | ForEach-Object { $folder = $_; Get-ChildItem -LiteralPath $folder -Recurse -File |
            Where-Object { $_.FullName -notlike (Join-Path $folder 'bin\*') } } | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        (Get-Item -LiteralPath $Exe).LastWriteTimeUtc -lt $newest.LastWriteTimeUtc
    }
    $door = Join-Path $repo 'helpers\Tailnet\door'
    $pc = Join-Path $repo 'helpers\Tailnet\pc'
    if ((Test-TailnetStale (Join-Path $door 'bin\windows-amd64\messages-tailnet.exe') @($door)) -or
        (Test-TailnetStale (Join-Path $pc 'bin\windows-amd64\tailnet-helper.exe') @($pc, (Join-Path $repo 'android\tailnet')))) {
        Write-Host 'Tailnet door or helper is missing or stale; building.'
        powershell -NoProfile -File (Join-Path $repo 'helpers\Tailnet\Build.ps1'); Native 'Tailnet Build.ps1'
        $rebuilt += 'Tailnet'
    }
    if ($rebuilt) { $notes.Add("Helpers rebuilt: $($rebuilt -join ', ')") } else { Write-Host 'All four helpers, the tailnet door and the tailnet helper match their source.' }
}

Step 'Build the solution' {
    dotnet build (Join-Path $repo 'MessageLink.slnx') -p:Platform=x64 -nologo -v:minimal; Native 'dotnet build'
}

# The ALL line of a full harness run with Python recorded for HEAD's tree (tools\Write-HarnessPass.ps1), when the
# checkout differs from HEAD only in the app's version line; null otherwise.
function Get-EarlierPass {
    $app = 'src/MessageLink.App/MessageLink.App.csproj'
    $changed = @(git -C $repo diff --name-only HEAD)
    if ($LASTEXITCODE -ne 0 -or ($changed -join "`n") -ne $app) { return $null }
    $lines = @(git -C $repo diff -U0 HEAD -- $app | Where-Object { $_ -match '^[-+](?![-+])' })
    if ($lines.Count -ne 2 -or @($lines | Where-Object { $_ -notmatch '^[-+]\s*<Version>[^<]+</Version>\s*$' }).Count -gt 0) { return $null }
    $common = git -C $repo rev-parse --path-format=absolute --git-common-dir
    $mark = Join-Path $common ('harness-pass\' + (git -C $repo rev-parse 'HEAD^{tree}'))
    if (-not (Test-Path -LiteralPath $mark)) { return $null }
    $line = Get-Content -LiteralPath $mark -TotalCount 1
    if ($line -notmatch '^ALL \d+ checks passed' -or $line -match 'without Python') { return $null }
    $line
}

Step $(if ($Suites) { "Contract harness: $($Suites -join ', ') only" } else { 'Contract harness' }) {
    # A full run with Python already passed on this commit (a landing's run) and the release changed only the version
    # number: that pass stands for this tree too, and is recorded for it so the pre-push hook takes the release commit.
    if (-not $Suites -and ($earlier = Get-EarlierPass)) {
        Write-Host "Not run again: $earlier, on this commit before the version change."
        $notes.Add("Contract harness: $earlier on this commit before the version change (not run again)")
        & powershell -NoProfile -File (Join-Path $PSScriptRoot 'Write-HarnessPass.ps1') -Line "$earlier (tools\Release.ps1: the same tree apart from the version)"
        if ($LASTEXITCODE -ne 0) { $notes.Add('Harness pass NOT recorded for the pre-push hook (tools\Write-HarnessPass.ps1 failed)') }
        return
    }
    $only = if ($Suites) { @('--', '--only', ($Suites -join ',')) } else { @() }
    # The Hermes report scripts ship in the server: a release checks them with Python, never skips them.
    $env:MESSAGELINK_REQUIRE_PYTHON = '1'
    $out = dotnet run --project (Join-Path $repo 'tests\MessageLink.ContractTests') --no-build @only 2>&1
    $code = $LASTEXITCODE
    # A failure's own line can sit far above the last lines of the run, and without it a failed release doesn't say why.
    if ($code -ne 0) { $out | Where-Object { "$_" -cmatch '^(FAIL|SLOW) ' } | ForEach-Object { Write-Host $_ } }
    $out | Select-Object -Last 15 | ForEach-Object { Write-Host $_ }
    if ($code -ne 0) { throw "Contract harness failed (exit $code)." }
    if ($Suites) {
        $ran = $out | Select-String -Pattern '^ONLY (\d+) checks passed' | Select-Object -Last 1
        if (-not $ran -or [int]$ran.Matches[0].Groups[1].Value -eq 0) { throw "No harness suite matched $($Suites -join ', ')." }
        $notes.Add("Contract harness: $($ran.Matches[0].Groups[1].Value) checks passed in $($Suites -join ', ') only (-Suites: a look-only change, not a full run)")
        # The gate the repository guide sets for a look-only change, so the pre-push hook takes it as the full run's. A full
        # run records its own pass on its ALL line.
        & powershell -NoProfile -File (Join-Path $PSScriptRoot 'Write-HarnessPass.ps1') -Line "$($ran.Line) (tools\Release.ps1 -Suites $($Suites -join ','))"
        if ($LASTEXITCODE -ne 0) { $notes.Add('Harness pass NOT recorded for the pre-push hook (tools\Write-HarnessPass.ps1 failed)') }
    } else {
        $all = $out | Select-String -Pattern 'ALL (\d+) checks passed' | Select-Object -Last 1
        if ($all) { $notes.Add("Contract harness: $($all.Matches[0].Groups[1].Value) checks passed") }
    }
}

if (-not $NoProbes -and $Probes.Count -gt 0) {
    Step "Native probes ($($Probes -join ', '))" {
        # In-process, so the probe list reaches -Probe as an array; the script's exit code still lands in $LASTEXITCODE.
        # Write-Host output is the information stream (6): captured so the FAIL lines can be matched, and shown as it goes.
        $lines = @(& (Join-Path $repo 'tools\Run-Probes.ps1') -Probe $Probes 6>&1 | ForEach-Object { Write-Host $_; [string]$_ })
        if ($LASTEXITCODE -ne 0) {
            # The failure itself is the probe's own FAIL line, indented under the run's verdict; a run that wrote no
            # result has only the verdict.
            $failures = @($lines | Where-Object { $_ -match '^\s+FAIL ' })
            if ($failures.Count -eq 0) { $failures = @($lines | Where-Object { $_ -match '^FAIL ' }) }
            $unknown = @($failures | Where-Object { $line = $_; -not ($KnownProbeFailure | Where-Object { $line -like "*$_*" }) })
            if ($unknown.Count -gt 0) {
                throw ("A probe failure not named by -KnownProbeFailure:" + [Environment]::NewLine + (($unknown | ForEach-Object { $_.Trim() }) -join [Environment]::NewLine))
            }
            Write-Host "Only known probe failures ($($KnownProbeFailure -join '; ')); continuing." -ForegroundColor Yellow
            $notes.Add("Known probe failures accepted: $(($failures | ForEach-Object { $_.Trim() }) -join ' | ')")
        } else { $notes.Add("Probes passed: $($Probes -join ', ')") }
    }
} else { $notes.Add('Probes skipped (-NoProbes): not a release check') }

if (-not $NoPackage) {
    Step 'Build the Store packages' {
        powershell -NoProfile -File (Join-Path $repo 'installer\Build-StorePackage.ps1') -StoreIdentityTest; Native 'Build-StorePackage.ps1'
    }
    $notes.Add("Store packages built for $Version (artifacts\store); install the StoreSigned one by hand")
}

Write-Host ""
Write-Host ("=== Release {0} finished in {1:n1} min" -f $Version, ((Get-Date) - $started).TotalMinutes) -ForegroundColor Green
$notes | ForEach-Object { Write-Host "  $_" }
Write-Host ""
Write-Host 'Left by hand: docs/PROVIDERS.md if something changed there, the notes AGENTS.local.md names,'
Write-Host 'The guide if needed, then a focused commit and push of main (docs/release.md steps 5-6).'
# Settings > About's "View source" opens this tag (SourceCode.cs), the AGPL offer for the release.
Write-Host "After the push: git tag v$Version <the release commit>; git push origin v$Version"
Write-Host "Then release the Linux server: powershell -NoProfile -File tools\Publish-ServerRelease.ps1"
