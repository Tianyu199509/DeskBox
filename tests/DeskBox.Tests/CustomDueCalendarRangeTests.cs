using DeskBox.Controls.Todo;
using DeskBox.Controls.WidgetContents;

namespace DeskBox.Tests;

public sealed class CustomDueCalendarRangeTests
{
    [Theory]
    [InlineData(2026, 12, 18, 3)]
    [InlineData(2026, 12, 31, 1)]
    [InlineData(2026, 1, 1, -14)]
    [InlineData(2028, 2, 29, 2)]
    public void FirstMonthDisplaysInFullWithoutChangingTheSelectionFloor(
        int year, int month, int day, int dueInDays)
    {
        var today = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Local);
        var due = new DateTimeOffset(today.AddDays(dueInDays).AddHours(9));
        var minimum = TodoWidgetContent.ResolveCustomDuePickerMinDate(due, today);
        var start = CustomDueCalendarRange.DisplayStart(minimum);
        Assert.Equal(new DateTime(minimum.Year, minimum.Month, 1), start.Date);
        Assert.True(CustomDueCalendarRange.IsUnavailable(minimum.AddDays(-1), minimum));
        Assert.False(CustomDueCalendarRange.IsUnavailable(minimum, minimum));
        Assert.False(CustomDueCalendarRange.IsUnavailable(due, minimum));
    }
}
