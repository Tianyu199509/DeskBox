using System.Collections.ObjectModel;
using System.Collections.Specialized;
using DeskBox.Models;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class FileItemReconcilerTests
{
    [Theory]
    [InlineData(0, 10_000)]
    [InlineData(1, 5_000)]
    [InlineData(24, 300)]
    [InlineData(29, 30)]
    public void OneDepartureNeverMovesSurvivors(int removed, int count)
    {
        var data = Items(count);
        var rows = new ObservableCollection<WidgetItem>(data);
        WidgetItem departing = data[removed];
        data.RemoveAt(removed);
        var changes = Observe(rows);

        FileItemReconciler.Apply(rows, data);

        Assert.Equal(data, rows);
        var single = Assert.Single(changes);
        Assert.Equal(NotifyCollectionChangedAction.Remove, single.Action);
        Assert.Equal(removed, single.OldStartingIndex);
        Assert.Same(departing, single.OldItems![0]);
    }

    [Fact]
    public void BoundedPrefixAdmitsOneNewRowAndEvictsOneWithoutGrowing()
    {
        var data = Items(10_000);
        const int limit = 5000;
        var rows = new ObservableCollection<WidgetItem>(data.Take(limit));
        int peak = limit;
        rows.CollectionChanged += (_, _) => peak = Math.Max(peak, rows.Count);
        var changes = Observe(rows);
        var deleted = data[1];
        data.RemoveAt(1);
        WidgetViewModel.ReconcileRenderWindowPrefix(data, rows, limit, data.Count);
        Assert.Equal(data.Take(limit), rows);
        Assert.Equal(2, changes.Count);
        Assert.Same(deleted, changes[0].OldItems![0]);
        Assert.Same(data[limit - 1], changes[1].NewItems![0]);
        changes.Clear();
        data.Insert(1, deleted);
        WidgetViewModel.ReconcileRenderWindowPrefix(data, rows, limit, data.Count);
        Assert.Equal(data.Take(limit), rows);
        Assert.Equal(2, changes.Count);
        Assert.Same(deleted, changes[1].NewItems![0]);
        Assert.Equal(limit, peak);

        changes.Clear();
        data.RemoveAt(limit);
        FileItemReconciler.Apply(rows, data, limit);
        Assert.Empty(changes);
    }

    [Theory]
    [InlineData(2, 497)]
    [InlineData(497, 2)]
    [InlineData(100, 101)]
    public void AReorderIsOneMoveAndPreservesExistingObjects(int from, int to)
    {
        var data = Items(500);
        var rows = new ObservableCollection<WidgetItem>(data);
        var changes = Observe(rows);
        data[from].IsSelected = true;
        data[from].IsCut = true;
        var it = data[from];
        data.RemoveAt(from);
        data.Insert(to, it);
        FileItemReconciler.Apply(rows, data);
        Assert.Equal(data, rows);
        Assert.Equal(NotifyCollectionChangedAction.Move, Assert.Single(changes).Action);
        Assert.True(rows[to].IsSelected);
        Assert.True(rows[to].IsCut);
    }

    [Fact]
    public void ChangesRespectIdentityAndReplaceStaleModelsAtTheSamePath()
    {
        var data = Items(200);
        var rows = new ObservableCollection<WidgetItem>(data);
        var changes = Observe(rows);
        var prior = data[5];
        data[5] = new WidgetItem { Path = prior.Path, Name = "new" };
        FileItemReconciler.Apply(rows, data);
        Assert.Single(changes);
        Assert.NotSame(prior, rows[5]);
        Assert.Same(data[5], rows[5]);

        changes.Clear();
        var changed = data[50];
        data.RemoveAt(50);
        data.Insert(190, new WidgetItem { Path = changed.Path.ToUpperInvariant() });
        FileItemReconciler.Apply(rows, data);
        Assert.Equal(2, changes.Count);
        Assert.DoesNotContain(changed, rows);
        Assert.Equal(data, rows);
    }

    [Fact]
    public void InterleavedBatchDoesNotShuffleUnaffectedObjects()
    {
        var data = Items(5000);
        var rows = new ObservableCollection<WidgetItem>(data);
        var changes = Observe(rows);
        data.RemoveRange(2500, 17);
        data.RemoveAt(20);
        data.RemoveAt(0);
        data.InsertRange(45, Items(7));
        data.Insert(4050, new WidgetItem());
        FileItemReconciler.Apply(rows, data);
        Assert.Equal(data, rows);
        Assert.Equal(27, changes.Count);
        Assert.DoesNotContain(changes, c => c.Action == NotifyCollectionChangedAction.Move);

        changes.Clear();
        var moved = data.GetRange(900, 4);
        data.RemoveRange(900, 4);
        data.InsertRange(4560, moved);
        FileItemReconciler.Apply(rows, data);
        Assert.Equal(data, rows);
        Assert.Equal(4, changes.Count);
        Assert.All(changes, c => Assert.Equal(NotifyCollectionChangedAction.Move, c.Action));
    }

    [Fact]
    public void DuplicateReferencesAndCappedEnumerableUseTheExactProjection()
    {
        var x = Items(5);
        var rows = new ObservableCollection<WidgetItem> { x[0], x[1], x[2], x[3], x[4], x[0] };
        WidgetItem[] view = [x[0], x[2], x[2], x[0], x[4], x[0]];
        Observe(rows);
        FileItemReconciler.Apply(rows, view);
        Assert.Equal(view, rows);
        WidgetViewModel.ReconcileRenderWindowPrefix(StopAtLimit(), rows, 2, 900);
        Assert.Equal(view.Take(2), rows);

        IEnumerable<WidgetItem> StopAtLimit()
        {
            yield return view[0];
            yield return view[1];
            throw new InvalidOperationException("Read past the render window");
        }
    }

    [Fact]
    public void SeededBatchesMatchTheProjectionAndReplayEveryNotification()
    {
        var random = new Random(270412);
        for (int trial = 0; trial < 1500; trial++)
        {
            var data = Items(random.Next(100));
            var mirror = data.Take(random.Next(data.Count + 1)).ToList();
            var rows = new ObservableCollection<WidgetItem>(mirror);
            rows.CollectionChanged += (_, change) =>
            {
                if (change.Action == NotifyCollectionChangedAction.Reset) throw new InvalidOperationException("Reset");
                if (change.OldItems != null)
                {
                    Assert.Same(mirror[change.OldStartingIndex], change.OldItems[0]);
                    mirror.RemoveAt(change.OldStartingIndex);
                }
                if (change.NewItems != null)
                    mirror.Insert(change.NewStartingIndex, (WidgetItem)change.NewItems[0]!);
            };
            int count = random.Next(1, 18);
            for (int step = 0; step < count; step++)
            {
                int pos = random.Next(data.Count + 1);
                switch (random.Next(5))
                {
                    case 0 when pos < data.Count: data.RemoveAt(pos); break;
                    case 1 when pos < data.Count: data.Insert(random.Next(data.Count + 1), data[pos]); break;
                    case 2 when pos < data.Count:
                        var item = data[pos];
                        data.RemoveAt(pos);
                        data.Insert(random.Next(data.Count + 1), item);
                        break;
                    case 3: data.Reverse(); break;
                    default: data.Insert(pos, new WidgetItem()); break;
                }
            }
            int limit = random.Next(120);
            FileItemReconciler.Apply(rows, data, limit);
            Assert.Equal(data.Take(limit), rows);
            Assert.Equal(mirror, rows);
        }
    }

    [Fact]
    public void BulkHostIsOfferedOnlyActualChangesAndCanDeclineBeforeAnyNotification()
    {
        var source = Items(5000);
        var oldOrder = source.ToArray();
        var rows = new ObservableCollection<WidgetItem>(source);
        var changes = Observe(rows);
        int requests = 0;
        bool Decline(IReadOnlyList<WidgetItem> target, int count)
        {
            requests++;
            Assert.Equal(oldOrder, rows);
            Assert.Empty(changes);
            Assert.Same(source, target);
            Assert.Equal(oldOrder.Length, count);
            return false;
        }

        source.RemoveAt(1);
        FileItemReconciler.Apply(rows, source, publishBatch: Decline);
        source.Insert(1, oldOrder[1]);
        FileItemReconciler.Apply(rows, source, publishBatch: Decline);
        Assert.Equal(0, requests);
        Assert.Equal(2, changes.Count);
        changes.Clear();
        source.Reverse(20, 160);
        FileItemReconciler.Apply(rows, source, publishBatch: Decline);
        Assert.Equal(1, requests);
        Assert.Equal(source, rows);
        Assert.Equal(159, changes.Count);
        Assert.All(changes, c => Assert.Equal(NotifyCollectionChangedAction.Move, c.Action));
    }

    [Fact]
    public void PublishedBatchKeepsPrefixLimitAndNeverResetsAnAttachedCollection()
    {
        var source = Items(10000);
        var rows = new ObservableCollection<WidgetItem>(source.Take(5000));
        var changes = Observe(rows);
        ObservableCollection<WidgetItem>? next = null;
        bool Publish(IReadOnlyList<WidgetItem> target, int count)
        {
            next = new(target.Take(count));
            return true;
        }
        source.Reverse();
        WidgetViewModel.ReconcileRenderWindowPrefix(source, rows, 5000, source.Count, Publish);
        Assert.Empty(changes);
        Assert.Equal(source.Take(5000), next);
        Assert.DoesNotContain(source[5000], next!);
        FileItemReconciler.Apply(rows, source, 10000, Publish);
        Assert.Empty(changes);
        Assert.Equal(source, next);
        next = null;
        FileItemReconciler.Apply(rows, rows, 100, Publish);
        Assert.Empty(changes);
        Assert.Equal(rows.Take(100), next);
    }

    [Fact]
    public void UnboundPermutationPublishesOnceButARealRemovalStillPrunesCutPaths()
    {
        var source = Items(5000);
        var items = new FileItemCollection();
        items.ReplaceDirectory(source);
        var events = new List<NotifyCollectionChangedAction>();
        items.CollectionChanged += (_, e) => events.Add(e.Action);
        source.Reverse();
        FileItemReconciler.Apply(items, source);
        Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(events));
        Assert.Equal(source, items);
        events.Clear();
        source.RemoveAt(2);
        source.Reverse();
        FileItemReconciler.Apply(items, source);
        Assert.Contains(NotifyCollectionChangedAction.Remove, events);
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, events);
        Assert.Equal(source, items);
    }

    [Fact]
    public void ExplicitSortRetainsTheLastSelectedSurvivorWithoutGrowingPastIt()
    {
        var page = Items(1500);
        WidgetItem[] selection = [page[7], page[10], page[19]];
        Assert.Equal(30, WidgetViewModel.SortedSelectionMinimum(page, selection, 30));
        page.Reverse();
        Assert.Equal(1493, WidgetViewModel.SortedSelectionMinimum(page, selection, 30));
        page[1492] = new WidgetItem { Path = selection[0].Path };
        Assert.Equal(1490, WidgetViewModel.SortedSelectionMinimum(page, selection, 30));
        Assert.Equal(30, WidgetViewModel.SortedSelectionMinimum(page, [selection[0]], 30));
        Assert.Equal(30, WidgetViewModel.SortedSelectionMinimum(page, [], 30));
        Assert.Equal(1500, WidgetViewModel.SortedSelectionMinimum(page, selection, 1500));
    }

    private static List<WidgetItem> Items(int count) =>
        Enumerable.Range(0, count).Select(i => new WidgetItem { Path = $"C:\\fixture\\item{i}.txt" }).ToList();

    private static List<NotifyCollectionChangedEventArgs> Observe(ObservableCollection<WidgetItem> rows)
    {
        var changes = new List<NotifyCollectionChangedEventArgs>();
        rows.CollectionChanged += (_, e) =>
        {
            Assert.NotEqual(NotifyCollectionChangedAction.Reset, e.Action);
            changes.Add(e);
        };
        return changes;
    }
}
