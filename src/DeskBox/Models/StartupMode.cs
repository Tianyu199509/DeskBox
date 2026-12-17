namespace DeskBox.Models;

public enum StartupMode
{
    Standard,
    ScheduledTask
}

// Kept separate from the last effective mechanism, which may be a fallback.
public enum StartupPreference
{
    Automatic,
    Fast,
    Compatible
}
