using System.Runtime.InteropServices;
using DeskBox.Helpers;

namespace DeskBox.Platform;

/// <summary>
/// Probes whether a screen point over Explorer's desktop <c>SysListView32</c>
/// lands on blank desktop space using MSAA (<c>oleacc.dll!AccessibleObjectFromWindow</c>
/// + <c>IAccessible::accHitTest</c>). The Windows proxy itself may be blocked
/// by Explorer protection. Both the probe and its Shell fallback share a
/// single bounded STA operation and watchdog, off the low-level mouse hook.
/// </summary>
internal static unsafe partial class DesktopListViewAccessibilityInterop
{
    private const uint ObjIdClient = 0xFFFFFFFCu;
    private const ushort VtI4 = 3;
    private const int ChildIdSelf = 0;

    private static readonly Guid IidIAccessible =
        new("618736E0-3C3D-11CF-810C-00AA00389B71");

    private static readonly DesktopListViewHitTestPolicy s_policy = new(
        DesktopIconPositionInterop.ReadListViewCount,
        HitTestOnStaThread,
        DesktopIconPositionInterop.HitTestDesktopIcons,
        static message => App.Log(message));

    private static readonly BoundedStaOperationRunner s_hitTestStaRunner = new(
        maxConcurrency: 1,
        maxQueued: 4,
        queueTimeout: TimeSpan.FromMilliseconds(120),
        threadName: "DeskBox.DesktopHitTestSta");

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public nint Data1;
        public nint Data2;
    }

    [LibraryImport("oleacc.dll")]
    private static partial int AccessibleObjectFromWindow(
        IntPtr hwnd,
        uint dwId,
        in Guid riid,
        out nint ppvObject);

    [LibraryImport("oleaut32.dll")]
    private static partial int VariantClear(ref NativeVariant pvarg);

    internal static bool TryHitTestBlankListView(
        IntPtr listView,
        int screenX,
        int screenY)
    {
        if (listView == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var watchdog = new StaOperationWatchdog(
                TimeSpan.FromMilliseconds(250),
                pollInterval: TimeSpan.FromMilliseconds(25));
            StaOperationResult<bool> result = s_hitTestStaRunner.RunAsync(
                    () => s_policy.IsBlank(listView, screenX, screenY, Environment.TickCount64),
                    CancellationToken.None,
                    watchdog)
                .GetAwaiter()
                .GetResult();
            return result.Started && result.Value;
        }
        catch (StaOperationAbandonedException)
        {
            s_policy.BackOff(listView, Environment.TickCount64);
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            long now = Environment.TickCount64;
            s_policy.BackOff(listView, now);
            s_policy.ReportFailure("STA", ex.HResult, now);
            return false;
        }
    }

    internal static bool IsBlankHitTestResult(
        int hresult,
        ushort variantType,
        int childId) =>
        hresult == 0 && variantType == VtI4 && childId == ChildIdSelf;

    private static DesktopAccessibleHit HitTestOnStaThread(
        IntPtr listView,
        int screenX,
        int screenY)
    {
        int hr = AccessibleObjectFromWindow(
            listView,
            ObjIdClient,
            in IidIAccessible,
            out nint accessible);
        if (hr < 0 || accessible == 0)
        {
            return new(hr, false, "AccessibleObjectFromWindow");
        }

        try
        {
            NativeVariant varChild = default;
            try
            {
                // IAccessible::accHitTest sits at vtable slot 24
                // (IUnknown: 3 + IDispatch: 4 + IAccessible[0..16]: 17).
                nint* vtable = *(nint**)accessible;
                var accHitTest = (delegate* unmanaged[Stdcall]<
                    nint,
                    int,
                    int,
                    NativeVariant*,
                    int>)vtable[24];
                int hitHr = accHitTest(accessible, screenX, screenY, &varChild);
                bool blank = IsBlankHitTestResult(
                    hitHr,
                    varChild.Vt,
                    unchecked((int)varChild.Data1));
                return new(hitHr, blank, "accHitTest");
            }
            finally
            {
                _ = VariantClear(ref varChild);
            }
        }
        finally
        {
            Marshal.Release(accessible);
        }
    }
}
