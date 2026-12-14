using DeskBox.Services;

namespace DeskBox.Tests;

public class StudioWorkspaceLayoutTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(280, 1)]
    [InlineData(360, 2)]
    [InlineData(639, 2)]
    [InlineData(640, 4)]
    [InlineData(872, 4)]
    public void ComponentPaletteAdaptsToTheInspectorWidth(double width, int columns) =>
        Assert.Equal(columns, StudioWorkspaceLayout.PaletteColumns(width));

    [Theory]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, true, false, false, true)]
    [InlineData(false, true, false, false, true)]
    [InlineData(true, false, true, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(true, false, false, true, false)]
    [InlineData(false, true, false, true, false)]
    public void BothComposersUseSameSubmitRules(bool enter, bool control, bool shift, bool alt, bool submit) =>
        Assert.Equal(submit, StudioWorkspaceLayout.ShouldSubmit(enter, control, shift, alt));

    [Fact]
    public void RememberedWidthScalesWithoutStarvingTheConversationOrOverridingReset()
    {
        Assert.Equal(441, StudioWorkspaceLayout.StageWidth(1336, 300));
        Assert.Equal(574, StudioWorkspaceLayout.StageWidth(1336, 300, .43));
        Assert.Equal(430, StudioWorkspaceLayout.StageWidth(1000, 300, .43));
        Assert.Equal(304, StudioWorkspaceLayout.StageWidth(728, 640, .80));
        Assert.Equal(300, StudioWorkspaceLayout.StageWidth(960, 320, .10));
        Assert.Equal(840, StudioWorkspaceLayout.StageWidth(2500, 640, .50));
        Assert.Equal(380, StudioWorkspaceLayout.StageWidth(double.NaN, double.NaN));
    }

    [Fact]
    public void FailedSaveLeavesBothPreferencesAndNotificationsUntouched()
    {
        string root = Directory.CreateTempSubdirectory("deskbox-studio-prefs-").FullName;
        try
        {
            string blocker = Path.Combine(root, "blocker");
            File.WriteAllText(blocker, "file");
            using var prefs = new CustomWidgetStudioPreferencesStore(Path.Combine(blocker, "studio-prefs.json"));
            int changes = 0;
            prefs.PreferencesChanged += (_, _) => changes++;
            Assert.False(prefs.SetSendOnEnter(false));
            Assert.False(prefs.SetStageRatio(.48));
            Assert.False(prefs.SetStageRatio(double.NaN));
            Assert.True(prefs.SendOnEnter);
            Assert.Null(prefs.StageRatio);
            Assert.Equal(0, changes);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void PreviousPreferencesKeepExplicitShortcutAndIgnoreInvalidStage()
    {
        string dir = Directory.CreateTempSubdirectory("deskbox-studio-legacy-").FullName;
        try
        {
            string path = Path.Combine(dir, "studio-prefs.json");
            File.WriteAllText(path, """{"sendOnEnter":false,"stageRatio":12}""");
            using var prefs = new CustomWidgetStudioPreferencesStore(path);
            Assert.False(prefs.SendOnEnter);
            Assert.Null(prefs.StageRatio);
            Assert.True(prefs.SetStageRatio(0.47));
            using var next = new CustomWidgetStudioPreferencesStore(path);
            Assert.False(next.SendOnEnter);
            Assert.Equal(.47, next.StageRatio);
        }
        finally { Directory.Delete(dir, true); }
    }
}
