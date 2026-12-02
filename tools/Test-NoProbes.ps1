# Fails when a Release build of the app carries the native probes (docs/probes.md), which are test code. Two checks:
# the project's Release evaluation compiles nothing under src\MessageLink.App\Probes, and the given MessageLink.dll defines
# none of the probes' top-level types: those declared there, and any named like one (...Probe, ...ProbeChecks,
# ...ProbeCases) wherever it is declared, so a probe file moved out of Probes fails here. Build-StorePackage.ps1 runs it
# on the folder it packages, so no Store package ships a probe. By hand:
#   powershell -NoProfile -File tools\Test-NoProbes.ps1 -Assembly <folder>\MessageLink.dll
param([Parameter(Mandatory)][string]$Assembly)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\MessageLink.App'
$probes = Join-Path $project 'Probes'

$evaluation = & dotnet msbuild (Join-Path $project 'MessageLink.App.csproj') -getItem:Compile -p:Configuration=Release -p:Platform=x64 -nologo
if ($LASTEXITCODE -ne 0) { throw "Evaluating the app's Release build failed: $evaluation" }
$compiled = @(($evaluation | Out-String | ConvertFrom-Json).Items.Compile | ForEach-Object { $_.FullPath })
if ($compiled.Count -eq 0) { throw "The app's Release evaluation listed no files to compile." }
$inProbes = @($compiled | Where-Object { $_.StartsWith($probes + '\', [StringComparison]::OrdinalIgnoreCase) })
if ($inProbes.Count -gt 0) { throw "The app's Release build compiles $($inProbes.Count) probe file(s), first $($inProbes[0].Substring($root.Length + 1))." }

# A type a probe file declares at the top level, unless the app's own code declares it too (MainWindow's probe partials).
$declaration = '(?m)^(?:(?:internal|public|file|static|sealed|partial|abstract)\s+)*(?:class|record|struct|enum|interface)\s+(\w+)'
function Get-TopLevelTypes([IO.FileInfo[]]$files) {
    foreach ($file in $files) { foreach ($match in [regex]::Matches([IO.File]::ReadAllText($file.FullName), $declaration)) { $match.Groups[1].Value } }
}
$probeFiles = @(Get-ChildItem $probes -Recurse -Filter *.cs -File)
$appFiles = @(Get-ChildItem $project -Recurse -Filter *.cs -File | Where-Object { $_.FullName.Substring($project.Length) -notmatch '^\\(bin|obj|Probes)\\' })
$appTypes = @(Get-TopLevelTypes $appFiles | Sort-Object -Unique)
$probeTypes = @(@(Get-TopLevelTypes $probeFiles | Where-Object { $_ -notin $appTypes }) + @($appTypes -match 'Probe(Checks|Cases)?$') | Sort-Object -Unique)
if ($probeTypes.Count -eq 0) { throw "No probe types found under $probes; the declaration pattern no longer matches them." }

# A type's name is a NUL-terminated entry in the assembly's string heap. Only the end is matched: the compiler may store a
# name as the tail of a longer one.
$heap = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Assembly)))
$present = @($probeTypes | Where-Object { $heap.Contains($_ + [char]0) })
if ($present.Count -gt 0) { throw "$Assembly defines probe type(s): $($present -join ', ')." }
Write-Host "No probes: $($compiled.Count) files compiled in Release, none under Probes; none of $($probeTypes.Count) probe types in $(Split-Path -Leaf $Assembly)."
