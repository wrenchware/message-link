namespace MessageLink.Core.Services;

/// <summary>
/// A request Message Link's own code refused before doing anything, in words for the person who asked (a Hermes
/// address that isn't one, a scheduled message with nothing in it). Only this type's words cross the wire as a
/// refusal; any other <see cref="ArgumentException"/>, the framework's included, is not believed to be one. An
/// <see cref="ArgumentException"/> so that what already catches those still does.
/// </summary>
public sealed class RefusedException(Sentence message) : ArgumentException(message.Text)
{
    public Sentence Sentence { get; } = message;
}
