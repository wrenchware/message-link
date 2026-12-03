using Microsoft.Extensions.DependencyInjection;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Private reading (Settings → Private reading); see PrivateReading and PrivateReadingGate. Registered with the other
// services in OnLaunched, where the gate replaces the routers as IReadStateWriter and ITypingService.
public partial class App
{
    // This run's private reading counts, appended to the activity summary line; empty while it was never used.
    private string PrivateReadingSummary() => services?.GetService<PrivateReading>()?.Summary() ?? "";
}
