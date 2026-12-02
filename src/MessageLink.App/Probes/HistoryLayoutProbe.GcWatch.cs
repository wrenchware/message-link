using System.Diagnostics.Tracing;

namespace MessageLink.App;

// Why the runtime collected during a step, and what filled the large-object heap: a step full of full collections with a
// small heap (the captioned photo send: 25 gen-2 in 12 s, 2.5 s paused, 12 MB) is large allocations running the LOH budget
// out, and the pause lands in the middle of what is being measured. Reads the runtime's own GC events in process: each
// collection's reason and generation, and the allocation ticks (one per ~100 KB) of large objects by type name. Type names
// only, never any content. Printed beside each PACE line when MESSAGELINK_PROBE_GC=1.
internal sealed partial class HistoryLayoutProbe
{
    private GcListener? gcListener;
    private void StartGcWatch()
    {
        if (gcListener is null && Environment.GetEnvironmentVariable("MESSAGELINK_PROBE_GC") == "1") gcListener = new GcListener();
    }
    private string GcStepSummary() => gcListener?.TakeSummary() ?? "";

    private sealed class GcListener : EventListener
    {
        private readonly object sync = new();
        private readonly Dictionary<string, int> reasons = [];
        private readonly Dictionary<string, long> large = [];

        protected override void OnEventSourceCreated(EventSource source)
        {
            // The runtime's provider, GC keyword (0x1), verbose for the allocation ticks.
            if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.PayloadNames is null || e.Payload is null) return;
            object? Get(string name) { var i = e.PayloadNames.IndexOf(name); return i >= 0 ? e.Payload[i] : null; }
            lock (sync)
            {
                if (e.EventName?.StartsWith("GCStart", StringComparison.Ordinal) == true)
                {
                    var key = $"{Reason(Convert.ToInt32(Get("Reason") ?? -1))}/g{Get("Depth")}";
                    reasons[key] = reasons.GetValueOrDefault(key) + 1;
                }
                else if (e.EventName?.StartsWith("GCAllocationTick", StringComparison.Ordinal) == true && Convert.ToInt32(Get("AllocationKind") ?? 0) == 1)
                {
                    var type = Get("TypeName") as string ?? "?";
                    large[type] = large.GetValueOrDefault(type) + Convert.ToInt64(Get("AllocationAmount64") ?? Get("AllocationAmount") ?? 0L);
                }
            }
        }

        public string TakeSummary()
        {
            lock (sync)
            {
                var text = $" gc_reasons {string.Join(",", reasons.OrderByDescending(r => r.Value).Select(r => $"{r.Key}:{r.Value}"))}" +
                    $" loh {string.Join(",", large.OrderByDescending(l => l.Value).Take(6).Select(l => $"{l.Key}:{l.Value / 1048576.0:0.#}MB"))}";
                reasons.Clear(); large.Clear();
                return text;
            }
        }

        // The runtime's GC reason codes (gc_reason in gcinterface.h).
        private static string Reason(int code) => code switch
        {
            0 => "alloc_soh", 1 => "induced", 2 => "low_memory", 3 => "empty", 4 => "alloc_loh", 5 => "oos_soh", 6 => "oos_loh",
            7 => "induced_noforce", 8 => "gcstress", 9 => "lowmemory_blocking", 10 => "induced_compacting", 11 => "lowmemory_host",
            12 => "pm_full_gc", 13 => "lowmemory_host_blocking", 14 => "bgc_tuning_soh", 15 => "bgc_tuning_loh", 16 => "bgc_stepping",
            17 => "induced_aggressive", _ => $"r{code}"
        };
    }
}
