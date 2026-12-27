using System.Text;
using DeskBox.Helpers;

namespace DeskBox.Tests;

public sealed class ShellClipboardHelperTests
{
    [Theory]
    [InlineData(@"C:\Tools\图像.png")]
    [InlineData(@"C:\Screenshots\Folder\")]
    public void SinglePathPreservesUnicodeAndTrailingSeparators(string path)
    {
        AssertDropFilesPayload([path], path + "\0\0");
    }

    [Fact]
    public void MultiplePathsPreserveOrderAndEndWithDoubleNull()
    {
        string[] paths =
        [
            @"C:\Users\Test\Desktop\first.txt",
            @"C:\Users\Test\Desktop\second folder",
            @"D:\Archive\third.png"
        ];
        AssertDropFilesPayload(paths, string.Join('\0', paths) + "\0\0");
    }

    private static void AssertDropFilesPayload(string[] paths, string expectedPathList)
    {
        byte[] payload = ShellClipboardHelper.CreateDropFilesPayload(paths);
        const int headerSize = 20;
        Assert.Equal(headerSize, BitConverter.ToInt32(payload, 0)); // pFiles
        Assert.Equal(new byte[12], payload[4..16]); // pt and fNC
        Assert.Equal(1, BitConverter.ToInt32(payload, 16)); // fWide
        Assert.Equal(Encoding.Unicode.GetBytes(expectedPathList), payload[headerSize..]);
    }

    [Fact]
    public void DuplicatePathsAreCollapsedBeforeSerialization()
    {
        string directory = Environment.SystemDirectory;
        string[] paths = ShellClipboardHelper.NormalizeFileDropSelection(
            [directory, directory.ToLowerInvariant(), directory.ToUpperInvariant()]);
        Assert.Equal(directory, Assert.Single(paths));
        AssertDropFilesPayload(paths, directory + "\0\0");
    }

    [Fact]
    public void EmptyOrIncompleteSelectionIsRejectedBeforeSerialization()
    {
        Assert.Empty(ShellClipboardHelper.NormalizeFileDropSelection([]));
        Assert.Empty(ShellClipboardHelper.NormalizeFileDropSelection([Environment.SystemDirectory, ""]));
        Assert.Empty(ShellClipboardHelper.NormalizeFileDropSelection([Environment.SystemDirectory, "   "]));
    }

    [Fact]
    public void ClipboardFileDropDetection_DoesNotThrow()
    {
        Exception? exception = Record.Exception(
            () => _ = ShellClipboardHelper.HasFileDropList());

        Assert.Null(exception);
    }
}
