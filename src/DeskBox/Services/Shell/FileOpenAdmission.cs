namespace DeskBox.Services;

internal sealed class FileOpenAdmission : IDisposable
{
    private static readonly Dictionary<string, FileOpenAdmission> Active = new(StringComparer.OrdinalIgnoreCase);
    private static long _next;
    private readonly string _key;
    internal long Id { get; }

    private FileOpenAdmission(string key)
    {
        _key = key;
        Id = ++_next;
    }

    internal static FileOpenAdmission? TryAcquire(string path)
    {
        string key = path;
        try
        {
            if (Path.IsPathFullyQualified(path)) key = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            // Let Shell decide whether a non-file parsing name is valid.
        }

        lock (Active)
        {
            if (Active.ContainsKey(key)) return null;
            var ticket = new FileOpenAdmission(key);
            Active.Add(key, ticket);
            return ticket;
        }
    }

    public void Dispose()
    {
        lock (Active)
        {
            if (ReferenceEquals(Active.GetValueOrDefault(_key), this))
                Active.Remove(_key);
        }
    }
}
