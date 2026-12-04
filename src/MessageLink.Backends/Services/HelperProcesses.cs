using MessageLink.App.Services.Helpers;

namespace MessageLink.App.Services;

// Helpers started as processes beside the program.
internal static class HelperProcesses
{
    /// <summary>Helpers started as processes beside the application: every backend's launcher outside the harness
    /// (HelperSlot).</summary>
    internal static readonly IHelperLauncher Launcher = new ProcessLauncher();

    private sealed class ProcessLauncher : IHelperLauncher
    {
        public bool Installed(string executable) => File.Exists(HelperExecutables.PathFor(executable));
        public Task<HelperConnection> StartAsync(string executable, string? arguments, IReadOnlyDictionary<string, string>? environment,
            CancellationToken cancellationToken) =>
            HelperConnection.StartAsync(HelperExecutables.PathFor(executable), arguments, cancellationToken, environment);
    }
}
