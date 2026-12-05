using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MessageLink.Core.Services;

/// <summary>
/// Words Message Link's own code wrote for a person: the only text an error or a refusal carries to a client. One is
/// made from an interpolated string (<c>$"That photo is too large."</c>), whose holes may be only numbers, other
/// sentences, a service or a contact, or from a constant (<see cref="Of"/>). Nothing makes one from a string held in a
/// variable, so an exception's message, which may name a path, an account or a response body, can't become one: the
/// build refuses it. The one other way in is <see cref="WireConverter"/>, for a sentence a server already sent.
/// </summary>
/// <remarks>
/// A literal goes to a parameter of this type as <c>$"..."</c>. In a conditional or a switch arm, where an
/// interpolated string would be read as a plain string, a constant goes in as <see cref="Of"/> and a formatted one as
/// <c>(Sentence)$"..."</c>. The build checks calls as written, so code never calls <see cref="AppendLiteral"/> itself or
/// passes <see cref="Of"/> as a method group, which would get a variable past it.
/// </remarks>
[InterpolatedStringHandler]
[JsonConverter(typeof(WireConverter))]
public sealed class Sentence : IEquatable<Sentence>
{
    private string text;

    /// <summary>For the compiler, which builds a sentence from an interpolated string.</summary>
    public Sentence(int literalLength, int formattedCount) => text = "";

    private Sentence(string text) => this.text = text;

    public string Text => text;

    /// <summary>A sentence from a constant. The build refuses anything else here (CA1857).</summary>
    public static Sentence Of([ConstantExpected] string text) => new(text);

    public void AppendLiteral(string literal) => text += literal;

    public void AppendFormatted(int value) => text += value.ToString(CultureInfo.InvariantCulture);

    public void AppendFormatted(long value) => text += value.ToString(CultureInfo.InvariantCulture);

    public void AppendFormatted(Sentence value) => text += value.text;

    /// <summary>A service by the name a person reads (Messenger).</summary>
    public void AppendFormatted(ServiceTag service) => text += service.Name;

    /// <summary>A contact by their name, in words for the person whose contact they are.</summary>
    public void AppendFormatted(ContactPerson contact) => text += contact.Name;

    /// <summary>A fixed code word, which an <c>account_failed</c> error carries in place of a sentence.</summary>
    public void AppendFormatted(CodeWord word) => text += word.Text;

    /// <summary>Two sentences one after the other, as one.</summary>
    public static Sentence operator +(Sentence first, Sentence second) => new(first.text + second.text);

    public override string ToString() => text;

    public bool Equals(Sentence? other) => other is not null && string.Equals(text, other.text, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is Sentence other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(text);

    public static bool operator ==(Sentence? left, Sentence? right) => left is null ? right is null : left.Equals(right);

    public static bool operator !=(Sentence? left, Sentence? right) => !(left == right);

    [return: NotNullIfNotNull(nameof(sentence))]
    public static implicit operator string?(Sentence? sentence) => sentence?.text;

    /// <summary>
    /// A sentence as JSON: a plain string, so the wire is what it was. Reading one takes a server's words, which that
    /// server's own build held to this type.
    /// </summary>
    public sealed class WireConverter : JsonConverter<Sentence>
    {
        public override Sentence Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new(reader.GetString() ?? "");

        public override void Write(Utf8JsonWriter writer, Sentence value, JsonSerializerOptions options) => writer.WriteStringValue(value.text);
    }
}
