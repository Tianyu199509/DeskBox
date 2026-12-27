using DeskBox.Controls;
using DeskBox.Helpers;
using System.Runtime.InteropServices;
using DeskBox.Controls.WidgetContents;
using DeskBox.Services.DragDrop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace DeskBox.Tests;

public sealed class NativeFileOleSessionTests
{
    private const string Lab = @"C:\qa\DeskBoxDragQA\CTrial-20261226-Shell-5DA19B";
    private const string Profile = Lab + @"\Profile";
    private const string Item = Lab + @"\Source\01-Desk-5DA19B.txt";
    [Theory]
    [InlineData("Move", true)]
    [InlineData("Copy", false)]
    [InlineData("FollowWindows", false)]
    [InlineData("", false)]
    [InlineData("move", false)]
    public void OptInOnlyForMove(string action, bool result)
    {
        Assert.Equal(result, FileDragTrial.Eligible(action, false, true, false, false, false, false, true));
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(287.9, 31.9, true)]
    [InlineData(-0.1, 8, false)]
    [InlineData(4, -0.5, false)]
    [InlineData(288, 1, false)]
    [InlineData(4, 32, false)]
    public void ABackgroundClickMustEndOnTheSameRow(double x, double y, bool remains) =>
        Assert.Equal(remains, FileDragTrial.StayedOnRow(new Point(x, y), 288, 32));

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    public void AdjacentNativeHitAreasNeitherOverlapNorDropAnEdgePixel(double scale)
    {
        const double start = -2.25, seam = 31.25, end = 62.5;
        int first = FileDragTrial.PixelBoundary(start, scale);
        int split = FileDragTrial.PixelBoundary(seam, scale);
        int last = FileDragTrial.PixelBoundary(end, scale);
        for (int x = first - 2; x <= last + 2; x++)
        {
            Assert.Equal(x / scale >= start && x / scale < seam, x >= first && x < split);
            Assert.Equal(x / scale >= seam && x / scale < end, x >= split && x < last);
        }
    }

    [Fact]
    public void ExplicitGateCoversEveryMask()
    {
        for (int i = 0; i < 128; i++)
        {
            bool Has(int bit) => (i & (1 << bit)) != 0;
            Assert.Equal(i == 0, FileDragTrial.Eligible("Move", Has(0), !Has(1), Has(2), Has(3), Has(4), Has(5), !Has(6)));
        }
    }

    [Theory]
    [InlineData(@"C:\Users\test\Desktop\01-Desk-5DA19B.txt")]
    [InlineData(Lab + @"\Source\01-Desk-AAAAAA.txt")]
    [InlineData(Lab + @"\Source\..\Other\01-Desk-5DA19B.txt")]
    [InlineData(Lab + @"\Source\Folder\01-Desk-5DA19B.txt")]
    [InlineData("01-Desk-5DA19B.txt")]
    [InlineData(@"\\server\share\01-Desk-5DA19B.txt")]
    [InlineData(@"\\?\C:\qa\DeskBoxDragQA\CTrial-20261226-Shell-5DA19B\Source\01-Desk-5DA19B.txt")]
    [InlineData("")]
    [InlineData(Item)]
    public void ForeignOrDuplicateMemberBlocksEntireTrial(string p) =>
        Assert.False(FileDragTrial.AllowedPaths(Profile, [Item, p]));

    [Fact]
    public void TrialAndSelectionAreScoped()
    {
        Assert.True(FileDragTrial.AllowedPaths(Profile, [Item, Lab + @"\Source\02-中文 空格-5DA19B.txt"]));
        Assert.True(FileDragTrial.AllowedPaths(Profile, [Lab + @"\Dest\Z-Folder-5DA19B"]));
        Assert.False(FileDragTrial.AllowedPaths(Profile, []));
        Assert.False(FileDragTrial.AllowedPaths(@"C:\Users\Test\AppData\Local\DeskBox", [Item]));
        Assert.False(FileDragTrial.AllowedPaths(Profile, [Item, Item.ToLowerInvariant()]));
    }

