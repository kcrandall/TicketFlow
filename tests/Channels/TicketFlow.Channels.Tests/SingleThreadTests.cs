using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Channels.Testing;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Channels.Tests;

[TestClass]
public sealed class SingleThreadTests
{
    private static async Task RunAsync(Func<ChannelHost, FakeChannel, Task> scenario)
    {
        var channel = SingleThreadScenarios.Channel();
        await using var host = await ChannelTestSupport.HostAsync(channel);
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

    [TestMethod]
    public async Task ApplicationPolicyReplacesTheInboxRuleAndMayOnlyChooseOfferedConversations()
    {
        var policy = new ScriptedPolicy();
        await using var host = await ChannelHost.CreateAsync(services =>
        {
            services.AddSingleton<ITicketChannel>(SingleThreadScenarios.Channel());
            services.AddSingleton<ISingleThreadPolicy>(policy);
        });
        var first = await SingleThreadScenarios.ReceiveAsync(host, "wamid.1");
        ChannelHost.Is<ConversationApplied>((await host.Conversations.SetPriorityAsync(host.Owner, first.Conversation, ConversationPriority.Urgent)).Value);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await SingleThreadScenarios.ReceiveAsync(host, "wamid.2");
        Assert.AreNotEqual(first.Conversation, second.Conversation, "The policy may leave an active conversation behind.");
        Assert.AreEqual(ConversationPriority.Urgent, (await SingleThreadScenarios.ViewAsync(host, second.Conversation)).Priority, "Its carry-over overrides the inbox.");
        policy.Next = new(new ReuseConversation(new ConversationId("someone-elses")));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => SingleThreadScenarios.ReceiveAsync(host, "wamid.3"));
    }

    [TestMethod]
    public async Task ARedeliveryRepairsLostStateForTheNumbersNewOwner()
    {
        SingleThreadScenarios.LosingStates? states = null;
        await using var host = await ChannelHost.CreateAsync(services =>
        {
            services.AddSingleton<ITicketChannel>(SingleThreadScenarios.Channel());
            services.AddSingleton<IChannelConversationStateStore>(provider => states ??= new(provider.GetRequiredService<InMemoryChannelStore>()));
        });
        host.Services.GetRequiredService<IChannelConversationStateStore>();
        await SingleThreadScenarios.NumberChangesHandsLostStateAsync(host, states!);
    }

    [TestMethod]
    public async Task OptionsTreatAChannelWithoutTheCapabilityAsSingleThread()
    {
        await using var host = await ChannelHost.CreateAsync(services => services.AddSingleton<ITicketChannel>(ChannelTestSupport.WhatsAppChannel()),
            channelOptions: options => options.SingleThreadKinds.Add(new ChannelKind("whatsapp")));
        await SingleThreadScenarios.UnlockedAsync(host);
    }

    [TestMethod]
    public void ThreadingAndSingleThreadAreExclusive() =>
        Assert.ThrowsExactly<ArgumentException>(() => new ChannelCapabilities(ChannelFeatures.SingleThread | ChannelFeatures.Threading));

    private sealed class ScriptedPolicy : ISingleThreadPolicy
    {
        public SingleThreadDecision Next { get; set; } = new(new StartNewConversation(InboxCarryOver.Priority));

        public ValueTask<SingleThreadDecision> DecideAsync(SingleThreadContext context, CancellationToken cancellationToken = default) => ValueTask.FromResult(Next);
    }
}
