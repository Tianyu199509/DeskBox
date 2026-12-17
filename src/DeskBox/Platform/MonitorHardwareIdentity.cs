using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace DeskBox.Platform;

internal static class MonitorHardwareIdentity
{
    internal static bool IsDisconnected(string? id) =>
        string.Equals(id?.Trim(), "WinDisc", StringComparison.OrdinalIgnoreCase);

    // Only accept a monitor device interface, not a friendly name, DISPLAYn
    // alias or a generic driver placeholder such as Default_Monitor.
    internal static string? ModelOf(string? path)
    {
        if (path is null || !path.StartsWith(@"\\?\DISPLAY#", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string[] parts = path.Split('#');
        if (parts.Length != 4 || parts[1].Length != 7 ||
            !parts[1].Take(3).All(char.IsAsciiLetter) || !parts[1].Skip(3).All(char.IsAsciiHexDigit) ||
            parts[2].Length == 0 || parts[2].Contains('\\') || parts[2].Contains('/') ||
            !parts[3].StartsWith('{') || !parts[3].EndsWith('}'))
        {
            return null;
        }

        return parts[1].ToUpperInvariant();
    }

    // A disconnected monitor normally remains registered. An orphan binding
    // without a saved profile is eligible for model matching only after its
    // device instance has actually disappeared from the device inventory.
    internal static bool IsInstanceMissing(string path)
    {
        if (ModelOf(path) is not { } model)
        {
            return false;
        }

        try
        {
            using var displays = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\DISPLAY");
            if (displays is null)
            {
                return false;
            }

            using var instance = displays.OpenSubKey($@"{model}\{path.Split('#')[2]}");
            return instance is null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    // The interface path contains port and adapter instance data. Use it only
    // to locate the EDID, never as part of the hardware fingerprint.
    internal static string? Read(string? devicePath)
    {
        if (devicePath is null || !devicePath.StartsWith(@"\\?\DISPLAY#", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string[] parts = devicePath.Split('#');
        if (parts.Length != 4 || parts[1].Length == 0 || parts[2].Length == 0 ||
            parts[1].Contains('\\') || parts[2].Contains('\\'))
        {
            return null;
        }

        try
        {
            using var parameters = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{parts[1]}\{parts[2]}\Device Parameters");
            return parameters?.GetValue("EDID") is byte[] edid ? FromEdid(edid) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static string? FromEdid(ReadOnlySpan<byte> edid)
    {
        ReadOnlySpan<byte> header = [0, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0];
        if (edid.Length < 128 || !edid.StartsWith(header) || (edid[8] | edid[9]) == 0)
        {
            return null;
        }

        int checksum = 0;
        foreach (byte value in edid[..128])
        {
            checksum += value;
        }

        if ((checksum & 0xff) != 0)
        {
            return null;
        }

        // A model is not a serial fingerprint. The layout service may use it
        // separately after checking the whole display set for ambiguity.
        uint number = BinaryPrimitives.ReadUInt32LittleEndian(edid[12..16]);
        string? serial = number is 0 or uint.MaxValue ? null : number.ToString("X8");
        ReadOnlySpan<byte> serialTag = [0, 0, 0, 0xff, 0];
        for (int offset = 54; offset <= 108; offset += 18)
        {
            var descriptor = edid.Slice(offset, 18);
            if (!descriptor.StartsWith(serialTag))
            {
                continue;
            }

            string text = Encoding.ASCII.GetString(descriptor[5..]).Trim('\0', ' ', '\n', '\r');
            if (text.Any(c => char.IsAsciiLetterOrDigit(c) && c != '0') &&
                text.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            {
                serial = $"{serial}/{text}";
                break;
            }
        }

        if (serial is null)
        {
            return null;
        }

        string identity = $"{Convert.ToHexString(edid[8..12])}:{serial}";
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(identity)).AsSpan(0, 16));
    }
}
