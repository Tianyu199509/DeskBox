namespace DeskBox.Services;

internal static class StorageFileNamePolicy
{
    internal static bool IsWindowsReservedDeviceFileName(string fileName)
    {
        int dotIndex = fileName.IndexOf('.');
        ReadOnlySpan<char> stem = (dotIndex >= 0 ? fileName.AsSpan(0, dotIndex) : fileName.AsSpan()).Trim();
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            stem[3] is >= '0' and <= '9')
        {
            return true;
        }

        return false;
    }
}
