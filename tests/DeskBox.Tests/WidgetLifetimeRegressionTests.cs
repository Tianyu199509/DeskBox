using DeskBox.Controls;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class WidgetLifetimeRegressionTests
{
    [Fact]
    public void ShadowCapturesCoalesceAndDiscardUnloadedGenerations()
    {
        // Complete each await on this thread to model a single UI dispatcher.
        var settle = new Queue<TaskCompletionSource>();
        var renders = new List<(int Generation, TaskCompletionSource Done)>();
        var queue = new MarkdownSnapshotQueue(
            generation =>
            {
                var done = new TaskCompletionSource();
                renders.Add((generation, done));
                return done.Task;
            },
            () =>
            {
                var delay = new TaskCompletionSource();
                settle.Enqueue(delay);
                return delay.Task;
            });
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            for (int i = 0; i < 100; i++) queue.Request();
            Assert.Single(settle);
            settle.Dequeue().SetResult();
            var first = Assert.Single(renders);
            Assert.True(queue.IsCurrent(first.Generation));
            for (int i = 0; i < 100; i++) queue.Request();
            Assert.False(queue.IsCurrent(first.Generation));
            Assert.Empty(settle);
            first.Done.SetResult();
            Assert.Single(settle);
            queue.Clear();
            settle.Dequeue().SetResult();
            Assert.Single(renders);
            queue.Request();
            settle.Dequeue().SetResult();
            Assert.Equal(2, renders.Count);
            Assert.True(queue.IsCurrent(renders[1].Generation));
            renders[1].Done.SetResult();
            Assert.Empty(settle);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    [Fact]
    public void FailedMusicSourcesExpireAndEvictOldestAtCapacity()
    {
        var cache = new MusicSourceAppIconResolver.FailureCache(2, 10);
        cache.Record("old", 0);
        cache.Record("second", 2);
        cache.Record("third", 3);
        Assert.False(cache.Contains("old", 3));
        Assert.True(cache.Contains("SECOND", 11));
        cache.Record("fourth", 12);
        Assert.False(cache.Contains("second", 12));
        Assert.True(cache.Contains("third", 12));
        cache.Remove("fourth");
        Assert.False(cache.Contains("fourth", 12));
        Assert.False(cache.Contains("third", 13));
    }
}
