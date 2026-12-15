using DeskBox.Helpers;
using DeskBox.Services;
using DeskBox.Views;
using Windows.Graphics;
using Windows.UI;

namespace DeskBox.Tests;

public sealed class SharedPresentationAndStorageTests
{
    [Theory]
    [InlineData("aux.JPG", true)]
    [InlineData(" COM1 .txt", true)]
    [InlineData("Lpt0", true)]
    [InlineData("COM12.txt", false)]
    [InlineData("auxiliary.txt", false)]
    public void NamesUseTheSameDeviceStemRules(string name, bool reserved) =>
        Assert.Equal(reserved, StorageFileNamePolicy.IsWindowsReservedDeviceFileName(name));

    [Fact]
    public void DialogBounds_CenterOnNegativeMonitorAndClampToWorkArea()
    {
        var area = new RectInt32(-1200, 30, 1200, 800);
        var bounds = DialogPlacement.CenteredBounds(area, 1.5, 500, 600, 80);
        Assert.Equal((-975, 90, 750, 680), (bounds.X, bounds.Y, bounds.Width, bounds.Height));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0.5, 128)]
    [InlineData(2, 255)]
    public void ColorBlend_ClampsRoundsAndAlwaysReturnsOpaque(double amount, int expected)
    {
        var color = AccentColorHelper.BlendOpaqueRgb(Color.FromArgb(0, 0, 0, 0),
            Color.FromArgb(40, 255, 255, 255), amount);
        Assert.Equal(Color.FromArgb(255, (byte)expected, (byte)expected, (byte)expected), color);
    }

    [Fact]
    public void TokenDiagnostics_KeepUnknownDistinctFromStandardUser()
    {
        var unknown = Win32Helper.ReadProcessTokenDiagnostics(IntPtr.Zero);
        Assert.Null(unknown.IsElevated);
        Assert.Equal("unknown", unknown.Integrity);
        var handle = DragDropPermissionNativeMethods.GetCurrentProcess();
        var own = Win32Helper.ReadProcessTokenDiagnostics(handle);
        Assert.NotNull(own.IsElevated);
        Assert.True(Win32Helper.TryReadProcessIntegrityRid(handle, out int rid, out _));
        Assert.EndsWith($"(0x{rid:X})", own.Integrity);
    }
}
