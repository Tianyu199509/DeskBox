namespace DeskBox.Services;

public sealed partial class SettingsService
{
    internal bool LoadCommitFailed { get; private set; }
    internal bool CanMutateProfile => !_settingsSchemaNewerThanBuild && Layout.CanWrite &&
        Settings.SchemaVersion <= SettingsMigrationPipeline.CurrentSchemaVersion;

    internal void RequireWritableProfile()
    {
        if (!CanMutateProfile)
            throw new InvalidOperationException("A compatible DeskBox version is required to modify this profile.");
    }
}
