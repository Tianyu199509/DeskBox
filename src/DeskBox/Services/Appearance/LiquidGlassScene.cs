using System.Diagnostics;
using DeskBox.Platform;
using Microsoft.UI.Dispatching;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Microsoft.UI.Composition;

namespace DeskBox.Services;

/// <summary>
/// A shared desktop frame and shader pipeline. Frame arrival only posts a coalesced
/// notification. All frame leases, drawing surfaces and brush changes belong to the UI dispatcher.
/// </summary>
internal sealed class LiquidGlassScene
{
    [ThreadStatic] private static LiquidGlassScene? s_current;
    private readonly DispatcherQueue _queue;
    private readonly List<Pane> _panes = [];
    private LiquidGlassDevice? _gpu;
    private CompositionGraphicsDevice? _graphics;
    private readonly Compositor _compositor;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private Direct3D11CaptureFrame? _frame;
    private Win32Helper.RECT _desktop;
    private int _posted;
    private int _newFrame;
    private bool _stopped;
    private int _generation;
    private int _activePanes;
    private long _captureStart;
    private long _lastRender;

#if DEBUG
    // Allow side-by-side measurements with an isolated preview profile.
    internal static readonly bool LiveTransitions =
        Environment.GetEnvironmentVariable("DESKBOX_GLASS_TRANSITION") != "frozen";
#else
    internal const bool LiveTransitions = true;
#endif

    internal enum Presentation { Hidden, Covered, Animating, Visible }

    // Position-only invalidations can arrive at 240–360 Hz on gaming panels.
    // New desktop frames, resizes and the final position bypass this limit.
    internal static bool MotionDrawDue(long last, long now) =>
        last == 0 || now - last >= Stopwatch.Frequency / 120;

    internal static bool ShouldSample(Presentation state, bool live, bool hasBrush, bool warming) => state switch
    {
        Presentation.Hidden => false,
        Presentation.Covered => !hasBrush || (live && warming),
        Presentation.Animating => !hasBrush || live,
        _ => true
    };

    internal static void OnWindowMinimizing()
    {
        // The normal monitor evaluation is deliberately debounced. Start WGC
        // on the leading edge so its first frame can precede the DWM reveal.
        if (s_current is not { _stopped: false } scene || !LiveTransitions) return;
        foreach (var pane in scene._panes) pane.WarmIfCovered();
    }

    private LiquidGlassScene(DispatcherQueue queue, Compositor compositor) =>
        (_queue, _compositor) = (queue, compositor);

    internal static Pane Attach(DispatcherQueue queue, Compositor compositor, Action refresh)
    {
        var scene = s_current ??= new(queue, compositor);
        var pane = new Pane(scene, refresh);
        scene._panes.Add(pane);
        return pane;
    }

    internal sealed class Pane : IDisposable
    {
        private readonly LiquidGlassScene _scene;
        private readonly Action _refresh;
        private CompositionDrawingSurface? _surface;
        private CompositionSurfaceBrush? _brush;
        private int _width, _height;
        private bool _disposed;
        private LiquidGlassDevice.Lens _lens;
        private int _left, _top;
        private bool _dirty;
        private TaskCompletionSource? _firstDraw;
        private Presentation _state;
        private int _transition;
        private bool _warming;
#if DEBUG
        private int _drawCount, _desktopFrames;
        private long _enteredAt;
#endif

        internal Pane(LiquidGlassScene scene, Action refresh) => (_scene, _refresh) = (scene, refresh);
        internal CompositionSurfaceBrush? Brush => _scene._stopped ? null : _brush;
        internal bool IsActive { get; private set; }

        // Keep the composited pane in the visual tree. A covered or hidden
        // window needs neither new frames nor its own desktop-sized texture.
        internal void Present(Presentation state)
        {
            if (_disposed || _scene._stopped) return;
            if (_state != state)
            {
#if DEBUG
                if (_enteredAt != 0)
                {
                    App.LogVerbose($"[LiquidGlass] {_state} -> {state}, live={LiveTransitions}, " +
                        $"duration={Stopwatch.GetElapsedTime(_enteredAt).TotalMilliseconds:F1} ms, " +
                        $"draws={_drawCount}, newFrames={_desktopFrames}, brushed={_brush is not null}.");
                }
                _enteredAt = Stopwatch.GetTimestamp();
                _drawCount = _desktopFrames = 0;
#endif
                _state = state;
                _transition++;
                _warming = false;
                if (state == Presentation.Covered && LiveTransitions) WarmIfCovered();
                if (state == Presentation.Visible && _dirty && _scene._frame is not null) _scene.Post();
            }
            SetActive(ShouldSample(state, LiveTransitions, _brush is not null, _warming));
        }

