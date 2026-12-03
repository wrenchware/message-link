# Records, or checks, which source a helper binary was built from. Each helpers\<Provider>\Build.ps1 writes the stamp
# after a successful build; installer\Publish-App.ps1 and Build-MergedDev.ps1 check it, so a helper whose Go source changed
# without its Build.ps1 being rerun cannot ship. A content hash rather than file times: `go build -o` leaves an
# up-to-date binary's time alone, so after a checkout that only touched times the binary would look stale forever and
# rerunning Build.ps1 could not clear it.
param(
    [Parameter(Mandatory)][ValidateSet('GoogleMessages', 'Messenger', 'GoogleVoice', 'Instagram')][string]$Provider,
    [switch]$Write
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$helper = Join-Path $root "helpers\$Provider\helper"
$exe = @{ GoogleMessages = 'gmessages-helper.exe'; Messenger = 'messenger-helper.exe'; GoogleVoice = 'gvoice-helper.exe'; Instagram = 'instagram-helper.exe' }[$Provider]
$stamp = Join-Path $helper "bin\$exe.source-sha256"

# The helper's own Go source and module files, plus the locally patched mautrix-meta or libgm its go.mod replaces the
# module with.
# Also the kinds of file //go:embed compiles in: the patched module's bloks package embeds minify.json and a captcha
# .png and .ogg into both Meta helpers, and its database and config packages embed .sql and .yaml. A change to one of
# those left the stamp as it was, and a helper carrying the old copy shipped. Instagram's web sign-in embeds a captcha .js
# too; RepositoryHygieneChecks fails when an embed's kind is missing here.
$folders = @($helper)
if ($Provider -in 'Messenger', 'Instagram') { $folders += Join-Path $root 'third_party\mautrix-meta' }
if ($Provider -eq 'GoogleMessages') { $folders += Join-Path $root 'third_party\mautrix-gmessages' }
$compiled = '.go', '.json', '.sql', '.yaml', '.png', '.ogg', '.js'
# Build.ps1 runs under Windows PowerShell and the publish may not, so nothing here depends on the engine: .NET
# Framework hashing and hex, an ordinal sort rather than a culture-dependent one, and a plain .NET listing, because
# Get-ChildItem -Include matches different files in Windows PowerShell than in PowerShell 7.
$sha = [Security.Cryptography.SHA256]::Create()
function Hex([byte[]]$bytes) { [BitConverter]::ToString($bytes).Replace('-', '') }
$listing = New-Object Text.StringBuilder
foreach ($folder in $folders) {
    [string[]]$files = @([IO.Directory]::GetFiles($folder, '*', [IO.SearchOption]::AllDirectories) |
        Where-Object { ([IO.Path]::GetExtension($_) -in $compiled -or [IO.Path]::GetFileName($_) -in 'go.mod', 'go.sum') -and
            $_.Substring($folder.Length) -notmatch '\\bin\\' } |
        ForEach-Object { $_.Substring($root.Length + 1).Replace('\', '/') })
    [Array]::Sort($files, [StringComparer]::Ordinal)
    foreach ($file in $files) {
        [void]$listing.Append("$file`n$(Hex $sha.ComputeHash([IO.File]::ReadAllBytes((Join-Path $root $file))))`n")
    }
}
$current = Hex $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($listing.ToString()))

if ($Write) {
    [IO.File]::WriteAllText($stamp, $current, (New-Object Text.UTF8Encoding $false))
    return
}
if (-not (Test-Path -LiteralPath (Join-Path $helper "bin\$exe"))) { throw "Build the helper first: powershell -NoProfile -File helpers\$Provider\Build.ps1" }
# A binary built before Build.ps1 wrote stamps has none, and saying so tells a release run it is a one-time rerun.
if (-not (Test-Path -LiteralPath $stamp)) { throw "The $Provider helper has no source stamp (built before Build.ps1 wrote one): run helpers\$Provider\Build.ps1" }
if (([IO.File]::ReadAllText($stamp)).Trim() -ne $current) { throw "The $Provider helper was not built from the current source: run helpers\$Provider\Build.ps1" }
