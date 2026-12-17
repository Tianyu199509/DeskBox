using System.Buffers.Binary;
using System.Text.Json;
using DeskBox.Models;

namespace DeskBox.Services;

// Only the desktop host chooses directories. A client can supply bytes, never a local path or URL to fetch.
internal sealed class PersonalFiles : IAsyncDisposable
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    private static readonly string[] Extensions = [".txt", ".csv", ".md", ".json", ".pdf", ".png", ".jpg", ".jpeg", ".docx", ".xlsx", ".pptx"];
    private readonly List<(string Label, byte[] Bytes)> _uploads = [];
    private readonly List<(string Path, string Root)> _created = [];
    private readonly Func<string, Task<bool>>? _recycle;
    private readonly string[] _remove;
    private readonly byte[]? _image;
    internal bool HasImage => _image is not null;

    internal PersonalFiles(PersonalInput input, Func<string, Task<bool>>? recycle)
    {
        _recycle = recycle;
        int total = 0;
        byte[] Decode(string encoded)
        {
            if (encoded.Length > MaxBytes * 2) throw PersonalInput.Invalid("file size");
            byte[] raw;
            try { raw = Convert.FromBase64String(encoded); }
            catch (FormatException) { throw PersonalInput.Invalid("base64"); }
            if (raw.Length == 0 || (total += raw.Length) > MaxBytes) throw PersonalInput.Invalid("file size");
            return raw;
        }
        _remove = input.Strings("removeAttachmentIds", 32);
        if (input.Read("imageBase64", MaxBytes * 2) is { } image)
        {
            _image = Decode(image);
            _ = ImageExtension(_image);
        }
        foreach (var item in input.Array("addAttachments", 8))
        {
            var args = PersonalInput.Child(item, "fileName", "dataBase64");
            var label = args.Read("fileName", 128) ?? throw PersonalInput.Invalid("fileName");
            string ext = Path.GetExtension(label).ToLowerInvariant();
            if (label.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                label.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
                !Extensions.Contains(ext)) throw PersonalInput.Invalid("fileName");
            var bytes = Decode(args.Read("dataBase64", MaxBytes * 2) ?? throw PersonalInput.Invalid("dataBase64"));
            if (ext is ".png" or ".jpg" or ".jpeg" && ImageExtension(bytes) != (ext == ".jpeg" ? ".jpg" : ext))
                throw PersonalInput.Invalid("image type");
            if (ext == ".pdf" && !bytes.AsSpan().StartsWith("%PDF-"u8)) throw PersonalInput.Invalid("pdf");
            if (ext is ".docx" or ".xlsx" or ".pptx" && !bytes.AsSpan().StartsWith("PK\u0003\u0004"u8))
                throw PersonalInput.Invalid("Office document");
            _uploads.Add((label, bytes));
        }
    }

    private static string ImageExtension(byte[] bytes)
    {
        static bool Valid(long width, long height) => width is > 0 and <= 8192 &&
            height is > 0 and <= 8192 && width * height <= 24_000_000;
        if (bytes.Length >= 45 && bytes[0] == 137 && bytes.AsSpan(1).StartsWith("PNG\r\n\u001a\n"u8) &&
            bytes.AsSpan(12).StartsWith("IHDR"u8) && Valid(BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)),
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20))) && bytes.AsSpan(bytes.Length - 8).StartsWith("IEND"u8))
            return ".png";
        if (bytes.Length >= 12 && bytes[0] == 255 && bytes[1] == 216 && bytes[^2] == 255 && bytes[^1] == 217)
        {
            // Inspect the frame dimensions before handing compressed input to a desktop image decoder.
            int offset = 2;
            while (offset + 9 <= bytes.Length && bytes[offset++] == 255)
            {
                int marker = bytes[offset++];
                int length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset));
                if (length < 2 || offset + length > bytes.Length || marker == 0xDA) break;
                if (marker is 0xC0 or 0xC1 or 0xC2)
                {
                    if (length >= 8 && Valid(BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 3)),
                        BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 5)))) return ".jpg";
                    break;
                }
                offset += length;
            }
        }
        throw PersonalInput.Invalid("PNG or JPEG image");
    }

    private static void CheckDirectory(string path)
    {
        if (Path.GetFullPath(path).StartsWith(@"\\", StringComparison.Ordinal)) throw PersonalInput.Invalid("storage");
        for (DirectoryInfo? folder = new(path); folder is not null; folder = folder.Parent)
            if (folder.LinkTarget is not null || folder.Exists && folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw PersonalInput.Invalid("storage");
    }

    private async Task<TodoAttachment> StoreAsync(string folder, string extension, byte[] data, CancellationToken token)
    {
        CheckDirectory(folder);
        using var stream = new MemoryStream(data, writable: false);
        token.ThrowIfCancellationRequested();
        var attachment = await AttachmentStorageService.SaveStreamAsync(stream, Guid.NewGuid().ToString("N") + extension, folder)
            ?? throw new IOException();
        _created.Add((attachment.FilePath, folder));
        return attachment;
    }

    internal async Task ApplyAsync(List<TodoAttachment> files, string directory, string ownerId, CancellationToken token, string? primary = null)
    {
        foreach (string id in _remove)
        {
            var entry = files.SingleOrDefault(f => f.Id == id);
            if (entry is null || entry.FilePath == primary) throw PersonalInput.Invalid("removeAttachmentIds");
            files.Remove(entry);
        }
        foreach (var (name, data) in _uploads)
        {
            // Native stores also keep per-item subdirectories. Never trust a restored item ID as a path.
            if (ownerId is "" or "." or ".." || ownerId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                ownerId != ownerId.TrimEnd(' ', '.')) throw PersonalInput.Invalid("attachment owner");
            bool duplicate = false;
            foreach (var existing in files.Where(f => f.DisplayName == name && f.IsManagedCopy).Take(8))
            {
                if (await SameContentAsync(existing, directory, data, token)) { duplicate = true; break; }
            }
            if (duplicate) continue;
            var file = await StoreAsync(Path.Combine(directory, ownerId), Path.GetExtension(name).ToLowerInvariant(), data, token);
            file.DisplayName = name;
            files.Add(file);
        }
        token.ThrowIfCancellationRequested();
    }

    internal async Task<TodoAttachment> StoreImageAsync(string folder, TodoAttachment? previous, CancellationToken token)
    {
        if (previous?.IsManagedCopy == true && await SameContentAsync(previous, folder, _image!, token))
            return previous;
        var image = await StoreAsync(folder, ImageExtension(_image!), _image!, token);
        image.DisplayName = "image" + Path.GetExtension(image.FilePath);
        return image;
    }

    internal void Commit() => _created.Clear();
    public async ValueTask DisposeAsync()
    {
        // Failed or cancelled writes follow the same ownership and recycling policy as native edits.
        foreach (var file in _created)
            await AttachmentStorageService.TryDeleteManagedCopyAsync(file.Path, file.Root, _recycle);
    }

    // Both editors make a deep clone before patching. Files are immutable and get new IDs on replacement.
    internal static bool SameAttachments(List<TodoAttachment> before, List<TodoAttachment> after) =>
        before.Count == after.Count && before.Select(file => file.Id).SequenceEqual(after.Select(file => file.Id));

    internal static void WriteMetadata(Utf8JsonWriter w, IEnumerable<TodoAttachment> files)
    {
        w.WriteStartArray("attachments");
        foreach (var file in files)
        {
            w.WriteStartObject();
            w.WriteString("id", file.Id);
            w.WriteString("name", Path.GetFileName(file.DisplayName));
            w.WriteString("type", file.Type);
            w.WriteBoolean("managed", file.IsManagedCopy);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static bool TryResolveFile(TodoAttachment file, string folder, out string path)
    {
        path = Path.GetFullPath(file.FilePath);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
            !Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) ||
            path.AsSpan(root.Length).Contains(':')) return false;
        CheckDirectory(Path.GetDirectoryName(path)!);
        var info = new FileInfo(path);
        return info.Exists && info.LinkTarget is null && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            info.Length is >= 1 and <= MaxBytes;
    }

    private static async Task<bool> SameContentAsync(TodoAttachment file, string folder, byte[] data, CancellationToken token)
    {
        if (!TryResolveFile(file, folder, out string path)) return false;
        using var stream = File.OpenRead(path);
        if (stream.Length != data.Length) return false;
        byte[] existing = new byte[data.Length];
        await stream.ReadExactlyAsync(existing, token);
        return existing.AsSpan().SequenceEqual(data);
    }

    internal static async Task<string> ReadAsync(IEnumerable<TodoAttachment> files, string id,
        string folder, CancellationToken token, string? image = null, string? imageFolder = null)
    {
        var file = files.SingleOrDefault(f => id == "image" ? image is not null && f.FilePath == image : f.Id == id);
        if (file is null || !file.IsManagedCopy) return DeskBoxAgentBridgeServer.BuildErrorJson("attachment.unavailable");
        if (!TryResolveFile(file, folder, out var path) &&
            !(file.FilePath == image && imageFolder is not null && TryResolveFile(file, imageFolder, out path)))
            return DeskBoxAgentBridgeServer.BuildErrorJson("attachment.unavailable");
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxBytes) return DeskBoxAgentBridgeServer.BuildErrorJson("attachment.too_large");
        byte[] bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token);
        return DeskBoxAgentBridgeServer.BuildSuccessJson(w =>
        {
            w.WriteString("name", Path.GetFileName(file.DisplayName));
            w.WriteBase64String("dataBase64", bytes);
        });
    }
}
