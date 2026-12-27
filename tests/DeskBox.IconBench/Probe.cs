using DeskBox.Controls.WidgetContents;
using DeskBox.Services;
using DeskBox.Models;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using System.Text.Json;

namespace DeskBox;

public partial class App
{
    private async Task MeasureIconsAsync()
    {
        var path = Environment.GetEnvironmentVariable("DESKBOX_ICON_BENCH")!;
        var log = Path.Combine(DeskBoxDataPathService.Current.RootPath, "metrics.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        UnhandledException += (_, e) => { File.AppendAllText(log, e.Exception.ToString()); Environment.Exit(2); };
        try
        {
            UiDispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            DeskBox.Platform.UiDispatch.MarkReady(UiDispatcherQueue);
            WidgetSegmentedLayoutHelper.Initialize(UiDispatcherQueue);
            Services = ServiceRegistry.CreateContainer();
            SettingsService = Services.SettingsService;
            var settings = SettingsService.Settings;
            settings.FileStacksEnabled = Environment.GetEnvironmentVariable("BENCH_STACKS") == "1";
            settings.HideShortcutArrowOverlay = true;
            settings.FileWidgetFolderOpenBehavior = "Embedded";
            var config = new WidgetConfig { MappedFolderPath = path, SortMode = WidgetSortMode.Name, Width = 490, Height = 412 };
            if (Path.GetFileName(path).StartsWith("managed", StringComparison.Ordinal))
            {
                settings.DefaultManagedStorageRootPath = Path.GetDirectoryName(path)!;
                config.FollowsDefaultStoragePath = true;
                config.ManagedFolderName = Path.GetFileName(path);
                config.SortMode = WidgetSortMode.Manual;
            }
            settings.Widgets.Add(config);
            var window = new Window();
            window.Closed += (_,_) => File.AppendAllText(log+".closed", "closed");
            window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-9000,-9000,560,490));
            var host = new Grid();
            window.Content = host;
            window.AppWindow.Show(false);
            await Task.Delay(200);
            var sw = Stopwatch.StartNew();
            var vm = new WidgetViewModel(config, Services.FileService, Services.OrganizerService, SettingsService,
                Services.LocalizationService, UiDispatcherQueue);
            var surface = new FileSurfaceContent(vm, Services.FileService, SettingsService, Services.LocalizationService);
            host.Children.Add(surface);
            surface.OnWindowVisibilityChanged(true);
            var view = (GridView)surface.FindName("ItemsGrid");
            using var process = Process.GetCurrentProcess();
            long WorkerMemory()
            {
                long total = 0;
                foreach (var worker in Process.GetProcessesByName("DeskBox.ThumbnailProxy"))
                {
                    using (worker)
                    {
                        try
                        {
                            if (string.Equals(worker.MainModule?.FileName, Path.Combine(AppContext.BaseDirectory,
                                "DeskBox.ThumbnailProxy.exe"), StringComparison.OrdinalIgnoreCase))
                                total += worker.PrivateMemorySize64;
                        }
                        catch (Exception) { /* exited */ }
                    }
                }
                return total >> 20;
            }
            async Task Measure(string phase, Func<Task> operation, int offset = 0)
            {
                long list = -1, first = -1, usable = -1, full = -1;
                if (phase != "open") sw.Restart();
                await operation();
                long model = sw.ElapsedMilliseconds;
                int n = Math.Min(20,vm.RenderedItems.Count-offset);
                if (n <= 0) throw new InvalidOperationException($"Empty {phase} {offset} {vm.RenderedItems.Count}");
                var done = new TaskCompletionSource();
                int ready = 0, exact = 0;
                void Frame(object? _, object e)
                {
                    if (view.ContainerFromIndex(offset) is not FrameworkElement { ActualWidth: >0 } element) return;
                    var top = element.TransformToVisual(view).TransformPoint(default).Y;
                    if (top > view.ActualHeight || top < -element.ActualHeight) return;
                    long ms = sw.ElapsedMilliseconds;
                    if (list < 0) list = ms;
                    ready = exact = 0;
                    for (int i=offset; i<offset+n && i<vm.RenderedItems.Count; i++)
                    {
                        var item = vm.RenderedItems[i];
                        if (item is WidgetStackItem stack)
                        {
                            var preview = stack.Members.Take(4).ToArray();
                            if (preview.Length != 0 && preview.All(m => m.Icon is { PixelWidth: > 0 }))
                            {
                                ready++;
                                if (!preview.Any(m => m.IsProvisionalIcon)) exact++;
                            }
                        }
                        else if (item.Icon is { PixelWidth: > 0 })
                        {
                            ready++;
                            if (!item.IsProvisionalIcon) exact++;
                        }
                    }
                    if (ready > 0 && first < 0) first = ms;
                    if (ready*10 >= n*9 && usable < 0) usable = ms;
                    if (exact == n) { full = ms; done.TrySetResult(); }
                }
                CompositionTarget.Rendering += Frame;
                try { await Task.WhenAny(done.Task, Task.Delay(12000)); }
                finally { CompositionTarget.Rendering -= Frame; }
                process.Refresh();
                File.AppendAllText(log, JsonSerializer.Serialize(new { phase, count=vm.Items.Count,
                    rendered=vm.RenderedItems.Count, offset, n, model, list, first, usable, full, ready, exact,
                    icons=vm.Items.Count(i=>i.Icon!=null), privateMB=process.PrivateMemorySize64>>20,
                    wsMB=process.WorkingSet64>>20, peakMB=process.PeakWorkingSet64>>20,
                    workerMB=WorkerMemory(), cpuMs=(int)process.TotalProcessorTime.TotalMilliseconds })+"\n");
            }
            await Measure("open", async () => { await surface.InitializeAsync(); surface.OnWindowRevealCompleted(); });
            await Task.Delay(200);
            if (vm.RenderedItems.FirstOrDefault(i=>i.IsFolder) is { } folder)
            {
                await Measure("enter", async ()=>{ if (!await vm.NavigateIntoFolderAsync(folder)) throw new Exception("enter"); });
                await Measure("back", async ()=>{ if (!await vm.NavigateUpAsync()) throw new Exception("back"); });
            }
            if (settings.FileStacksEnabled)
            {
                await Task.Delay(500);
                await Measure("stack", () => Task.CompletedTask);
            }
            else if (vm.Items.Count>=1000 && Environment.GetEnvironmentVariable("BENCH_WALK") == "1")
            {
                for (int i = 0; i < vm.Items.Count; i += 20)
                {
                    int start = i;
                    await Measure("page", async () =>
                    {
                        vm.EnsureItemRendered(vm.Items[Math.Min(start + 19, vm.Items.Count - 1)]);
                        await Task.Yield();
                        view.ScrollIntoView(vm.Items[start], ScrollIntoViewAlignment.Leading);
                    }, start);
                }
                await Measure("top", () => { view.ScrollIntoView(vm.Items[0], ScrollIntoViewAlignment.Leading); return Task.CompletedTask; });
            }
            else if (vm.Items.Count>=1000)
            {
                int index=vm.Items.Count-40;
                await Measure("jump", async ()=>{
                    var item=vm.Items[index];
                    vm.EnsureItemRendered(item);
                    await Task.Yield();
                    view.ScrollIntoView(item, ScrollIntoViewAlignment.Leading);
                }, index);
                await Task.Delay(1000);
                await Measure("top", ()=>{ view.ScrollIntoView(vm.Items[0], ScrollIntoViewAlignment.Leading); return Task.CompletedTask; });
            }
            if (Environment.GetEnvironmentVariable("BENCH_IDLE") == "1")
            {
                await Task.Delay(34000);
                await Measure("idle", () => Task.CompletedTask);
            }
            await Task.Delay(200);
            GC.KeepAlive(window);
            surface.Dispose();
            Environment.Exit(0);
        }
        catch (Exception ex) { File.AppendAllText(log,ex.ToString()); Environment.Exit(1); }
    }
}
