using System.Linq;
using System.Threading.Tasks;
using Void.Proxy.Plugins.Containers;
using Xunit;

namespace Void.Unit.Tests.Plugins;

public class CopyOnWriteCollectionTests
{
    [Fact]
    public void AddingWhileEnumeratingASnapshotDoesNotDisturbIt()
    {
        // A plugin's dependency lookup enumerates the containers while another plugin's load adds one (issue #1594).
        var collection = new CopyOnWriteCollection<int>();
        collection.Add(1);
        collection.Add(2);
        var seen = new System.Collections.Generic.List<int>();

        foreach (var item in collection.Snapshot)
        {
            seen.Add(item);
            collection.Add(item + 10);
        }

        Assert.Equal([1, 2], seen);
        Assert.Equal([1, 2, 11, 12], collection.Snapshot);
    }

    [Fact]
    public void KeepsEveryItemAddedConcurrentlyWhileOthersRead()
    {
        var collection = new CopyOnWriteCollection<int>();

        Parallel.For(0, 1_000, item =>
        {
            collection.Add(item);
            Assert.Contains(collection.Snapshot, existing => existing == item);
        });

        Assert.Equal(Enumerable.Range(0, 1_000), collection.Snapshot.Order());
    }

    [Fact]
    public void RemoveAllLeavesEarlierSnapshotsIntact()
    {
        var collection = new CopyOnWriteCollection<string>();
        collection.Add("unloaded");
        collection.Add("alive");
        var before = collection.Snapshot;

        collection.RemoveAll(item => item == "unloaded");

        Assert.Equal(["alive"], collection.Snapshot);
        Assert.Equal(["unloaded", "alive"], before);
    }
}