    [Fact]
    public void CancelTakesPrecedenceOverDropOnEveryButtonCombination()
    {
        for (uint keys = 0; keys < 128; keys++)
        {
            Assert.Equal(FileOleSource.Cancel, FileOleSource.Decide(true, keys, false));
            Assert.Equal(FileOleSource.Cancel, FileOleSource.Decide(false, keys, true));
            Assert.Equal((keys & 18) != 0 ? FileOleSource.Cancel : (keys & 1) != 0 ? 0 : FileOleSource.Drop,
                FileOleSource.Decide(false, keys, false));
        }
    }

    [Fact]
    public void ModifierChangesSurviveInFlight()
    {
        var s = new FileOleSource(default);
        Assert.Equal(0, s.QueryContinueDrag(0, 1));
        Assert.Equal(0, s.QueryContinueDrag(0, 9));
        Assert.Equal(0, s.QueryContinueDrag(0, 5));
        Assert.Equal(FileOleSource.Drop, s.QueryContinueDrag(0, 4));
        Assert.Equal((uint)1, s.FirstKeys);
        Assert.Equal((uint)4, s.LastKeys);
        Assert.Equal(4, s.Queries);
        Assert.False(s.Escaped);
    }

    [Fact]
    public void NoResurrectionAfterEscapeOrLifetimeCancellation()
    {
        using var cts = new CancellationTokenSource();
        var s = new FileOleSource(cts.Token);
        Assert.Equal(0, s.QueryContinueDrag(0, 1));
        Assert.Equal(FileOleSource.Cancel, s.QueryContinueDrag(1, 1));
        Assert.Equal(FileOleSource.Cancel, s.QueryContinueDrag(0, 0));
        var next = new FileOleSource(cts.Token);
        cts.Cancel();
        Assert.Equal(FileOleSource.Cancel, next.QueryContinueDrag(0, 1));
    }

    [Theory]
    [InlineData(FileOleSource.Cancel, 2u, false, DataPackageOperation.None)]
    [InlineData(FileOleSource.Drop, 2u, true, DataPackageOperation.None)]
    [InlineData(FileOleSource.Drop, 0u, false, DataPackageOperation.None)]
    [InlineData(FileOleSource.Drop, 1u, false, DataPackageOperation.Copy)]
    [InlineData(FileOleSource.Drop, 2u, false, DataPackageOperation.Move)]
    [InlineData(FileOleSource.Drop, 3u, false, DataPackageOperation.None)]
    [InlineData(-1, 1u, false, DataPackageOperation.None)]
    public void CancellationAndCompositeMasksAreNeverPositive(int hr, uint effect, bool esc, DataPackageOperation op)
    {
        var result = new FileOleOutcome(hr, effect, 0, esc);
        Assert.Equal(op, result.ReportedOperation);
    }

    [Theory]
    [InlineData(3, 3, 1, false)]
    [InlineData(-4, 0, 1, true)]
    [InlineData(0, 4, 1, true)]
    [InlineData(2, 1, 2, true)]
    [InlineData(1, 1, 2, false)]
    public void DragThresholdUsesPhysicalPixels(double x, double y, double scale, bool expected) =>
        Assert.Equal(expected, FileSurfaceContent.ReachedTrialThreshold(new Point(), new Point(x, y), scale, 4, 4));

    [Fact]
    public void SnapshotNotSharedAcrossGestures()
    {
        string[] names = [Item];
        var session = new NativeFileOleSession("a", "b", names);
        names[0] = "irrelevant";
        Assert.Equal(Item, Assert.Single(session.Paths));
        Assert.Null(NativeFileOleSession.Current);
        session.Claim("foreign");
        Assert.Null(session.ClaimedBy);
    }

    [Fact]
    public void PreviewNamesOnlyTheFrozenSelectionAndNeverIncludesTheParent()
    {
        Assert.Equal("01-Desk-5DA19B.txt", ShellFileDragImage.Caption([Item]));
        Assert.Equal("2  ·  09-中文 & 空格.txt", ShellFileDragImage.Caption([Lab + @"\Source\09-中文 & 空格.txt", Item]));
        Assert.Equal("", ShellFileDragImage.Caption([]));
        Assert.False(ShellFileDragImage.TryAttach(0, [Item], 1));
    }

