using MessageLink.App.Services;
using MessageLink.Core.Services;

namespace MessageLink.SampleServer;

// What the made-up services say of themselves to the whole history: the Instagram account answers as Instagram does, so
// the sample shows its pacing and read-backs, and Hermes's threads as the server keeps them; its reads cost nothing here, so none is ever put off.
internal sealed partial class SampleProvider : IHistoryFacts
{
    private static readonly HistoryFacts InstagramFacts = new(ReadsCostBudget: true, EchoesOwnSends: false, EventsNameEveryArrival: false);
    private static readonly HistoryFacts HermesFacts = new(KeptOnServer: true);
    public HistoryFacts FactsOf(string chatId) =>
        ServiceTags.Instagram.Owns(chatId) ? InstagramFacts : ServiceTags.Hermes.Owns(chatId) ? HermesFacts : HistoryFacts.Plain;
    public bool TryTakeUnaskedRead(string chatId) => true;
}
