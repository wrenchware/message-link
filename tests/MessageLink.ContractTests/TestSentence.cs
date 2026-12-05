using System.Text.Json;
using MessageLink.Core.Services;

// A sentence from a check's own data, read as a client reads a server's words (Sentence.WireConverter). Only a check
// makes a sentence from a string held in a variable: the app's code can't, which is the point of the type.
internal static class TestSentence
{
    public static Sentence Of(string text) => JsonSerializer.Deserialize<Sentence>(JsonSerializer.Serialize(text))!;
}