    [Fact]
    public async Task TwoGuardedDragsPublishDistinctShellPicturesAndKeepTheFileDrop()
    {
        var task = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try
            {
                Marshal.ThrowExceptionForHR(Win32Helper.InitializeOleOnCurrentThread());
                try
                {
                    var root = Directory.CreateTempSubdirectory("DeskBox-DragImage-");
                    try
                    {
                        ShellDragImage a = GetImage(root.FullName, "01-A.txt", 1);
                        ShellDragImage b = GetImage(root.FullName, "10-B.txt", 1);
                        ShellDragImage scaled = GetImage(root.FullName, "09-中文 & 空格.txt", 1.5);
                        Assert.False(a.Pixels.AsSpan().SequenceEqual(b.Pixels));
                        Assert.Equal(32, a.Height);
                        Assert.Equal(48, scaled.Height);
                        Assert.InRange(scaled.OffsetX, 1, scaled.Width - 1);
                        // The Shell applies system drag translucency when serializing the image.
                        var pixels = MemoryMarshal.Cast<byte, uint>(scaled.Pixels);
                        var center = pixels[scaled.Width * scaled.Height / 2 + scaled.Width / 2];
                        Assert.Equal(0u, pixels[0] >> 24);
                        Assert.InRange(center >> 24, 128u, 255u);
                        int visible = 0, ink = 0;
                        for (int i = 0; i < pixels.Length; i++)
                        {
                            if (pixels[i] >> 24 < 128) continue;
                            visible++;
                            if (i % scaled.Width > 18 && (pixels[i] & 255) < 96) ink++;
                        }
                        Assert.True(visible * 10 > pixels.Length * 9);
                        Assert.True(ink > 20);
                    }
                    finally { root.Delete(); }
                }
                finally { OleDropTargetNativeMethods.OleUninitialize(); }
                task.SetResult();
            }
            catch (Exception ex) { task.SetException(ex); }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        await task.Task.WaitAsync(TimeSpan.FromSeconds(20));

        static ShellDragImage GetImage(string root, string name, double scale)
        {
            var file = Path.Combine(root, name);
            nint shell = 0, guard = 0;
            File.WriteAllText(file, name);
            try
            {
                shell = NativeShellFileDragProvider.CreateShellDataObject([file]);
                Assert.NotEqual(0, shell);
                guard = FileDragSourceGuardDataObject.CreateInterfacePointer(shell, effect => effect);
                Assert.True(ShellFileDragImage.TryAttach(guard, [file], scale));
                Assert.True(NativeShellFileDragProvider.HasFileDropFormat(guard));
                var format = new NativeFormatEtc
                {
                    ClipboardFormat = Win32Helper.GetRegisteredClipboardFormat(ShellDragImageBits.FormatId),
                    Aspect = 1, Index = -1, MediumType = 1
                };
                var data = new NativeOleDataObject(guard);
                Assert.Equal(0, data.GetData(ref format, out var medium));
                try
                {
                    int size = checked((int)OleDropTargetNativeMethods.GlobalSize(medium.Content));
                    Assert.InRange(size, 24, ShellDragImageBits.MaxPayloadBytes);
                    byte[] copy = new byte[size];
                    nint p = OleDropTargetNativeMethods.GlobalLock(medium.Content);
                    Assert.NotEqual(0, p);
                    try { Marshal.Copy(p, copy, 0, size); }
                    finally { OleDropTargetNativeMethods.GlobalUnlock(medium.Content); }
                    Assert.True(ShellDragImageBits.TryParse(copy, out var image));
                    return image;
                }
                finally { Win32Helper.ReleaseStorageMedium(ref medium); }
            }
            finally
            {
                FileDragSourceGuardDataObject.ReleaseInterfacePointer(guard);
                NativeShellFileDragProvider.ReleaseInterface(shell);
                File.Delete(file);
            }
        }
    }

