namespace DeskBox.Tests;

public sealed class Win32HelperProcessIntegrityTests
{
    [Fact]
    public void TryReadProcessIntegrityRid_CurrentProcess_ReturnsPositiveIntegrityRid()
    {
        bool ok = Win32Helper.TryReadProcessIntegrityRid(
            DragDropPermissionNativeMethods.GetCurrentProcess(),
            out int integrityRid,
            out int win32Error);

        Assert.True(ok);
        Assert.Equal(0, win32Error);
        Assert.True(integrityRid >= 0x1000, $"Expected at least Low IL RID, got 0x{integrityRid:X}.");
    }

    [Fact]
    public void TryReadProcessIntegrityRid_InvalidHandle_PreservesNonZeroWin32ErrorAcrossCleanup()
    {
        bool ok = Win32Helper.TryReadProcessIntegrityRid(
            IntPtr.Zero,
            out int integrityRid,
            out int win32Error);

        Assert.False(ok);
        Assert.Equal(0, integrityRid);
        Assert.NotEqual(0, win32Error);
    }
}
