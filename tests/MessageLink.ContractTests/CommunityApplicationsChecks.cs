using System.Runtime.CompilerServices;
using System.Xml.Linq;
using MessageLink.Server.Linux;

/// <summary>
/// The Unraid Community Applications listing (docs/release.md, "Community Applications listing") and what the public
/// image must carry for it: a template that installs with no step on Unraid's console and keeps Chrome's sandbox, a
/// template repository in the layout Unraid's starter uses, and SMBLibrary's licence texts and source inside the image.
/// </summary>
internal static class CommunityApplicationsChecks
{
    private const string TemplateRepository = "https://raw.githubusercontent.com/wrenchware/unraid-templates/main/";

    public static Task RunAsync()
    {
        ImageCarriesSmbLibraryLicences();
        TemplateNeedsNoConsole();
        TemplateRepositoryLayout();
        return Task.CompletedTask;
    }

    // The publish copies third_party/SMBLibrary to licenses/SMBLibrary through a wildcard, which matches nothing (and
    // is no error) when the folder is missing from the build, so an image can ship SMBLibrary.dll alone.
    private static void ImageCarriesSmbLibraryLicences()
    {
        var ignore = Read(".dockerignore").Split('\n').Select(line => line.Trim()).ToArray();
        var included = Array.IndexOf(ignore, "!third_party/SMBLibrary");
        Check(included > 0, "the build context leaves out SMBLibrary's licences and source");
        // A later exclusion would take the files out again.
        Check(!ignore.Skip(included + 1).Any(line => line.Length > 0 && line[0] is not '#' and not '!'
            && (line.Contains("third_party", StringComparison.Ordinal) || line.EndsWith(".txt", StringComparison.Ordinal) || line.EndsWith(".zip", StringComparison.Ordinal))),
            "a later .dockerignore line excludes SMBLibrary's licences or source");
        var image = Read("docker", "messages-server", "Dockerfile");
        var copy = image.IndexOf("COPY third_party/SMBLibrary/ third_party/SMBLibrary/", StringComparison.Ordinal);
        var publish = image.IndexOf("RUN dotnet publish src/MessageLink.Server.Linux/", StringComparison.Ordinal);
        Check(copy > 0 && publish > copy && image.LastIndexOf("FROM ", copy, StringComparison.Ordinal) == image.LastIndexOf("FROM ", publish, StringComparison.Ordinal),
            "the server stage does not copy SMBLibrary's folder before it publishes");
        var stage = image[publish..image.IndexOf("\nFROM ", publish, StringComparison.Ordinal)];
        var loop = stage.IndexOf("&& for file in SMBLibrary.dll licenses/SMBLibrary/", StringComparison.Ordinal);
        Check(loop > 0, "the publish is not checked for SMBLibrary");
        var gate = stage[loop..(stage.IndexOf("done", loop, StringComparison.Ordinal) + 4)];
        Check(gate.Contains("if [ ! -s \"/out/$file\" ]; then", StringComparison.Ordinal) && gate.Contains("exit 1; fi;", StringComparison.Ordinal), "a missing SMBLibrary file does not stop the build");
        var shipped = Directory.GetFiles(Path.Combine(Root(), "third_party", "SMBLibrary")).Select(Path.GetFileName).ToArray();
        Check(shipped.Length == 4 && shipped.Contains("LGPL-3.0.txt") && shipped.Contains("GPL-3.0.txt") && shipped.Contains("NOTICE.txt"), "SMBLibrary's licence files changed");
        foreach (var file in shipped) Check(gate.Contains("licenses/SMBLibrary/" + file, StringComparison.Ordinal), "the image's publish check does not name " + file);
        Check(Read("src", "MessageLink.Server", "MessageLink.Server.csproj").Contains(
            "<Content Include=\"../../third_party/SMBLibrary/*\" Link=\"licenses/SMBLibrary/%(Filename)%(Extension)\"", StringComparison.Ordinal),
            "the server does not publish SMBLibrary's files from where the image copies them");
        Console.WriteLine("PASS The server image's build context and publish carry SMBLibrary's licence texts, notice and exact source, and the build fails without any of them");
    }