    [Fact]
    public void ShellGuardReevaluatesAuthorityAndRetainsAllFilesAcrossTargets()
    {
        var dir = Directory.CreateTempSubdirectory("DeskBoxOle-");
        var a = Path.Combine(dir.FullName, "01.txt");
        var b = Path.Combine(dir.FullName, "02-中文 空格.txt");
        string[] paths = [a, b];
        nint shell = 0, guard = 0;
        try
        {
            File.WriteAllText(a, "first");
            File.WriteAllText(b, "second");
            shell = NativeShellFileDragProvider.CreateShellDataObject(paths, out string[] actual);
            Assert.Equal(paths, actual);
            Assert.NotEqual(0, shell);
            var trust = OutboundMoveTargetTrust.DesktopOrDeskBox;
            guard = FileDragSourceGuardDataObject.CreateInterfacePointer(shell,
                effect => TargetAwareDropEffectPolicy.ResolvePreferredDropEffect(effect, () => trust));
            var data = new NativeOleDataObject(guard);
            static NativeFormatEtc Format(string name) => new()
            {
                ClipboardFormat = Win32Helper.GetRegisteredClipboardFormat(name),
                Aspect = 1,
                Index = -1,
                MediumType = 1
            };
            static byte[] Read(NativeOleDataObject data, NativeFormatEtc format, int size)
            {
                Assert.Equal(0, data.QueryGetData(ref format));
                Assert.Equal(0, data.GetData(ref format, out var medium));
                try
                {
                    var ptr = OleDropTargetNativeMethods.GlobalLock(medium.Content);
                    Assert.NotEqual(0, ptr);
                    try
                    {
                        byte[] copy = new byte[size];
                        Marshal.Copy(ptr, copy, 0, size);
                        return copy;
                    }
                    finally { OleDropTargetNativeMethods.GlobalUnlock(medium.Content); }
                }
                finally { Win32Helper.ReleaseStorageMedium(ref medium); }
            }

            var nonce = Guid.NewGuid().ToByteArray();
            string marker = "DeskBox.FileDrag.Ole.v1";
            const string preferred = "Preferred DropEffect";
            Assert.Equal(0, NativeFileOleSession.Put(guard, preferred, BitConverter.GetBytes(2u)));
            Assert.Equal(0, NativeFileOleSession.Put(guard, marker, nonce));
            Assert.Contains(Format(marker).ClipboardFormat, data.EnumerateGetFormatIds());
            Assert.Equal(nonce, Read(data, Format(marker), nonce.Length));
            foreach (var (place, expected) in new[]
            {
                (OutboundMoveTargetTrust.Untrusted, 1u),
                (OutboundMoveTargetTrust.DesktopOrDeskBox, 2u),
                (OutboundMoveTargetTrust.ExplorerFolderWindow, 0u),
                (OutboundMoveTargetTrust.Untrusted, 1u),
                (OutboundMoveTargetTrust.DesktopOrDeskBox, 2u)
            })
            {
                trust = place;
                var pref = Format(preferred);
                var available = data.EnumerateGetFormatIds();
                Assert.Contains((ushort)15, available);
                Assert.Equal(expected != 0, available.Contains(pref.ClipboardFormat));
                Assert.Equal(expected != 0, data.QueryGetData(ref pref) == 0);
                if (expected > 0)
                    Assert.Equal(expected, BitConverter.ToUInt32(Read(data, pref, 4)));
                Assert.True(NativeShellFileDragProvider.HasFileDropFormat(guard));
            }
            foreach (string key in new[] { "Performed DropEffect", "Logical Performed DropEffect", "Paste Succeeded", "TargetCLSID" })
            {
                var format = Format(key);
                byte[] value = key == "TargetCLSID"
                    ? new Guid("645FF040-5081-101B-9F08-00AA002F954E").ToByteArray()
                    : BitConverter.GetBytes(2u);
                Assert.Equal(0, NativeFileOleSession.Put(guard, key, value));
                Assert.NotEqual(0, new NativeOleDataObject(shell).QueryGetData(ref format));
                Assert.NotEqual(0, data.QueryGetData(ref format));
            }
            Assert.Equal("first", File.ReadAllText(a));
            Assert.Equal("second", File.ReadAllText(b));
        }
        finally
        {
            FileDragSourceGuardDataObject.ReleaseInterfacePointer(guard);
            NativeShellFileDragProvider.ReleaseInterface(shell);
            File.Delete(a);
            File.Delete(b);
            dir.Delete();
        }
    }

