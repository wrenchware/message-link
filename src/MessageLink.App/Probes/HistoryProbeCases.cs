namespace MessageLink.App;

// Shared by the native runner and the windowless contracts, so a partial "window" run exercises every window case and
// cannot silently skip the restored-window one.
internal static class HistoryProbeCases
{
    public static IReadOnlyList<string> Select(IEnumerable<string> available, string? only = null)
    {
        var cases = available.ToHashSet(StringComparer.Ordinal);
        string[] selected = only switch
        {
            null => [.. cases.Order(StringComparer.Ordinal)],
            "window" => ["ExtraCaseHistoryWindowAsync", "ExtraCaseRestoredWindowsAsync"],
            "restore" => ["ExtraCaseRestoredWindowsAsync"],
            "history-window" => ["ExtraCaseHistoryWindowAsync"],
            "gif" => ["ExtraCaseGifLoopAsync"],
            "scheduled" => ["ExtraCaseScheduledSendAsync"],
            "short" => ["ExtraCaseShortHistoryAsync"],
            "drag" => ["ExtraCaseScrollBarDragAsync"],
            "switch" => ["ExtraCaseSwitchBenchmarkAsync"],
            _ => throw new ArgumentException("Unknown history extra-case selection.", nameof(only)),
        };
        // A missing registration must fail a partial run, not produce a misleading PASS with the check omitted.
        foreach (var name in selected)
            if (!cases.Contains(name)) throw new InvalidOperationException("The selected history probe case is missing: " + name);
        return selected;
    }
}
