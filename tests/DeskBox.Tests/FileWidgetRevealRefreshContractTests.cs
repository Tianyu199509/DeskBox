namespace DeskBox.Tests;

public sealed class FileWidgetRevealRefreshContractTests
{
    [Fact]
    public void DiskReconciliation_PreservesHydratedIconsWhenSnapshotOmitsThem()
    {
        string hydration = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/ViewModels/WidgetViewModel.ItemHydration.cs"));
        string merge = File.ReadAllText(TestPaths.FromRepository(
            "src/DeskBox/ViewModels/WidgetViewModel.SortingAndWatchers.cs"));

        // Both manual and automatic order feed a single identity-preserving
        // merge now. Neither sort branch may install a fresh snapshot over
        // the live objects.
        int start = hydration.IndexOf("private void SyncFolderItems(", StringComparison.Ordinal);
        int end = hydration.IndexOf("internal int ComputeCurrentIconRequestSignature()", start, StringComparison.Ordinal);
        string sync = hydration[start..end];
        Assert.Contains("OrderFolderSnapshot(refreshedItems)", sync);
        Assert.Contains("existingByPath.TryGetValue(refreshedItem.Path", sync);
        Assert.DoesNotContain("WidgetSortMode.Manual", sync);
        Assert.Equal(1, CountOccurrences(sync, "ApplyRuntimeItemData("));
        Assert.Equal(1, CountOccurrences(sync, "preserveExistingIconWhenMissing: true"));
        Assert.Contains(
            "if (!preserveExistingIconWhenMissing || source.Icon is not null)",
            merge,
            StringComparison.Ordinal);
        Assert.Contains("target.Icon = source.Icon;", merge, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string source, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