    [Fact]
    public void DelayedAvailabilityMayOnlyResumeTheOriginalLivePress()
    {
        for (int state = 0; state < 128; state++)
        {
            bool Bit(int n) => (state & (1 << n)) != 0;
            Assert.Equal(state == 0, FileDragTrial.CanResume(
                41, Bit(0) ? 42 : 41, Bit(1) ? 0 : 120, Bit(2) ? 220 : 120,
                Lab, Bit(3) ? Lab + @"\Other" : Lab.ToUpperInvariant(),
                Bit(4), !Bit(5), Bit(6)));
        }
        Assert.False(FileDragTrial.CanResume(1, 1, 0, 0, Lab, Lab, false, true, false));
    }

    [Theory]
    [InlineData(false, true, "Mouse", 0, true)]
    [InlineData(false, true, "Ole", 0, false)]
    [InlineData(false, false, "Mouse", 0, false)]
    [InlineData(true, true, "Mouse", 0, false)]
    [InlineData(true, false, "Ole", 0, false)]
    [InlineData(false, true, "Mouse", 129, false)]
    [InlineData(false, true, "Mouse", 130, false)]
    [InlineData(false, true, "Mouse", 132, false)]
    [InlineData(false, true, "Mouse", 136, false)]
    [InlineData(false, true, "", 0, false)]
    [InlineData(false, true, "Legacy", 0, false)]
    [InlineData(false, true, "Proxy", 0, false)]
    [InlineData(false, true, "Copy", 0, false)]
    [InlineData(false, true, "Windows", 0, false)]
    public void PreviewOnlyRunsInAMouseOnlyIsolatedWin10Trial(bool win11, bool isolated, string mode, int digitizer, bool expected)
        => Assert.Equal(expected, FileDragTrial.UseNative(win11, isolated, mode, digitizer));

