using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MessageLink.Presentation.Services;
using MessageLink.Terminal.Install;

// mlink packaged: the Windows Terminal profile it writes, and where it ships (the PC installer, the Store package, the
// server image and the tarball). The builders are scripts the harness cannot run (Inno Setup, makeappx, Docker), so
// those checks are on their text.
internal static class MlinkPackagingChecks
{
    public static Task RunAsync()
    {
        Profile();
        PrintAndRemove();
        Installer();
        Setup();
        StorePackage();
        LinuxImage();
        return Task.CompletedTask;
    }

    // The fragment: one profile that runs this mlink.exe, and one complete color scheme per console theme, each color
    // the theme ink of the same meaning.
    private static void Profile()
    {
        var scratch = Scratch();
        try
        {
            var (localAppData, program, folder) = Install(scratch);
            var output = new StringWriter();
            Check(TerminalProfile.Run([], output, localAppData, program, folder) == 0 && output.ToString().Contains("Added Message Link to Windows Terminal", StringComparison.Ordinal));
            var fragmentFolder = Path.Combine(localAppData, "Microsoft", "Windows Terminal", "Fragments", "Message Link");
            Check(TerminalProfile.FragmentFolder(localAppData) == fragmentFolder);
            var file = Path.Combine(fragmentFolder, "message-link.json");
            var bytes = File.ReadAllBytes(file);
            Check(bytes.Length > 3 && !(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF), "the fragment has a byte order mark");
            Check(Directory.GetFiles(fragmentFolder).Length == 1, "the fragment folder holds more than the fragment");

            using var json = JsonDocument.Parse(bytes);
            var profiles = json.RootElement.GetProperty("profiles");
            Check(profiles.GetArrayLength() == 1);
            var profile = profiles[0];
            Check(profile.GetProperty("guid").GetString() == TerminalProfile.ProfileGuid && TerminalProfile.ProfileGuid == "{" + FragmentGuid("Message Link", "Message Link") + "}",
                "the profile's GUID is not the one Windows Terminal derives for it");
            Check(profile.GetProperty("name").GetString() == "Message Link");
            Check(profile.GetProperty("commandline").GetString() == "\"" + program + "\"", "the profile does not run this mlink.exe, quoted");
            Check(profile.GetProperty("icon").GetString() == Path.Combine(folder, "Assets", "AppIcon.ico"), "the profile's icon is not the one installed beside mlink");
            Check(profile.GetProperty("colorScheme").GetString() == "Message Link" && profile.GetProperty("startingDirectory").GetString() == "%USERPROFILE%" &&
                profile.GetProperty("hidden").ValueKind == JsonValueKind.False);

            var schemes = json.RootElement.GetProperty("schemes").EnumerateArray().ToList();
            Check(schemes.Count == ConsoleThemes.All.Count, "not one scheme per console theme");
            string[] table = ["black", "red", "green", "yellow", "blue", "purple", "cyan", "white", "brightBlack", "brightRed", "brightGreen", "brightYellow",
                "brightBlue", "brightPurple", "brightCyan", "brightWhite"];
            foreach (var (theme, scheme) in ConsoleThemes.All.Zip(schemes))
            {
                var name = scheme.GetProperty("name").GetString();
                Check(name == (theme.Name == ConsoleThemes.Default ? "Message Link" : "Message Link " + char.ToUpperInvariant(theme.Name[0]) + theme.Name[1..]), "scheme named " + name);
                // Windows Terminal refuses a fragment's scheme without every one of the sixteen.
                foreach (var key in table.Concat(["background", "foreground", "cursorColor", "selectionBackground"]))
                    Check(Regex.IsMatch(scheme.GetProperty(key).GetString() ?? "", "^#[0-9A-F]{6}$"), name + " has no " + key);
                string Color(string key) => scheme.GetProperty(key).GetString()!;
                string Ink(uint argb) => "#" + (argb & 0xFFFFFF).ToString("X6");
                Check(Color("background") == Ink(theme.Surface) && Color("foreground") == Ink(theme.Text) && Color("cursorColor") == Ink(theme.Accent) &&
                    Color("selectionBackground") == Ink(theme.Selection), name + "'s surface, text, cursor or selection is not the theme's");
                Check(Color("black") == Ink(theme.Surface) && Color("brightBlack") == Ink(theme.Dim) && Color("red") == Ink(theme.Error) && Color("brightRed") == Ink(theme.Error) &&
                    Color("green") == Ink(theme.Ok) && Color("brightGreen") == Ink(theme.Ok) && Color("yellow") == Ink(theme.Warn) && Color("brightYellow") == Ink(theme.Warn) &&
                    Color("cyan") == Ink(theme.Accent) && Color("brightCyan") == Ink(theme.Accent) && Color("white") == Ink(theme.Text) && Color("brightWhite") == Ink(theme.Strong),
                    name + "'s ANSI colors are not the theme's inks of the same meaning");
                // Blue and purple, which no ink means, are the accent turned to that hue: a gray accent (mono) stays
                // gray.
                var gray = ((theme.Accent >> 16) & 0xFF) == ((theme.Accent >> 8) & 0xFF) && ((theme.Accent >> 8) & 0xFF) == (theme.Accent & 0xFF);
                Check(Color("blue") == Color("brightBlue") && Color("purple") == Color("brightPurple") &&
                    (gray ? Color("blue") == Ink(theme.Accent) && Color("purple") == Ink(theme.Accent) : Color("blue") != Color("purple") && Color("blue") != Color("cyan")),
                    name + "'s blue and purple are not the accent turned");
            }
            Check(TerminalProfile.Hex(0xFF61D6D6) == "#61D6D6" && TerminalProfile.Rotate(0xFF61D6D6, 180) == 0xFF61D6D6 && TerminalProfile.Rotate(0xFF8C8C8C, 215) == 0xFF8C8C8C,
                "the hue turn changes what it should keep");

            // Run again (an upgrade): the same bytes, nothing left beside them.
            Check(TerminalProfile.Run([], new StringWriter(), localAppData, program, folder) == 0 && File.ReadAllBytes(file).SequenceEqual(bytes) &&
                Directory.GetFiles(fragmentFolder).Length == 1, "a second run is not the same");
            // A build folder has no Assets: the profile then has no icon rather than a missing one.
            Check(TerminalProfile.FindIcon(Path.Combine(scratch, "nowhere")) is null);
            Console.WriteLine("PASS mlink terminal-profile writes Windows Terminal's Message Link profile (this mlink.exe, its installed icon, Terminal's own GUID for it) and one complete scheme per console theme in the theme's inks, without a BOM, the same on every run");
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    // --print writes the same fragment to the output (and with --packaged the Store's: the alias and the icon beside
    // it); --remove takes the folder away.
    private static void PrintAndRemove()
    {
        var scratch = Scratch();
        try
        {
            var (localAppData, program, folder) = Install(scratch);
            Check(TerminalProfile.Run([], new StringWriter(), localAppData, program, folder) == 0);
            var written = File.ReadAllText(Path.Combine(TerminalProfile.FragmentFolder(localAppData), TerminalProfile.FileName));
            var printed = new StringWriter();
            Check(TerminalProfile.Run(["--print"], printed, localAppData, program, folder) == 0 && printed.ToString() == written, "--print is not the fragment written");
            var packaged = new StringWriter();
            Check(TerminalProfile.Run(["--print", "--packaged"], packaged, localAppData, program, folder) == 0);
            using (var json = JsonDocument.Parse(packaged.ToString()))
            {
                var profile = json.RootElement.GetProperty("profiles")[0];
                Check(profile.GetProperty("commandline").GetString() == "mlink.exe" && profile.GetProperty("icon").GetString() == "AppIcon.png" &&
                    profile.GetProperty("guid").GetString() == TerminalProfile.ProfileGuid, "the packaged fragment does not run the alias with the icon beside it");
                Check(json.RootElement.GetProperty("schemes").GetArrayLength() == ConsoleThemes.All.Count);
            }

            var removed = new StringWriter();
            Check(TerminalProfile.Run(["--remove"], removed, localAppData, program, folder) == 0 && !Directory.Exists(TerminalProfile.FragmentFolder(localAppData)) &&
                removed.ToString().Contains("Removed Message Link from Windows Terminal", StringComparison.Ordinal), "--remove leaves the fragment");
            Check(Directory.Exists(Path.Combine(localAppData, "Microsoft", "Windows Terminal", "Fragments")), "--remove took more than its own folder");
            Check(TerminalProfile.Run(["--remove"], new StringWriter(), localAppData, program, folder) == 0, "--remove with nothing there fails");
            foreach (var wrong in new string[][] { ["--bogus"], ["--packaged"], ["--remove", "--print"] })
                Check(TerminalProfile.Run(wrong, new StringWriter(), localAppData, program, folder) == 2, "terminal-profile takes " + string.Join(' ', wrong));
            Console.WriteLine("PASS mlink terminal-profile --print gives the fragment it writes (--packaged: the alias and its own icon), --remove takes only its folder, and anything else is refused");
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    // The publish (Publish-App.ps1, which the Store package is made from) publishes mlink after the server, from its
    // own locked restore, for the app's Windows framework and ahead of time, refuses a shared file that differs, copies
    // only mlink's own, and requires its files and the icon its profile names.
    private static void Installer()
    {
        var build = Source("installer", "Publish-App.ps1");
        var serverCopy = build.IndexOf("foreach ($relative in $serverOnly)", StringComparison.Ordinal);
        var restore = build.IndexOf("& dotnet restore $mlinkProject -p:Platform=x64 -p:RestoreLockedMode=true -p:SelfContained=true -p:PublishReadyToRun=true", StringComparison.Ordinal);
        var publish = build.IndexOf("& dotnet publish $mlinkProject -c Release -f net10.0-windows10.0.22621.0 -p:Platform=x64 --no-restore -r win-x64 --self-contained true -p:PublishReadyToRun=true -o $mlinkStage", StringComparison.Ordinal);
        var hash = build.IndexOf("$mlinkDiffering.Add($relative)", StringComparison.Ordinal);
        var refusal = build.IndexOf("mlink and the app publish", StringComparison.Ordinal);
        var copy = build.IndexOf("foreach ($relative in $mlinkOnly)", StringComparison.Ordinal);
        var required = build.IndexOf("foreach ($required in", StringComparison.Ordinal);
        Check(build.Contains(@"'src\MessageLink.Terminal\MessageLink.Terminal.csproj'", StringComparison.Ordinal) && serverCopy > 0 && restore > serverCopy && publish > restore &&
            hash > publish && refusal > hash && copy > refusal && required > copy, "mlink's restore, publish, comparison, refusal and copy are not in that order after the server's");
        Check(build.Contains("(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $existing -Algorithm SHA256).Hash) { $mlinkDiffering.Add($relative) }", StringComparison.Ordinal) &&
            build.Contains("$_ -notlike 'mlink.*'", StringComparison.Ordinal), "mlink's shared files are not compared, or files beyond its own are copied");
        var list = build[required..build.IndexOf("Published app is missing", required, StringComparison.Ordinal)];
        foreach (var file in new[] { "mlink.exe", "mlink.dll", "mlink.deps.json", "mlink.runtimeconfig.json", @"Assets\AppIcon.ico" })
            Check(list.Contains($"'{file}'", StringComparison.Ordinal), "Publish-App.ps1 does not require " + file);
        Check(build.Contains("'MessageLink.Terminal*'", StringComparison.Ordinal), "a file under mlink's project name could ship");
        // The Windows framework is the app's own, which is what makes the package builds the same; the app ships the
        // icon the profile names.
        var app = Source("src", "MessageLink.App", "MessageLink.App.csproj");
        var appFramework = Regex.Match(app, "<TargetFramework>([^<]+)</TargetFramework>").Groups[1].Value;
        var frameworks = Regex.Match(Source("src", "MessageLink.Terminal", "MessageLink.Terminal.csproj"), "<TargetFrameworks>([^<]+)</TargetFrameworks>").Groups[1].Value.Split(';');
        Check(appFramework == "net10.0-windows10.0.22621.0" && frameworks.Contains(appFramework) && frameworks.Contains("net10.0"), "mlink's frameworks are not net10.0 and the app's");
        Check(app.Contains("<Content Include=\"Assets\\AppIcon.ico\" CopyToOutputDirectory=\"PreserveNewest\"/>", StringComparison.Ordinal), "the app no longer ships Assets\\AppIcon.ico");
        // The lock file covers both frameworks on both runtimes, so every locked restore above and in the images stays
        // inside it.
        var lockFile = Source("src", "MessageLink.Terminal", "packages.lock.json");
        foreach (var target in new[] { "net10.0/linux-x64", "net10.0/win-x64", "net10.0-windows10.0.22621/win-x64" })
            Check(lockFile.Contains($"\"{target}\"", StringComparison.Ordinal), "mlink's lock file has no " + target);
        Console.WriteLine("PASS The publish takes mlink after the server from its own locked restore, for the app's Windows framework and ahead of time, refuses a shared file that differs, copies only mlink's own and requires them");
    }

    // The console shortcut runs mlink in its Terminal profile, and a device asking to join shows in the window.
    // (The package's alias and Terminal extension put mlink on the Path and in Terminal, StorePackage below.)
    private static void Setup()
    {        // The console shortcut names mlink as well as its profile, so a profile turned off still runs mlink.
        var launcher = Source("src", "MessageLink.App", "Services", "TerminalLauncher.cs");
        Check(launcher.Contains("[\"-p\", ProfileName, packaged ? FileName : mlink]", StringComparison.Ordinal) && launcher.Contains("TerminalArguments(mlink, AppPaths.IsPackaged)", StringComparison.Ordinal),
            "the console shortcut does not name mlink to Windows Terminal");
        Console.WriteLine("PASS The console shortcut runs mlink in its Terminal profile");
        // A device asking to join (mlink, a phone, a PC): the window says so in a bar of its own with the way to the
        // page, and closes it once the request is answered.
        var watch = Source("src", "MessageLink.App", "App.Protocol.cs");
        Check(watch.Contains("window.ShowJoinNotice(request.Id, notice)", StringComparison.Ordinal) && watch.Contains("shown.JoinRequestsWaiting(still)", StringComparison.Ordinal), "the join notice is not closed once answered");
        Check(Source("src", "MessageLink.App", "MainWindow.xaml").Contains("<InfoBar x:Name=\"JoinNotice\"", StringComparison.Ordinal)
            && Source("src", "MessageLink.App", "MainWindow.Notices.cs").Contains("OpenServerPageAsync(\"join\")", StringComparison.Ordinal), "the join notice has no way to the page");
        Console.WriteLine("PASS A request to join shows with the way to the server's page, and the bar closes once it is answered");
    }

    // The Store package: a second application for the console program (console subsystem, multi-instanced, no Start
    // entry) with the mlink.exe alias, and Windows Terminal's extension, whose fragment the package build prints with
    // --packaged into Public\Fragments with the icon it names.
    private static void StorePackage()
    {
        var manifest = XDocument.Parse(Source("installer", "Package.appxmanifest"));
        XNamespace f = "http://schemas.microsoft.com/appx/manifest/foundation/windows10", uap = "http://schemas.microsoft.com/appx/manifest/uap/windows10",
            uap3 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/3", uap5 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/5",
            desktop4 = "http://schemas.microsoft.com/appx/manifest/desktop/windows10/4";
        var applications = manifest.Root!.Element(f + "Applications")!.Elements(f + "Application").ToList();
        var mlink = applications.Single(application => (string?)application.Attribute("Executable") == "mlink.exe");
        Check((string?)mlink.Attribute("EntryPoint") == "Windows.FullTrustApplication" && (string?)mlink.Attribute(desktop4 + "Subsystem") == "console" &&
            (string?)mlink.Attribute(desktop4 + "SupportsMultipleInstances") == "true", "mlink is not a multi-instanced console application");
        Check((string?)mlink.Element(uap + "VisualElements")?.Attribute("AppListEntry") == "none", "mlink has an entry in Start");
        var alias = mlink.Descendants(uap5 + "Extension").Single(extension => (string?)extension.Attribute("Category") == "windows.appExecutionAlias");
        Check((string?)alias.Attribute("Executable") == "mlink.exe" && (string?)alias.Element(uap5 + "AppExecutionAlias")?.Attribute(desktop4 + "Subsystem") == "console" &&
            (string?)alias.Element(uap5 + "AppExecutionAlias")?.Element(uap5 + "ExecutionAlias")?.Attribute("Alias") == TerminalProfile.PackagedCommandLine, "mlink.exe is not a console alias");
        var extension = manifest.Descendants(uap3 + "AppExtension").Single(element => (string?)element.Attribute("Name") == "com.microsoft.windows.terminal.settings");
        Check((string?)extension.Attribute("PublicFolder") == "Public" && !string.IsNullOrEmpty((string?)extension.Attribute("DisplayName")) &&
            Regex.IsMatch((string?)extension.Attribute("Id") ?? "", "^[A-Za-z0-9][A-Za-z0-9.-]{1,38}$"), "Windows Terminal's extension is not declared");
        foreach (var prefix in new[] { "uap5", "desktop4" })
            Check(((string?)manifest.Root.Attribute("IgnorableNamespaces"))!.Split(' ').Contains(prefix), prefix + " is not ignorable");
        var build = Source("installer", "Build-StorePackage.ps1");
        var copied = build.IndexOf("Copy-Item (Join-Path $publish '*') $layout -Recurse -Force", StringComparison.Ordinal);
        var printed = build.IndexOf("& (Join-Path $layout 'mlink.exe') terminal-profile --print --packaged", StringComparison.Ordinal);
        Check(copied > 0 && printed > copied && build.Contains(@"$fragments = Join-Path $layout 'Public\Fragments'", StringComparison.Ordinal) &&
            build.Contains($"(Join-Path $fragments '{TerminalProfile.FileName}')", StringComparison.Ordinal) &&
            build.Contains($"(Join-Path $fragments '{TerminalProfile.PackagedIcon}')", StringComparison.Ordinal), "the package build does not print the fragment into Public\\Fragments with its icon");
        Console.WriteLine("PASS The Store package declares mlink as a multi-instanced console application with the mlink.exe alias and no Start entry, and Windows Terminal's extension, whose fragment the build prints into Public\\Fragments");
    }

    // The image and the tarball: mlink's plain net10.0 build from its own locked restore, laid beside the server with
    // every shared file the same (one named exception, at the same versions), and on PATH as /usr/local/bin/mlink.
    private static void LinuxImage()
    {
        var image = Source("docker", "messages-server", "Dockerfile");
        var serverPublish = image.IndexOf("RUN dotnet publish src/MessageLink.Server.Linux/MessageLink.Server.Linux.csproj", StringComparison.Ordinal);
        var restore = image.IndexOf("dotnet restore src/MessageLink.Terminal/MessageLink.Terminal.csproj --locked-mode -p:SelfContained=true;", StringComparison.Ordinal);
        var publish = image.IndexOf("dotnet publish src/MessageLink.Terminal/MessageLink.Terminal.csproj -c Release -f net10.0 --no-restore -r linux-x64 -p:SelfContained=true -o /out-mlink;", StringComparison.Ordinal);
        var compare = image.IndexOf("elif ! cmp -s \"$file\" \"/out/$file\"; then", StringComparison.Ordinal);
        var runtime = image.IndexOf("FROM debian:", StringComparison.Ordinal);
        Check(serverPublish > 0 && restore > serverPublish && publish > restore && compare > publish && runtime > compare, "mlink is not published and compared after the server, in the server's stage");
        Check(image.Contains("case \"$file\" in mlink|mlink.*|MessageLink.Client.*) cp -p \"$file\" \"/out/$file\" ;;", StringComparison.Ordinal) &&
            image.Contains("[ \"$file\" = Microsoft.Extensions.DependencyInjection.Abstractions.dll ] && [ -n \"$server_di\" ] && [ \"$server_di\" = \"$mlink_di\" ]", StringComparison.Ordinal),
            "the image copies more than mlink's own files, or lets a shared file differ beyond the one named");
        var copy = image.IndexOf("COPY --from=server /out/ /app/", StringComparison.Ordinal);
        var link = image.IndexOf("RUN ln -s /app/mlink /usr/local/bin/mlink", StringComparison.Ordinal);
        var user = image.IndexOf("USER $PUID:$PGID", StringComparison.Ordinal);
        Check(copy > runtime && link > copy && user > link, "mlink is not linked into /usr/local/bin while the image is still root");

        var tarball = Source("tools", "Build-ServerTarball.ps1");
        Check(tarball.Contains(@"$mlinkProject = Join-Path $root 'src\MessageLink.Terminal\MessageLink.Terminal.csproj'", StringComparison.Ordinal) &&
            tarball.Contains("& dotnet restore $mlinkProject --locked-mode -p:SelfContained=true -p:NETCoreSdkPortableRuntimeIdentifier=linux-x64", StringComparison.Ordinal) &&
            tarball.Contains("& dotnet publish $mlinkProject -c Release -f net10.0 --no-restore -r linux-x64 -p:SelfContained=true -o $mlinkStage", StringComparison.Ordinal) &&
            tarball.Contains("$executable = @('messages-server', 'mlink',", StringComparison.Ordinal), "the tarball does not carry mlink, executable");
        Check(Source("docker", "messages-server", "systemd", "install.sh").Contains("ln -sfn \"$app/mlink\" /usr/local/bin/mlink", StringComparison.Ordinal) &&
            Source("docker", "messages-server", "systemd", "uninstall.sh").Contains("if [ \"$(readlink /usr/local/bin/mlink 2>/dev/null)\" = /opt/messages-server/mlink ]; then rm -f /usr/local/bin/mlink; fi", StringComparison.Ordinal),
            "the tarball's install does not link mlink, or its uninstall does not take only its own link away");
        Console.WriteLine("PASS The image and the tarball carry mlink's Linux build beside the server from its own locked restore, every shared file the same, linked as /usr/local/bin/mlink");
    }

    // A scratch LOCALAPPDATA and an install folder holding mlink.exe and the app's icon where the installer puts it.
    private static (string LocalAppData, string Program, string Folder) Install(string scratch)
    {
        var localAppData = Path.Combine(scratch, "Local");
        var folder = Path.Combine(scratch, "Programs", "Message Link");
        Directory.CreateDirectory(Path.Combine(folder, "Assets"));
        File.WriteAllBytes(Path.Combine(folder, "Assets", "AppIcon.ico"), [0, 0, 1, 0]);
        return (localAppData, Path.Combine(folder, "mlink.exe"), folder);
    }

    // Windows Terminal's documented GUID for a fragment profile: UUIDv5 of the profile's name (UTF-16LE) in the app's
    // namespace, itself UUIDv5 of the app's name in Terminal's fragment namespace.
    private static Guid FragmentGuid(string app, string profile) => Version5(Version5(Guid.Parse("f65ddb7e-706b-4499-8a50-40313caf510a"), app), profile);

    private static Guid Version5(Guid space, string name)
    {
        var hash = SHA1.HashData([.. space.ToByteArray(bigEndian: true), .. Encoding.Unicode.GetBytes(name)]);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    private static string Scratch()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mlink-packaging-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string Section(string text, string from, string to)
    {
        var start = text.IndexOf(from, StringComparison.Ordinal);
        Check(start >= 0, "no " + from);
        var end = text.IndexOf(to, start + from.Length, StringComparison.Ordinal);
        Check(end > start, "no " + to + " after " + from);
        return text[start..end];
    }

    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine([RepositoryRoot(), .. parts])).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at MlinkPackagingChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
