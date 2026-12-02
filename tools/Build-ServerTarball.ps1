#Requires -Version 7.4
# Builds Message Link Server for a Linux host without Docker: artifacts\server-tarball\messages-server-<version>-linux-x64.tar.gz
# and its .sha256. Inside: the server published self-contained for linux-x64 (no .NET needed on the host) with mlink beside it, the Messenger, Instagram, Google Messages
# and Google Voice helpers and the tailnet door (messages-tailnet) cross-built for Linux, Chrome's policy, the licences, and docker\messages-server\systemd
# (install.sh, uninstall.sh, update.sh, the units, google.conf, README.md).
# On the host: tar -xzf messages-server-<version>-linux-x64.tar.gz && sudo ./messages-server-<version>-linux-x64/install.sh [--google]
#
# Google Messages and Google Voice run only beside the server's own Google Chrome, which install.sh --google installs from Google's repository; without
# it their helpers sit unused. docker\messages-server\proxmox\install-proxmox.sh installs this package in a Proxmox container.
#
#   pwsh -NoProfile -File tools\Build-ServerTarball.ps1
#   pwsh -NoProfile -File tools\Build-ServerTarball.ps1 -Go <go.exe> -GoPath <folder> -GoCache <folder>    (a worktree: the main checkout's Go and caches)
#
# The tarball is written here rather than by tar.exe, which on Windows cannot record Unix modes: every entry is root:root, the programs and
# scripts 0755 and the rest 0644, with one modification time (the commit's), in name order.
param([string]$OutDir, [string]$Go, [string]$GoPath, [string]$GoCache)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $root 'artifacts\server-tarball' }
$version = ([xml](Get-Content -Raw (Join-Path $root 'src\MessageLink.App\MessageLink.App.csproj'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw 'No <Version> in MessageLink.App.csproj.' }
$name = "messages-server-$version-linux-x64"
$stage = Join-Path $OutDir "stage\$name"
if (Test-Path -LiteralPath (Join-Path $OutDir 'stage')) { [IO.Directory]::Delete((Join-Path $OutDir 'stage'), $true) }
New-Item -ItemType Directory -Force -Path $stage | Out-Null

# The server, self-contained: a bare host has no .NET. Locked restore, as the images restore (the project lists its Linux runtimes). A self-contained
# restore adds the SDK's own runtime to that list, win-x64 here, which the lock file does not name (NU1004); it is told it runs on linux-x64, as the
# Google image's restore does. Not -r: that flows into every referenced project, whose lock files name no runtime.
$project = Join-Path $root 'src\MessageLink.Server.Linux\MessageLink.Server.Linux.csproj'
& dotnet restore $project --locked-mode -p:SelfContained=true -p:NETCoreSdkPortableRuntimeIdentifier=linux-x64
if ($LASTEXITCODE -ne 0) { throw 'Restore failed (locked mode refuses a dependency graph that differs from the lock files).' }
& dotnet publish $project -c Release --no-restore -r linux-x64 -p:SelfContained=true -o $stage
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
if (-not (Test-Path -LiteralPath (Join-Path $stage 'messages-server'))) { throw 'The publish has no messages-server executable.' }

# mlink, Message Link in a terminal, beside the server as the images carry it (Dockerfile): its own locked restore, its plain
# net10.0 build, every file the server's publish also made byte-identical, and only its own files copied (its program and the client library,
# MessageLink.Client, which the server does not use); install.sh links it into /usr/local/bin. The one
# file allowed to differ is the images' one too: the server's ASP.NET Core runtime pack carries Microsoft's own build of
# Microsoft.Extensions.DependencyInjection.Abstractions.dll, which mlink takes from NuGet; at the same assembly and file version the server's copy is kept.
$mlinkProject = Join-Path $root 'src\MessageLink.Terminal\MessageLink.Terminal.csproj'
$mlinkStage = Join-Path $OutDir 'stage-mlink'
if (Test-Path -LiteralPath $mlinkStage) { [IO.Directory]::Delete($mlinkStage, $true) }
& dotnet restore $mlinkProject --locked-mode -p:SelfContained=true -p:NETCoreSdkPortableRuntimeIdentifier=linux-x64
if ($LASTEXITCODE -ne 0) { throw 'mlink''s restore failed (locked mode refuses a dependency graph that differs from its lock file).' }
& dotnet publish $mlinkProject -c Release -f net10.0 --no-restore -r linux-x64 -p:SelfContained=true -o $mlinkStage
if ($LASTEXITCODE -ne 0) { throw 'mlink''s publish failed.' }
$mlinkOwn = 0
foreach ($file in @(Get-ChildItem -LiteralPath $mlinkStage -Recurse -File | Sort-Object FullName)) {
    $relative = $file.FullName.Substring($mlinkStage.Length + 1)
    $existing = Join-Path $stage $relative
    if (-not (Test-Path -LiteralPath $existing)) {
        if ($relative -ne 'mlink' -and $relative -notlike 'mlink.*' -and $relative -notlike 'MessageLink.Client.*') { throw "mlink's publish holds $relative, which the server's does not." }
        Copy-Item -LiteralPath $file.FullName $existing
        $mlinkOwn++
        continue
    }
    if ((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -eq (Get-FileHash -LiteralPath $existing -Algorithm SHA256).Hash) { continue }
    if ($relative -eq 'Microsoft.Extensions.DependencyInjection.Abstractions.dll' -and
        [Reflection.AssemblyName]::GetAssemblyName($file.FullName).Version -eq [Reflection.AssemblyName]::GetAssemblyName($existing).Version -and
        $file.VersionInfo.FileVersion -eq (Get-Item -LiteralPath $existing).VersionInfo.FileVersion) { continue }
    throw "mlink and the server publish $relative with different contents. Nothing was overwritten."
}
[IO.Directory]::Delete($mlinkStage, $true)
if (-not (Test-Path -LiteralPath (Join-Path $stage 'mlink'))) { throw 'The publish has no mlink executable.' }
Write-Host "mlink: $mlinkOwn file(s) of its own beside the server."

# The helpers and the tailnet door, static and for Linux, from the same source the images build (their tests run in Build.ps1, Build-Linux.ps1 and in the images).
$portable = Join-Path $root '.local\toolchains\go\bin\go.exe'
$go = if ($Go) { $Go } elseif (Test-Path -LiteralPath $portable) { $portable } else { (Get-Command go -ErrorAction Stop).Source }
$saved = @{}
$goEnvironment = @{ GOOS = 'linux'; GOARCH = 'amd64'; CGO_ENABLED = '0'; GOTOOLCHAIN = 'local'; GOFLAGS = '-mod=readonly'
    GOPATH = $(if ($GoPath) { $GoPath } else { Join-Path $root '.local\go-work' }); GOCACHE = $(if ($GoCache) { $GoCache } else { Join-Path $root '.local\go-cache' }) }
$tailnetLicences = Join-Path $stage 'licenses\tailnet'
foreach ($key in $goEnvironment.Keys) { $saved[$key] = [Environment]::GetEnvironmentVariable($key); [Environment]::SetEnvironmentVariable($key, $goEnvironment[$key]) }
try {
    foreach ($helper in @(@{ Folder = 'Messenger\helper'; Exe = 'messenger-helper' }, @{ Folder = 'Instagram\helper'; Exe = 'instagram-helper' },
            @{ Folder = 'GoogleMessages\helper'; Exe = 'gmessages-helper' }, @{ Folder = 'GoogleVoice\helper'; Exe = 'gvoice-helper' },
            @{ Folder = 'Tailnet\door'; Exe = 'messages-tailnet'; Flags = @('-ldflags=-s -w') })) {
        Push-Location (Join-Path $root "helpers\$($helper.Folder)")
        try {
            $flags = @(if ($helper.Flags) { $helper.Flags })
            & $go build -trimpath @flags -o (Join-Path $stage $helper.Exe) .
            if ($LASTEXITCODE -ne 0) { throw "$($helper.Exe) did not build." }
            if ($helper.Exe -eq 'messages-tailnet') {
                # The licence files of every module the door links, and Go's own, as the images carry them (Dockerfile, tailnet-door stage). A module without
                # one stops the build.
                New-Item -ItemType Directory -Force -Path (Join-Path $tailnetLicences 'go') | Out-Null
                # Go keeps its module cache, a downloaded toolchain included, read-only; each copy is made writable so the next build can clear the stage.
                [IO.File]::Copy((Join-Path (& $go env GOROOT) 'LICENSE'), (Join-Path $tailnetLicences 'go\LICENSE'), $true)
                [IO.File]::SetAttributes((Join-Path $tailnetLicences 'go\LICENSE'), [IO.FileAttributes]::Normal)
                $modules = & $go list -deps -f '{{with .Module}}{{.Path}}@{{.Version}} {{.Dir}}{{end}}' .
                if ($LASTEXITCODE -ne 0) { throw 'The door''s modules could not be listed.' }
                foreach ($line in ($modules | Where-Object { $_ } | Sort-Object -Unique -Culture '')) {
                    $module, $dir = $line.Split(' ', 2)
                    if (-not $dir -or $module.StartsWith('messagelink.local/tailnet-door@', [StringComparison]::Ordinal)) { continue }
                    $files = @(Get-ChildItem -LiteralPath $dir -File | Where-Object { $_.Name -match '^(LICEN[CS]E|COPYING|NOTICE|PATENTS)' })
                    if ($files.Count -eq 0) { throw "Tailnet door: no licence file in $module." }
                    $into = Join-Path $tailnetLicences ($module.Replace('/', '\'))
                    New-Item -ItemType Directory -Force -Path $into | Out-Null
                    foreach ($file in $files) {
                        $copy = Join-Path $into $file.Name
                        [IO.File]::Copy($file.FullName, $copy, $true)
                        [IO.File]::SetAttributes($copy, [IO.FileAttributes]::Normal)
                    }
                }
            }
        } finally { Pop-Location }
    }
} finally { foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) } }

# The licences, as the main image carries them.
$licences = Join-Path $stage 'licenses'
New-Item -ItemType Directory -Force -Path $licences | Out-Null
Copy-Item (Join-Path $root 'THIRD_PARTY_NOTICES.md') (Join-Path $licences 'THIRD_PARTY_NOTICES.md')
Copy-Item (Join-Path $root 'helpers\Messenger\helper\UPSTREAM_LICENSE.txt') (Join-Path $licences 'MESSENGER_LICENSE.txt')
Copy-Item (Join-Path $root 'third_party\mautrix-meta\LICENSE') (Join-Path $licences 'MAUTRIX_META_LICENSE.txt')
Copy-Item (Join-Path $root 'third_party\mautrix-meta\LICENSE.exceptions') (Join-Path $licences 'MAUTRIX_META_LICENSE_EXCEPTIONS.txt')
$packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget\packages' }
$skia = Get-ChildItem (Join-Path $packages 'skiasharp.nativeassets.linux.nodependencies') -Directory | Sort-Object Name | Select-Object -Last 1
if (-not $skia) { throw 'SkiaSharp''s Linux package is not in the NuGet cache; the restore above should have put it there.' }
Copy-Item (Join-Path $skia.FullName 'THIRD-PARTY-NOTICES.txt') (Join-Path $licences 'SKIASHARP_NATIVE_NOTICES.txt')
# Google Messages' and Google Voice's, as the Google image carries them.
Copy-Item (Join-Path $root 'helpers\GoogleMessages\helper\UPSTREAM_LICENSE.txt') (Join-Path $licences 'GOOGLE_MESSAGES_LICENSE.txt')
Copy-Item (Join-Path $root 'third_party\mautrix-gmessages\LICENSE') (Join-Path $licences 'MAUTRIX_GMESSAGES_LICENSE.txt')
Copy-Item (Join-Path $root 'third_party\mautrix-gmessages\LICENSE.exceptions') (Join-Path $licences 'MAUTRIX_GMESSAGES_LICENSE_EXCEPTIONS.txt')
Copy-Item (Join-Path $root 'helpers\GoogleVoice\helper\UPSTREAM_LICENSE.txt') (Join-Path $licences 'GOOGLE_VOICE_LICENSE.txt')
Copy-Item (Join-Path $root 'helpers\GoogleVoice\helper\UPSTREAM_LICENSE_EXCEPTIONS.txt') (Join-Path $licences 'GOOGLE_VOICE_LICENSE_EXCEPTIONS.txt')

# Install, uninstall, the update, the units and the README, and Chrome's policy (install.sh --google puts it where Chrome reads it), with Unix line endings
# whatever the checkout has: sh and systemd refuse a CR at the end of a line.
$installFiles = @('install.sh', 'uninstall.sh', 'update.sh', 'messages-server.service', 'messages-server-update.service', 'messages-server-update.timer', 'google.conf', 'README.md')
foreach ($file in $installFiles + 'chrome-policy.json') {
    $from = if ($file -eq 'chrome-policy.json') { Join-Path $root "docker\messages-server\$file" } else { Join-Path $root "docker\messages-server\systemd\$file" }
    $text = [IO.File]::ReadAllText($from).Replace("`r`n", "`n")
    [IO.File]::WriteAllText((Join-Path $stage $file), $text, [Text.UTF8Encoding]::new($false))
}

# The archive. Programs are the server, mlink, the helpers, the door, the three scripts and the runtime's createdump; nothing else is executable.
$executable = @('messages-server', 'mlink', 'messenger-helper', 'instagram-helper', 'gmessages-helper', 'gvoice-helper', 'messages-tailnet', 'install.sh', 'uninstall.sh', 'update.sh', 'createdump')
$when = [DateTimeOffset]::FromUnixTimeSeconds([long](& git -C $root log -1 --format=%ct).Trim())
$archive = Join-Path $OutDir "$name.tar.gz"
$entries = @(Get-ChildItem -LiteralPath $stage -Recurse -Force | Sort-Object { $_.FullName.Substring($stage.Length).Replace('\', '/') } -Culture '')
$output = [IO.File]::Create($archive)
try {
    $gzip = [IO.Compression.GZipStream]::new($output, [IO.Compression.CompressionLevel]::SmallestSize)
    $tar = [Formats.Tar.TarWriter]::new($gzip, [Formats.Tar.TarEntryFormat]::Pax, $false)
    try {
        $top = [Formats.Tar.PaxTarEntry]::new([Formats.Tar.TarEntryType]::Directory, "$name/")
        $top.Mode = [IO.UnixFileMode]'UserRead, UserWrite, UserExecute, GroupRead, GroupExecute, OtherRead, OtherExecute'
        $top.Uid = 0; $top.Gid = 0; $top.UserName = 'root'; $top.GroupName = 'root'; $top.ModificationTime = $when; $tar.WriteEntry($top)
        foreach ($item in $entries) {
            $relative = $item.FullName.Substring($stage.Length + 1).Replace('\', '/')
            if ($item.PSIsContainer) {
                $entry = [Formats.Tar.PaxTarEntry]::new([Formats.Tar.TarEntryType]::Directory, "$name/$relative/")
                $entry.Mode = [IO.UnixFileMode]'UserRead, UserWrite, UserExecute, GroupRead, GroupExecute, OtherRead, OtherExecute'
            } else {
                $entry = [Formats.Tar.PaxTarEntry]::new([Formats.Tar.TarEntryType]::RegularFile, "$name/$relative")
                $entry.Mode = if ($executable -contains $relative) { [IO.UnixFileMode]'UserRead, UserWrite, UserExecute, GroupRead, GroupExecute, OtherRead, OtherExecute' }
                    else { [IO.UnixFileMode]'UserRead, UserWrite, GroupRead, OtherRead' }
                $entry.DataStream = [IO.File]::OpenRead($item.FullName)
            }
            $entry.Uid = 0; $entry.Gid = 0; $entry.UserName = 'root'; $entry.GroupName = 'root'; $entry.ModificationTime = $when
            try { $tar.WriteEntry($entry) } finally { if ($entry.DataStream) { $entry.DataStream.Dispose() } }
        }
    } finally { $tar.Dispose(); $gzip.Dispose() }
} finally { $output.Dispose() }
$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$archive.sha256", "$hash  $name.tar.gz`n", [Text.UTF8Encoding]::new($false))
# The same package under a name without its version, for a release's "latest" address: what the nightly update (update.sh) and install-proxmox.sh fetch,
# with its .sha256 beside it.
$latest = Join-Path $OutDir 'messages-server-linux-x64.tar.gz'
Copy-Item -LiteralPath $archive $latest -Force
[IO.File]::WriteAllText("$latest.sha256", "$hash  messages-server-linux-x64.tar.gz`n", [Text.UTF8Encoding]::new($false))
"Built $archive ($([math]::Round((Get-Item $archive).Length / 1MB, 1)) MB, sha256 $hash), and its copy $latest"