    [Fact]
    public void OnlySpecificMappedQaRootsAreActive()
    {
        Assert.True(FileDragTrial.IsTrialDirectory(Profile, Lab + @"\Source"));
        Assert.True(FileDragTrial.IsTrialDirectory(Profile, Lab + @"\Dest\"));
        Assert.False(FileDragTrial.IsTrialDirectory(Profile, Lab + @"\Source\Child"));
        Assert.False(FileDragTrial.IsTrialDirectory(Profile, Lab + @"\Desktop"));
        Assert.False(FileDragTrial.IsTrialDirectory(Profile, null));
        Assert.False(FileDragTrial.IsTrialDirectory(@"C:\Real\Profile", @"C:\Real\Source"));
        Assert.False(FileDragTrial.IsTrialDirectory(@"C:\DeskBoxDragQA\CTrial-Test-ZZZZ\Profile", @"C:\DeskBoxDragQA\CTrial-Test-ZZZZ\Source"));
    }

    [Theory]
    [InlineData(Item, true)]
    [InlineData(Lab + @"\Source\Z-Folder-5DA19B", true)]
    [InlineData(Lab + @"\Source\other-ABCDEF.txt", false)]
    [InlineData(Lab + @"\Dest\01-Desk-5DA19B.txt", false)]
    [InlineData(Lab + @"\Source\sub\01-Desk-5DA19B.txt", false)]
    [InlineData(Lab + @"\Source\01-Desk-5DA19B.extra.txt", false)]
    [InlineData("", false)]
    public void NativeRegionOnlyAdmitsThisBatchAndThisExactFolder(string path, bool match) =>
        Assert.Equal(match, FileDragTrial.IsTrialItem(path, Lab + @"\Source\", "-5DA19B"));

    [Fact]
    public void ReleaseThatNeverReachesOleCannotBeReplayedByTheNextClick()
    {
        var gate = new FileDragLoopGate();
        gate.Observe(0, down: true, escapeOrOwnerGone: false);
        gate.Observe(11, down: false, escapeOrOwnerGone: false);
        gate.Observe(20, down: true, escapeOrOwnerGone: false);
        Assert.Equal(FileOleSource.Cancel, gate.Decide(21, FileOleSource.Drop, false));


        gate.Observe(6000, false, false);
        Assert.Equal(FileOleSource.Cancel, gate.Decide(6000, FileOleSource.Drop, false));
    }

    [Fact]
    public void OnlyOleCanIssueDropAndNoTimeoutMayInterruptAnAcceptedTransfer()
    {
        var gate = new FileDragLoopGate();
        Assert.Equal(0, gate.Decide(0, 0, true));
        gate.Observe(100_000, down: true, escapeOrOwnerGone: false);
        gate.Observe(105_000, down: false, escapeOrOwnerGone: false);
        Assert.Equal(FileOleSource.Drop, gate.Decide(105_001, FileOleSource.Drop, false));
        gate.Observe(long.MaxValue, false, true);
        gate.Observe(long.MaxValue, true, true);
        Assert.Equal(FileOleSource.Cancel, gate.Decide(105_003, FileOleSource.Drop, false));
        gate.Finish();
        gate.Observe(long.MaxValue, false, true);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, FileDragLoopGate.ReleaseGraceMs)]
    public void EscapeOrMissingReleaseCannotBeConvertedToDrop(bool escape, int delay)
    {
        var gate = new FileDragLoopGate();
        gate.Observe(100, false, escape);
        Assert.Equal(FileOleSource.Cancel, gate.Decide(100 + delay, FileOleSource.Drop, false));
        gate.Finish();
        gate.Observe(10000, false, true);
    }

    [Fact]
    public void DisposeAndReleaseNeverFightCompletionEvenWhenConcurrent()
    {
        for (int i = 0; i < 200; i++)
        {
            var gate = new FileDragLoopGate();
            int choice = -1;
            Parallel.Invoke(
                () => choice = gate.Decide(1, FileOleSource.Drop, false),
                () => gate.Observe(1, false, true));
            Assert.True(choice == FileOleSource.Drop || choice == FileOleSource.Cancel);
            gate.Observe(2000, false, true);
            Assert.Equal(FileOleSource.Cancel, gate.Decide(2001, FileOleSource.Drop, false));
            gate.Finish();
            gate.Observe(5000, true, false);
        }
    }

    [Fact]
    public void UpIndicationWithANewPhysicalPressIsNotADrop()
    {
        var gate = new FileDragLoopGate();
        Assert.Equal(FileOleSource.Cancel, gate.Decide(100, FileOleSource.Drop, true));
        Assert.Equal(FileOleSource.Cancel, gate.Decide(101, FileOleSource.Drop, false));
    }

    [Theory]
    [InlineData(1u, 1u, 0u, 0, true)]
    [InlineData(1u, 2u, 0u, 2, false)]
    [InlineData(1u, 3u, 0u, 2, false)]
    [InlineData(3u, 1u, 0u, 0, true)]
    [InlineData(3u, 1u, 8u, 0, true)]
    [InlineData(3u, 2u, 0u, 0, false)]
    [InlineData(3u, 3u, 0u, 0, false)]
    [InlineData(3u, 3u, 0u, 2, true)]
    [InlineData(3u, 2u, 0u, 2, true)]
    [InlineData(3u, 2u, 4u, 1, true)]
    [InlineData(3u, 2u, 8u, 1, false)]
    [InlineData(3u, 0x80000002u, 0u, 2, true)]
    [InlineData(3u, 0x80000002u, 0u, 0, false)]
    [InlineData(3u, 0u, 0u, 2, false)]
    [InlineData(3u, 4u, 0u, 2, false)]
    [InlineData(3u, 7u, 0u, 2, false)]
    [InlineData(0u, 1u, 0u, 1, false)]
    [InlineData(7u, 1u, 0u, 2, false)]
    public void ReleaseRespectsActualFeedbackAndOnlyAllowsTrustedMoves(uint allowed, uint effect, uint keys, int trust, bool expected)
        => Assert.Equal(expected, FileDragTrial.CanDeliver(allowed, effect, keys, (OutboundMoveTargetTrust)trust));

    [Theory]
    [InlineData(Lab + @"\Source\Folder\..\02-Edge-5DA19B.txt")]
    [InlineData(Lab + @"\Source\02-Edge-5DA19B.txt:side")]
    [InlineData(Lab + @"\Dest\02-Edge-5DA19B.txt")]
    public void RejectMixedOrAmbiguousSelectionsBeforeHandoff(string ambiguous)
        => Assert.False(FileDragTrial.AllowedPaths(Profile, [Item, ambiguous]));

    [Fact]
    public void MissingOrReplacedMemberCancelsTheWholeOriginalBatch()
    {
        var temp = Directory.CreateTempSubdirectory("DeskBox.Identity.");
        try
        {
            string a = Path.Combine(temp.FullName, "01.txt");
            string b = Path.Combine(temp.FullName, "02-中文 空格.txt");
            string saved = Path.Combine(temp.FullName, "renamed.txt");
            File.WriteAllText(a, "aaa");
            File.WriteAllText(b, "bbb");
            string[] paths = [a, b];
            string? expected = FileDragSelectionStamp.Capture(paths);
            Assert.NotNull(expected);
            Assert.True(FileDragSelectionStamp.IsSame(paths, expected));
            Assert.False(FileDragSelectionStamp.IsSame([a], expected));
            Assert.False(FileDragSelectionStamp.IsSame([b, a], expected));
            Assert.Null(FileDragSelectionStamp.Capture([a, a]));
            DateTime modified = File.GetLastWriteTimeUtc(b);
            File.Move(b, saved);
            Assert.Null(FileDragSelectionStamp.Capture(paths));
            File.WriteAllText(b, "new");
            File.SetLastWriteTimeUtc(b, modified);
            Assert.False(FileDragSelectionStamp.IsSame(paths, expected));
            bool called = false;
            var drag = new FileOleSource(default, confirmSelection: () =>
            {
                called = true;
                return FileDragSelectionStamp.IsSame(paths, expected);
            });
            Assert.Equal(0, drag.QueryContinueDrag(0, 1));
            Assert.False(called);
            Assert.Equal(FileOleSource.Cancel, drag.QueryContinueDrag(0, 0));
            Assert.True(called);
            Assert.Equal("aaa", File.ReadAllText(a));
            Assert.Equal("new", File.ReadAllText(b));
            Assert.Equal("bbb", File.ReadAllText(saved));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void FolderAndFileMembersHaveIndependentIdentities()
    {
        var temp = Directory.CreateTempSubdirectory("DeskBox.FolderIdentity.");
        try
        {
            var dir = temp.CreateSubdirectory("Z");
            var a = Path.Combine(temp.FullName, "a.txt");
            File.WriteAllText(a, "a");
            string[] paths = [dir.FullName, a];
            string? stamp = FileDragSelectionStamp.Capture(paths);
            Assert.NotNull(stamp);
            Assert.True(FileDragSelectionStamp.IsSame(paths, stamp));
            File.AppendAllText(a, "longer");
            Assert.False(FileDragSelectionStamp.IsSame(paths, stamp));
            stamp = FileDragSelectionStamp.Capture(paths);
            dir.MoveTo(Path.Combine(temp.FullName, "saved"));
            temp.CreateSubdirectory("Z");
            Assert.False(FileDragSelectionStamp.IsSame(paths, stamp));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void NoValidationOnEscapeAndNoHandoffOnValidationError()
    {
        int reads = 0;
        bool Check() { reads++; throw new IOException(); }
        var drag = new FileOleSource(default, confirmSelection: Check);
        Assert.Equal(FileOleSource.Cancel, drag.QueryContinueDrag(1, 0));
        Assert.Equal(0, reads);
        var next = new FileOleSource(default, confirmSelection: Check);
        Assert.Equal(FileOleSource.Cancel, next.QueryContinueDrag(0, 0));
        Assert.Equal(1, reads);
    }

    [Fact]
    public void ExplicitCopyNeverExpandsBackToMove()
    {
        Assert.Equal(1u, FileDragTrial.AllowedEffects(true));
        Assert.Equal(3u, FileDragTrial.AllowedEffects(false));
        var copy = new NativeFileOleSession("a", "b", [Item], null, FileDragTrial.AllowedEffects(true));
        Assert.Equal(1u, copy.Allowed);
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeFileOleSession("a", "b", [Item], null, 7));
    }

    [Fact]
    public void ARecipientMustBeLiveAndContainTheActualHitNotMerelyShareAProcess()
    {
        var a = new FileDragTarget(10, 5, 6);
        var peer = new FileDragTarget(11, 5, 6);
        Assert.True(a.Matches(a, 10, false));
        Assert.True(a.Matches(a, 12, true));
        Assert.False(a.Matches(a, 0, true));
        Assert.False(a.Matches(a, peer.Window, false));
        Assert.False(a.Matches(peer, 10, true));
        Assert.False(a.Matches(a with { ProcessId = 9 }, 10, true));
        Assert.False(a.Matches(a with { ThreadId = 9 }, 10, true));
        Assert.False(default(FileDragTarget).Matches(default, 12, true));
    }

    [Fact]
    public void OleSourceExposesBothWindowsDragInterfacesAndClearsTheOldRecipient()
    {
        var source = new FileOleSource(default);
        Assert.IsAssignableFrom<IFileOleSourceNotify>(source);
        Assert.Equal(new Guid("0000012B-0000-0000-C000-000000000046"), typeof(IFileOleSourceNotify).GUID);
        nint window = Win32Helper.CreateWindowEx(0, "STATIC", "QA", unchecked((int)0x80000000),
            0, 0, 0, 0, 0, 0, 0, 0);
        Assert.NotEqual(0, window);
        try
        {
            Assert.Equal(0, source.DragEnterTarget(window));
            Assert.Equal(window, source.LastTarget.Window);
            Assert.Equal(0, source.DragLeaveTarget());
            Assert.Equal(default, source.LastTarget);
            Assert.Equal(0, source.DragEnterTarget(window));
            Assert.Equal(0, source.DragEnterTarget(0));
            Assert.Equal(default, source.LastTarget);
        }
        finally { Win32Helper.DestroyWindow(window); }
    }

    [Fact]
    public void ConfirmedHitNeverInheritsPermissionFromAnUnrelatedWindow()
    {
        nint NewWindow() => Win32Helper.CreateWindowEx(0, "STATIC", "QA", unchecked((int)0x80000000),
            0, 0, 4, 4, 0, 0, 0, 0);
        nint w = NewWindow(), other = NewWindow();
        var snapshot = FileDragTarget.Snapshot(w);
        try
        {
            Assert.NotEqual(0, w);
            Assert.NotEqual(0, other);
            Assert.True(snapshot.StillContains(w));
            Assert.False(snapshot.StillContains(other));
            Assert.Equal(OutboundMoveTargetTrust.DesktopOrDeskBox,
                DesktopToastHudInterop.ClassifyHitMoveTargetTrust(w, snapshot.ProcessId));
            foreach (uint foreign in new[] { 0u, snapshot.ProcessId + 1 })
                Assert.Equal(OutboundMoveTargetTrust.Untrusted,
                    DesktopToastHudInterop.ClassifyHitMoveTargetTrust(w, foreign));
            Assert.Equal(OutboundMoveTargetTrust.Untrusted,
                DesktopToastHudInterop.ClassifyHitMoveTargetTrust(0, snapshot.ProcessId));
            var session = new NativeFileOleSession("s", "w", [Item]);
            Assert.False(session.AcceptsRelease(snapshot, w, 2, 0));
            Assert.False(session.AcceptsRelease(snapshot, other, 2, 0));
        }
        finally
        {
            if (other != 0) Win32Helper.DestroyWindow(other);
            if (w != 0) Win32Helper.DestroyWindow(w);
        }
        Assert.False(snapshot.StillContains(w));
        Assert.Equal(OutboundMoveTargetTrust.Untrusted,
            DesktopToastHudInterop.ClassifyHitMoveTargetTrust(w, snapshot.ProcessId));
    }

    [Fact]
    public void UnrelatedViewOrRetiredSessionCannotStartADeferredFileOperation()
    {
        var session = new NativeFileOleSession("s", "w", [Item]);
        Assert.False(session.Defer("w", () => throw new InvalidOperationException()));
        Assert.False(session.IsReleaseTarget(0));
        Assert.False(session.AcceptsRelease(new FileDragTarget(0, (uint)Environment.ProcessId, 0), 0, 1, 0));
        Assert.False(session.RunFromOriginalWindow(0, CancellationToken.None).DropRequested);
        using var lifetime = new CancellationTokenSource();
        lifetime.Cancel();
        Assert.False(session.RunFromOriginalWindow(1, lifetime.Token).DropRequested);
        Assert.Null(NativeFileOleSession.Current);
    }
}
