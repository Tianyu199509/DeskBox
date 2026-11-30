using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// The post-restore machine-local path rebase runs on the restored settings
/// object. A null element in the widget list or in a file widget's items —
/// which the typed loader accepts — used to abort the whole pass with
/// NullReferenceException, so every other machine-local path stayed pointing
/// at the source profile after a cross-profile restore.
/// </summary>
public sealed class RestorePathRebaseNullElementTests
{
    private const string AliceDataPath = @"C:\Users\alice\AppData\Local\DeskBox\data";
    private const string BobProfile = @"C:\Users\bob";

    [Fact]
    public void Rebase_SkipsNullWidgetElements_AndStillRebasesEverythingElse()
    {
        var followsDefault = new WidgetConfig
        {
            Id = "follows",
            WidgetKind = WidgetKind.File,
            FollowsDefaultStoragePath = true,
            MappedFolderPath = @"C:\Users\alice\DeskBox\Work",
            Items = [null!],
        };
        var settings = new AppSettings
        {
            DefaultManagedStorageRootPath = @"C:\Users\alice\DeskBox",
            Widgets = [null!, followsDefault],
        };

        RestorePathRebaseResult result = RestoreMachineLocalPathRebase.Rebase(settings, AliceDataPath, BobProfile);

        Assert.Equal(1, result.SettingsPathsRebased);
        Assert.Equal(1, result.WidgetsRebased);
        Assert.Equal(@"C:\Users\bob\DeskBox", settings.DefaultManagedStorageRootPath);
        Assert.Equal(@"C:\Users\bob\DeskBox\Work", followsDefault.MappedFolderPath);
    }

    [Fact]
    public void Rebase_TreatsANullWidgetListAsEmpty()
    {
        var settings = new AppSettings
        {
            DefaultManagedStorageRootPath = @"C:\Users\alice\DeskBox",
            Widgets = null!,
        };

        RestorePathRebaseResult result = RestoreMachineLocalPathRebase.Rebase(settings, AliceDataPath, BobProfile);

        Assert.Equal(1, result.SettingsPathsRebased);
        Assert.Equal(0, result.WidgetsRebased);
        Assert.Equal(@"C:\Users\bob\DeskBox", settings.DefaultManagedStorageRootPath);
    }

    [Fact]
    public void RebaseFolderTree_LeavesNullItemsAlone_AndRebasesTheRemainingOnes()
    {
        var config = new WidgetConfig
        {
            MappedFolderPath = @"C:\Users\alice\DeskBox\Work",
            Items =
            [
                null!,
                new WidgetItemConfig { Path = @"C:\Users\alice\DeskBox\Work\a.txt" },
            ],
        };

        bool changed = WidgetPathRebaseHelper.RebaseFolderTree(
            config,
            @"C:\Users\alice\DeskBox\Work",
            @"C:\Users\bob\DeskBox\Work");

        Assert.True(changed);
        Assert.Equal(@"C:\Users\bob\DeskBox\Work", config.MappedFolderPath);
        Assert.Null(config.Items[0]);
        Assert.Equal(@"C:\Users\bob\DeskBox\Work\a.txt", config.Items[1].Path);
    }
}
