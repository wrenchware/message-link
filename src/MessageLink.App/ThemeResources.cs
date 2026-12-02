using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace MessageLink.App;

/// <summary>Which of App.xaml's theme dictionaries: WinUI files the dark one under "Default".</summary>
internal enum ResourceTheme { Dark, Light, HighContrast }

/// <summary>
/// The application's resources (App.xaml and WinUI's own) as the views built in code read them. <see cref="Brush"/>, <see cref="Style"/> and
/// <see cref="Value"/> throw for a missing key, as indexing does; the <c>Find</c> forms answer null, also before the application's resources exist.
/// </summary>
internal static class ThemeResources
{
    private static ResourceDictionary Resources => Application.Current.Resources;

    public static Brush Brush(string key) => (Brush)Resources[key];

    public static Style Style(string key) => (Style)Resources[key];

    /// <summary>A resource that is a brush for some keys and a colour for others.</summary>
    public static object Value(string key) => Resources[key];

    public static object? Find(string key) => Application.Current?.Resources.TryGetValue(key, out var value) == true ? value : null;

    public static Brush? FindBrush(string key) => Find(key) as Brush;

    public static Style? FindStyle(string key) => Find(key) as Style;

    public static ResourceDictionary Theme(ResourceTheme theme) => (ResourceDictionary)Resources.ThemeDictionaries[Key(theme)];

    public static ResourceDictionary Theme(bool dark) => Theme(dark ? ResourceTheme.Dark : ResourceTheme.Light);

    public static ResourceDictionary? FindTheme(bool dark) =>
        Application.Current?.Resources.ThemeDictionaries.TryGetValue(Key(dark ? ResourceTheme.Dark : ResourceTheme.Light), out var theme) == true
            ? theme as ResourceDictionary : null;

    /// <summary>Resources made at run time (LabelPill's styles), merged so a theme resource in them resolves wherever they are used.</summary>
    public static void Merge(ResourceDictionary dictionary) => Resources.MergedDictionaries.Add(dictionary);

    private static string Key(ResourceTheme theme) => theme switch
    {
        ResourceTheme.Dark => "Default",
        ResourceTheme.Light => "Light",
        _ => "HighContrast",
    };
}
