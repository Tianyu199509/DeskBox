using System.Diagnostics;
using System.Text.Json.Nodes;

namespace DeskBox.Services;

/// <summary>Per-instance elapsed times. Six fixed buckets, no sampling thread or retained payloads.</summary>
internal sealed class WidgetPerformanceMonitor
{
    internal static bool Requested(string? message) =>
        !string.IsNullOrWhiteSpace(message) && new[] { "卡顿","很卡","卡死","资源占用","CPU","内存","耗电","性能",
            "计时器","重建","掉帧","很慢","performance","slow","memory","laggy","rebuild","battery","high usage" }
            .Any(word => message.Contains(word,StringComparison.OrdinalIgnoreCase));

    internal enum Work { Script, Tick, Build, Patch }

    private struct Bucket
    {
        public long End;
        public int Calls, Failures, Ticks, Builds, Patches;
        public double ScriptMs, PeakMs, BuildMs, PatchMs, TickMs;
    }

    private readonly Bucket[] _windows = new Bucket[6];
    private readonly long _start = Environment.TickCount64;
    private readonly Lock _sync = new();

    internal void Record(Work kind, long start, bool failed = false) =>
        Observe(kind, Stopwatch.GetElapsedTime(start).TotalMilliseconds, failed, Environment.TickCount64 - _start);

    internal void Observe(Work kind, double ms, bool failed, long elapsed)
    {
        lock (_sync)
        {
            long epoch = elapsed / 5000;
            ref Bucket b = ref _windows[epoch % _windows.Length];
            long end = (epoch + 1) * 5000;
            if (end != b.End) b = new Bucket { End = end };
            switch (kind)
            {
                case Work.Build: b.Builds++; b.BuildMs += ms; break;
                case Work.Patch: b.Patches++; b.PatchMs += ms; break;
                default:
                    b.Calls++;
                    if (failed) b.Failures++;
                    if (kind == Work.Tick) { b.Ticks++; b.TickMs += ms; }
                    b.ScriptMs += ms;
                    b.PeakMs = Math.Max(ms,b.PeakMs);
                    break;
            }
        }
    }

    internal JsonObject Snapshot(int requestedMs, int effectiveMs, bool trial, bool includeHost = false, long? at = null)
    {
        long elapsed = at ?? Environment.TickCount64 - _start;
        long from = Math.Max(0,(elapsed / 5000 - 5) * 5000);
        long duration = elapsed - from;
        Bucket total = default;
        lock (_sync)
        {
            foreach (Bucket b in _windows)
            {
                if (b.End <= from) continue;
                total.Calls += b.Calls;
                total.Failures += b.Failures;
                total.Ticks += b.Ticks;
                total.Builds += b.Builds;
                total.Patches += b.Patches;
                total.ScriptMs += b.ScriptMs;
                total.PeakMs = Math.Max(total.PeakMs,b.PeakMs);
                total.BuildMs += b.BuildMs;
                total.PatchMs += b.PatchMs;
                total.TickMs += b.TickMs;
            }
        }
        var issues = new JsonArray();
        if (requestedMs is > 0 and < 1000)
            Issue(issues,"timer_clamped","Use tickIntervalMs >= 1000. Prefer event handlers for input and data changes.");
        if (total.Failures > 0)
            Issue(issues,"script_failure","Inspect runtimeTrace and handle errors before retrying.");
        if (total.PeakMs >= 100)
            Issue(issues,"slow_script","Check expensive handlers. Bound loops and cache invariant calculations.");
        if (!trial && duration >= 5000)
        {
            if (total.Calls >= 3 && total.ScriptMs > duration * 0.15)
                Issue(issues,"script_load","Reduce repeated handler work, batch state writes and prefer computed values.");
            if (total.Builds >= 5 && total.Builds * 1000 >= duration)
                Issue(issues,"rebuild_rate","Keep element IDs stable. Update bound values instead of replacing the tree.");
            if (total.Ticks >= 3 && effectiveMs > 0 && total.TickMs / total.Ticks >= effectiveMs * 0.1)
                Issue(issues,"tick_load","Increase tickIntervalMs or move work to an event.");
        }
        var report = new JsonObject
        {
            ["scope"] = trial ? "isolated replay, timers simulated" : "widget, elapsed time not CPU",
            ["windowMs"] = duration, ["scriptCalls"] = total.Calls, ["scriptFailures"] = total.Failures,
            ["scriptMs"] = Math.Round(total.ScriptMs,2), ["peakScriptMs"] = Math.Round(total.PeakMs,2),
            ["ticks"] = total.Ticks, ["tickMs"] = Math.Round(total.TickMs,2),
            ["requestedTickMs"] = requestedMs, ["effectiveTickMs"] = trial ? null : effectiveMs,
            ["fullBuilds"] = total.Builds, ["buildMs"] = Math.Round(total.BuildMs,2),
            ["patches"] = total.Patches, ["patchMs"] = Math.Round(total.PatchMs,2),
            ["issues"] = issues
        };
        if (includeHost && !trial) report["hostProcess"] = ReadHost();
        return report;
    }

    private static void Issue(JsonArray issues, string code, string fix) =>
        issues.Add((JsonNode)new JsonObject { ["code"] = "performance." + code, ["suggestion"] = fix });

    // Sample the shared process only when explicitly inspecting live widgets. Never assign it to a widget.
    private static readonly HostTrend Host = new();
    private static JsonObject? ReadHost()
    {
        try
        {
            lock (Host)
            {
                using var process = Process.GetCurrentProcess();
                return Host.Sample(Environment.TickCount64, process.TotalProcessorTime.TotalMilliseconds,
                    process.PrivateMemorySize64, process.WorkingSet64, Environment.ProcessorCount);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    internal sealed class HostTrend
    {
        private long? _last;
        private double _cpu;
        private long _private;
        private int _growth;
        private double? _percent;
        private long? _delta;
        private long _interval;

        internal JsonObject Sample(long at, double cpuMs, long privateBytes, long workingSet, int cores)
        {
            if (_last is long last && at-last > 120000)
            {
                _last = null;
                _growth = 0;
                _delta = null;
                _percent = null;
                _interval = 0;
            }
            if (_last is null || at - _last >= 5000)
            {
                if (_last is long then)
                {
                    _interval = at - then;
                    _percent = Math.Round(Math.Clamp((cpuMs-_cpu)*100 / _interval / Math.Max(1,cores),0,100),2);
                    _delta = privateBytes - _private;
                    _growth = _delta >= 4 * 1024 * 1024 ? _growth + 1 : 0;
                }
                _last = at;
                _cpu = cpuMs;
                _private = privateBytes;
            }
            var issues = new JsonArray();
            if (_growth >= 2) Issue(issues,"host_growth","Host private bytes rose across samples. Compare idle baselines and collection counts. This alone cannot establish a leak.");
            if (_percent >= 20) Issue(issues,"host_cpu","Inspect hot scripts and rebuild rates across widgets before attributing host CPU.");
            return new JsonObject
            {
                ["scope"]="whole DeskBox process. Query again after 5-120s for deltas.",
                ["intervalMs"]=_interval, ["cpuPercent"]=_percent, ["privateDeltaBytes"]=_delta,
                ["privateBytes"]=privateBytes, ["workingSetBytes"]=workingSet, ["issues"]=issues
            };
        }
    }
}
