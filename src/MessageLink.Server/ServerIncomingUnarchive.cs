using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>What a server needs to run the incoming unarchive itself.</summary>
/// <param name="State">The server's own private state (the backends' <c>BackendServices.ServerTokensKey</c> one,
/// <c>state.db</c> at the server's root), where its <c>incoming-unarchive</c> watermarks are kept. Never the shared
/// state: that is no shared category, so no client ever holds or writes these rows.</param>
/// <param name="Merges">The clients' merges, the server's shared state's row: an arrival in a conversation a merge
/// shows returns the merge, whose archive is that row's. <see cref="ProtocolServer.Create"/> gives them to a server
/// that keeps a shared state and an identity; one without a shared state has no merges.</param>
/// <param name="ArchivesHere">The archives Message Link keeps for a service that cannot archive from here (Instagram), the
/// clients' <c>chatpref:</c> rows in the same shared state: an arrival lifts one older than it. Given with
/// <paramref name="Merges"/>.</param>
internal sealed record ServerUnarchive(PrivateState State, TimeProvider? Clock = null, SharedMergeMembership? Merges = null,
    SharedArchivesHere? ArchivesHere = null);

/// <summary>
/// The incoming unarchive: an archived conversation, or the archived merge that shows it, goes back to the inbox when a
/// new message arrives in it. Every message reaches the server first and the merges are its rows, so the server does it
/// for every conversation, once for all its clients and with none running. It is the
/// <see cref="IncomingMessageUnarchiver"/> in a <see cref="NotificationRealtimeFeed"/> without notifications.
/// </summary>
/// <remarks>
/// <para><b>At most once.</b> The watermark is written before anything is asked, so a replay of the same arrival, in this
/// run or after a restart, stops at it. A service's archive is asked through the server's <see cref="OperationJournal"/>
/// under the arrival's id, like a client's mutation: a repeat answers the first outcome without asking again, and one
/// that was running when the server died is <c>outcome_unknown</c> after the restart, never made again. A merge's
/// archive is lifted in the merges row by compare-and-set, so a person's change to the row meanwhile is never written
/// over. Nothing here retries.</para>
/// <para><b>What decides.</b> The service's archive is the router's to say (<c>chats.settings</c>). Instagram's archive
/// is never a service archive but Message Link's own (<c>chatpref:</c> rows, <see cref="SharedArchivesHere"/>), lifted
/// only while it is older than the arrival, so a later archive by the person stays. A conversation a merge shows is the merge's: its member stays as it is at its
/// service. Merges that cannot be read leave the arrival alone, rather than return a member on its service under an
/// archived merge.</para>
/// <para><b>Never holding the feed.</b> Every event goes on to the log at once. The unarchive's own queue drops what
/// does not fit rather than wait (counted in the log).</para>
/// </remarks>
internal static class ServerIncomingUnarchive
{
    /// <summary>
    /// The start of every journal id the server makes for its own unarchive. The rest names the arrival alone, as the
    /// Windows app named its own ask before the server took every conversation (<c>IncomingMessageUnarchiver.ArrivalId</c>), so
    /// an app installed from before then that still asks for the same arrival makes one operation in this journal with the server's, and the service is
    /// asked once.
    /// </summary>
    public const string OperationPrefix = "unarchive:";

    /// <summary>The providers' feed with the server's incoming unarchive behind it: every event passes through at once,
    /// and a conversation it unarchived is announced to every client as changed, in the log's own order.</summary>
    public static IRealtimeFeed Over(IRealtimeFeed providers, IChatSettingsBackend settings, IMessageSender messages, OperationJournal journal,
        ServerUnarchive options, Action<string> log)
    {
        var merges = options.Merges;
        var unarchiver = new IncomingMessageUnarchiver(settings, messages, options.State, options.Clock)
        {
            MergeOf = merges is null ? null : async (chat, cancellationToken) =>
            {
                try { return await merges.MergeOfAsync(chat, cancellationToken).ConfigureAwait(false); }
                catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    Write(log, $"incoming unarchive via=host merges=unreadable error={failure.GetType().Name}");
                    throw;
                }
            },
            MergeArrived = async (chat, newest, lift, cancellationToken) =>
            {
                var changed = await merges!.ArrivedAsync(chat, newest, lift, cancellationToken).ConfigureAwait(false);
                Write(log, $"incoming unarchive via=host merge={(changed ? "changed" : "unchanged")} lift={(lift ? "yes" : "no")}");
                return changed && lift;
            },
            ArchivedHereAt = options.ArchivesHere is not { } here ? null : async (chat, cancellationToken) =>
            {
                try { return await here.ArchivedAtAsync(chat, cancellationToken).ConfigureAwait(false); }
                catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    Write(log, $"incoming unarchive via=host here=unreadable error={failure.GetType().Name}");
                    throw;
                }
            },
            HereArrived = async (chat, newest, cancellationToken) =>
            {
                var lifted = await options.ArchivesHere!.ArrivedAsync(chat, newest, cancellationToken).ConfigureAwait(false);
                Write(log, $"incoming unarchive via=host here={(lifted ? "lifted" : "unchanged")}");
                return lifted;
            },
            Submit = (chatId, attempt, cancellationToken) => SubmitAsync(settings, journal, chatId, attempt, log, cancellationToken),
            Log = line => Write(log, line),
        };
        return new NotificationRealtimeFeed(providers, null, unarchiver) { Skipped = count => Write(log, $"incoming unarchive via=host skipped={count}") };
    }

    // As chats.set would be served: the same params and fingerprint, through the same journal, so a repeat of the same
    // attempt id is answered, not made.
    private static async Task<ChatSummary> SubmitAsync(IChatSettingsBackend settings, OperationJournal journal, string chatId, string attempt, Action<string> log,
        CancellationToken cancellationToken)
    {
        var id = OperationPrefix + attempt;
        var request = JsonSerializer.SerializeToElement(new ChatSetParams(id, chatId, ChatSetting.Archived, false), ProtocolJson.Options);
        try
        {
            var answer = await journal.ExecuteAsync(id, OperationJournal.Fingerprint(ProtocolMethods.ChatsSet, request), async token =>
                JsonSerializer.SerializeToUtf8Bytes(await settings.SetAsync(chatId, ChatSetting.Archived, false, token).ConfigureAwait(false), ProtocolJson.Options),
                cancellationToken).ConfigureAwait(false);
            var updated = JsonSerializer.Deserialize<ChatSummary>(answer, ProtocolJson.Options) ?? throw new InvalidDataException();
            Write(log, $"incoming unarchive via=host outcome=done archived={(updated.IsArchived ? "true" : "false")}");
            return updated;
        }
        catch (ProtocolException failure)
        {
            // The code is a fixed word of the protocol's; one this build does not know is not repeated.
            Write(log, $"incoming unarchive via=host outcome=failed code={(ProtocolErrors.IsKnown(failure.Error.Code) ? failure.Error.Code : "other")}");
            throw;
        }
    }

    private static void Write(Action<string> log, string line)
    {
        try { log(line); } catch (Exception) { /* a logger that fails must not fail the feed */ }
    }
}
