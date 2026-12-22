using TicketFlow.Channels.StoreContracts;
using TicketFlow.Testing;

namespace TicketFlow.Channels.Tests;

[TestClass]
public sealed class InMemoryChannelStoreTests
{
    [TestMethod]
    public async Task EndpointContract()
    {
        var store = new InMemoryChannelStore();
        await ChannelStoreContract.VerifyEndpointsAsync(store, store);
    }

    [TestMethod]
    public async Task ThreadActivityContract()
    {
        var store = new InMemoryChannelStore();
        await ChannelStoreContract.VerifyThreadActivityAsync(store, store);
    }

    [TestMethod]
    public async Task ReceiptRetentionContract()
    {
        var store = new InMemoryChannelStore();
        await ChannelStoreContract.VerifyReceiptRetentionAsync(store, store);
    }

    [TestMethod]
    public async Task ReceiptRecordsEvictTheOldestAtCapacityInsteadOfRefusing()
    {
        var store = new InMemoryChannelStore();
        var scope = TestScopes.Create();
        var start = DateTimeOffset.UnixEpoch.AddDays(300);
        for (var i = 0; i < InMemoryChannelStore.MaximumRecords; i++)
            await store.GetOrAddReceiptTimeAsync(scope, $"r{i}", start.AddSeconds(i));

        var overflow = start.AddDays(1);
        Assert.AreEqual(overflow, await store.GetOrAddReceiptTimeAsync(scope, "overflow", overflow), "A full store keeps accepting receipts.");
        Assert.AreEqual(overflow, await store.GetOrAddReceiptTimeAsync(scope, "overflow", overflow.AddHours(1)));
        Assert.AreEqual(start.AddSeconds(1), await store.GetOrAddReceiptTimeAsync(scope, "r1", overflow), "Only the oldest record was evicted.");
        Assert.AreEqual(start.AddSeconds(InMemoryChannelStore.MaximumRecords - 1),
            await store.GetOrAddReceiptTimeAsync(scope, $"r{InMemoryChannelStore.MaximumRecords - 1}", overflow));

        Assert.AreEqual(IChannelEndpointStore.MaximumReceiptPrune, await store.PruneReceiptTimesAsync(scope, overflow, IChannelEndpointStore.MaximumReceiptPrune));
        for (var i = 0; i < 3; i++)
            Assert.AreEqual(overflow.AddDays(1), await store.GetOrAddReceiptTimeAsync(scope, $"fresh{i}", overflow.AddDays(1)), "Pruned capacity is reusable.");
    }

    [TestMethod]
    public async Task ConversationStateContract()
    {
        var store = new InMemoryChannelStore();
        await ChannelStoreContract.VerifyConversationStateAsync(store, store);
    }

    [TestMethod]
    public async Task ThreadContract()
    {
        var store = new InMemoryChannelStore();
        await ChannelStoreContract.VerifyThreadsAsync(store, store);
    }

    [TestMethod]
    public async Task DispatchContract()
    {
        var store = new InMemoryChannelStore();
        await ChannelStoreContract.VerifyDispatchesAsync(store, store);
    }
}
