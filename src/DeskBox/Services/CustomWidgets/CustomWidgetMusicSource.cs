namespace DeskBox.Services;

// UI subscriptions and one-shot reads share a lease. The final reader may finish after its widget is hidden.
internal sealed class CustomWidgetMusicSource(Func<IMusicSessionController> createSession, Func<string> cacheDirectory)
{
    internal static CustomWidgetMusicSource Shared { get; } = new(
        static () => new MusicSessionService(), CustomWidgetHostSnapshotService.GetSmtcCoverCacheDirectory);

    private readonly object _gate = new();
    private readonly List<EventHandler> _handlers = [];
    private CustomWidgetMusicObserver? _observer;
    private int _readers;

    internal bool IsObserved
    {
        get { lock (_gate) return _handlers.Count != 0; }
    }

    internal bool IsConnected
    {
        get { lock (_gate) return _observer?.IsConnected == true; }
    }

    internal IDisposable Subscribe(EventHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
        {
            GetObserverLocked();
            _handlers.Add(handler);
        }
        return new Subscription(this, handler);
    }

    internal async Task<CustomWidgetMusicSnapshot> ReadAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        CustomWidgetMusicObserver observer;
        lock (_gate)
        {
            observer = GetObserverLocked();
            _readers++;
        }
        try { return await observer.ReadAsync(forceRefresh, ct).ConfigureAwait(false); }
        finally { Release(null); }
    }

    private CustomWidgetMusicObserver GetObserverLocked() =>
        _observer ??= new CustomWidgetMusicObserver(createSession(), cacheDirectory, Notify);

    private void Release(EventHandler? subscriber)
    {
        CustomWidgetMusicObserver? retired = null;
        lock (_gate)
        {
            if (subscriber is null) _readers--;
            else _handlers.Remove(subscriber);
            if (_handlers.Count == 0 && _readers == 0)
            {
                retired = _observer;
                _observer = null;
            }
        }
        retired?.Dispose();
    }

    private void Notify(CustomWidgetMusicObserver sender)
    {
        EventHandler[] handlers;
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _observer)) return;
            handlers = _handlers.ToArray();
        }
        foreach (EventHandler handler in handlers)
        {
            try { handler(sender, EventArgs.Empty); }
            catch (Exception ex) { App.LogVerbose($"[CustomWidgetMusic] Subscriber failed: {ex.Message}"); }
        }
    }

    private sealed class Subscription(CustomWidgetMusicSource owner, EventHandler handler) : IDisposable
    {
        private EventHandler? _handler = handler;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _handler, null) is { } subscribed)
                owner.Release(subscribed);
        }
    }
}
