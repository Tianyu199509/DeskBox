using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class FileDropSourceAuthorityTests
{
    [Fact]
    public void LegacyMessagesDoNotGrantMoveOrRecycle()
    {
        foreach (bool temporary in new[] { false, true })
        {
            uint allowed = NativeDropHostBridge.LegacyEffects(temporary);
            Assert.True((allowed & NativeDropEffectPolicy.Copy) != 0);
            Assert.Equal(0u, allowed & NativeDropEffectPolicy.Move);
        }
        Assert.Equal(FileDropIntent.Copy, NativeDropHostBridge.LegacyIntent(false, false, false));
        Assert.Equal(FileDropIntent.None, NativeDropHostBridge.LegacyIntent(false, true, false));
        Assert.Equal(FileDropIntent.Shortcut, NativeDropHostBridge.LegacyIntent(true, true, false));
    }

    [Fact]
    public void OnlyRealInternalSourcesMayIgnoreWin10sSingleOutboundEffect()
    {
        var normal = new DroppedFilePath(@"C:\A.txt", "A", false);
        var temporary = new DroppedFilePath(@"C:\B.txt", "B", true);
        FileDropIntent Resolve(bool own, bool mixed, bool readOnly, FileDropIntent? intent) =>
            FileDropIntentPolicy.ResolveNativeBatch(mixed ? [normal, temporary] : [normal],
                SourceOriginSnapshot.Empty with { HasMoveProtectedRoot = readOnly },
                true, own, NativeDropEffectPolicy.Copy, intent, true, false, true);
        Assert.Equal(FileDropIntent.Move, Resolve(true, false, false, FileDropIntent.Move));
        Assert.Equal(FileDropIntent.None, Resolve(false, false, false, FileDropIntent.Move));
        foreach (bool own in new[] { false, true })
        {
            Assert.Equal(FileDropIntent.None, Resolve(own, true, false, FileDropIntent.Move));
            Assert.Equal(FileDropIntent.Copy, Resolve(own, true, false, null));
            Assert.Equal(FileDropIntent.None, Resolve(own, false, true, FileDropIntent.Move));
            Assert.Equal(FileDropIntent.Copy, Resolve(own, false, true, null));
        }
    }
}
