using System.IO.Compression;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DeskBox.Contracts;
using DeskBox.Features.Interaction;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Services.Distribution;
using DeskBox.Services.ShellIntegration;

namespace DeskBox.Tests;

public sealed class ShellContextMenuAndSparseMsixTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "DeskBox.Tests.ShellMenu",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static ShellMenuStrings CreateSampleStrings() =>
        new(
            RootSendToDeskBox: "Send to DeskBox",
            RootBackground: "DeskBox Widgets",
            MoreWidgets: "More widgets…",
            CreateWidgetAndImport: "New managed widget & import",
            MapFolderAsWidget: "Map folder as desktop widget",
            OrganizeDesktopNow: "Organize desktop now",
            CreateManagedWidget: "New managed widget here",
            ToggleAllWidgets: "Show / hide all widgets",
            MapCurrentFolderAsWidget: "Map current folder as widget",
            OpenSettings: "Open DeskBox Settings");

    [Theory]
    [InlineData("Partial")]
    [InlineData("Unknown")]
    public async Task IncompleteImportsAreRetainedAndNeverReplayedAsABatch(string outcomeName)
    {
        var outcome = Enum.Parse<ShellCommandResult>(outcomeName);
        string dir = Directory.CreateDirectory(Path.Combine(_tempRoot, "incomplete", ShellContextMenuConstants.PendingImportsSubdirectoryName)).FullName;
        var command = new ShellContextMenuCommandEnvelope(1, "send_to_widget", "target", ["one", "two"])
            { RequestId = Guid.NewGuid() };
        string json = JsonSerializer.Serialize(command, ShellContextMenuJsonContext.Default.ShellContextMenuCommandEnvelope);
        await File.WriteAllTextAsync(Path.Combine(dir, "first.json"), json);
        int calls = 0;
        await using var server = new ShellContextMenuCommandServer("test", (_, _) =>
        {
            calls++;
            return Task.FromResult(outcome);
        });
        Assert.Equal(0, await server.DrainPendingQueueDirectoriesAsync([dir]));
        await File.WriteAllTextAsync(Path.Combine(dir, "duplicate.json"), json);
        Assert.Equal(0, await server.DrainPendingQueueDirectoriesAsync([dir]));
        Assert.Equal(1, calls);
        Assert.Equal(2, Directory.GetFiles(dir, "*.processing." + outcomeName).Length);
    }

    [Fact]
    public async Task OnlyUnstartedTransientImportRetriesOnce()
    {
        string dir = Directory.CreateDirectory(Path.Combine(_tempRoot, "retry", ShellContextMenuConstants.PendingImportsSubdirectoryName)).FullName;
        var command = new ShellContextMenuCommandEnvelope(1, "send_to_widget", "target", ["one"])
            { RequestId = Guid.NewGuid() };
        await File.WriteAllTextAsync(Path.Combine(dir, "work.json"),
            JsonSerializer.Serialize(command, ShellContextMenuJsonContext.Default.ShellContextMenuCommandEnvelope));
        int calls = 0;
        await using var server = new ShellContextMenuCommandServer("test", (_, _) =>
            Task.FromResult(++calls == 1 ? ShellCommandResult.NotStartedTransient : ShellCommandResult.Completed));
        Assert.Equal(1, await server.DrainPendingQueueDirectoriesAsync([dir]));
        Assert.Equal(2, calls);
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public async Task DrainLeavesFilesOutsideTheShellQueueUntouched()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_tempRoot, "other"));
        string file = Path.Combine(dir.FullName, "work.json");
        const string payload = """{"schemaVersion":1,"action":"organize_desktop","paths":[]}""";
        await File.WriteAllTextAsync(file, payload);
        int calls = 0;
        await using var server = new ShellContextMenuCommandServer("test", (_, _) =>
        {
            calls++;
            return Task.CompletedTask;
        });
        Assert.Equal(0, await server.DrainPendingQueueDirectoriesAsync([dir.FullName]));
        Assert.Equal(0, calls);
        Assert.Equal(payload, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public void ShellImportCompletionMatchesTheRequestedSourceSet()
    {
        string a = Path.Combine(_tempRoot, "a");
        string b = Path.Combine(_tempRoot, "b");
        string other = Path.Combine(_tempRoot, "other");
        Assert.Equal(ShellCommandResult.Completed, WidgetManager.ClassifyShellImport([a, b], [b, a, a]));
        Assert.Equal(ShellCommandResult.Rejected, WidgetManager.ClassifyShellImport([a, b], []));
        Assert.Equal(ShellCommandResult.Partial, WidgetManager.ClassifyShellImport([a, b], [a]));
        Assert.Equal(ShellCommandResult.Partial, WidgetManager.ClassifyShellImport([a, b], [a, other]));
    }

    [Fact]
    public void StateWriter_WritesAtomically_DeduplicatesIdenticalSnapshots_AndSupportsForceRefresh()
    {
        string statePath = Path.Combine(_tempRoot, "state", ShellContextMenuConstants.StateFileName);
        bool enabled = true;
        string mruId = "w-2";

        var writer = new ShellContextMenuStateWriter(
            () => new ShellMenuStateDocument(
                SchemaVersion: 1,
                Channel: "Direct",
                Enabled: enabled,
                InstanceScope: "ProdTest",
                PipeName: "DeskBox_Shell_Ipc_ProdTest_S1",
                ActivationEventName: "DeskBox_Activate_Event_ProdTest",
                PendingImportsDir: Path.Combine(_tempRoot, "pending-shell-imports"),
                ExePath: @"C:\Program Files\DeskBox\DeskBox.exe",
                MruWidgetId: mruId,
                Widgets:
                [
                    new ShellMenuWidgetEntry("w-1", "Inbox"),
                    new ShellMenuWidgetEntry("w-2", "Projects"),
                ],
                Strings: CreateSampleStrings()),
            () => [statePath]);

        Assert.True(writer.WriteSnapshot());
        Assert.True(File.Exists(statePath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(statePath)!, "*.tmp"));

        // Identical snapshot skips redundant disk I/O unless forced.
        Assert.False(writer.WriteSnapshot());
        Assert.True(writer.WriteSnapshot(force: true));

        // Flipping enabled writes immediately so Explorer's <0.5ms GetState hides the root verb.
        enabled = false;
        Assert.True(writer.WriteSnapshot());

        byte[] raw = File.ReadAllBytes(statePath);
        ShellMenuStateDocument? parsed = JsonSerializer.Deserialize(
            raw,
            ShellContextMenuJsonContext.Default.ShellMenuStateDocument);
        Assert.NotNull(parsed);
        Assert.False(parsed!.Enabled);
        Assert.Equal("w-2", parsed.MruWidgetId);
        Assert.Equal(2, parsed.Widgets.Length);
    }

    [Fact]
    public void BuildLocalizedStrings_SelectsDynamicSingleVerbForVisibilityAndNeutralVerbWhenExited()
    {
        ShellMenuStrings visibleStrings = ShellContextMenuStateWriter.BuildLocalizedStrings(
            static key => key,
            widgetsCurrentlyVisible: true);
        Assert.Equal("ShellMenu.Background.HideWidgets", visibleStrings.ToggleAllWidgets);

        ShellMenuStrings hiddenStrings = ShellContextMenuStateWriter.BuildLocalizedStrings(
            static key => key,
            widgetsCurrentlyVisible: false);
        Assert.Equal("ShellMenu.Background.ShowWidgets", hiddenStrings.ToggleAllWidgets);

        ShellMenuStrings exitedStrings = ShellContextMenuStateWriter.BuildLocalizedStrings(
            static key => key,
            widgetsCurrentlyVisible: null);
        Assert.Equal("ShellMenu.Background.ToggleAllWidgets", exitedStrings.ToggleAllWidgets);
    }

    [Fact]
    public async Task CommandServer_ReceivesNamedPipeEnvelopeAndReturnsAck()
    {
        string pipeName = $"DeskBox_Shell_TestPipe_{Guid.NewGuid():N}";
        var received = new TaskCompletionSource<ShellContextMenuCommandEnvelope>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        int calls = 0;
        await using var server = new ShellContextMenuCommandServer(
            pipeName,
            (envelope, _) =>
            {
                Interlocked.Increment(ref calls);
                received.TrySetResult(envelope);
                return Task.CompletedTask;
            });
        server.Start();

        using var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);

        var outbound = new ShellContextMenuCommandEnvelope(
            SchemaVersion: 1,
            Action: ShellContextMenuConstants.ActionSendToWidget,
            TargetWidgetId: "widget-alpha",
            Paths: [@"C:\Users\Demo\Desktop\report.pdf", @"C:\Users\Demo\Desktop\notes.txt"])
        { RequestId = Guid.NewGuid() };
        string jsonLine = JsonSerializer.Serialize(
            outbound,
            ShellContextMenuJsonContext.Default.ShellContextMenuCommandEnvelope) + "\n";
        byte[] payloadBytes = Encoding.UTF8.GetBytes(jsonLine);

        await client.WriteAsync(payloadBytes);
        await client.FlushAsync();

        byte[] ackBuffer = new byte[16];
        int ackRead = await client.ReadAsync(ackBuffer);
        string ackText = Encoding.ASCII.GetString(ackBuffer, 0, ackRead);
        Assert.Equal("ok\n", ackText);

        ShellContextMenuCommandEnvelope delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ShellContextMenuConstants.ActionSendToWidget, delivered.Action);
        Assert.Equal("widget-alpha", delivered.TargetWidgetId);
        Assert.Equal(2, delivered.Paths?.Length);
        // The extension's durable fallback carries the same ID if the ACK
        // was lost after the server accepted the command.
        string pendingDir = Directory.CreateDirectory(Path.Combine(_tempRoot, ShellContextMenuConstants.PendingImportsSubdirectoryName)).FullName;
        await File.WriteAllTextAsync(Path.Combine(pendingDir, "retry.json"), jsonLine);
        Assert.Equal(0, await server.DrainPendingQueueDirectoriesAsync([pendingDir]));
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Empty(Directory.GetFiles(pendingDir, "*.json"));
    }

    [Fact]
    public async Task FullCommandQueueDeclinesAckAndLaterProcessesDurableFallbackOnce()
    {
        string pipe = $"DeskBox_Queue_{Guid.NewGuid():N}";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actions = new List<string>();
        await using var server = new ShellContextMenuCommandServer(pipe, async (envelope, ct) =>
        {
            actions.Add(envelope.Action);
            if (envelope.Action == "hold")
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
        });
        server.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        async Task<(bool Accepted, string Json)> Send(string action)
        {
            var command = new ShellContextMenuCommandEnvelope(1, action, null, []) { RequestId = Guid.NewGuid() };
            string json = JsonSerializer.Serialize(command, ShellContextMenuJsonContext.Default.ShellContextMenuCommandEnvelope);
            using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(deadline.Token);
            await client.WriteAsync(Encoding.UTF8.GetBytes(json + "\n"), deadline.Token);
            using var response = new StreamReader(client);
            return (await response.ReadLineAsync(deadline.Token) == "ok", json);
        }
        try
        {
            Assert.True((await Send("hold")).Accepted);
            await entered.Task.WaitAsync(deadline.Token);
            for (int i = 0; i < 64; i++) Assert.True((await Send($"item-{i}")).Accepted);
            var fallback = await Send("overflow");
            Assert.False(fallback.Accepted);
            string pendingDir = Directory.CreateDirectory(Path.Combine(_tempRoot, ShellContextMenuConstants.PendingImportsSubdirectoryName)).FullName;
            await File.WriteAllTextAsync(Path.Combine(pendingDir, "overflow.json"), fallback.Json, deadline.Token);
            release.SetResult();
            Assert.Equal(1, await server.DrainPendingQueueDirectoriesAsync([pendingDir], deadline.Token));
            Assert.Equal(new[] { "hold" }.Concat(Enumerable.Range(0, 64).Select(i => $"item-{i}")).Append("overflow"), actions);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task CommandServer_DrainsColdStartQueueInCreationOrderAndDeletesProcessedAndCorruptFiles()
    {
        string queueDir = Path.Combine(_tempRoot, ShellContextMenuConstants.PendingImportsSubdirectoryName);
        Directory.CreateDirectory(queueDir);

        string firstFile = Path.Combine(queueDir, "01_first.json");
        string corruptFile = Path.Combine(queueDir, "02_corrupt.json");
        string secondFile = Path.Combine(queueDir, "03_second.json");

        DateTime baseUtc = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        await File.WriteAllTextAsync(
            firstFile,
            """{"schemaVersion":1,"action":"organize_desktop","targetWidgetId":null,"paths":[]}""");
        File.SetCreationTimeUtc(firstFile, baseUtc);

        await File.WriteAllTextAsync(corruptFile, "{invalid-json");
        File.SetCreationTimeUtc(corruptFile, baseUtc.AddSeconds(1));

        await File.WriteAllTextAsync(
            secondFile,
            """{"schemaVersion":1,"action":"send_to_widget","targetWidgetId":"w-9","paths":["D:\\a.txt"]}""");
        File.SetCreationTimeUtc(secondFile, baseUtc.AddSeconds(2));

        var actions = new List<string>();
        await using var server = new ShellContextMenuCommandServer(
            $"DeskBox_Shell_DrainTest_{Guid.NewGuid():N}",
            (envelope, _) =>
            {
                actions.Add($"{envelope.Action}:{envelope.TargetWidgetId ?? "-"}");
                return Task.CompletedTask;
            });

        int processed = await server.DrainPendingQueueDirectoriesAsync([queueDir]);
        Assert.Equal(2, processed);
        Assert.Equal(["organize_desktop:-", "send_to_widget:w-9"], actions);
        Assert.Empty(Directory.GetFiles(queueDir, "*.json"));
    }

    [Fact]
    public async Task CommandServer_DrainDeletesOnlyStaleTempOrphans()
    {
        string queueDir = Path.Combine(_tempRoot, ShellContextMenuConstants.PendingImportsSubdirectoryName);
        Directory.CreateDirectory(queueDir);

        string freshTemp = Path.Combine(queueDir, "fresh.tmp");
        string staleTemp = Path.Combine(queueDir, "stale.tmp");
        await File.WriteAllTextAsync(freshTemp, """{"schemaVersion":1,"action":"send_to_widget"}""");
        await File.WriteAllTextAsync(staleTemp, """{"schemaVersion":1,"action":"send_to_widget"}""");
        File.SetLastWriteTimeUtc(freshTemp, DateTime.UtcNow.AddMinutes(-1));
        File.SetLastWriteTimeUtc(staleTemp, DateTime.UtcNow.AddMinutes(-11));

        await using var server = new ShellContextMenuCommandServer(
            $"DeskBox_Shell_DrainTest_{Guid.NewGuid():N}",
            (_, _) => Task.CompletedTask);

        // No *.json to drain: the orphan sweep must still run for an otherwise empty queue.
        Assert.Equal(0, await server.DrainPendingQueueDirectoriesAsync([queueDir]));
        Assert.False(File.Exists(staleTemp));
        Assert.True(File.Exists(freshTemp));
    }

    [Fact]
    public void CommandGate_RefusesEverythingWhenDisabled_AndOnlyFileCommandsWhenElevatedAboveShell()
    {
        string[] fileCommands =
        [
            ShellContextMenuConstants.ActionSendToWidget,
            ShellContextMenuConstants.ActionMoreWidgets,
            ShellContextMenuConstants.ActionCreateWidgetAndImport,
            ShellContextMenuConstants.ActionMapFolders,
        ];
        string[] uiCommands =
        [
            ShellContextMenuConstants.ActionOrganizeDesktop,
            ShellContextMenuConstants.ActionCreateManagedWidget,
            ShellContextMenuConstants.ActionToggleWidgets,
            ShellContextMenuConstants.ActionOpenSettings,
        ];

        // 1. The feature switch refuses every action, open_settings included.
        foreach (string action in fileCommands.Concat(uiCommands))
        {
            Assert.True(ShellContextMenuCommandGate.ShouldReject(
                action, shellContextMenuEnabled: false, elevatedAboveShell: false, out string reason));
            Assert.Equal(ShellContextMenuCommandGate.ReasonSettingDisabled, reason);
        }

        // 2. A host at the shell's integrity refuses nothing.
        foreach (string action in fileCommands.Concat(uiCommands))
        {
            Assert.False(ShellContextMenuCommandGate.ShouldReject(
                action, shellContextMenuEnabled: true, elevatedAboveShell: false, out _));
        }

        // 3. Elevated above the shell: exactly the file-moving set is refused.
        foreach (string action in fileCommands)
        {
            Assert.True(ShellContextMenuCommandGate.ShouldReject(
                action, shellContextMenuEnabled: true, elevatedAboveShell: true, out string reason));
            Assert.Equal(ShellContextMenuCommandGate.ReasonElevatedAboveShell, reason);
        }

        foreach (string action in uiCommands)
        {
            Assert.False(ShellContextMenuCommandGate.ShouldReject(
                action, shellContextMenuEnabled: true, elevatedAboveShell: true, out _));
        }
    }

    [Fact]
    public void StateDocument_SuppressFileOperationsRoundTrips_AndLegacyOrColdSnapshotsNeverSuppress()
    {
        var suppressed = new ShellMenuStateDocument(
            SchemaVersion: 1,
            Channel: "Direct",
            Enabled: true,
            InstanceScope: "ProdTest",
            PipeName: "DeskBox_Shell_Ipc_ProdTest_S1",
            ActivationEventName: "DeskBox_Activate_Event_ProdTest",
            PendingImportsDir: Path.Combine(_tempRoot, "pending-shell-imports"),
            ExePath: @"C:\Program Files\DeskBox\DeskBox.exe",
            MruWidgetId: null,
            Widgets: [],
            Strings: CreateSampleStrings(),
            SuppressFileOperations: true);

        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(
            suppressed,
            ShellContextMenuJsonContext.Default.ShellMenuStateDocument);
        string json = Encoding.UTF8.GetString(raw);
        Assert.Contains("\"suppressFileOperations\":true", json, StringComparison.Ordinal);

        ShellMenuStateDocument? parsed = JsonSerializer.Deserialize(
            raw,
            ShellContextMenuJsonContext.Default.ShellMenuStateDocument);
        Assert.NotNull(parsed);
        Assert.True(parsed!.SuppressFileOperations);

        // A state file written by a host that predates the field has no such member:
        // the extension must read that as "show".
        string legacyJson = json.Replace(",\"suppressFileOperations\":true", string.Empty, StringComparison.Ordinal);
        Assert.NotSame(json, legacyJson);
        ShellMenuStateDocument? legacy = JsonSerializer.Deserialize(
            Encoding.UTF8.GetBytes(legacyJson),
            ShellContextMenuJsonContext.Default.ShellMenuStateDocument);
        Assert.NotNull(legacy);
        Assert.False(legacy!.SuppressFileOperations);

        // Live snapshot of an elevated-above-shell host asks the menu to hide the file
        // commands; the cold snapshot never does, because the instance a menu click
        // launches next inherits explorer's integrity.
        Assert.True(ShellContextMenuCommandGate.ShouldSuppressFileOperations(
            useNeutralWhenExited: false, elevatedAboveShell: true));
        Assert.False(ShellContextMenuCommandGate.ShouldSuppressFileOperations(
            useNeutralWhenExited: true, elevatedAboveShell: true));
        Assert.False(ShellContextMenuCommandGate.ShouldSuppressFileOperations(
            useNeutralWhenExited: false, elevatedAboveShell: false));
    }

    [Fact]
    public void ElevatedAboveShell_IsNotTakenFromASnapshotMadeBeforeTheShellWasRunning()
    {
        var resolvedLevel = new StartupElevationAssessment(true, true, false, false, ExplorerTokenKnown: true);
        var resolvedAbove = new StartupElevationAssessment(true, false, true, false, ExplorerTokenKnown: true);
        var unresolved = new StartupElevationAssessment(true, false, true, false, ExplorerTokenKnown: false);

        // UAC-off desktop, DeskBox up before Explorer (logon autostart): the probe had no
        // shell to compare against and recorded "shell unelevated". That snapshot must not
        // drive the file-command gate or hide the menu items for the rest of the process.
        Assert.Equal(ShellIntegrityMismatch.AppAboveShell, unresolved.Mismatch);
        Assert.False(DragDropPermissionService.DecideAppAboveShell(unresolved));
        Assert.False(DragDropPermissionService.DecideAppAboveShell(resolvedLevel));
        Assert.True(DragDropPermissionService.DecideAppAboveShell(resolvedAbove));

        // The unresolved snapshot is re-probed on a fixed cadence; a resolved one never is.
        const long t0 = 100_000;
        Assert.True(DragDropPermissionService.ShouldReprobeUnknownExplorer(unresolved, t0, 0));
        Assert.False(DragDropPermissionService.ShouldReprobeUnknownExplorer(unresolved, t0 + 1, t0));
        Assert.True(DragDropPermissionService.ShouldReprobeUnknownExplorer(
            unresolved,
            t0 + DragDropPermissionService.UnknownExplorerReprobeIntervalMs,
            t0));
        Assert.False(DragDropPermissionService.ShouldReprobeUnknownExplorer(
            resolvedLevel,
            t0 + 10 * DragDropPermissionService.UnknownExplorerReprobeIntervalMs,
            0));
    }

    [Fact]
    public void ElevatedRejectionNotice_SpendsItsSingleShotOnlyWhenTheToastWasShown()
    {
        string source = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/App.ShellContextMenu.cs"));

        string notice = SectionOf(
            source,
            "private void ShowElevatedShellCommandRejectionNoticeOnce()",
            "private void CloseActiveShellMoreWidgetsWindow()");
        Assert.Contains("Interlocked.CompareExchange(ref _shellMenuElevatedRejectionNoticeShown, 1, 0) != 0", notice, StringComparison.Ordinal);
        Assert.Contains("if (!DesktopToastHudService.Shared.TryShow(", notice, StringComparison.Ordinal);
        Assert.Contains("Volatile.Write(ref _shellMenuElevatedRejectionNoticeShown, 0);", notice, StringComparison.Ordinal);

        // A first snapshot written while the shell was still missing is refreshed afterwards
        // (the snapshot builder is what re-probes the shell).
        string runtime = SectionOf(
            source,
            "private void StartShellContextMenuRuntime()",
            "private void ScheduleShellMenuStateRefreshWhileShellUnresolved()");
        Assert.True(
            runtime.IndexOf("ScheduleShellMenuStateRefreshWhileShellUnresolved();", StringComparison.Ordinal) >
            runtime.IndexOf("_shellMenuStateWriter.WriteSnapshot(force: true);", StringComparison.Ordinal),
            "the refresh must be scheduled after the first snapshot is written");
        string refresh = SectionOf(
            source,
            "private void ScheduleShellMenuStateRefreshWhileShellUnresolved()",
            "private void ShutdownShellContextMenuRuntime()");
        Assert.Contains("_shellMenuStateWriter?.WriteSnapshot();", refresh, StringComparison.Ordinal);
        Assert.Contains("IsShellElevationResolvedCached()", refresh, StringComparison.Ordinal);
        Assert.Contains("ShellMenuShellResolveMaxRefreshes", refresh, StringComparison.Ordinal);
    }

    private static string SectionOf(string source, string startMarker, string endMarker)
    {
        int start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"marker not found: {startMarker}");
        int end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"marker not found after start: {endMarker}");
        return source[start..end];
    }

    [Fact]
    public async Task SparsePackageRegistrar_EnforcesSignatureIdempotencyExpectedHResultsAndDisableRemoval()
    {
        string appDir = Path.Combine(_tempRoot, "app");
        Directory.CreateDirectory(appDir);
        string msixPath = Path.Combine(appDir, ShellContextMenuConstants.DirectSparseMsixFileName);
        string dllPath = Path.Combine(appDir, ShellContextMenuConstants.ShellExtensionDllFileName);

        CreateSyntheticMsixZip(msixPath, "1.6.3.0");
        await File.WriteAllBytesAsync(dllPath, [0x4D, 0x5A]);

        Assert.Equal(new Version(1, 6, 3, 0), DirectShellSparsePackageRegistrar.TryReadMsixIdentityVersion(msixPath));

        var directDistribution = new AppDistributionService(
            AppDistributionChannel.Direct,
            isPackaged: false,
            packageFullName: null);
        var backend = new FakeSparsePackageBackend();
        bool trustedSignature = false;

        var registrar = new DirectShellSparsePackageRegistrar(
            directDistribution,
            backend,
            _ => trustedSignature
                ? new OfficialPackageSignatureCheckResult(true, 0, "Tianyu Zhu", "D3DD483E2BBF4C05E8AF10F5FA7626CFD3DC3092", string.Empty)
                : new OfficialPackageSignatureCheckResult(false, unchecked((int)0x800B0100), null, null, "unsigned"),
            DirectShellSparsePackageRegistrar.TryReadMsixIdentityVersion);

        // 1. Unsigned payload skips cleanly without calling PackageManager.
        SparsePackageReconcileResult unsignedResult = await registrar.ReconcileAsync(enabled: true, appDir);
        Assert.Equal(SparsePackageReconcileStatus.UnsignedOrUntrustedPayload, unsignedResult.Status);
        Assert.Equal(0, backend.RegisterCalls);

        // 2. Trusted signature registers Sparse MSIX with trailing-slash ExternalLocationUri.
        trustedSignature = true;
        SparsePackageReconcileResult registered = await registrar.ReconcileAsync(enabled: true, appDir);
        Assert.Equal(SparsePackageReconcileStatus.RegisteredOrUpdated, registered.Status);
        Assert.Equal(1, backend.RegisterCalls);

        // 3. Matching version + external location skips redundant registration.
        backend.Packages =
        [
            new RegisteredSparsePackageInfo(
                "TianyuZhu.DeskBox.Shell_1.6.3.0_x64__abcdef",
                new Version(1, 6, 3, 0),
                appDir)
        ];
        SparsePackageReconcileResult upToDate = await registrar.ReconcileAsync(enabled: true, appDir);
        Assert.Equal(SparsePackageReconcileStatus.AlreadyUpToDate, upToDate.Status);
        Assert.Equal(1, backend.RegisterCalls);

        // 4. Version bump triggers in-place update registration.
        CreateSyntheticMsixZip(msixPath, "1.6.4.0");
        SparsePackageReconcileResult updated = await registrar.ReconcileAsync(enabled: true, appDir);
        Assert.Equal(SparsePackageReconcileStatus.RegisteredOrUpdated, updated.Status);
        Assert.Equal(2, backend.RegisterCalls);

        // 5. Sideloading policy block (0x80073CFF) is treated as expected non-fatal environment skip.
        backend.Packages = [];
        backend.NextRegisterOutcome = new SparseDeploymentOutcome(false, unchecked((int)0x80073CFF), "Sideloading blocked");
        SparsePackageReconcileResult policyBlocked = await registrar.ReconcileAsync(enabled: true, appDir);
        Assert.Equal(SparsePackageReconcileStatus.DeploymentSkippedExpectedEnvironmentError, policyBlocked.Status);

        // 6. Disabling toggle unregisters existing Sparse package.
        backend.Packages =
        [
            new RegisteredSparsePackageInfo(
                "TianyuZhu.DeskBox.Shell_1.6.4.0_x64__abcdef",
                new Version(1, 6, 4, 0),
                appDir)
        ];
        SparsePackageReconcileResult disabled = await registrar.ReconcileAsync(enabled: false, appDir);
        Assert.Equal(SparsePackageReconcileStatus.DisabledRemoved, disabled.Status);
        Assert.Equal(["TianyuZhu.DeskBox.Shell_1.6.4.0_x64__abcdef"], backend.RemovedPackageFullNames);
    }

    [Fact]
    public void PackageIdentityIsolation_NeverConfusesDirectSparsePackageWithMicrosoftStoreEdition()
    {
        var sparseIdentityService = new AppDistributionService(
            AppDistributionChannel.Direct,
            isPackaged: true,
            packageFullName: "TianyuZhu.DeskBox.Shell_1.6.3.0_x64__8wekyb3d8bbwe");
        Assert.True(sparseIdentityService.IsPackaged);
        Assert.False(sparseIdentityService.IsStorePackageIdentity);
        Assert.False(sparseIdentityService.IsMicrosoftStore);
        Assert.IsType<AppUpdateService>(AppUpdateServiceFactory.Create(sparseIdentityService));
        Assert.IsType<DirectStartupService>(StartupServiceFactory.Create(sparseIdentityService));

        var storeIdentityService = new AppDistributionService(
            AppDistributionChannel.Direct,
            isPackaged: true,
            packageFullName: "D1FC332A.DeskBoxWidgets_1.6.3.0_x64__k9x1234567890");
        Assert.True(storeIdentityService.IsStorePackageIdentity);
        Assert.IsType<StoreAppUpdateService>(AppUpdateServiceFactory.Create(storeIdentityService));
        Assert.IsType<StoreStartupService>(StartupServiceFactory.Create(storeIdentityService));

        // ChannelCoexistenceService and DeskBox.Uninstall.iss only treat D1FC332A.DeskBoxWidgets as Store.
        Assert.Equal("D1FC332A.DeskBoxWidgets", ChannelCoexistenceService.StorePackageIdentityName);
        string uninstallIss = File.ReadAllText(TestPaths.FromRepository("installer/DeskBox.Uninstall.iss"));
        Assert.Contains("DeskBoxStorePackageIdentityName = 'D1FC332A.DeskBoxWidgets';", uninstallIss, StringComparison.Ordinal);
        Assert.Contains("DeskBoxDirectShellSparsePackageIdentityName = 'TianyuZhu.DeskBox.Shell';", uninstallIss, StringComparison.Ordinal);
        Assert.Contains("RemoveDirectShellSparsePackage;", uninstallIss, StringComparison.Ordinal);
        Assert.Contains("CleanupDirectShellContextMenuState;", uninstallIss, StringComparison.Ordinal);
    }

    [Fact]
    public void DualRootClsidsAndManifestContracts_AreAlignedAcrossRustDirectSparseAndStoreManifests()
    {
        string rustExt = File.ReadAllText(TestPaths.FromRepository("native/deskbox-shell-ext/src/win_ext.rs"));
        string sparseTemplate = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/ShellExtension/SparseAppxManifest.template.xml"));
        string storeManifest = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Package.appxmanifest"));

        // 4 distinct CLSIDs (2 Direct + 2 Store)
        string[] allClsids =
        [
            ShellContextMenuConstants.DirectItemMenuClsid,
            ShellContextMenuConstants.DirectBackgroundMenuClsid,
            ShellContextMenuConstants.StoreItemMenuClsid,
            ShellContextMenuConstants.StoreBackgroundMenuClsid,
        ];
        Assert.Equal(4, allClsids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (string clsid in allClsids)
        {
            Assert.Contains("0x" + clsid.Replace('-', '_'), rustExt, StringComparison.OrdinalIgnoreCase);
        }

        // Direct Sparse template uses Direct CLSIDs, AllowExternalContent, disabled VFS/registry write virtualization, and ThumbnailProxy host (never DeskBox.exe!)
        var sparseDoc = XDocument.Parse(sparseTemplate);
        Assert.NotNull(sparseDoc.Root);
        XNamespace foundationNs = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
        XNamespace desktop6Ns = "http://schemas.microsoft.com/appx/manifest/desktop/windows10/6";
        string? ignorable = sparseDoc.Root!.Attribute("IgnorableNamespaces")?.Value;
        Assert.NotNull(ignorable);
        Assert.Contains("desktop6", ignorable!.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        XElement? sparseProps = sparseDoc.Root.Element(foundationNs + "Properties");
        Assert.NotNull(sparseProps);
        Assert.Equal("disabled", sparseProps!.Element(desktop6Ns + "FileSystemWriteVirtualization")?.Value);
        Assert.Equal("disabled", sparseProps.Element(desktop6Ns + "RegistryWriteVirtualization")?.Value);

        Assert.Contains(ShellContextMenuConstants.DirectItemMenuClsid, sparseTemplate, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ShellContextMenuConstants.DirectBackgroundMenuClsid, sparseTemplate, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ShellContextMenuConstants.StoreItemMenuClsid, sparseTemplate, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ShellContextMenuConstants.StoreBackgroundMenuClsid, sparseTemplate, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Name=\"TianyuZhu.DeskBox.Shell\"", sparseTemplate, StringComparison.Ordinal);
        Assert.Contains("Publisher=\"CN=Tianyu Zhu, O=Tianyu Zhu, L=Wuhan, S=Hubei, C=CN\"", sparseTemplate, StringComparison.Ordinal);
        Assert.Contains("<uap10:AllowExternalContent>true</uap10:AllowExternalContent>", sparseTemplate, StringComparison.Ordinal);
        Assert.Contains("Executable=\"DeskBox.ThumbnailProxy.exe\"", sparseTemplate, StringComparison.Ordinal);
        Assert.Contains("AppListEntry=\"none\"", sparseTemplate, StringComparison.Ordinal);
        Assert.DoesNotContain("DeskBox.exe", sparseTemplate, StringComparison.OrdinalIgnoreCase);

        // Rust wakeup uses deskbox://shell-queue and never calls synchronous FlushFileBuffers on pipes
        Assert.Contains(ShellContextMenuConstants.ShellQueueProtocolUri, rustExt, StringComparison.Ordinal);
        Assert.DoesNotContain("deskbox://wakeup", rustExt, StringComparison.Ordinal);
        string rustExtNonCommentLines = string.Join(
            '\n',
            rustExt.Split('\n').Where(static line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Assert.DoesNotContain("FlushFileBuffers(", rustExtNonCommentLines, StringComparison.Ordinal);

        // Store Package.appxmanifest uses Store CLSIDs and preserves Store Identity & PublisherDisplayName
        var storeDoc = XDocument.Parse(storeManifest);
        Assert.NotNull(storeDoc.Root);
        Assert.Contains(ShellContextMenuConstants.StoreItemMenuClsid, storeManifest, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ShellContextMenuConstants.StoreBackgroundMenuClsid, storeManifest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ShellContextMenuConstants.DirectItemMenuClsid, storeManifest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ShellContextMenuConstants.DirectBackgroundMenuClsid, storeManifest, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Name=\"D1FC332A.DeskBoxWidgets\"", storeManifest, StringComparison.Ordinal);
        Assert.Contains("Publisher=\"CN=3B75AA4A-2433-4F71-9CC1-B644B26F474A\"", storeManifest, StringComparison.Ordinal);
        Assert.Contains("<PublisherDisplayName>朱天雨</PublisherDisplayName>", storeManifest, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InteractionSettingsToggle_PersistsEnableShellContextMenuThroughSliceAndDisk()
    {
        string settingsDir = Path.Combine(_tempRoot, "settings");
        var settings = new SettingsService(settingsDir);
        var coordinator = new InteractionSettingsCoordinator(settings);
        var editor = new InteractionSettingsViewModel(coordinator, static key => key);

        Assert.True(editor.ShellContextMenuEnabled);
        Assert.True(settings.Settings.Core.EnableShellContextMenu);

        editor.ShellContextMenuEnabled = false;
        Assert.False(settings.Settings.Core.EnableShellContextMenu);
        await settings.SaveAsync();

        var reloaded = new SettingsService(settingsDir);
        await reloaded.LoadAsync();
        var reloadedEditor = new InteractionSettingsViewModel(
            new InteractionSettingsCoordinator(reloaded),
            static key => key);
        Assert.False(reloaded.Settings.Core.EnableShellContextMenu);
        Assert.False(reloadedEditor.ShellContextMenuEnabled);
    }

    [Fact]
    public void StoreRootIsolation_ExcludesLocalAppDataDeskBoxFromStateWriterAndPendingQueuePaths()
    {
        string storeRoot = Path.Combine(_tempRoot, "profile", ".deskbox");
        string localAppData = Path.Combine(_tempRoot, "LocalAppData");
        string localDeskBoxState = Path.GetFullPath(
            Path.Combine(localAppData, "DeskBox", ShellContextMenuConstants.StateFileName));
        string localDeskBoxQueue = Path.GetFullPath(
            Path.Combine(localAppData, "DeskBox", ShellContextMenuConstants.PendingImportsSubdirectoryName));

        // Store root must NEVER write or drain %LOCALAPPDATA%\DeskBox (prevents MSIX VFS fall-through
        // from polluting or deleting a co-installed Direct edition's state/queue).
        IReadOnlyList<string> storeStatePaths = ShellContextMenuStateWriter.ResolveDefaultStateFilePathsCore(
            rootPath: storeRoot,
            defaultProductionRootPath: storeRoot,
            isDevelopmentRoot: false,
            isMicrosoftStoreRoot: true,
            localAppDataOverride: localAppData);
        Assert.Single(storeStatePaths);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(storeRoot, ShellContextMenuConstants.StateFileName)),
            storeStatePaths[0],
            ignoreCase: true);
        Assert.DoesNotContain(localDeskBoxState, storeStatePaths, StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string> storeQueueDirs = ShellContextMenuCommandServer.ResolvePendingQueueDirectoriesCore(
            rootPath: storeRoot,
            defaultProductionRootPath: storeRoot,
            isDevelopmentRoot: false,
            isMicrosoftStoreRoot: true,
            localAppDataOverride: localAppData);
        Assert.Single(storeQueueDirs);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(storeRoot, ShellContextMenuConstants.PendingImportsSubdirectoryName)),
            storeQueueDirs[0],
            ignoreCase: true);
        Assert.DoesNotContain(localDeskBoxQueue, storeQueueDirs, StringComparer.OrdinalIgnoreCase);

        // Direct production root still includes %LOCALAPPDATA%\DeskBox for cold-start unredirected sync.
        string customDirectRoot = Path.Combine(_tempRoot, "DirectCustomRoot");
        string defaultDirectRoot = Path.Combine(localAppData, "DeskBox");
        IReadOnlyList<string> directStatePaths = ShellContextMenuStateWriter.ResolveDefaultStateFilePathsCore(
            rootPath: customDirectRoot,
            defaultProductionRootPath: defaultDirectRoot,
            isDevelopmentRoot: false,
            isMicrosoftStoreRoot: false,
            localAppDataOverride: localAppData);
        Assert.Contains(localDeskBoxState, directStatePaths, StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string> directQueueDirs = ShellContextMenuCommandServer.ResolvePendingQueueDirectoriesCore(
            rootPath: customDirectRoot,
            defaultProductionRootPath: defaultDirectRoot,
            isDevelopmentRoot: false,
            isMicrosoftStoreRoot: false,
            localAppDataOverride: localAppData);
        Assert.Contains(localDeskBoxQueue, directQueueDirs, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CrossAdminSparseUninstall_EnumeratesFindUsersAndCleansUpPerUserWhenRemoveForAllUsersFails()
    {
        const string fullName = "TianyuZhu.DeskBox.Shell_1.6.3.0_x64__abcdef";
        const string packageName = ShellContextMenuConstants.DirectSparsePackageIdentityName;

        var fakeUninstall = new FakeSparsePackageUninstallBackend
        {
            AllUsersResult = false,
            AssociatedUserSids = ["S-1-5-21-1000-1001", "S-1-5-21-1000-1002"],
        };

        await DirectShellSparsePackageRegistrar.RemoveOwnedPackageWithCrossAdminFallbackAsync(
            fakeUninstall,
            fullName,
            packageName,
            removeForAllUsers: true,
            CancellationToken.None);

        Assert.Equal([fullName], fakeUninstall.AllUsersCalls);
        Assert.Equal(
            [
                $"{packageName}|S-1-5-21-1000-1001",
                $"{packageName}|S-1-5-21-1000-1002",
            ],
            fakeUninstall.CleanupForUserCalls);
        Assert.Equal([fullName], fakeUninstall.CurrentUserCalls);

        // When RemoveForAllUsers succeeds directly, per-user fallback is skipped.
        var cleanAllUsers = new FakeSparsePackageUninstallBackend
        {
            AllUsersResult = true,
            AssociatedUserSids = ["S-1-5-21-1000-1001"],
        };
        await DirectShellSparsePackageRegistrar.RemoveOwnedPackageWithCrossAdminFallbackAsync(
            cleanAllUsers,
            fullName,
            packageName,
            removeForAllUsers: true,
            CancellationToken.None);
        Assert.Equal([fullName], cleanAllUsers.AllUsersCalls);
        Assert.Empty(cleanAllUsers.CleanupForUserCalls);
        Assert.Empty(cleanAllUsers.CurrentUserCalls);
    }

    private static void CreateSyntheticMsixZip(string msixPath, string fourPartVersion)
    {
        if (File.Exists(msixPath))
        {
            File.Delete(msixPath);
        }

        using ZipArchive archive = ZipFile.Open(msixPath, ZipArchiveMode.Create);
        ZipArchiveEntry manifestEntry = archive.CreateEntry("AppxManifest.xml");
        using var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Identity Name="TianyuZhu.DeskBox.Shell" Publisher="CN=Tianyu Zhu, O=Tianyu Zhu, L=Wuhan, S=Hubei, C=CN" Version="{fourPartVersion}" ProcessorArchitecture="x64" />
            </Package>
            """);
    }

    private sealed class FakeSparsePackageBackend : IDirectSparsePackageBackend
    {
        public IReadOnlyList<RegisteredSparsePackageInfo> Packages { get; set; } = [];
        public SparseDeploymentOutcome NextRegisterOutcome { get; set; } = new(true, 0, null);
        public int RegisterCalls { get; private set; }
        public List<string> RemovedPackageFullNames { get; } = [];

        public IReadOnlyList<RegisteredSparsePackageInfo> FindCurrentUserPackages(string packageIdentityName) =>
            Packages;

        public Task<SparseDeploymentOutcome> RegisterSparsePackageAsync(
            Uri msixFileUri,
            Uri externalLocationUri,
            CancellationToken cancellationToken)
        {
            RegisterCalls++;
            return Task.FromResult(NextRegisterOutcome);
        }

        public Task<SparseDeploymentOutcome> RemovePackageAsync(
            string packageFullName,
            CancellationToken cancellationToken)
        {
            RemovedPackageFullNames.Add(packageFullName);
            return Task.FromResult(new SparseDeploymentOutcome(true, 0, null));
        }
    }

    private sealed class FakeSparsePackageUninstallBackend
        : DirectShellSparsePackageRegistrar.ISparsePackageUninstallBackend
    {
        public bool AllUsersResult { get; set; }
        public IReadOnlyList<string> AssociatedUserSids { get; set; } = [];
        public List<string> AllUsersCalls { get; } = [];
        public List<string> CleanupForUserCalls { get; } = [];
        public List<string> CurrentUserCalls { get; } = [];

        public Task<bool> TryRemovePackageAllUsersAsync(string packageFullName, CancellationToken cancellationToken)
        {
            AllUsersCalls.Add(packageFullName);
            return Task.FromResult(AllUsersResult);
        }

        public IReadOnlyList<string> FindPackageUserSids(string packageFullName) =>
            AssociatedUserSids;

        public Task<bool> TryCleanupPackageForUserAsync(
            string packageName,
            string userSecurityId,
            CancellationToken cancellationToken)
        {
            CleanupForUserCalls.Add($"{packageName}|{userSecurityId}");
            return Task.FromResult(true);
        }

        public Task<bool> TryRemovePackageCurrentUserAsync(string packageFullName, CancellationToken cancellationToken)
        {
            CurrentUserCalls.Add(packageFullName);
            return Task.FromResult(true);
        }
    }
}