        internal void WarmIfCovered()
        {
            if (_state != Presentation.Covered || _disposed || _scene._stopped) return;
            _warming = true;
            SetActive(true);
            _ = EndWarmupAsync(++_transition);
        }

        private async Task EndWarmupAsync(int transition)
        {
            await Task.Delay(260);
            if (_disposed || transition != _transition) return;
            _warming = false;
            Present(_state);
        }

        private void SetActive(bool active)
        {
            if (_disposed || IsActive == active || _scene._stopped) return;
            IsActive = active;
            if (active)
            {
                _dirty = true;
                if (++_scene._activePanes == 1) _ = _scene.StartAsync();
                else if (_scene._frame is not null) _scene.Post();
            }
            else
            {
                CompleteWait();
                if (--_scene._activePanes == 0) _scene.StopCapture();
            }
        }

        internal Task WaitForFirstDrawAsync()
        {
            if (!IsActive || _scene._stopped || !_dirty) return Task.CompletedTask;
            _firstDraw ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _firstDraw.Task;
        }

        private void CompleteWait()
        {
            _firstDraw?.TrySetResult();
            _firstDraw = null;
        }

        internal void Update(Win32Helper.RECT bounds, float scale, float radius, bool dark,
            Windows.UI.Color tint, float intensity, float opacity, float blur)
        {
            if (_disposed || _scene._stopped) return;
            var lens = new LiquidGlassDevice.Lens
            {
                Extent = new(bounds.Right - bounds.Left, bounds.Bottom - bounds.Top),
                Dpi = scale,
                Radius = radius * scale,
                Strength = intensity,
                Blur = blur,
                Opacity = opacity,
                Tint = new(tint.R / 255f, tint.G / 255f, tint.B / 255f),
                Dark = dark ? 1 : 0
            };
            if (lens.Extent.X < 1 || lens.Extent.Y < 1) return;
            if (_left == bounds.Left && _top == bounds.Top && _lens.Equals(lens)) return;
            _left = bounds.Left;
            _top = bounds.Top;
            _lens = lens;
            _dirty = true;
            if (IsActive && _scene._frame is not null) _scene.Post();
        }

        internal void MoveTo(Windows.Graphics.PointInt32 position)
        {
            if (!IsActive || _disposed || _scene._stopped ||
                (_left == position.X && _top == position.Y)) return;
            _left = position.X;
            _top = position.Y;
            _dirty = true;
            if (_scene._frame is not null && (_state != Presentation.Animating ||
                MotionDrawDue(_scene._lastRender, Stopwatch.GetTimestamp()))) _scene.Post();
        }

        internal void Draw(bool changed)
        {
            if (!IsActive || _disposed || (!_dirty && !changed) || _lens.Extent.X <= 0 || _lens.Extent.Y <= 0) return;
            int width = (int)_lens.Extent.X, height = (int)_lens.Extent.Y;
            if (_surface is null)
            {
                _surface = _scene._graphics!.CreateDrawingSurface(new(width, height),
                    Microsoft.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    Microsoft.Graphics.DirectX.DirectXAlphaMode.Premultiplied);
            }
            else if (_width != width || _height != height)
            {
                _surface.Resize(new(width, height));
            }
            _width = width;
            _height = height;
            var lens = _lens;
            lens.DesktopOrigin = new(_left - _scene._desktop.Left, _top - _scene._desktop.Top);
            var desktop = _scene._desktop;
            lens.Texel = new(1f / (desktop.Right - desktop.Left), 1f / (desktop.Bottom - desktop.Top));
            _scene._gpu!.Draw(_surface, lens);
#if DEBUG
            ++_drawCount;
            if (changed) ++_desktopFrames;
#endif
            _dirty = false;
            if (_brush is null)
            {
                _brush = _scene._compositor.CreateSurfaceBrush(_surface);
                _brush.Stretch = CompositionStretch.Fill;
                // Keep acrylic connected until the first complete frame is available.
                _refresh();
            }
            CompleteWait();
        }

        internal void Invalidate()
        {
            CompleteWait();
            if (!_disposed && _brush is not null) _refresh();
        }

        public void Dispose()
        {
            if (_disposed) return;
            SetActive(false);
            _disposed = true;
            _scene._panes.Remove(this);
            try { _brush?.Dispose(); } catch { }
            try { _surface?.Dispose(); } catch { }
            _brush = null;
            _surface = null;
            if (_scene._panes.Count == 0)
            {
                s_current = null;
                _scene.Stop();
            }
        }
    }

