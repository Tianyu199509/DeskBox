namespace DeskBox.Services;

internal static class FileDeleteFeedback
{
    // Windows may recycle some entries and permanently delete others after
    // warning the user. Never describe the whole batch as recoverable.
    internal static string Completed(string culture, int deletedCount, int permanentCount)
    {
        if (deletedCount <= 0) return string.Empty;
        int permanent = Math.Clamp(permanentCount, 0, deletedCount);
        int recycled = deletedCount - permanent;
        string Format(string key, int count) => LocalizationService.FormatForCulture(culture, key, count);
        if (permanent == 0) return Format("Widget.MovedToRecycleBin", recycled);
        string warning = Format("Widget.PermanentlyDeletedCount", permanent);
        return recycled == 0 ? warning : warning + " · " + Format("Widget.MovedToRecycleBin", recycled);
    }
}
