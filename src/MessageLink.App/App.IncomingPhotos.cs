using Microsoft.Extensions.DependencyInjection;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.App.Views;

namespace MessageLink.App;

public partial class App
{
    // The most of a GIF's clip kept on disk ahead of its conversation opening. Facebook's and Instagram's GIF clips are a
    // few hundred kilobytes; anything near this is not a GIF any more, and is left for the conversation to fetch if it is
    // ever shown.
    private const long PreparedClipLimit = 8L * 1024 * 1024;

    private void StartIncomingPhotos(ServiceProvider provider)
    {
        if (provider.GetService<IMessagePeek>() is not { } peek || provider.GetService<IUiDispatcher>() is not { } ui ||
            provider.GetService<SyncViewModel>() is not { } sync) return;
        var previews = AttachmentPreviews.For(provider.GetRequiredService<IMediaReader>());
        previews.Scope(token => ProfileEpochs.ReadAsync(provider.GetRequiredService<IAccessTokenStore>(), token));
        var preparer = provider.GetService<IMediaPreparer>();
        var cards = provider.GetService<IIncomingCards>();
        var catalog = provider.GetService<LocalSearchCatalog>();
        var photos = new IncomingPhotos(peek, (photo, token) => ui.InvokeAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            // Whether anything was fetched ahead, which is what a later opening drawing it at once depends on: kind and
            // provider only, never an address or an identifier.
            if (previews.TryGet(photo, out _)) return;
            var began = System.Diagnostics.Stopwatch.GetTimestamp();
            await previews.LoadAsync(photo, token);
            AppLog.Write($"media prepared kind={IncomingPhotos.KindOf(photo)} provider={ProviderMedia.DiagnosticFor(photo.Id)} " +
                $"ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds}");
        }),
            // The server makes the card where its own rules allow (IncomingCardRequester); the settings and how the list shows the conversation
            // are this side's to say. Neither with link previews turned off, which is the user saying no page is to be fetched for them:
            // the server's view of it under the switch (client.state, the most restrictive of its clients), this PC's setting otherwise.
            requestCard: cards is null ? null : (chat, id, token) =>
                cards.RequestAsync(chat, id, AppPreferences.LoadLinkPreviews, catalog?.Chat(chat) is { } shown ? shown.IsSpam : null, token),
            // Which messages a card is asked for, per provider. Messenger: a Facebook or Instagram share in an encrypted
            // conversation. Google Messages: any link, subject to GoogleIncomingCards. Nothing else.
            wantsCard: message => MessengerModels.Owns(message.ChatId) ? IncomingPhotos.WantsCard(message)
                : GoogleModels.Owns(message.ChatId) && IncomingPhotos.WantsAnyCard(message),
            // A video's still, where its provider names one, is drawn behind its play button as a picture (MessageBubble).
            hasStill: attachment => ProviderMedia.IsVideoStill(attachment.SourceUrl),
            prepareClip: preparer is null ? null : async (clip, token) =>
            {
                var began = System.Diagnostics.Stopwatch.GetTimestamp();
                if (await preparer.PrepareClipAsync(clip, PreparedClipLimit, token))
                    AppLog.Write($"media prepared kind=clip provider={ProviderMedia.DiagnosticFor(clip.Id)} " +
                        $"ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds}");
            });
        // What came while the app was closed: Instagram's and Google's catch-ups read it, Messenger delivers it as it
        // connects (and announces it, so it is only named here). Each is also the helper handing those messages out, which
        // a picture waiting for exactly that hears (MediaNews).
        if (provider.GetService<ICaughtUpFeed>() is { } caughtUp)
            caughtUp.CaughtUp += notice => { MediaNews.Read(notice.ChatId, notice.Ids); photos.OfferCaughtUp(notice.ChatId, notice.Ids, notice.Announced); };
        sync.BatchApplied += (_, batch) => { NoteMediaNews(batch); photos.Offer(batch); };
        _ = Task.Run(() => photos.RunAsync(snoozeLifetime.Token));
    }

    // A message a provider announces has been handed out by its helper, so its pictures can be asked for. Instagram's
    // announcements come from polling, and one it could not read whole in time goes out with the list's words alone
    // (InstagramBackend.CatchUp), so they only prompt a waiting picture to ask again and never count towards calling one
    // gone. A helper that connects again forgets what the last one named itself, as it starts (MediaNews.Forget in each
    // backend): done here, after the connection's resync is applied, it would be seconds late, and a picture asked in
    // between would be called gone on the old session's word. Once per conversation per batch: every name wakes every
    // waiting picture, and a resync's batch names a hundred messages.
    private static void NoteMediaNews(AppliedBatch batch)
    {
        var named = new Dictionary<string, List<string>?>(StringComparer.Ordinal);
        foreach (var change in batch.Events)
        {
            if (change is not { Kind: RealtimeKind.MessageChanged, ReceiptOnly: false, ChatId: { } chat, Ids: { Count: > 0 } ids }) continue;
            if (InstagramIdentity.OwnsAny(chat)) { named.TryAdd(chat, null); continue; }
            if (!named.TryGetValue(chat, out var list) || list is null) named[chat] = list = [];
            list.AddRange(ids);
        }
        foreach (var (chat, ids) in named) MediaNews.Read(chat, ids);
    }
}
