using System.Diagnostics;
using System.Runtime.InteropServices;
using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class LaunchEnvironmentTests
{
    private const string Broken = "%PATHEXT%;.RB;.RBW;.RB;.RBW;.RB;.RBW";
    private const string Expanded = ".COM;.EXE;.BAT;.CMD;.VBS;.VBE;.JS;.JSE;.WSF;.WSH;.MSC;.RB;.RBW";
    private static Dictionary<string, string> Fixture() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["SystemRoot"] = @"C:\Windows",
        ["USERPROFILE"] = @"C:\Users\例",
        ["Path"] = @"C:\Windows\system32;D:\工具 目录",
        ["PathExt"] = Expanded,
        ["PYTHONPATH"] = @"D:\自定义",
        ["LITERAL"] = "%NOT_EXPANDED%=x"
    };

    [Fact]
    public void Issue739_UsesNativeValuesVerbatimAndIsolatesEachChild()
    {
        var source = Fixture();
        var snapshot = new LaunchEnvironment(source, 1);
        source["PATHEXT"] = Broken;
        var start = new ProcessStartInfo { UseShellExecute = false };
        start.Environment["PATHEXT"] = Broken;
        start.Environment["ELECTRON_RUN_AS_NODE"] = "1";
        start.Environment["__COMPAT_LAYER"] = "RUNASADMIN";
        start.Environment["DESKBOX_PRIVATE"] = "1";
        snapshot.Apply(start);
        Assert.Equal(Expanded, start.Environment["PATHEXT"]);
        Assert.Equal(@"D:\自定义", start.Environment["PYTHONPATH"]);
        Assert.Equal(snapshot.Variables.Count, start.Environment.Count);
        Assert.False(start.Environment.ContainsKey("ELECTRON_RUN_AS_NODE"));
        Assert.False(start.Environment.ContainsKey("__COMPAT_LAYER"));
        Assert.False(start.Environment.ContainsKey("DESKBOX_PRIVATE"));
        Assert.Equal("%NOT_EXPANDED%=x", start.Environment["LITERAL"]);
        start.Environment["PATHEXT"] = "changed";
        Assert.Equal(Expanded, snapshot.Variables["pathext"]);
        Assert.EndsWith("\0\0", snapshot.UnicodeBlock, StringComparison.Ordinal);
        Assert.Contains("PathExt=" + Expanded + "\0", snapshot.UnicodeBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("changed", snapshot.UnicodeBlock, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refresh_CoalescesInvalidationsAndNeverPublishesStaleRead()
    {
        int reads = 0;
        using var entered = new ManualResetEventSlim();
        using var unblock = new ManualResetEventSlim();
        var cache = new LaunchEnvironmentCache(() =>
        {
            var data = Fixture();
            int attempt = Interlocked.Increment(ref reads);
            if (attempt == 1)
            {
                data["PATHEXT"] = Broken;
                entered.Set();
                unblock.Wait(TimeSpan.FromSeconds(5));
            }
            return data;
        }, () => throw new Exception(), _ => { }, debounceMs: 10);
        var consumers = Enumerable.Range(0, 24).Select(_ => cache.GetAsync()).ToArray();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
            for (int i = 0; i < 10; i++) cache.Invalidate();
        }
        finally { unblock.Set(); }
        var snapshots = await Task.WhenAll(consumers);
        Assert.Equal(2, reads);
        Assert.All(snapshots, value => Assert.Same(snapshots[0], value));
        Assert.Equal(Expanded, snapshots[0].Variables["PATHEXT"]);
        Assert.Equal(1, snapshots[0].Version);
        cache.Invalidate();
        Assert.Same(snapshots[0], await cache.GetAsync());
    }

    [Fact]
    public async Task Refresh_PreservesLastGoodThenAcceptsDeletionsAndNewValues()
    {
        int read = 0;
        var logs = new List<string>();
        var cache = new LaunchEnvironmentCache(() =>
        {
            var data = Fixture();
            switch (++read)
            {
                case 2: throw new IOException("DO_NOT_LOG");
                case 3: data.Remove("USERPROFILE"); break;
                case 4: data.Remove("PYTHONPATH"); data["PathExt"] += ";.NEW"; break;
            }
            return data;
        }, () => throw new Exception(), logs.Add, debounceMs: 1);
        var first = await cache.GetAsync();
        cache.Invalidate();
        Assert.Same(first, await cache.GetAsync());
        cache.Invalidate();
        Assert.Same(first, await cache.GetAsync());
        cache.Invalidate();
        var next = await cache.GetAsync();
        Assert.Equal(2, next.Version);
        Assert.False(next.Variables.ContainsKey("PYTHONPATH"));
        Assert.Equal(Expanded + ";.NEW", next.Variables["PATHEXT"]);
        Assert.DoesNotContain(logs, s => s.Contains("DO_NOT_LOG") || s.Contains(Expanded));
    }

    [Fact]
    public async Task ColdStart_ReadFailureCanRecoverWithoutBroadcast()
    {
        int calls = 0;
        var cache = new LaunchEnvironmentCache(
            () => ++calls == 1 ? throw new IOException() : Fixture(),
            () => new LaunchEnvironment(Fixture(), 0), _ => { }, retryMs: 0);
        Assert.Equal(0, (await cache.GetAsync()).Version);
        Assert.Equal(1, (await cache.GetAsync()).Version);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ColdStart_TimesOutWithoutCancellingReaderAndRecovers()
    {
        using var release = new ManualResetEventSlim();
        var cache = new LaunchEnvironmentCache(() =>
        {
            release.Wait(TimeSpan.FromSeconds(5));
            return Fixture();
        }, () => new LaunchEnvironment(Fixture(), 0), _ => { }, waitMs: 25);
        var read = cache.EnsureStarted();
        try { Assert.Equal(0, (await cache.GetAsync()).Version); }
        finally { release.Set(); }
        await read;
        Assert.Equal(1, (await cache.GetAsync()).Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowsNativeReadAndRealShellChild_IgnoreBrokenParentAndPreserveArguments(bool shortcut)
    {
        string? old = Environment.GetEnvironmentVariable("PATHEXT");
        string marker = "DESKBOX_TEST_" + Guid.NewGuid().ToString("N");
        string dir = Directory.CreateTempSubdirectory("DeskBox 环境 ").FullName;
        try
        {
            string expected = WindowsUserEnvironment.Read()["PATHEXT"];
            string source = Path.Combine(dir, "probe.cs");
            string exe = Path.Combine(dir, "probe.exe");
            string output = Path.Combine(dir, "result.txt");
            await File.WriteAllTextAsync(source, """
                using System;
                using System.IO;
                public class Probe {
                    public static void Main(string[] args) {
                        File.WriteAllLines(args[0] + ".tmp", new [] {
                            Environment.GetEnvironmentVariable("PATHEXT"),
                            Environment.GetEnvironmentVariable(args[1]) ?? "absent",
                            Environment.CurrentDirectory, args[2]
                        });
                        File.Move(args[0] + ".tmp", args[0]);
                    }
                }
                """);
            string compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "Microsoft.NET", "Framework", "v4.0.30319", "csc.exe");
            var compile = new ProcessStartInfo(compiler) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "/nologo", "/target:winexe", "/out:" + exe, source })
                compile.ArgumentList.Add(arg);
            using var build = Process.Start(compile)!;
            await build.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0, build.ExitCode);
            Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "DeskBox.ThumbnailProxy.exe")));
            Environment.SetEnvironmentVariable("PATHEXT", Broken);
            Environment.SetEnvironmentVariable(marker, "parent-only");
            Assert.Equal(expected, WindowsUserEnvironment.Read()["PATHEXT"]);

            string target = exe;
            if (shortcut)
            {
                target = Path.Combine(dir, "测试.lnk");
                var link = new ShortcutInfo(exe, "test", string.Empty, dir, string.Empty, 0);
                Assert.True(ShortcutNativeBackend.WriteShortcut(target, link).Success);
            }
            var info = new ElevatedLaunchNativeMethods.ShellExecuteInfo
            {
                Size = (uint)Marshal.SizeOf<ElevatedLaunchNativeMethods.ShellExecuteInfo>(),
                FileName = target, Directory = dir, Show = 1, Mask = 0x100,
                Parameters = $"\"{output}\" {marker} \"中文 = spaces\""
            };
            Assert.True(IsolatedShellLaunch.Execute(ref info, out int error), $"Shell error {error}");
            Assert.True(SpinWait.SpinUntil(() => File.Exists(output), TimeSpan.FromSeconds(10)));
            string[] lines = await File.ReadAllLinesAsync(output);
            Assert.Equal(expected, lines[0]);
            Assert.Equal("absent", lines[1]);
            Assert.Equal(dir, lines[2], ignoreCase: true);
            Assert.Equal("中文 = spaces", lines[3]);
            Assert.Equal(Broken, Environment.GetEnvironmentVariable("PATHEXT"));
            Assert.Equal("parent-only", Environment.GetEnvironmentVariable(marker));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATHEXT", old);
            Environment.SetEnvironmentVariable(marker, null);
            // A Shell dispatch can return just before the child's image is unmapped.
            for (int i = 0; ; i++)
            {
                try { Directory.Delete(dir, true); break; }
                catch (Exception ex) when (i < 30 && ex is IOException or UnauthorizedAccessException)
                { await Task.Delay(50); }
            }
        }
    }
}
