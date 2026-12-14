using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeskBox.Platform;

internal static partial class WindowsUserEnvironment
{
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("userenv.dll", SetLastError = true)]
    private static partial int CreateEnvironmentBlock(out nint block, SafeAccessTokenHandle token, int inherit);

    [LibraryImport("userenv.dll")]
    private static partial int DestroyEnvironmentBlock(nint block);

    internal static unsafe Dictionary<string, string> Read()
    {
        // Use the process identity even when running on an impersonating thread.
        const uint QueryAndDuplicate = 0x0008 | 0x0002;
        if (OpenProcessToken(-1, QueryAndDuplicate, out var token) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        using (token)
        {
            if (CreateEnvironmentBlock(out nint block, token, inherit: 0) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            try
            {
                var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (char* p = (char*)block; *p != '\0';)
                {
                    var entry = new string(p);
                    p += entry.Length + 1;
                    int equals = entry.IndexOf('=');
                    // Skip cmd's private =C: drive state, not a named variable.
                    if (equals > 0)
                        result[entry[..equals]] = entry[(equals + 1)..];
                }

                // Some remote sessions supply these only through the logon process.
                foreach (string key in new[] { "SESSIONNAME", "CLIENTNAME", "LOGONSERVER" })
                    if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } value)
                        result.TryAdd(key, value);

                return result;
            }
            finally
            {
                DestroyEnvironmentBlock(block);
            }
        }
    }
}
