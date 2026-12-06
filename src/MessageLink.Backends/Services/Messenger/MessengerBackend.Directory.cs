using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using System.Text.Json;

namespace MessageLink.App.Services.Messenger;

internal sealed record MessengerContact(string Id, string Name, string? Username, bool CannotMessage, bool Self, string? AvatarUrl);

internal sealed partial class MessengerBackend : IContactBackend, IDirectChatLookup
{
    public Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken = default)
        => Task.FromResult(accountId == Models.Account && helper is not null
            ? new ContactOptions(true, true, "Search Messenger people by name, then start the conversation without sending a message.", RemoteSearch: true)
            : new ContactOptions(false, false, "Connect Messenger in Settings first."));

    public async Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken = default)
    {
        if (accountId != Models.Account || helper is not { } started)
            throw new BackendException(BackendFailure.Unavailable, $"Connect Messenger in Settings first.");
        if (string.IsNullOrWhiteSpace(query) || query.Length > 1000) return [];
        // The search rules of the window (three characters, 900 ms apart, answers kept five minutes) are held here, for
        // whoever asks: see PacedDirectorySearch. Answers are kept per connection (a new sign-in is a new helper), so a
        // person who signs in as somebody else is never shown the last one's results.
        return await directorySearch.SearchAsync(accountId + "#" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(started), query, async text =>
        {
            try
            {
                var result = await started.CallAsync("ui.searchContacts", new { query = text }, cancellationToken);
                return (IReadOnlyList<ContactPerson>)(result.Deserialize<MessengerContact[]>(Json) ?? [])
                    .Select(person => new ContactPerson(Models.Account, person.Id, person.Name,
                        person.Username, null, null, person.CannotMessage, person.Self,
                        Models.QualifyMedia(person.AvatarUrl ?? ""))).ToArray();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not BackendException)
            {
                _ = ex;
                throw new BackendException(BackendFailure.Unavailable, $"Messenger contact search could not complete. Try again.");
            }
        }, cancellationToken);
    }

    // Held by the backend so the rules apply to every client of it, not only the window's own picker.
    internal readonly MessageLink.App.Services.PacedDirectorySearch directorySearch = new();

    public ChatSummary? FindDirectChat(ContactPerson contact)
    {
        if (contact.AccountId != Models.Account) return null;
        // Somebody picked from a conversation carries the "fb:" form; search answers with Facebook's own id.
        var id = MessengerGroupChanges.NativePerson(contact.Id);
        var found = chats.FirstOrDefault(chat => !chat.Group && !chat.ReadOnly && chat.Participants.Any(person => person.Id == id && !person.Self));
        return found is null ? null : Models.Map(found);
    }

    // A conversation of the list as last read, without asking the helper: how a server with no window's catalogue
    // presents a kept search's conversations (MessengerKeptHistory's liveChat).
    internal ChatSummary? KnownChat(string chatId)
    {
        if (!Models.Owns(chatId)) return null;
        var native = Models.Native(chatId);
        var found = chats.FirstOrDefault(chat => chat.Id == native);
        return found is null ? null : Models.Map(found);
    }

    public async Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken = default)
    {
        if (contact.AccountId != Models.Account || contact.CannotMessage || contact.IsSelf || string.IsNullOrWhiteSpace(contact.Id))
            throw new SendException(false, $"Choose a Messenger contact you can message.");
        if (FindDirectChat(contact) is { } existing) return existing;
        if (helper is not { } started) throw new SendException(false, $"Connect Messenger in Settings first.");
        try
        {
            var result = await started.CallAsync("ui.startDirect", new { personId = MessengerGroupChanges.NativePerson(contact.Id) }, cancellationToken);
            var created = result.Deserialize<MessengerChat>(Json) ?? throw new SendException(true, Sentence.Of(StartMayHaveHappened));
            chats = chats.Where(chat => chat.Id != created.Id).Append(created).ToArray();
            _ = SaveChatsAsync(chats);
            ChatsChanged?.Invoke(this, EventArgs.Empty);
            return Models.Map(created);
        }
        catch (OperationCanceledException) { throw; }
        catch (SendException) { throw; }
        // A refusal before Facebook was asked anything made nothing, and must not be reported as unknown: that would
        // close New chat to that person for good.
        catch (Exception failure)
        {
            throw MessengerFailure.Failed(failure, code => code switch
            {
                "start_rejected" => Sentence.Of("Messenger would not start that conversation."),
                "start_unavailable" => Sentence.Of("Messenger started the conversation but hasn't finished setting it up. Refresh chats, then try again."),
                "start_failed" => Sentence.Of(StartMayHaveHappened),
                "invalid_input" => Sentence.Of("Messenger couldn't start a conversation with that person."),
                "login_required" or "not_connected" => Sentence.Of("Messenger isn't connected right now. Try again in a moment."),
                _ => Sentence.Of("The result is unknown. Refresh chats before trying again."),
            }, send: false);
        }
    }

    private const string StartMayHaveHappened = "Messenger may have started the conversation. Refresh chats before trying again.";
}
