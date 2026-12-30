using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class MusicWidgetContent
{
    private PointerEventHandler? _lyricsWheel;
    private CancellationTokenSource? _lyricsResume;
    private bool _browsingLyrics;
    private bool _draggingLyrics;
    private MenuFlyout? _lyricsMenu;
    private bool _invalidLyricFile;

    private (int First, int Last) RealizedLyricRange()
    {
        int last = (LyricsListView?.Items.Count ?? 0) - 1;
        return LyricsListView?.ItemsPanelRoot is ItemsStackPanel panel && panel.FirstCacheIndex >= 0
            ? (panel.FirstCacheIndex, Math.Min(last, panel.LastCacheIndex))
            : (0, last);
    }

    private double LyricOpacity(int itemIndex, int activeIndex) =>
        _browsingLyrics && itemIndex != activeIndex ? 0.78 : ComputeBaseLyricDistanceOpacity(itemIndex, activeIndex);

    private void LyricsManipulationStarted(object? sender, object e)
    {
        _draggingLyrics = true;
        BeginLyricsBrowsing();
    }

    private void LyricsManipulationCompleted(object? sender, object e)
    {
        _draggingLyrics = false;
        BeginLyricsBrowsing();
    }

    private void CancelLyricsResume()
    {
        var previous = _lyricsResume;
        _lyricsResume = null;
        previous?.Cancel();
        previous?.Dispose();
    }

    private void BeginLyricsBrowsing()
    {
        if (_isDisposed || !IsLyricsOverlayActive || ViewModel?.LyricLines.Count is not > 0) return;
        ++_lyricsTapVersion;
        if (!_browsingLyrics)
        {
            _browsingLyrics = true;
            UpdateLyricsAction();
            UpdateLyricsItemHighlighting();
        }
        CancelLyricsResume();
        if (!_draggingLyrics)
        {
            _lyricsResume = new CancellationTokenSource();
            _ = ResumeLyricsAfterIdleAsync(_lyricsResume.Token);
        }
    }

    private async Task ResumeLyricsAfterIdleAsync(CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(6), token); }
        catch (OperationCanceledException) { return; }
        if (token.IsCancellationRequested || _isDisposed || !IsLyricsOverlayActive) return;
        ResetLyricsBrowsing();
        ScrollActiveLyricIntoView();
    }

    private void ResetLyricsBrowsing()
    {
        CancelLyricsResume();
        _browsingLyrics = _draggingLyrics = _invalidLyricFile = false;
        _lyricsMenu?.Hide();
        _lyricsMenu = null;
        if (!_isDisposed) UpdateLyricsAction();
    }

    private void UpdateLyricsAction()
    {
        if (ViewModel is not { } vm || LyricsAction is null || LyricsMore is null) return;
        string label = vm.Text("Music.Lyrics.Options");
        ToolTipService.SetToolTip(LyricsMore, label);
        AutomationProperties.SetName(LyricsMore, label);
        bool visible = _browsingLyrics || vm.CanRetryLyrics || _invalidLyricFile;
        LyricsAction.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        LyricsAction.Content = vm.Text(_invalidLyricFile ? "Music.Lyrics.Invalid" :
            _browsingLyrics ? "Music.Lyrics.Return" : "Music.Action.RetryConnection");
    }

    private bool IsInsideLyricsAction(DependencyObject? source)
    {
        for (var node = source; node is not null && node != LyricsOverlayPanel; node = VisualTreeHelper.GetParent(node))
            if (node == LyricsMore || node == LyricsAction) return true;
        return false;
    }

    private void LyricsAction_Click(object sender, RoutedEventArgs e)
    {
        if (_invalidLyricFile) { PickLyricsFile(); return; }
        if (_browsingLyrics)
        {
            ResetLyricsBrowsing();
            ScrollActiveLyricIntoView();
        }
        else ViewModel?.RematchLyrics();
    }

    private void LyricsPanel_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        ShowLyricsMenu();
    }

    private void LyricsMore_Click(object sender, RoutedEventArgs e)
    {
        ShowLyricsMenu();
    }

    private void ShowLyricsMenu()
    {
        if (ViewModel is not { } vm || LyricsMore?.IsLoaded != true) return;
        ++_lyricsTapVersion;
        _lyricsMenu?.Hide();
        var menu = _lyricsMenu = new MenuFlyout();
        void Add(string text, Action action, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (vm.LyricLines.Count > 0)
        {
            Add(vm.LyricsOffsetEarlierTooltip, () => AdjustOffset(-500));
            Add(vm.LyricsOffsetLaterTooltip, () => AdjustOffset(500));
            Add(vm.LyricsOffsetResetTooltip + "  " + vm.LyricsOffsetText, () => AdjustOffset(0), vm.HasNonZeroLyricsOffset);
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        Add(vm.Text("Music.Lyrics.Rematch"), () => { _invalidLyricFile = false; vm.RematchLyrics(); });
        Add(vm.Text("Music.Lyrics.File"), PickLyricsFile);
        menu.Closed += (_, _) => { if (ReferenceEquals(menu, _lyricsMenu)) _lyricsMenu = null; };
        menu.ShowAt(LyricsMore);
    }

    private async void AdjustOffset(int delta)
    {
        if (ViewModel is not { } vm) return;
        try
        {
            await vm.AdjustLyricsOffsetAsync(delta, reset: delta == 0);
            if (!_isDisposed) ScrollActiveLyricIntoView();
        }
        catch (Exception ex) { App.LogVerbose($"[MusicWidget] Offset change skipped: {ex.GetType().Name}"); }
    }

    private async void PickLyricsFile()
    {
        if (ViewModel is not { } vm || XamlRoot?.ContentIslandEnvironment is not { } env) return;
        var identity = vm.TrackIdentity;
        try
        {
            nint owner = Microsoft.UI.Win32Interop.GetWindowFromWindowId(env.AppWindowId);
            string? file = await FileOpenPickerService.PickSingleFileAsync(owner,
                [".lrc", ".qrc", ".krc", ".yrc", ".ttml", ".vtt", ".srt", ".lrcx", ".json", ".txt"],
                PickerLocationId.MusicLibrary);
            if (file is null || _isDisposed || identity != vm.TrackIdentity) return;
            bool valid = await vm.SelectLyricsFileAsync(file, identity);
            if (_isDisposed || identity != vm.TrackIdentity) return;
            _invalidLyricFile = !valid;
            UpdateLyricsAction();
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[MusicWidget] Lyrics selection failed: {ex.GetType().Name}");
            if (!_isDisposed) { _invalidLyricFile = true; UpdateLyricsAction(); }
        }
    }
}