    private async Task StartAsync()
    {
        int generation = ++_generation;
        _captureStart = Stopwatch.GetTimestamp();
        try
        {
            if (_gpu is null)
            {
                // Device creation and the first shader compile can take several frames.
                var gpu = await Task.Run(LiquidGlassDevice.Create);
                if (generation != _generation)
                {
                    gpu.Dispose();
                    return;
                }
                _gpu = gpu;
                _graphics = gpu.CreateGraphicsDevice(_compositor);
            }
            else
            {
                // Let the entire group reattach its existing visuals first.
                await Task.Yield();
                if (generation != _generation) return;
            }
            _item = DesktopGlassSource.Open(out _desktop);
            var size = _item.Size;
            if (!AcceptsFrame(_desktop, size.Width, size.Height))
                throw new NotSupportedException("Unsupported desktop bounds.");
            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_gpu.CaptureDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
            _session = _pool.CreateCaptureSession(_item);
            DesktopGlassSource.Configure(_session);
            _item.Closed += Closed;
            _pool.FrameArrived += FrameArrived;
            _session.StartCapture();
            App.LogVerbose("[LiquidGlass] Desktop capture started.");
            await Task.Delay(TimeSpan.FromSeconds(3));
            if (generation == _generation && _frame is null) Fail("No desktop frame.");
        }
        catch (Exception ex)
        {
            if (generation == _generation) Fail($"Initialization failed (0x{ex.HResult:X8}).");
        }
    }

    internal static bool AcceptsFrame(Win32Helper.RECT desktop, int width, int height) =>
        width is >= 32 and <= 16384 && height is >= 32 and <= 16384 &&
        width == desktop.Right - desktop.Left && height == desktop.Bottom - desktop.Top &&
        (long)width * height <= 33_554_432;

    private void Closed(GraphicsCaptureItem sender, object args) =>
        _queue.TryEnqueue(() =>
        {
            if (ReferenceEquals(sender, _item)) Fail("Desktop window closed.");
        });

    private void FrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        Interlocked.Exchange(ref _newFrame, 1);
        Post();
    }

    private void Post()
    {
        if (Interlocked.Exchange(ref _posted, 1) == 0 && !_queue.TryEnqueue(Render))
            Interlocked.Exchange(ref _posted, 0);
    }

    private void Render()
    {
        Interlocked.Exchange(ref _posted, 0);
        if (_stopped || _pool is null) return;
        try
        {
            bool changed = false;
            if (Interlocked.Exchange(ref _newFrame, 0) != 0 && _pool.TryGetNextFrame() is { } next)
            {
                // Lease one of the two buffers for clear glass and static-desktop
                // drags. Return it as soon as its replacement is bound.
                try
                {
                    var size = next.ContentSize;
                    if (!AcceptsFrame(_desktop, size.Width, size.Height))
                        throw new InvalidOperationException("Desktop size changed.");
                    _gpu!.SetFrame(next);
                }
                catch
                {
                    next.Dispose();
                    throw;
                }
                var previous = _frame;
                _frame = next;
                previous?.Dispose();
                changed = true;
            }
            if (_frame is null) return;
            _lastRender = Stopwatch.GetTimestamp();
            foreach (var pane in _panes) pane.Draw(changed);
            if (_captureStart != 0)
            {
                App.LogVerbose($"[LiquidGlass] First draw in {Stopwatch.GetElapsedTime(_captureStart).TotalMilliseconds:F1} ms, panes={_activePanes}.");
                _captureStart = 0;
            }
        }
        catch (Exception ex) { Fail($"Drawing failed (0x{ex.HResult:X8})."); }
    }

    private void Fail(string reason)
    {
        if (_stopped) return;
        App.Log($"[LiquidGlass] {reason} Using acrylic.");
        Stop();
        foreach (var pane in _panes) pane.Invalidate();
    }

    private void StopCapture()
    {
        ++_generation;
        if (_session is not null) App.LogVerbose("[LiquidGlass] Desktop capture stopped.");
        try { if (_pool is not null) _pool.FrameArrived -= FrameArrived; } catch { }
        try { if (_item is not null) _item.Closed -= Closed; } catch { }
        try { _session?.Dispose(); } catch { }
        _gpu?.ReleaseFrame();
        try { _frame?.Dispose(); } catch { }
        try { _pool?.Dispose(); } catch { }
        Interlocked.Exchange(ref _newFrame, 0);
        _session = null;
        _frame = null;
        _pool = null;
        _item = null;
    }

    private void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        StopCapture();
        try { _graphics?.Dispose(); } catch { }
        _gpu?.Dispose();
        _graphics = null;
        _gpu = null;
    }
}