    private static void TemplateNeedsNoConsole()
    {
        var template = XDocument.Load(Path.Combine(Root(), "docker", "messages-server", "unraid", "ca", "templates", "messages-server.xml")).Root!;
        string Field(string name) => (string?)template.Element(name) ?? "";
        var configs = template.Elements("Config").ToArray();

        // Unraid's Docker manager makes a missing host folder owned by 99:100, which the server (2787) cannot write; it
        // skips a Path whose value and default are both empty. Data and keys are volumes, which take the image's owner.
        foreach (var path in configs.Where(config => (string?)config.Attribute("Type") == "Path"))
            Check(path.Value.Length == 0 && (string?)path.Attribute("Default") == "" && (string?)path.Attribute("Required") == "false",
                "the template maps a host folder Unraid would create for another user: " + (string?)path.Attribute("Target"));
        var extra = Field("ExtraParams").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var wanted in new[] { "--user=2787:2787", "--cap-drop=ALL", "--security-opt=no-new-privileges:true", "--security-opt=seccomp=unconfined", "--init", "--stop-timeout=60" })
            Check(extra.Contains(wanted), "Extra Parameters lack " + wanted);
        Check(Field("ExtraParams").Contains("-v messages-server-data:/data", StringComparison.Ordinal) && Field("ExtraParams").Contains("-v messages-server-keys:/keys", StringComparison.Ordinal),
            "data and keys are not Docker volumes");
        Check(!extra.Any(word => word.StartsWith("--privileged", StringComparison.Ordinal) || word.StartsWith("--cap-add", StringComparison.Ordinal)), "the template gives the container privileges");
        var image = Read("docker", "messages-server", "Dockerfile");
        Check(image.Contains("chown \"$PUID:$PGID\" /data /keys && chmod 700 /data /keys", StringComparison.Ordinal) && image.Contains("VOLUME [\"/data\", \"/keys\"]", StringComparison.Ordinal),
            "the image's folders a new volume copies are not the server's own");

        // Nothing for the console, and nothing CA's moderators could read as markup.
        foreach (var text in new[] { Field("Overview"), Field("Requires") })
            Check(!new[] { "chown", "chmod", "mkdir", "terminal", "docker run", "<", ">" }.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase)),
                "the listing asks for a console step or carries markup");
        Check(Field("Requires").Length == 0);

        // Unraid's editor needs every attribute on every field (ServerPageChecks).
        foreach (var config in configs)
            Check(new[] { "Name", "Target", "Default", "Mode", "Description", "Type", "Display", "Required", "Mask" }.All(name => config.Attribute(name) is not null),
                "a field lacks an attribute Unraid's editor needs: " + (string?)config.Attribute("Target"));
        Check(configs.Select(config => (string?)config.Attribute("Target")).Distinct().Count() == configs.Length);

        // What the variables mean to the server: Chrome keeps its sandbox, Google runs beside it, and no backups folder
        // exists.
        var environment = configs.Where(config => (string?)config.Attribute("Type") == "Variable")
            .ToDictionary(config => (string)config.Attribute("Target")!, config => config.Value);
        var options = LinuxServerOptions.Parse([], name => environment.GetValueOrDefault(name));
        Check(options is { ChromiumNoSandbox: false, Google: true, GoogleChrome: true, ChromiumHeaded: true, NetworkIsolated: true, Restore: true, Tailnet: true, DataRoot: "/data" },
            "the template's variables do not start the server with Chrome sandboxed");
        Check(options.Backups(_ => false) is null, "the server would assume a backups folder");
        Check(configs.Single(config => (string?)config.Attribute("Target") == "MESSAGES_CHROMIUM_NO_SANDBOX") is { } sandbox
            && (string?)sandbox.Attribute("Default") == "0" && sandbox.Value == "0", "Chrome's sandbox is off by default");
        Check(configs.Single(config => (string?)config.Attribute("Target") == "MESSAGES_ADMIN_PASSWORD") is { } password
            && (string?)password.Attribute("Mask") == "true" && password.Value.Length == 0);
        Console.WriteLine("PASS The Community Applications template installs with no console step (data and keys in volumes, no host folder Unraid would create for another user) and starts the server with Chrome's sandbox");
    }

    private static void TemplateRepositoryLayout()
    {
        var folder = Path.Combine(Root(), "docker", "messages-server", "unraid", "ca");
        var templates = Directory.GetFiles(Path.Combine(folder, "templates"));
        Check(templates.Length == 1 && Path.GetFileName(templates[0]) == "messages-server.xml" && Directory.GetFiles(folder, "*.xml").Select(Path.GetFileName).SequenceEqual(["ca_profile.xml"]),
            "the template repository holds other templates");
        var template = XDocument.Load(templates[0]).Root!;
        Check((string?)template.Element("TemplateURL") == TemplateRepository + "templates/messages-server.xml", "TemplateURL is not the template's own address");
        Check(((string?)template.Element("Repository"))?.StartsWith("ghcr.io/wrenchware/messages-server:", StringComparison.Ordinal) == true);
        foreach (var name in new[] { "Support", "Project", "Icon", "WebUI" }) Check(((string?)template.Element(name))?.Length > 0, name + " is empty");
        var profile = XDocument.Load(Path.Combine(folder, "ca_profile.xml")).Root!;
        Check(((string?)profile.Element("Profile"))?.Trim().Length > 0, "Community Applications blocks a profile without text");
        Check(File.ReadAllText(Path.Combine(folder, "LICENSE")).StartsWith("MIT License", StringComparison.Ordinal), "the template repository has no OSI-approved licence");
        foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            Check(!File.ReadAllText(file).Contains("TO-OPEN", StringComparison.Ordinal), "a placeholder is left in " + Path.GetFileName(file));
        Console.WriteLine("PASS The template repository has Unraid's starter layout: one template at its own TemplateURL, a profile with text and an MIT licence");
    }

    private static string Root() => TestKit.AppSourceRoot();

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Root(), .. parts])).ReplaceLineEndings("\n");

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at CommunityApplicationsChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
