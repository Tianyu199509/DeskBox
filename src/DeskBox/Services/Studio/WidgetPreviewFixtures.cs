using System.Text.Json.Nodes;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Deterministic in-memory values for detached trials. No subscription, device reads or credentials.</summary>
internal sealed class WidgetPreviewFixtures
{
    internal CustomWidgetSystemMetricsSnapshot? SystemMetrics { get; private set; }
    internal CustomWidgetAiMonitorSnapshot? AiMonitor { get; }
    internal CustomWidgetStorageDrivesSnapshot? StorageDrives { get; }
    internal CustomWidgetWeatherSnapshot? Weather { get; }
    internal CustomWidgetMusicSnapshot? Music { get; private set; }
    internal CustomWidgetClipboardSnapshot? Clipboard { get; }
    internal CustomWidgetTodoSnapshot? Todo { get; }
    internal CustomWidgetDeviceStateSnapshot? DeviceState { get; }
    internal JsonArray Sources { get; } = [];
    internal int SampleInterval { get; }
    internal int Samples { get; private set; }

    internal WidgetPreviewFixtures(CustomWidgetManifest manifest, string culture, DateTimeOffset now)
    {
        foreach (var source in manifest.Sources)
        {
            string mode = "synthetic";
            switch (source.Type)
            {
                case "systemMetrics":
                    SystemMetrics = SystemMetricsCapabilityProvider.BuildStudioPreviewSystemMetricsStandIn();
                    SampleInterval = CustomWidgetSystemMetricsSource.SamplingInterval(source.IntervalMs);
                    break;
                case "weather": Weather = WeatherCapabilityProvider.BuildPreviewWeather(culture, DateOnly.FromDateTime(now.DateTime)); break;
                case "storageDrives": StorageDrives = StorageDrivesCapabilityProvider.BuildStudioPreviewStorageDrivesStandIn(culture); break;
                case "aiMonitor": AiMonitor = AiMonitorCapabilityProvider.BuildStudioPreviewAiMonitorStandIn(culture); break;
                case "todo": Todo = TodoCapabilityProvider.BuildStudioPreviewTodoStandIn(culture); break;
                case "deviceState": DeviceState = new() { BrightnessSupported = true, AudioDeviceName = "Demo" }; break;
                case "clipboard": Clipboard = CustomWidgetClipboardSnapshot.FromText("Sample"); break;
                case "music":
                    Music = new(true, true, "playing", "Sample", "Demo", "", "", "", 30, 180, "0:30", "3:00", 17);
                    break;
                case "clock" or "countdown" or "pomodoro" or "calendar": continue;
                default: mode = "isolated_no_live_data"; break;
            }
            var item = new JsonObject { ["type"]=source.Type, ["mode"]=mode };
            if (source.Type=="systemMetrics")
            {
                item["sampleIntervalMs"]=SampleInterval;
                item["contract"]="ctx.env.sys flat values are display strings. cpu.percent, memory.percent and gpu.percent on that object are numbers. onSourceData is not a system metrics callback. Use live bindings or read the snapshot on a tick. Visual ticks may be faster than new samples.";
            }
            Sources.Add((JsonNode)item);
        }
    }

    internal void Advance(long ms)
    {
        if (SystemMetrics is { } initial && ms/SampleInterval > Samples)
        {
            Samples = (int)(ms/SampleInterval);
            double cpu = 30 + (Samples*17)%57;
            SystemMetrics = initial with
            {
                CpuPercent=cpu, CpuHistory=[..initial.CpuHistory.TakeLast(15),cpu],
                MemoryPercent=45+Samples%20, MemoryUsedGb=Math.Round((45+Samples%20)*initial.MemoryTotalGb/100,1),
                GpuPercent=15+Samples%30, NetDownText=$"{20+Samples%70} KB/s",
                UptimeMs=14_400_000+ms
            };
        }
        if (Music is { } song)
        {
            int position=(30+(int)(ms/1000))%song.DurationSeconds;
            Music=song with {PositionSeconds=position,PositionText=$"{position/60}:{position%60:00}",
                ProgressPercent=position*100/song.DurationSeconds};
        }
    }
}
