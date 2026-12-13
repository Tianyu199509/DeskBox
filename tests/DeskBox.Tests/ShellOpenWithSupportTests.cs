using DeskBox.Helpers;

namespace DeskBox.Tests;

/// <summary>
/// Executable file types (.exe/.cmd/...) cannot be opened with another app:
/// the Windows Open With dialog refuses them, so the grid menu hides the
/// whole Open With entry for them (real-world report: FFWallpapersetup.exe
/// and 实时翻译.cmd showed a dead "choose another app" entry).
/// </summary>
public sealed class ShellOpenWithSupportTests
{
    [Fact]
    public async Task MissingIconLocation_FallsBackToAssociatedExecutable()
    {
        var exe = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        if (!File.Exists(exe)) exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var app = new CachedOpenWithAppDescriptor(exe, "App", null, 0);
        var bytes = await ShellOpenWithHelper.ResolveDescriptorIconPngBytesAsync(app, 20);
        Assert.NotNull(bytes);
        Assert.True(bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71 }));
    }

    [Theory]
    [InlineData("F:\\工作文件\\FFWallpapersetup_2.5.5.1.exe", false)]
    [InlineData("E:\\box\\综合\\实时翻译.cmd", false)]
    [InlineData("C:\\tools\\setup.msi", false)]
    [InlineData("C:\\tools\\run.bat", false)]
    [InlineData("C:\\tools\\legacy.scr", false)]
    [InlineData("C:\\tools\\old.com", false)]
    [InlineData("C:\\Users\\me\\Desktop\\应用.lnk", false)]
    [InlineData("C:\\Favorites\\站点.url", false)]
    [InlineData("C:\\docs\\notes.txt", true)]
    [InlineData("C:\\docs\\photo.JPG", true)]
    [InlineData("C:\\docs\\archive.zip", true)]
    [InlineData("C:\\docs\\LICENSE", true)]
    [InlineData("", false)]
    public void SupportsOpenWith_HidesExecutablesAndShortcuts(string path, bool expected)
    {
        Assert.Equal(expected, ShellOpenWithHelper.SupportsOpenWith(path));
    }
}
