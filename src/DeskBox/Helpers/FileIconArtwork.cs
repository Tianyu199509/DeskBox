using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using DeskBox.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DeskBox.Helpers;

/// <summary>
/// Synchronous first paint, independent of Shell, file access and XAML's URI decoder.
/// Only the four pixel surfaces (144 KiB total) survive on each UI thread.
/// </summary>
internal sealed class FileIconArtwork
{
    internal const int Size = 96;
    internal enum Kind { Document, Folder, Picture, Application }

    [ThreadStatic] private static FileIconArtwork? s_current;
    internal static FileIconArtwork Current => s_current ??= new();

    private readonly WriteableBitmap[] _images =
        [Create("document"), Create("folder"), Create("picture"), Create("application")];

    private FileIconArtwork() { }

    internal WriteableBitmap this[Kind kind] => _images[(int)kind];

    internal static Kind ForFile(string path, bool folder = false, bool shortcut = false)
    {
        if (folder) return Kind.Folder;
        if (shortcut) return Kind.Document;
        if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return Kind.Application;
        return IconHelper.IsImageFile(path) ? Kind.Picture : Kind.Document;
    }

    internal static Kind? ForSearch(SearchResultKind kind, string path) => kind switch
    {
        SearchResultKind.Folder => Kind.Folder,
        SearchResultKind.PackagedApp => Kind.Application,
        SearchResultKind.File => ForFile(path),
        _ => null
    };

    // Never write a presentation fallback into the metadata or resolved-icon caches.
    internal static ImageSource? SearchIcon(SearchResultItem item) =>
        item.Icon ?? (ForSearch(item.Kind, item.DetailPath ?? item.Title) is { } kind ? Current[kind] : null);

    // Unbound search/drag Images only. Bound file cells recover through the view model.
    internal static void OnImageFailed(object sender, ExceptionRoutedEventArgs args)
    {
        if (sender is not Image { Source: BitmapImage failed } image) return;
        image.DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(image.Source, failed))
                image.Source = Current[Kind.Document];
        });
    }

    private static WriteableBitmap Create(string name)
    {
        using var resource = typeof(FileIconArtwork).Assembly.GetManifestResourceStream(
            $"DeskBox.FilePlaceholders.{name}.bgra.gz");
        byte[] pixels = ReadPixels(resource);
        var bitmap = new WriteableBitmap(Size, Size);
        pixels.AsBuffer().CopyTo(bitmap.PixelBuffer);
        bitmap.Invalidate();
        return bitmap;
    }

    internal static byte[] ReadPixels(Stream? resource)
    {
        var pixels = new byte[Size * Size * 4];
        if (resource is not null)
        {
            try
            {
                using var gzip = new GZipStream(resource, CompressionMode.Decompress, leaveOpen: true);
                gzip.ReadExactly(pixels);
                if (gzip.ReadByte() == -1) return pixels;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                // Even a partial read must end in a fully initialized image.
            }
        }

        // Last resort if an embedded asset is missing or damaged. No other assets needed.
        var sheet = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        sheet.Clear();
        for (int y = 8; y < 88; y++)
        {
            int right = Math.Min(78, y + 52);
            var row = sheet.Slice(y * Size + 18, right - 18);
            row.Fill(0xff969fae);
            if (y is > 9 and < 86)
                row[2..^2].Fill(0xfff7f9fc);
            if (y < 27)
                row[40..].Fill(0xffc0cad8);
        }
        return pixels;
    }
}
