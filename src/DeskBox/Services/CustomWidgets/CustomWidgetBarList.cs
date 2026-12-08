using System.Globalization;
using DeskBox.Models;

namespace DeskBox.Services;

internal static class CustomWidgetBarList
{
    internal static int ResolveLimit(CustomWidgetNodeSpec node, CustomWidgetEvaluationContext? context)
    {
        int limit = node.MaxItems;
        if (node.BarListRowLimitBinding is { } binding && context is not null &&
            int.TryParse(CustomWidgetExpressionEvaluator.Interpolate(binding, context), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int evaluated))
        {
            limit = evaluated;
        }
        if (limit <= 0) limit = node.MaxLines > 0 ? node.MaxLines : 8;
        return Math.Clamp(limit, 1, 30);
    }
}
