namespace DeskBox.Services;

// Desktop widgets and in-flight actions share a transport until the last consumer leaves.
// The Studio/settings host keeps its own process-lifetime service.
internal sealed class WidgetAiRuntime : IDisposable
{
    private static readonly object Gate = new();
    private static DeskBoxAiService? _active;
    private static Lazy<HttpClient>? _client;
    private static CustomWidgetAiCredentialStore? _credentials;
    private static CustomWidgetStudioPreferencesStore? _preferences;
    private static int _users;
    private int _released;

    internal DeskBoxAiService Service { get; }
    private readonly bool _borrowed;

    private WidgetAiRuntime(DeskBoxAiService service, bool borrowed)
    {
        Service = service;
        _borrowed = borrowed;
    }

    internal static WidgetAiRuntime Acquire(DeskBoxAiService? provided = null)
    {
        if (provided is not null) return new(provided, true);
        lock (Gate)
        {
            _client ??= new(DeskBoxAiService.CreateTransport);
            _credentials ??= CustomWidgetAiCredentialStore.CreateWhileObserved();
            _preferences ??= new();
            _active ??= DeskBoxAiService.CreateWidgetRuntimeService(_credentials, _preferences, _client);
            _users++;
            return new(_active, false);
        }
    }

    internal static bool IsActive { get { lock (Gate) return _active is not null; } }

    public void Dispose()
    {
        if (_borrowed || Interlocked.Exchange(ref _released, 1) != 0) return;
        lock (Gate)
        {
            if (--_users != 0) return;
            if (_client is { IsValueCreated: true }) _client.Value.Dispose();
            _credentials?.Dispose();
            _preferences?.Dispose();
            _credentials = null;
            _preferences = null;
            _active = null;
            _client = null;
        }
    }
}
