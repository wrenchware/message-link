// The project's earlier code name, which nothing a person sees may say. It is put together here so the checks
// that keep it out are not themselves places it is written.
internal static class EarlierNames
{
    public static readonly string Code = string.Concat("Native", "Beep", "er");

    /// <summary>A C# string literal that holds the code name.</summary>
    public static readonly string InStringLiteral = "\"[^\"\\r\\n]*" + Code + "[^\"\\r\\n]*\"";
}
