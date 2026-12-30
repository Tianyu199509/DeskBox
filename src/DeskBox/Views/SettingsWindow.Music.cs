using System.ComponentModel;
using DeskBox.Contracts;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private StackPanel? _musicFolderList;
    private int _musicFolderVersion;

    private void MusicFolderList_Loaded(object sender, RoutedEventArgs e)
    {
        _musicFolderList = (StackPanel)sender;
        _musicSettingsViewModel.PropertyChanged -= MusicFolderPreferencesChanged;
        _musicSettingsViewModel.PropertyChanged += MusicFolderPreferencesChanged;
        UpdateMusicFolders();
    }

    private void MusicFolderList_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _musicFolderList)) return;
        _musicSettingsViewModel.PropertyChanged -= MusicFolderPreferencesChanged;
        _musicFolderList = null;
        ++_musicFolderVersion;
    }

    private void MusicFolderPreferencesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(_musicSettingsViewModel.Locations)) UpdateMusicFolders();
    }

    private async void UpdateMusicFolders()
    {
        if (_musicFolderList is not { } panel || _isClosed) return;
        int version = ++_musicFolderVersion;
        string T(string key) => _localizationService.T(key);
        var locations = _musicSettingsViewModel.Locations;
        var paths = LocalLyricsFolderList.Split(locations.All);
        panel.Children.Clear();
        if (paths.Count == 0)
        {
            panel.Children.Add(new TextBlock { Text = T("Settings.Music.LocalLyricsFolder.Unset"), Opacity = 0.7 });
            return;
        }

        var active = await Task.Run(() => paths.Select(Directory.Exists).ToArray());
        if (_isClosed || version != _musicFolderVersion || !ReferenceEquals(_musicFolderList, panel)) return;
        for (int i = 0; i < paths.Count; i++)
        {
            string path = paths[i];
            string name = MusicPlayerCatalog.KnownName(path.Replace('\\', '.')) ??
                (path.Contains("KuGou", StringComparison.OrdinalIgnoreCase) ? T("Settings.Music.LocalLyricsFolder.Player.KuGou") :
                    Path.GetFileName(Path.TrimEndingDirectorySeparator(path)));
            string origin = T(locations.IsAutomatic(path) ? "Music.Folder.Auto" : "Music.Folder.Manual");
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new StackPanel { Spacing = 2 };
            label.Children.Add(new TextBlock
            {
                Text = $"{name} · {origin} · {T(active[i] ? "Music.Folder.Ready" : "Music.Volume.Unavailable")}",
                TextWrapping = TextWrapping.Wrap
            });
            var detail = new TextBlock { Text = path, Opacity = 0.72, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(detail, path);
            label.Children.Add(detail);
            row.Children.Add(label);
            Button ButtonFor(int column, string glyph, string text)
            {
                var button = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 14 }, MinWidth = 32, Padding = new Thickness(8) };
                AutomationProperties.SetName(button, text + " " + path);
                ToolTipService.SetToolTip(button, text);
                Grid.SetColumn(button, column);
                row.Children.Add(button);
                return button;
            }
            var open = ButtonFor(1, "\uE8B7", T("Settings.QuickCapture.MirrorFolder.Open"));
            open.IsEnabled = active[i];
            open.Click += (_, _) => ShellLaunchService.FireAndForgetRevealInExplorer(path);
            ButtonFor(2, "\uE711", T("Music.Folder.Remove")).Click += (_, _) => _musicSettingsViewModel.RemoveFolder(path);
            panel.Children.Add(row);
        }
    }
}
