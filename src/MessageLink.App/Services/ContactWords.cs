using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>
/// What the person is told after something they asked for. <paramref name="Done"/>: it happened, so the window confirms it in passing
/// (Views.FloatingConfirmation); otherwise it is a problem to read, and stays in a closable bar until dismissed.
/// </summary>
internal sealed record ActionOutcome(string Text, bool Done);

/// <summary>What Add to contacts and the contact photo tell the person of the phone's answer (PhoneContacts, protocol 29).</summary>
internal static class ContactWords
{
    /// <summary>
    /// What the person is told of a request's <paramref name="state"/>, for a new contact, a number added to <paramref name="existing"/> (its name), or a photo
    /// (<paramref name="photo"/>, set or <paramref name="removed"/>). Null while the phone hasn't answered yet: the outcome is told once it does.
    /// </summary>
    public static ActionOutcome? Said(PhoneContactState state, string phoneName, string? existing = null, bool photo = false, bool removed = false) => state.State switch
    {
        PhoneContactStates.Saved when photo => Done(removed ? "Removed the contact's photo." : "Saved the contact's photo."),
        PhoneContactStates.Saved when existing is not null => Done($"Added to {state.Name ?? existing}."),
        PhoneContactStates.Saved => Done("Saved to your contacts."),
        PhoneContactStates.Already => Done(state.Name is { Length: > 0 } name ? $"Already in your contacts as {name}." : "Already in your contacts."),
        PhoneContactStates.Waiting => null,
        PhoneContactStates.NotFound when photo => Problem("This number isn't in your contacts. Add it to your contacts first."),
        PhoneContactStates.NotFound => Problem("That contact is no longer on your phone."),
        PhoneContactStates.Several => Problem("Several contacts have this number. Change the photo on your phone."),
        PhoneContactStates.Refused => Problem($"{phoneName} can't save contacts now. Check Save contacts from your PC in Message Link on your phone."),
        PhoneContactStates.Full => Problem("Too many contacts are waiting for your phone. Try again once it connects."),
        PhoneContactStates.Unknown => Problem("Message Link couldn't tell whether your phone saved it. Check your contacts before trying again."),
        _ => Problem(photo ? "Your phone couldn't change the contact." : "Your phone couldn't save the contact."),
    };

    public static ActionOutcome Problem(string text) => new(text, Done: false);
    private static ActionOutcome Done(string text) => new(text, Done: true);
}
