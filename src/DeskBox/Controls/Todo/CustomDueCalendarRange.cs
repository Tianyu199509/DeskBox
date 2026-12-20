using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls.Todo;

/// <summary>
/// WinUI chooses the heading from the first complete visible month. A MinDate
/// late in December can open January without a usable Previous button. Keep
/// the first month whole and enforce the real lower bound on its day cells.
/// </summary>
internal sealed class CustomDueCalendarRange
{
    private static readonly ConditionalWeakTable<CalendarDatePicker, CustomDueCalendarRange> Ranges = new();
    private DateTimeOffset _minimum;

    internal static DateTimeOffset DisplayStart(DateTimeOffset minimum) =>
        new(new DateTime(minimum.Year, minimum.Month, 1));

    internal static bool IsUnavailable(DateTimeOffset day, DateTimeOffset minimum) =>
        day.Date < minimum.Date;

    internal static void Configure(CalendarDatePicker picker, DateTimeOffset minimum, DateTimeOffset selected)
    {
        var range = Ranges.GetValue(picker, static control => new CustomDueCalendarRange(control));
        range._minimum = minimum;
        picker.Date = null;
        // Recycle the cells when reusing the picker for another item with a
        // different lower bound within the same month.
        picker.MinDate = minimum;
        picker.MinDate = DisplayStart(minimum);
        picker.Date = selected;
    }

    private CustomDueCalendarRange(CalendarDatePicker picker)
    {
        picker.CalendarViewDayItemChanging += (_, args) =>
        {
            if (!args.InRecycleQueue && args.Phase == 0)
                args.Item.IsEnabled = !IsUnavailable(args.Item.Date, _minimum);
        };
        picker.DateChanged += (sender, _) =>
        {
            if (sender.Date is { } date && IsUnavailable(date, _minimum))
                sender.Date = _minimum;
        };
    }
}
