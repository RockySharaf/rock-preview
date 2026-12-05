using Anything.Core;

namespace Anything.Tests;

/// <summary>
/// <see cref="FileIndex.BatchChanges"/>: a batch of changes on one thread raises <see cref="FileIndex.Changed"/> once,
/// when it ends (a burst of a thousand watcher events is one notice, not a thousand), while other threads' changes don't wait.
/// </summary>
public sealed class FileIndexChangeBatchTests
{
    static (FileIndex Index, int[] Files) Index(int files)
    {
        var index = new FileIndex();
        int root = index.AddRoot(@"Q:\");
        var ids = Enumerable.Range(0, files).Select(i => index.Add($"f{i}.txt", root, FileAttributes.Archive, i, 1, 1)).ToArray();
        return (index, ids);
    }

    [Fact]
    public void Many_changes_in_a_batch_raise_Changed_once_when_it_ends()
    {
        var (index, files) = Index(10);
        int raised = 0;
        index.Changed += () => Interlocked.Increment(ref raised);
        using (index.BatchChanges())
        {
            index.Update(files[0], size: 99);
            index.Rename(files[1], "renamed.txt", index.Parent(files[1]));
            index.Remove(files[2]);
            index.Remove(files[3]);
            index.BulkAdd(b => b.Add("added.txt", index.Parent(files[4]), FileAttributes.Archive, 1, 1, 1));
            index.RaiseChanged();
            Assert.Equal(0, raised); // none inside it
        }
        Assert.Equal(1, raised);

        // Outside a batch, each change says so, as before.
        index.Update(files[5], size: 7);
        index.Remove(files[6]);
        Assert.Equal(3, raised);
    }

    [Fact]
    public void A_batch_with_no_change_raises_nothing()
    {
        var (index, _) = Index(1);
        int raised = 0;
        index.Changed += () => raised++;
        using (index.BatchChanges()) { }
        Assert.Equal(0, raised);
    }

    [Fact]
    public void Nested_batches_raise_once_when_the_outer_one_ends()
    {
        var (index, files) = Index(4);
        int raised = 0;
        index.Changed += () => raised++;
        using (index.BatchChanges())
        {
            using (index.BatchChanges()) index.Update(files[0], size: 5);
            Assert.Equal(0, raised);
            index.Update(files[1], size: 6);
        }
        Assert.Equal(1, raised);
    }

    [Fact]
    public void Another_threads_change_during_a_batch_raises_at_once()
    {
        var (index, files) = Index(4);
        var raisedOn = new List<int>();
        index.Changed += () => { lock (raisedOn) raisedOn.Add(Environment.CurrentManagedThreadId); };
        using (index.BatchChanges())
        {
            index.Update(files[0], size: 5);
            var other = new Thread(() => index.Update(files[1], size: 6));
            other.Start();
            Assert.True(other.Join(5_000));
            lock (raisedOn) Assert.Single(raisedOn); // the other thread's, not held back by this batch
        }
        lock (raisedOn) Assert.Equal(2, raisedOn.Count);
    }

    [Fact]
    public void A_batch_for_one_index_leaves_another_index_alone()
    {
        var (first, firstFiles) = Index(2);
        var (second, secondFiles) = Index(2);
        int raisedFirst = 0, raisedSecond = 0;
        first.Changed += () => raisedFirst++;
        second.Changed += () => raisedSecond++;
        using (first.BatchChanges())
        {
            using (second.BatchChanges()) second.Update(secondFiles[0], size: 3); // not batched: this thread batches the first
            Assert.Equal(1, raisedSecond);
            first.Update(firstFiles[0], size: 4);
            Assert.Equal(0, raisedFirst);
        }
        Assert.Equal(1, raisedFirst);
        Assert.Equal(1, raisedSecond);
    }
}
