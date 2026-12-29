using System.Runtime.InteropServices;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class DesktopBlankHitTestTests
{
    private const int WsOverlappedWindow = 0x00CF0000;

    private delegate IntPtr WindowProcedure(
        IntPtr window,
        uint message,
        UIntPtr wParam,
        IntPtr lParam);

    // Classic DllImport on purpose: the test project is not compiled with
    // unsafe blocks for LibraryImport source generation, and the Platform
    // interop ratchet only scans src/DeskBox.
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int extendedStyle,
        string className,
        string? windowName,
        int style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr parameter);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(
        IntPtr window,
        uint message,
        UIntPtr wParam,
        IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WindowClass windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string className, IntPtr instance);

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public WindowProcedure Procedure;
        public int ClassExtraBytes;
        public int WindowExtraBytes;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr BackgroundBrush;
        public string? MenuName;
        public string ClassName;
    }

    // Forwarding to DefWindowProc is required: a hand-rolled WndProc that
    // answers zero would fail WM_NCCREATE and CreateWindowExW would abort.
    private static readonly WindowProcedure DefaultProcedure =
        static (window, message, wParam, lParam) =>
            DefWindowProcW(window, message, wParam, lParam);

    [Fact]
    public void IsShellDesktopListView_RejectsForeignProcessListView()
    {
        IntPtr listView = CreateTopLevelWindow("SysListView32");
        Assert.NotEqual(IntPtr.Zero, listView);
        try
        {
            IntPtr shellWindow = Win32Helper.GetShellWindow();
            if (shellWindow == IntPtr.Zero)
            {
                // Explorer-restart fallback keeps the class-only verdict.
                Assert.True(DesktopBlankHitTest.IsShellDesktopListView(listView));
                return;
            }

            Win32Helper.GetWindowThreadProcessId(shellWindow, out uint shellProcessId);
            Win32Helper.GetWindowThreadProcessId(listView, out uint listProcessId);
            Assert.NotEqual(shellProcessId, listProcessId);
            Assert.False(DesktopBlankHitTest.IsShellDesktopListView(listView));
        }
        finally
        {
            DestroyWindow(listView);
        }
    }

    [Fact]
    public void IsShellDesktopListView_AcceptsMatchingShellProcessAndRealDesktopWhenAvailable()
    {
        Assert.False(DesktopBlankHitTest.IsShellDesktopListViewForProcessIds(
            IntPtr.Zero, new IntPtr(0x100), 1200, 1200));
        Assert.True(DesktopBlankHitTest.IsShellDesktopListViewForProcessIds(
            new IntPtr(0x200), IntPtr.Zero, 0, 4500));
        Assert.True(DesktopBlankHitTest.IsShellDesktopListViewForProcessIds(
            new IntPtr(0x200), new IntPtr(0x100), 1200, 1200));
        Assert.False(DesktopBlankHitTest.IsShellDesktopListViewForProcessIds(
            new IntPtr(0x200), new IntPtr(0x100), 1200, 9999));

        IntPtr shellWindow = Win32Helper.GetShellWindow();
        if (shellWindow != IntPtr.Zero)
        {
            IntPtr defView = Win32Helper.FindWindowEx(
                shellWindow,
                IntPtr.Zero,
                "SHELLDLL_DefView",
                null);
            IntPtr listView = defView != IntPtr.Zero
                ? Win32Helper.FindWindowEx(defView, IntPtr.Zero, "SysListView32", null)
                : IntPtr.Zero;
            if (listView != IntPtr.Zero)
            {
                Assert.True(DesktopBlankHitTest.IsShellDesktopListView(listView));
            }
        }
    }

    [Theory]
    [InlineData("WorkerW")]
    [InlineData("Progman")]
    public void IsDesktopHostWindow_RejectsForeignRootWindows(string className)
    {
        IntPtr window = CreateTopLevelWindow(className);
        Assert.NotEqual(IntPtr.Zero, window);
        try
        {
            IntPtr shellWindow = Win32Helper.GetShellWindow();
            if (shellWindow == IntPtr.Zero)
            {
                // Explorer-restart fallback keeps the class-only verdict.
                Assert.True(DesktopBlankHitTest.IsDesktopHostWindow(window));
                return;
            }

            Assert.False(DesktopBlankHitTest.IsDesktopHostWindow(window));
        }
        finally
        {
            DestroyWindow(window);
        }
    }

    [Theory]
    [InlineData("CabinetWClass", false)]
    [InlineData("ExploreWClass", false)]
    [InlineData("#32770", false)]
    [InlineData("Progman", true)]
    [InlineData("WorkerW", true)]
    public void NestedWorker_RequiresDesktopRootEvenWhenExplorerOwnsBothWindows(string rootClass, bool expected)
    {
        var shell = CreateTopLevelWindow("Progman");
        var root = CreateTopLevelWindow(rootClass);
        var worker = CreateTopLevelWindow("WorkerW", root);
        try
        {
            Assert.NotEqual(IntPtr.Zero, shell);
            Assert.NotEqual(IntPtr.Zero, root);
            Assert.NotEqual(IntPtr.Zero, worker);
            Assert.Equal(root, Win32Helper.GetAncestor(worker, Win32Helper.GA_ROOT));
            Assert.Equal(expected, DesktopBlankHitTest.IsDesktopHostWindow(worker, shell));
            Assert.Equal(expected, DesktopBlankHitTest.IsDesktopHostWindow(worker, IntPtr.Zero));
        }
        finally
        {
            DestroyWindow(worker);
            DestroyWindow(root);
            DestroyWindow(shell);
        }
    }

    [Fact]
    public void Seams_RejectMissingWindows()
    {
        Assert.False(DesktopBlankHitTest.IsShellDesktopListView(IntPtr.Zero));
        Assert.False(DesktopBlankHitTest.IsDesktopHostWindow(IntPtr.Zero));
    }

    [Fact]
    public void HitTest_SourceRestrictsClassMatchesToTheShellHost()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/DesktopBlankHitTest.cs"));

        Assert.Contains("GetShellWindow()", source, StringComparison.Ordinal);
        Assert.Contains("GetWindowThreadProcessId", source, StringComparison.Ordinal);
        Assert.Contains("GetAncestor", source, StringComparison.Ordinal);
        Assert.Contains("GA_ROOT", source, StringComparison.Ordinal);
    }

    [Fact]
    public void HitTest_DesktopHostBranchIsNoLongerUnconditional()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/DesktopBlankHitTest.cs"));
        string walk = ExtractMethod(
            source,
            "public static bool IsBlankDesktopPoint",
            "internal static bool IsShellDesktopListView");

        Assert.Contains("IsDesktopHostWindow(current)", walk, StringComparison.Ordinal);
        Assert.Contains("IsShellDesktopListView(listView)", walk, StringComparison.Ordinal);
        Assert.DoesNotContain("return true", walk, StringComparison.Ordinal);
    }

    [Fact]
    public void HitTest_ValidatesListViewIdentityBeforeAccessibilityProbe()
    {
        string source = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/Services/DesktopBlankHitTest.cs"));
        int seamCall = source.IndexOf(
            "IsShellDesktopListView(listView)",
            StringComparison.Ordinal);
        int interopCall = source.IndexOf(
            "DesktopListViewAccessibilityInterop.TryHitTestBlankListView",
            StringComparison.Ordinal);

        Assert.True(seamCall >= 0);
        Assert.True(interopCall > seamCall);
        Assert.DoesNotContain("RemoteProcessMemoryNativeMethods", source, StringComparison.Ordinal);
        Assert.DoesNotContain("VirtualAllocEx", source, StringComparison.Ordinal);
        Assert.DoesNotContain("WriteProcessMemory", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ReadProcessMemory", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 3, 0, true)]          // S_OK + VT_I4 + CHILDID_SELF -> blank list-view background
    [InlineData(0, 3, 1, false)]         // S_OK + VT_I4 + child index 1 -> desktop icon
    [InlineData(0, 9, 0, false)]         // S_OK + VT_DISPATCH -> child accessible object (icon/control)
    [InlineData(1, 3, 0, false)]         // S_FALSE -> miss / off-window
    [InlineData(-2147467259, 3, 0, false)] // E_FAIL -> fail closed
    public void AccessibilityHitTestResult_OnlyTreatsChildIdSelfWithVtI4AsBlank(
        int hresult,
        ushort variantType,
        int childId,
        bool expected)
    {
        Assert.Equal(
            expected,
            DeskBox.Platform.DesktopListViewAccessibilityInterop.IsBlankHitTestResult(
                hresult,
                variantType,
                childId));
    }

    [Fact]
    public void AccessibilityHitTest_FailsClosedForZeroWindowHandle()
    {
        Assert.False(DeskBox.Platform.DesktopListViewAccessibilityInterop.TryHitTestBlankListView(
            IntPtr.Zero,
            0,
            0));
    }

    [Fact]
    public void EmptyList_RechecksCountEditControlAndClientBoundsAtNegativeScreenOrigin()
    {
        nint previous = SetThreadDpiAwarenessContext(-4); // Per-monitor v2, like DeskBox.
        Assert.NotEqual(IntPtr.Zero, previous);
        try
        {
            VerifyEmptyListHitTest();
        }
        finally
        {
            SetThreadDpiAwarenessContext(previous);
        }
    }

    private static void VerifyEmptyListHitTest()
    {
        // Exercise the real scalar messages and screen-to-client conversion
        // without moving the cursor, changing monitors or editing a desktop item.
        int count = 0;
        nint edit = 0;
        var wc = new WindowClass
        {
            ClassName = $"DeskBoxTestList{Guid.NewGuid():N}",
            Instance = Win32Helper.GetModuleHandle(null),
            Procedure = (h, msg, w, l) => msg switch
            {
                0x1004 => count, // LVM_GETITEMCOUNT
                0x1018 => edit,  // LVM_GETEDITCONTROL
                _ => DefWindowProcW(h, msg, w, l)
            }
        };
        Assert.NotEqual((ushort)0, RegisterClassW(ref wc));
        nint list = CreateWindowExW(
            Win32Helper.WS_EX_NOACTIVATE | Win32Helper.WS_EX_TOOLWINDOW,
            wc.ClassName, null, Win32Helper.WS_POPUP | Win32Helper.WS_VISIBLE,
            -16000, -12000, 240, 120, 0, 0, wc.Instance, 0);
        try
        {
            Assert.NotEqual(IntPtr.Zero, list);
            bool? Test(int x) => DesktopIconPositionInterop.HitTestDesktopIcons(
                list, x, -11950, 0, Environment.TickCount64);

            Assert.Equal(0, DesktopIconPositionInterop.ReadListViewCount(list));
            Assert.True(Test(-15900));
            Assert.Null(Test(-16001));
            edit = list;
            Assert.False(Test(-15900));
            edit = 0;
            count = 1;
            Assert.Null(Test(-15900));
        }
        finally
        {
            DestroyWindow(list);
            UnregisterClassW(wc.ClassName, wc.Instance);
            GC.KeepAlive(wc.Procedure);
        }

        Assert.Null(DesktopIconPositionInterop.ReadListViewCount(list));
    }

    private static IntPtr CreateTopLevelWindow(string className, IntPtr parent = default)
    {
        var windowClass = new WindowClass
        {
            Procedure = DefaultProcedure,
            Instance = Win32Helper.GetModuleHandle(null),
            ClassName = className
        };

        // A global class (for example comctl32's SysListView32) may already
        // provide the name; the local registration only covers its absence.
        RegisterClassW(ref windowClass);
        return CreateWindowExW(
            0,
            className,
            null,
            parent == IntPtr.Zero ? WsOverlappedWindow : Win32Helper.WS_CHILD,
            0,
            0,
            160,
            120,
            parent,
            IntPtr.Zero,
            windowClass.Instance,
            IntPtr.Zero);
    }

    private static string ExtractMethod(string source, string startToken, string endToken)
    {
        int start = source.IndexOf(startToken, StringComparison.Ordinal);
        int end = source.IndexOf(endToken, start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        return source[start..end];
    }
}
