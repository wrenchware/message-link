namespace MessageLink.Core.Services;

/// <summary>
/// The account ports of the helper account kinds, as a set: Google Messages, Messenger, Instagram and Google Voice. A
/// kind left out has none here (a server's state then reads it as never set up), so a test builds only the kind it
/// checks.
/// </summary>
public sealed record AccountPorts(IGoogleMessagesAccount? Google = null, IMessengerAccount? Messenger = null, IInstagramAccount? Instagram = null,
    IGoogleVoiceAccounts? Voice = null);
