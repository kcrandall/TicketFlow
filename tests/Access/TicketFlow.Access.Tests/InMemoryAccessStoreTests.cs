using TicketFlow.Access.StoreContracts;
using TicketFlow.Core;
using TicketFlow.Testing;

namespace TicketFlow.Access.Tests;

[TestClass]
public sealed class InMemoryAccessStoreTests
{
    [TestMethod]
    public async Task RoleStoreSatisfiesTheContract()
    {
        var store = new InMemoryAccessRoleStore();
        await AccessStoreContract.VerifyRolesAsync(store, store);
        await AccessStoreContract.VerifyRoleCapacityAsync(new InMemoryAccessRoleStore());
    }

    [TestMethod]
    public async Task GrantStoreSatisfiesTheContract()
    {
        var store = new InMemoryAccessGrantStore();
        await AccessStoreContract.VerifyGrantsAsync(store, store);
        var targets = new InMemoryAccessGrantStore();
        await AccessStoreContract.VerifyGrantTargetsAsync(targets, targets);
        var breakGlass = new InMemoryAccessGrantStore();
        await AccessStoreContract.VerifyBreakGlassTargetsAsync(breakGlass, breakGlass);
        // The interface default (for stores that predate the member) satisfies the same contract.
        var fallback = new FixedGrantStoreAdapter(new InMemoryAccessGrantStore());
        await AccessStoreContract.VerifyBreakGlassTargetsAsync(fallback, fallback);
        await AccessStoreContract.VerifyGrantCapacityAsync(new InMemoryAccessGrantStore());
        var concurrent = new InMemoryAccessGrantStore();
        await AccessStoreContract.VerifyConcurrentGrantCapacityAsync(concurrent, concurrent);
    }

    [TestMethod]
    public async Task FieldPolicyStoreSatisfiesTheContract()
    {
        var store = new InMemoryAccessFieldPolicyStore();
        await AccessStoreContract.VerifyFieldPoliciesAsync(store, store);
    }

    [TestMethod]
    public async Task StoresAreBounded()
    {
        var grants = new InMemoryAccessGrantStore(maximumEntries: 1);
        var scope = TestScopes.Create();
        var partition = AccessPartition.From(scope);
        await grants.CreateAsync(new AccessGrant(new GrantId("a"), partition, new Core.UserId("u"), BuiltInRoles.Agent.Id, TenantGrantScope.Instance));
        var full = await grants.CreateAsync(new AccessGrant(new GrantId("b"), partition, new Core.UserId("u"), BuiltInRoles.Agent.Id, TenantGrantScope.Instance));
        Assert.AreEqual("rejected:CapacityExceeded", AccessStoreContract.Describe(full, stored => stored.Revision));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => grants.ListForSubjectsAsync(partition, scope.WorkspaceId,
            Enumerable.Range(0, AccessLimits.MaximumSubjectsPerQuery + 1).Select(index => (GrantSubject)new Core.UserId($"u{index}")).ToArray()));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => grants.ListAllForSubjectsAsync(partition,
            Enumerable.Range(0, AccessLimits.MaximumSubjectsPerQuery + 1).Select(index => (GrantSubject)new Core.UserId($"u{index}")).ToArray()));

        var sink = new InMemoryAccessAuditSink(maximumEvents: 1);
        var auditEvent = new AccessAuditEvent(Guid.NewGuid(), TestClock.DefaultStart, scope, AccessAuditKind.Decision, AccessAuditOutcome.Allowed, new AccessActor(AccessActorKind.User, "u"));
        await sink.RecordAsync(auditEvent);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => sink.RecordAsync(auditEvent));
        Assert.HasCount(1, sink.Snapshot());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new InMemoryAccessRoleStore(0));
    }

    /// <summary>Forwards every member except <see cref="IAccessGrantStore.ListBreakGlassForTargetAsync"/>, exercising its default.</summary>
    private sealed class FixedGrantStoreAdapter(IAccessGrantStore inner) : IAccessGrantStore
    {
        public Task<StoredAccessGrant?> GetAsync(AccessPartition partition, GrantId id, CancellationToken cancellationToken = default) => inner.GetAsync(partition, id, cancellationToken);

        public Task<IReadOnlyList<StoredAccessGrant>> ListForSubjectsAsync(AccessPartition partition, WorkspaceId workspace, IReadOnlyCollection<GrantSubject> subjects, CancellationToken cancellationToken = default) =>
            inner.ListForSubjectsAsync(partition, workspace, subjects, cancellationToken);

        public Task<IReadOnlyList<StoredAccessGrant>> ListAllForSubjectsAsync(AccessPartition partition, IReadOnlyCollection<GrantSubject> subjects, CancellationToken cancellationToken = default) =>
            inner.ListAllForSubjectsAsync(partition, subjects, cancellationToken);

        public Task<IReadOnlyList<StoredAccessGrant>> ListForTargetAsync(AccessPartition partition, GrantScope target, int limit, GrantId? after = null, CancellationToken cancellationToken = default) =>
            inner.ListForTargetAsync(partition, target, limit, after, cancellationToken);

        public Task<StoreWriteResult<StoredAccessGrant, AccessWriteRejection>> CreateAsync(AccessGrant grant, CancellationToken cancellationToken = default) => inner.CreateAsync(grant, cancellationToken);

        public Task<StoreWriteResult<StoredAccessGrant, AccessWriteRejection>> UpdateAsync(AccessGrant grant, long expectedRevision, CancellationToken cancellationToken = default) =>
            inner.UpdateAsync(grant, expectedRevision, cancellationToken);

        public Task<StoreWriteResult<StoredAccessGrant, AccessWriteRejection>> DeleteAsync(AccessPartition partition, GrantId id, long expectedRevision, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(partition, id, expectedRevision, cancellationToken);

        public Task<bool> HasLiveDenyForRoleAsync(AccessPartition partition, WorkspaceId workspace, RoleId role, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            inner.HasLiveDenyForRoleAsync(partition, workspace, role, now, cancellationToken);

        public Task<bool> HasLiveBreakGlassForRoleAsync(AccessPartition partition, WorkspaceId workspace, RoleId role, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            inner.HasLiveBreakGlassForRoleAsync(partition, workspace, role, now, cancellationToken);
    }
}
