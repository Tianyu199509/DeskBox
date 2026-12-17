namespace DeskBox.Models;

public static class TodoReminderOptions
{
    public const int ReminderOff = -1;

    public const int MaximumLeadMinutes = 7 * 24 * 60;

    public static readonly int[] SupportedOffsetMinutes =
    [
        0,
        5,
        10,
        15,
        30,
        60,
        1440
    ];

    public static int? NormalizeOffsetMinutes(int? minutes)
    {
        if (minutes is null)
        {
            return null;
        }

        return minutes.Value == ReminderOff ||
               minutes.Value is >= 0 and <= MaximumLeadMinutes
            ? minutes.Value
            : null;
    }

    public static bool IsReminderOff(int? minutes)
    {
        return minutes == ReminderOff;
    }
}
