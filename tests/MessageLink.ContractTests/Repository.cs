// The repository this harness was built from, for the checks that read its files. Every suite reaches it as plain
// `RepositoryRoot()` (the global using in GlobalUsings.cs).
internal static class Repository
{
    public static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
