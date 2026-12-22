namespace DeskBox.Models;

/// <summary>Null follows the shared preference. The safe defaults are
/// inside, always visible, and wheel only on the indicator.</summary>
public readonly record struct WidgetStackOptions(
    bool? Outside = null,
    bool? AutoHide = null,
    bool? SmartWheel = null,
    bool? Left = null)
{
    public WidgetStackOptions Resolve(WidgetStackOptions defaults) => new(
        Outside ?? defaults.Outside ?? false,
        AutoHide ?? defaults.AutoHide ?? false,
        SmartWheel ?? defaults.SmartWheel ?? false,
        Left ?? defaults.Left ?? false);
}
