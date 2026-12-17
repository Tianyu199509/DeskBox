using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Features.Appearance;

public sealed partial class AppearanceSettingsViewModel
{
    private FileIconProfile? _undoFileIcons;
    private FileIconProfile? _lastAppliedFileIcons;
    private bool _hasFileUndo;
    private bool _refreshingFileIcons;

    private FileIconProfile CurrentIcons => _settings.ReadFileProfile() ??
        new(IconSize, TextSize, LayoutDensityScale, HorizontalSpacingScale,
            VerticalSpacingScale, FileNameWidthScale, FileNameLineCount);

    public IReadOnlyList<SettingsOption> FilePresets => new SettingsOption[]
    {
        new(LayoutDensityKinds.Follow, _localize("Widget.ChromeMode.System")),
        new(LayoutDensityKinds.DesktopSmall, GetLayoutDensityDisplayName(LayoutDensityKinds.DesktopSmall)),
        new(LayoutDensityKinds.DesktopMedium, GetLayoutDensityDisplayName(LayoutDensityKinds.DesktopMedium)),
        new(LayoutDensityKinds.DesktopLarge, GetLayoutDensityDisplayName(LayoutDensityKinds.DesktopLarge)),
        new(LayoutDensityKinds.Custom, _localize("Settings.Density.Custom"))
    };

    public string FilePreset
    {
        get => _settings.ReadFileProfile()?.ResolveName() ?? LayoutDensityKinds.Follow;
        set
        {
            if (_refreshingFileIcons || _isSyncingPresentation || value == FilePreset) return;
            if (value == LayoutDensityKinds.Follow) SetFileIcons(null, true);
            else if (value == LayoutDensityKinds.Custom) SetFileIcons(CurrentIcons with { Custom = true }, true);
            else if (LayoutDensityKinds.IsDesktop(value)) SetFileIcons(FileIconProfile.FromPreset(value), true);
        }
    }

    public bool CanUndoFileIcons => _hasFileUndo && _lastAppliedFileIcons == _settings.ReadFileProfile();
    public bool HasFileNames => FileLines != LayoutDensityKinds.HiddenFileNameLineCount;
    public double FileImage { get => CurrentIcons.IconSize; set => SetFileIcons(CurrentIcons with { IconSize = value }); }
    public double FileFont { get => CurrentIcons.FontSize; set => SetFileIcons(CurrentIcons with { FontSize = value }); }
    public double FileSpacing { get => CurrentIcons.Density; set => SetFileIcons(CurrentIcons with { Density = value }); }
    public double FileHorizontal { get => CurrentIcons.Horizontal; set => SetFileIcons(CurrentIcons with { Horizontal = value }); }
    public double FileVertical { get => CurrentIcons.Vertical; set => SetFileIcons(CurrentIcons with { Vertical = value }); }
    public double FileLabelWidth { get => CurrentIcons.NameWidth; set => SetFileIcons(CurrentIcons with { NameWidth = value }); }
    public int FileLines { get => CurrentIcons.Lines; set => SetFileIcons(CurrentIcons with { Lines = value }); }

    public void UndoFileIcons()
    {
        if (CanUndoFileIcons) SetFileIcons(_undoFileIcons);
    }

    private void SetFileIcons(FileIconProfile? profile, bool canUndo = false)
    {
        if (_refreshingFileIcons || _isSyncingPresentation) return;
        var previous = _settings.ReadFileProfile();
        profile = profile?.Normalized();
        if (previous == profile) return;
        _undoFileIcons = previous;
        _lastAppliedFileIcons = profile;
        _hasFileUndo = canUndo;
        _settings.SetFileProfile(profile);
        RefreshFileIcons();
        AppearanceValueCommitted?.Invoke();
    }

    private void RefreshFileIcons()
    {
        _refreshingFileIcons = true;
        try
        {
            OnPropertyChanged(nameof(FilePreset));
            OnPropertyChanged(nameof(FileImage));
            OnPropertyChanged(nameof(FileFont));
            OnPropertyChanged(nameof(FileSpacing));
            OnPropertyChanged(nameof(FileHorizontal));
            OnPropertyChanged(nameof(FileVertical));
            OnPropertyChanged(nameof(FileLabelWidth));
            OnPropertyChanged(nameof(FileLines));
            OnPropertyChanged(nameof(HasFileNames));
            OnPropertyChanged(nameof(CanUndoFileIcons));
        }
        finally { _refreshingFileIcons = false; }
    }
}
