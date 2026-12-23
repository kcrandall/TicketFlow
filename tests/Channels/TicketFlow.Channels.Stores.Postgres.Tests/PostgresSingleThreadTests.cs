using TicketFlow.Channels.Testing;

namespace TicketFlow.Channels.Stores.Postgres.Tests;

/// <summary>The single-thread scenarios over the durable stores, including the creation fence under real concurrency.</summary>
[TestClass]
public sealed class PostgresSingleThreadTests
{
    private static async Task RunAsync(Func<ChannelHost, FakeChannel, Task> scenario)
    {
        await using var database = await PostgresChannelStoreTests.Database.CreateAsync();
        var channel = SingleThreadScenarios.Channel();
        await using var host = await PostgresChannelStoreTests.CreatePostgresHostAsync(database, channel);
        await scenario(host, channel);
    }

    [TestMethod]
    public Task HiddenNumber() => RunAsync((host, channel) => SingleThreadScenarios.HiddenNumberAsync(host, channel));

    [TestMethod]
    public Task ConflictingAddresses() => RunAsync((host, _) => SingleThreadScenarios.ConflictingAddressesAsync(host));

    [TestMethod]
    public Task Group() => RunAsync((host, channel) => SingleThreadScenarios.GroupAsync(host, channel));

    [TestMethod]
    public Task EntryPoint() => RunAsync((host, _) => SingleThreadScenarios.EntryPointAsync(host));

    [TestMethod]
    public Task AttachmentLimits() => RunAsync((host, channel) => SingleThreadScenarios.AttachmentLimitsAsync(host, channel));

    [TestMethod]
    public Task BlockedAddresses() => RunAsync((host, _) => SingleThreadScenarios.BlockedAddressesAsync(host));

    [TestMethod]
    public Task ClaimedMatch() => RunAsync((host, _) => SingleThreadScenarios.ClaimedMatchAsync(host));

    [TestMethod]
    public Task ForeignNamespace() => RunAsync((host, channel) => SingleThreadScenarios.ForeignNamespaceAsync(host, channel));

    [TestMethod]
    public Task Locked() => RunAsync((host, _) => SingleThreadScenarios.LockedAsync(host));

    [TestMethod]
    public Task Unlocked() => RunAsync((host, _) => SingleThreadScenarios.UnlockedAsync(host));

    [TestMethod]
    public Task GraceBoundaries() => RunAsync((host, _) => SingleThreadScenarios.GraceBoundariesAsync(host));

    [TestMethod]
    public Task QuotedReply() => RunAsync((host, channel) => SingleThreadScenarios.QuotedReplyAsync(host, channel));

    [TestMethod]
    public Task CarryOverFromClosed() => RunAsync((host, _) => SingleThreadScenarios.CarryOverFromClosedAsync(host));

    [TestMethod]
    public Task Quoted() => RunAsync((host, _) => SingleThreadScenarios.QuotedAsync(host));

    [TestMethod]
    public Task Concurrent() => RunAsync((host, _) => SingleThreadScenarios.ConcurrentAsync(host));

    [TestMethod]
    public Task SharedWindow() => RunAsync((host, channel) => SingleThreadScenarios.SharedWindowAsync(host, channel));

    [TestMethod]
    public Task CustomerLeft() => RunAsync((host, channel) => SingleThreadScenarios.CustomerLeftAsync(host, channel));

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task NumberChangesHands(bool blocked) => RunAsync((host, channel) => SingleThreadScenarios.NumberChangesHandsAsync(host, channel, blocked));

    [TestMethod]
    public Task NumberChangesHandsBothForms() => RunAsync((host, _) => SingleThreadScenarios.NumberChangesHandsBothFormsAsync(host));

    [TestMethod]
    public Task KnownElsewhere() => RunAsync((host, _) => SingleThreadScenarios.KnownElsewhereAsync(host));

    [TestMethod]
    public Task CarryOverFromAgentStarted() => RunAsync((host, _) => SingleThreadScenarios.CarryOverFromAgentStartedAsync(host));

    [TestMethod]
    public Task MergedGroup() => RunAsync((host, _) => SingleThreadScenarios.MergedGroupAsync(host));

    [TestMethod]
    public Task AgentStarted() => RunAsync((host, _) => SingleThreadScenarios.AgentStartedAsync(host));

    [TestMethod]
    public Task ResolvedOrder() => RunAsync((host, _) => SingleThreadScenarios.ResolvedOrderAsync(host));

    [TestMethod]
    public Task SplitWithDeletedTeam() => RunAsync((host, _) => SingleThreadScenarios.SplitWithDeletedTeamAsync(host));

    [TestMethod]
    public Task Split() => RunAsync((host, _) => SingleThreadScenarios.SplitAsync(host));

    [TestMethod]
    public Task Superseded() => RunAsync((host, _) => SingleThreadScenarios.SupersededAsync(host));

    [TestMethod]
    public Task History() => RunAsync((host, _) => SingleThreadScenarios.HistoryAsync(host));

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task CarryOver(bool teamDeleted) => RunAsync((host, _) => SingleThreadScenarios.CarryOverAsync(host, teamDeleted));
}
