namespace DeskBox.Services;

public sealed partial class SettingsService
{
    internal bool LoadCommitFailed { get; private set; }
    private bool _settingsReadIncomplete;
    internal bool CanMutateProfile => !_settingsSchemaNewerThanBuild && !_settingsReadIncomplete && Layout.CanWrite &&
        Settings.SchemaVersion <= SettingsMigrationPipeline.CurrentSchemaVersion;

    internal void RequireWritableProfile()
    {
        if (!CanMutateProfile)
            throw new InvalidOperationException("A compatible DeskBox version is required to modify this profile.");
    }
}
