using System.Globalization;

namespace DeskBox.Helpers;

// Single-value editors never run the natural-language parser over a partial edit.
internal static class TodoScheduleInput
{
    internal static bool TryTime(string? text, out TimeSpan time)
    {
        time = default;
        var input = Normalize(text);
        if (input.Length is 3 or 4 && !input.Contains(':')) input = input.Insert(input.Length - 2, ":");
        if (!input.Contains(':')) input += ":00";
        if (!TimeOnly.TryParseExact(input, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
            return false;
        time = value.ToTimeSpan();
        return true;
    }

    internal static bool TryNumber(string? text, int minimum, int maximum, out int minutes) =>
        int.TryParse(Normalize(text), NumberStyles.None, CultureInfo.InvariantCulture, out minutes)
        && minutes >= minimum && minutes <= maximum;

    private static string Normalize(string? text)
    {
        var chars = (text ?? "").Trim().ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (char.IsDigit(chars[i])) chars[i] = (char)('0' + (int)char.GetNumericValue(chars[i]));
            if (chars[i] == '：') chars[i] = ':';
        }
        return new string(chars);
    }
}
