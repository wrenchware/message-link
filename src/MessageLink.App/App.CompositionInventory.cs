#if DEBUG
using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;

namespace MessageLink.App;

// The window's container as it is built, for the composition fixture (tests\MessageLink.ContractTests\CompositionFixtureChecks.cs): started with
// --composition-inventory=<file> in an isolated data root, a development build builds its services exactly as any launch of that mode does, resolves every
// registration in turn and writes what each resolved to, then ends before the link begins, a notification registers or a window is made. The window itself
// (MainWindow) is not made: its constructor puts the tray icon on the screen. It is written as its registered type; the container's ValidateOnBuild has
// already checked what it is made from. Types are written by name alone (a nested type with the type it is in), so moving a type to another namespace
// changes nothing here.
public partial class App
{
    private const string InventoryArgument = "--composition-inventory=";

    private static string? CompositionInventoryFile =>
        Environment.GetCommandLineArgs().FirstOrDefault(argument => argument.StartsWith(InventoryArgument, StringComparison.Ordinal)) is { } found
            ? found[InventoryArgument.Length..] : null;

    /// <summary>
    /// An inventory asked for anywhere but an isolated data root, or written anywhere but the temporary folder: Program.Main ends such a launch first thing,
    /// before it could reach a running copy through the instance key (which would bring the real window forward) or touch any folder.
    /// </summary>
    internal static bool CompositionInventoryRefused() =>
        CompositionInventoryFile is { } file && (!AppPaths.IsIsolated || AppPaths.IsRealData(AppPaths.DataRoot) || file.Length == 0
            || !Path.GetFullPath(file).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase));

    // Writes the inventory and ends the run; false when this launch did not ask for one.
    private bool WriteCompositionInventory(ServiceCollection collection, IServiceProvider provider)
    {
        if (CompositionInventoryFile is not { Length: > 0 } file) return false;
        if (CompositionInventoryRefused()) throw new InvalidOperationException("The composition inventory needs an isolated data root and a file in the temporary folder.");
        var lines = new List<string>();
        foreach (var service in collection.Select(descriptor => descriptor.ServiceType).Where(type => !type.IsGenericTypeDefinition).Distinct().OrderBy(Name, StringComparer.Ordinal))
        {
            var descriptors = collection.Where(descriptor => descriptor.ServiceType == service).ToList();
            string resolved;
            if (descriptors.Any(descriptor => typeof(Microsoft.UI.Xaml.Window).IsAssignableFrom(descriptor.ImplementationType ?? descriptor.ServiceType)))
                resolved = string.Join(" | ", descriptors.Select(descriptor => Name(descriptor.ImplementationType ?? descriptor.ServiceType) + " (window, not made)"));
            else
            {
                try { resolved = string.Join(" | ", provider.GetServices(service).Select(instance => instance is null ? "null" : Name(instance.GetType()))); }
                catch (Exception failure) { resolved = "! " + failure.GetType().Name; }
            }
            lines.Add($"{Name(service)} = {resolved}");
        }
        var temporary = file + ".tmp";
        File.WriteAllLines(temporary, lines);
        File.Move(temporary, file, overwrite: true);
        AppLog.Write($"composition inventory services={lines.Count}");
        // As a run ends: the marker says it ended well, and Exit returns from Application.Start in Program.Main, which removes a sample's folder.
        Program.EndRun();
        Exit();
        return true;
    }

    private static string Name(Type type)
    {
        var name = type.IsGenericType ? type.Name[..type.Name.IndexOf('`')] + "<" + string.Join(", ", type.GetGenericArguments().Select(Name)) + ">" : type.Name;
        return type.IsNested && !type.IsGenericParameter && type.DeclaringType is { } outer ? Name(outer) + "." + name : name;
    }
}
#endif
