using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using TicketFlow.Core;

namespace TicketFlow.Access;

/// <summary>
/// Default <see cref="IServiceAccountService"/>. Enforces standard-grant-only administration (no break-glass),
/// scope containment, cascading API key and grant revocation on delete, fixed-time SHA-256 verification, and
/// zero-secret audit recording.
/// </summary>
public sealed class ServiceAccountService : IServiceAccountService
{
    public const string KeyPrefixMarker = "tf_sa_";

    private readonly IServiceAccountStore serviceAccountStore;
    private readonly IApiKeyStore apiKeyStore;
    private readonly IAccessGrantStore grantStore;
    private readonly IAccessRoleStore roleStore;
    private readonly IAccessAuditSink auditSink;
    private readonly AccessEngine engine;

    public ServiceAccountService(
        IServiceAccountStore serviceAccountStore,
        IApiKeyStore apiKeyStore,
        IAccessGrantStore grantStore,
        IAccessRoleStore roleStore,
        IPermissionCatalog catalog,
        IAccessAuditSink auditSink,
        TimeProvider? timeProvider = null,
        IOptions<AccessControlOptions>? options = null,
        IRoleFederationMappingStore? roleFederationMappings = null)
    {
        ArgumentNullException.ThrowIfNull(serviceAccountStore);
        ArgumentNullException.ThrowIfNull(apiKeyStore);
        ArgumentNullException.ThrowIfNull(grantStore);
        ArgumentNullException.ThrowIfNull(roleStore);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(auditSink);

        var resolvedOptions = options?.Value;
        resolvedOptions?.Validate();

        this.serviceAccountStore = serviceAccountStore;
        this.apiKeyStore = apiKeyStore;
        this.grantStore = grantStore;
        this.roleStore = roleStore;
        this.auditSink = auditSink;
        engine = new(catalog, grantStore, roleStore, timeProvider ?? TimeProvider.System, resolvedOptions, serviceAccountStore, roleFederationMappings);
    }

    public async ValueTask<TicketResult<IReadOnlyList<StoredServiceAccount>>> ListServiceAccountsAsync(
        PrincipalRef actor,
        bool includeDisabled = true,
        CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        var (authFailure, _) = await AuthorizeBaseAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        if (authFailure is not null)
            return authFailure;

        var partition = AccessPartition.From(actor.Scope);
        var accounts = await serviceAccountStore.ListForPartitionAsync(partition, includeDisabled, cancellationToken).ConfigureAwait(false);
        var visible = new List<StoredServiceAccount>(accounts.Count);
        for (var i = 0; i < accounts.Count; i++)
            if (IsVisibleInWorkspace(accounts[i].Account, actor.Scope))
                visible.Add(accounts[i]);

        return TicketResult.Ok<IReadOnlyList<StoredServiceAccount>>(visible.AsReadOnly());
    }

    public async ValueTask<TicketResult<StoredServiceAccount>> GetServiceAccountAsync(
        PrincipalRef actor,
        ApiClientId clientId,
        CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        if (!clientId.IsInitialized)
            return TicketFailure.Invalid("An API client identifier is required.");

        var (authFailure, _) = await AuthorizeBaseAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        if (authFailure is not null)
            return authFailure;

        var partition = AccessPartition.From(actor.Scope);
        var existing = await serviceAccountStore.FindAsync(partition, clientId, cancellationToken).ConfigureAwait(false);
        if (existing is null || !IsVisibleInWorkspace(existing.Account, actor.Scope))
            return TicketFailure.NotFound;

        return TicketResult.Ok(existing);
    }

    public async ValueTask<TicketResult<AccessChangeApplied<StoredServiceAccount>>> CreateServiceAccountAsync(
        PrincipalRef actor,
        ServiceAccount account,
        CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        ArgumentNullException.ThrowIfNull(account);

        var requiredPermission = GetRequiredAdminPermission(account.Scope);
        var targetResource = TargetForAudit(actor.Scope, account.Partition, account.Scope, account.ClientId.Value);

        var (authFailure, context) = await AuthorizeScopeManagementAsync(actor, account.Partition, account.Scope, requiredPermission, context: null, cancellationToken).ConfigureAwait(false);
        if (authFailure is not null)
            return await RefuseAsync<StoredServiceAccount>(actor, AccessAuditKind.ServiceAccountCreated, requiredPermission, targetResource, authFailure, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (engine.Options.ReservedServiceAccountClientIds.Contains(account.ClientId.Value))
            return await RefuseAsync<StoredServiceAccount>(actor, AccessAuditKind.ServiceAccountCreated, requiredPermission, targetResource,
                new TicketFailure(TicketFailureKind.Rejected, [$"Service account client identifier '{account.ClientId.Value}' is reserved for internal TicketFlow workers."], Code: "reserved-client-id"),
                cancellationToken: cancellationToken).ConfigureAwait(false);

        if (await serviceAccountStore.FindAsync(account.Partition, account.ClientId, cancellationToken).ConfigureAwait(false) is not null)
            return await RefuseAsync<StoredServiceAccount>(
                actor,
                AccessAuditKind.ServiceAccountCreated,
                requiredPermission,
                targetResource,
                ServiceAccountCreateConflict(account.ClientId),
                cancellationToken: cancellationToken).ConfigureAwait(false);

        var existingGrantsFailure = await ValidateExistingGrantsForCreateAsync(context!, actor.Scope, account, cancellationToken).ConfigureAwait(false);
        if (existingGrantsFailure is not null)
            return await RefuseAsync<StoredServiceAccount>(actor, AccessAuditKind.ServiceAccountCreated, requiredPermission, targetResource, existingGrantsFailure, cancellationToken: cancellationToken).ConfigureAwait(false);

        var existingKeys = await apiKeyStore.ListForClientAsync(account.Partition, account.ClientId, includeInactive: false, cancellationToken).ConfigureAwait(false);
        var now = engine.Now;
        for (var i = 0; i < existingKeys.Count; i++)
            if (existingKeys[i].IsActiveAt(now))
                return await RefuseAsync<StoredServiceAccount>(
                    actor,
                    AccessAuditKind.ServiceAccountCreated,
                    requiredPermission,
                    targetResource,
                    ServiceAccountCreateConflict(account.ClientId),
                    cancellationToken: cancellationToken).ConfigureAwait(false);

        var createResult = await serviceAccountStore.CreateAsync(account, FormatActorId(actor), cancellationToken).ConfigureAwait(false);
        if (createResult.TryGetValue(out TicketFailure failure))
        {
            var sanitizedFailure = failure.Kind == TicketFailureKind.Conflict
                ? ServiceAccountCreateConflict(account.ClientId)
                : failure;
            return await RefuseAsync<StoredServiceAccount>(actor, AccessAuditKind.ServiceAccountCreated, requiredPermission, targetResource, sanitizedFailure, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        createResult.TryGetValue(out TicketValue<StoredServiceAccount> ok);
        var auditEvent = await RecordAuditAsync(actor, AccessAuditKind.ServiceAccountCreated, AccessAuditOutcome.Allowed, requiredPermission, targetResource, cancellationToken: cancellationToken).ConfigureAwait(false);
        return TicketResult.Ok(new AccessChangeApplied<StoredServiceAccount>(ok.Value, auditEvent.Id));
    }

    public async ValueTask<TicketResult<AccessChangeApplied<StoredServiceAccount>>> UpdateServiceAccountAsync(
        PrincipalRef actor,
        ApiClientId clientId,
        string displayName,
        string? description = null,
        long? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        if (!clientId.IsInitialized)
            return TicketFailure.Invalid("An API client identifier is required.");
        if (!AccessText.IsValidText(displayName, ServiceAccount.MaximumDisplayNameLength))
            return TicketFailure.Invalid("Display name must be 1-256 non-control characters.");
        if (!string.IsNullOrWhiteSpace(description) && !AccessText.IsValidText(description, ServiceAccount.MaximumDescriptionLength))
            return TicketFailure.Invalid("Description must be at most 1024 non-control characters.");

        var fallbackResource = new AccessResource(actor.Scope, resourceId: clientId.Value);
        var (baseFailure, context) = await AuthorizeBaseAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        if (baseFailure is not null)
            return await RefuseAsync<StoredServiceAccount>(actor, AccessAuditKind.ServiceAccountUpdated, AccessPermissions.AccessManage, fallbackResource, baseFailure, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (expectedVersion is < 0)
            return await RefuseAsync<StoredServiceAccount>(actor, AccessAuditKind.ServiceAccountUpdated, AccessPermissions.AccessManage, fallbackResource,
                TicketFailure.Invalid("Expected version cannot be negative."), cancellationToken: cancellationToken).ConfigureAwait(false);

        var partition = AccessPartition.From(actor.Scope);
        var existing = await serviceAccountStore.FindAsync(partition, clientId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
            return await RefuseAsync<StoredServiceAccount>(actor, AccessAuditKind.ServiceAccountUpdated, AccessPermissions.AccessManage, fallbackResource, TicketFailure.NotFound, cancellationToken: cancellationToken).ConfigureAwait(false);

        var requiredPermission = GetRequiredAdminPermission(existing.Account.Scope);
        var (scopeFailure, _) = await AuthorizeScopeManagementAsync(actor, existing.Account.Partition, existing.Account.Scope, requiredPermission, context, cancellationToken).ConfigureAwait(false);
        if (scopeFailure is not null)
            return await RefuseAsync<StoredServiceAccount>(actor, AccessAuditKind.ServiceAccountUpdated, AccessPermissions.AccessManage, fallbackResource,
                AccessFailureSanitizer.ToOpaqueNotFound(scopeFailure), cancellationToken: cancellationToken).ConfigureAwait(false);

        var targetResource = TargetForAudit(actor.Scope, existing.Account.Partition, existing.Account.Scope, clientId.Value);

        if (ValidateExpectedVersion(expectedVersion, existing.Version, $"Service account '{clientId.Value}'") is { } versionFailure)
            return await RefuseAsync<StoredServiceAccount>(actor, AccessAuditKind.ServiceAccountUpdated, requiredPermission, targetResource, versionFailure, cancellationToken: cancellationToken).ConfigureAwait(false);

        var updatedAccount = new ServiceAccount(existing.Account.ClientId, existing.Account.Partition, existing.Account.Scope, displayName, description);
        var updateResult = await serviceAccountStore.UpdateAsync(updatedAccount, FormatActorId(actor), expectedVersion ?? existing.Version, cancellationToken).ConfigureAwait(false);
        if (updateResult.TryGetValue(out TicketFailure failure))
            return await RefuseAsync<StoredServiceAccount>(actor, AccessAuditKind.ServiceAccountUpdated, requiredPermission, targetResource, failure, cancellationToken: cancellationToken).ConfigureAwait(false);

        updateResult.TryGetValue(out TicketValue<StoredServiceAccount> ok);
        var auditEvent = await RecordAuditAsync(actor, AccessAuditKind.ServiceAccountUpdated, AccessAuditOutcome.Allowed, requiredPermission, targetResource, cancellationToken: cancellationToken).ConfigureAwait(false);
        return TicketResult.Ok(new AccessChangeApplied<StoredServiceAccount>(ok.Value, auditEvent.Id));
    }

    public async ValueTask<TicketResult<AccessChangeApplied<StoredServiceAccount>>> SetServiceAccountEnabledAsync(
        PrincipalRef actor,
        ApiClientId clientId,
        bool isEnabled,
        string? reason = null,
        long? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        var auditKind = isEnabled ? AccessAuditKind.ServiceAccountEnabled : AccessAuditKind.ServiceAccountDisabled;
        if (!clientId.IsInitialized)
            return TicketFailure.Invalid("An API client identifier is required.");
        if (!string.IsNullOrWhiteSpace(reason) && !AccessText.IsValidText(reason, AccessGrant.MaximumJustificationLength))
            return TicketFailure.Invalid("Reason must be at most 1024 non-control characters.");

        var safeReason = string.IsNullOrWhiteSpace(reason) ? null : reason;
        var fallbackResource = new AccessResource(actor.Scope, resourceId: clientId.Value);
        var (baseFailure, context) = await AuthorizeBaseAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        if (baseFailure is not null)
            return await RefuseAsync<StoredServiceAccount>(actor, auditKind, AccessPermissions.AccessManage, fallbackResource, baseFailure, safeReason, cancellationToken).ConfigureAwait(false);

        if (expectedVersion is < 0)
            return await RefuseAsync<StoredServiceAccount>(actor, auditKind, AccessPermissions.AccessManage, fallbackResource,
                TicketFailure.Invalid("Expected version cannot be negative."), safeReason, cancellationToken).ConfigureAwait(false);

        var partition = AccessPartition.From(actor.Scope);
        var existing = await serviceAccountStore.FindAsync(partition, clientId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
            return await RefuseAsync<StoredServiceAccount>(actor, auditKind, AccessPermissions.AccessManage, fallbackResource, TicketFailure.NotFound, safeReason, cancellationToken).ConfigureAwait(false);

        var requiredPermission = GetRequiredAdminPermission(existing.Account.Scope);
        var (scopeFailure, scopeContext) = await AuthorizeScopeManagementAsync(actor, existing.Account.Partition, existing.Account.Scope, requiredPermission, context, cancellationToken).ConfigureAwait(false);
        if (scopeFailure is not null)
            return await RefuseAsync<StoredServiceAccount>(actor, auditKind, AccessPermissions.AccessManage, fallbackResource,
                AccessFailureSanitizer.ToOpaqueNotFound(scopeFailure), safeReason, cancellationToken).ConfigureAwait(false);

        var targetResource = TargetForAudit(actor.Scope, existing.Account.Partition, existing.Account.Scope, clientId.Value);

        if (ValidateExpectedVersion(expectedVersion, existing.Version, $"Service account '{clientId.Value}'") is { } versionFailure)
            return await RefuseAsync<StoredServiceAccount>(actor, auditKind, requiredPermission, targetResource, versionFailure, safeReason, cancellationToken).ConfigureAwait(false);

        if (isEnabled)
        {
            var escalationFailure = await CheckActorCanConferClientGrantsAsync(scopeContext!, actor.Scope, partition, clientId, cancellationToken).ConfigureAwait(false);
            if (escalationFailure is not null)
                return await RefuseAsync<StoredServiceAccount>(actor, auditKind, requiredPermission, targetResource, escalationFailure, safeReason, cancellationToken).ConfigureAwait(false);
        }

        var setResult = await serviceAccountStore.SetEnabledAsync(partition, clientId, isEnabled, FormatActorId(actor), safeReason, expectedVersion ?? existing.Version, cancellationToken).ConfigureAwait(false);
        if (setResult.TryGetValue(out TicketFailure failure))
            return await RefuseAsync<StoredServiceAccount>(actor, auditKind, requiredPermission, targetResource, failure, safeReason, cancellationToken).ConfigureAwait(false);

        setResult.TryGetValue(out TicketValue<StoredServiceAccount> ok);
        var auditEvent = await RecordAuditAsync(actor, auditKind, AccessAuditOutcome.Allowed, requiredPermission, targetResource, justification: safeReason, cancellationToken: cancellationToken).ConfigureAwait(false);
        return TicketResult.Ok(new AccessChangeApplied<StoredServiceAccount>(ok.Value, auditEvent.Id));
    }

    public async ValueTask<TicketResult<AccessChangeApplied<ApiClientId>>> DeleteServiceAccountAsync(
        PrincipalRef actor,
        ApiClientId clientId,
        long? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        if (!clientId.IsInitialized)
            return TicketFailure.Invalid("An API client identifier is required.");

        var fallbackResource = new AccessResource(actor.Scope, resourceId: clientId.Value);
        var (baseFailure, context) = await AuthorizeBaseAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        if (baseFailure is not null)
            return await RefuseAsync<ApiClientId>(actor, AccessAuditKind.ServiceAccountDeleted, AccessPermissions.AccessManage, fallbackResource, baseFailure, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (expectedVersion is < 0)
            return await RefuseAsync<ApiClientId>(actor, AccessAuditKind.ServiceAccountDeleted, AccessPermissions.AccessManage, fallbackResource,
                TicketFailure.Invalid("Expected version cannot be negative."), cancellationToken: cancellationToken).ConfigureAwait(false);

        var partition = AccessPartition.From(actor.Scope);
        var existing = await serviceAccountStore.FindAsync(partition, clientId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
            return await RefuseAsync<ApiClientId>(actor, AccessAuditKind.ServiceAccountDeleted, AccessPermissions.AccessManage, fallbackResource, TicketFailure.NotFound, cancellationToken: cancellationToken).ConfigureAwait(false);

        var requiredPermission = GetRequiredAdminPermission(existing.Account.Scope);
        var (scopeFailure, scopeContext) = await AuthorizeScopeManagementAsync(actor, existing.Account.Partition, existing.Account.Scope, requiredPermission, context, cancellationToken).ConfigureAwait(false);
        if (scopeFailure is not null)
            return await RefuseAsync<ApiClientId>(actor, AccessAuditKind.ServiceAccountDeleted, AccessPermissions.AccessManage, fallbackResource,
                AccessFailureSanitizer.ToOpaqueNotFound(scopeFailure), cancellationToken: cancellationToken).ConfigureAwait(false);

        var targetResource = TargetForAudit(actor.Scope, existing.Account.Partition, existing.Account.Scope, clientId.Value);

        if (ValidateExpectedVersion(expectedVersion, existing.Version, $"Service account '{clientId.Value}'") is { } versionFailure)
            return await RefuseAsync<ApiClientId>(actor, AccessAuditKind.ServiceAccountDeleted, requiredPermission, targetResource, versionFailure, cancellationToken: cancellationToken).ConfigureAwait(false);

        var subjectGrants = await grantStore.ListAllForSubjectAsync(partition, clientId, actor.Scope.WorkspaceId, cancellationToken).ConfigureAwait(false);
        var (deletableGrants, grantDeleteFailure) = await ValidateGrantsForDeleteAsync(scopeContext!, actor.Scope, existing, subjectGrants, cancellationToken).ConfigureAwait(false);
        if (grantDeleteFailure is not null)
            return await RefuseAsync<ApiClientId>(actor, AccessAuditKind.ServiceAccountDeleted, requiredPermission, targetResource, grantDeleteFailure, cancellationToken: cancellationToken).ConfigureAwait(false);

        var deleteResult = await serviceAccountStore.DeleteAsync(partition, clientId, expectedVersion ?? existing.Version, cancellationToken).ConfigureAwait(false);
        if (deleteResult.TryGetValue(out TicketFailure failure))
            return await RefuseAsync<ApiClientId>(actor, AccessAuditKind.ServiceAccountDeleted, requiredPermission, targetResource, failure, cancellationToken: cancellationToken).ConfigureAwait(false);

        // Once DeleteAsync commits, complete key/grant revocation and audit recording with CancellationToken.None so caller disconnects cannot leave orphaned keys or grants.
        var actorId = FormatActorId(actor);
        await apiKeyStore.RevokeAllForClientAsync(partition, clientId, actorId, "Service account deleted.", CancellationToken.None).ConfigureAwait(false);

        if (deletableGrants is { Count: > 0 })
        {
            var batch = new (GrantId Id, long ExpectedRevision)[deletableGrants.Count];
            for (var i = 0; i < deletableGrants.Count; i++)
                batch[i] = (deletableGrants[i].Grant.Id, deletableGrants[i].Revision);
            var removed = await grantStore.DeleteManyAsync(partition, batch, CancellationToken.None).ConfigureAwait(false);
            for (var i = 0; i < removed.Count; i++)
            {
                var grant = removed[i].Grant;
                var grantAuditResource = grant.Partition == partition && grant.Workspace == actor.Scope.WorkspaceId
                    ? AccessEngine.Target(actor.Scope, grant.Scope)
                    : null;
                var grantAuditEvent = AccessEngine.AuditEvent(
                    engine.Now,
                    actor,
                    AccessAuditKind.GrantRevoked,
                    AccessAuditOutcome.Allowed,
                    GetRequiredAdminPermission(grant.Scope),
                    grantAuditResource,
                    grant: grant.Id,
                    role: grant.Role,
                    justification: "Service account deleted.");
                await auditSink.RecordAsync(grantAuditEvent, CancellationToken.None).ConfigureAwait(false);
            }
        }

        var auditEvent = await RecordAuditAsync(actor, AccessAuditKind.ServiceAccountDeleted, AccessAuditOutcome.Allowed, requiredPermission, targetResource, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        return TicketResult.Ok(new AccessChangeApplied<ApiClientId>(clientId, auditEvent.Id));
    }

    public async ValueTask<TicketResult<IReadOnlyList<StoredApiKey>>> ListApiKeysAsync(
        PrincipalRef actor,
        ApiClientId clientId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        if (!clientId.IsInitialized)
            return TicketFailure.Invalid("An API client identifier is required.");

        var (authFailure, _) = await AuthorizeBaseAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        if (authFailure is not null)
            return authFailure;

        var partition = AccessPartition.From(actor.Scope);
        var existing = await serviceAccountStore.FindAsync(partition, clientId, cancellationToken).ConfigureAwait(false);
        if (existing is null || !IsVisibleInWorkspace(existing.Account, actor.Scope))
            return TicketFailure.NotFound;

        var keys = await apiKeyStore.ListForClientAsync(partition, clientId, includeInactive, cancellationToken).ConfigureAwait(false);
        return TicketResult.Ok(keys);
    }

    public async ValueTask<TicketResult<AccessChangeApplied<IssuedApiKey>>> IssueApiKeyAsync(
        PrincipalRef actor,
        ApiKeyCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        ArgumentNullException.ThrowIfNull(request);

        var fallbackResource = new AccessResource(actor.Scope, resourceId: request.ClientId.Value);
        var (baseFailure, context) = await AuthorizeBaseAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        if (baseFailure is not null)
            return await RefuseAsync<IssuedApiKey>(actor, AccessAuditKind.ApiKeyCreated, AccessPermissions.AccessManage, fallbackResource, baseFailure, cancellationToken: cancellationToken).ConfigureAwait(false);

        var now = engine.Now;
        if (request.ExpiresAtUtc is { } expiresAt && expiresAt <= now)
            return await RefuseAsync<IssuedApiKey>(actor, AccessAuditKind.ApiKeyCreated, AccessPermissions.AccessManage, fallbackResource,
                TicketFailure.Invalid("API key expiration timestamp must be in the future."), cancellationToken: cancellationToken).ConfigureAwait(false);

        var partition = AccessPartition.From(actor.Scope);
        var existing = await serviceAccountStore.FindAsync(partition, request.ClientId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
            return await RefuseAsync<IssuedApiKey>(actor, AccessAuditKind.ApiKeyCreated, AccessPermissions.AccessManage, fallbackResource, TicketFailure.NotFound, cancellationToken: cancellationToken).ConfigureAwait(false);

        var requiredPermission = GetRequiredAdminPermission(existing.Account.Scope);
        var (scopeFailure, scopeContext) = await AuthorizeScopeManagementAsync(actor, existing.Account.Partition, existing.Account.Scope, requiredPermission, context, cancellationToken).ConfigureAwait(false);
        if (scopeFailure is not null)
            return await RefuseAsync<IssuedApiKey>(actor, AccessAuditKind.ApiKeyCreated, AccessPermissions.AccessManage, fallbackResource,
                AccessFailureSanitizer.ToOpaqueNotFound(scopeFailure), cancellationToken: cancellationToken).ConfigureAwait(false);

        var targetResource = TargetForAudit(actor.Scope, existing.Account.Partition, existing.Account.Scope, request.ClientId.Value);

        if (!existing.IsEnabled)
            return await RefuseAsync<IssuedApiKey>(actor, AccessAuditKind.ApiKeyCreated, requiredPermission, targetResource,
                TicketFailure.Conflict(existing.Version, ["Cannot issue an API key for a disabled service account."], code: "service-account-disabled"),
                cancellationToken: cancellationToken).ConfigureAwait(false);

        var escalationFailure = await CheckActorCanConferClientGrantsAsync(scopeContext!, actor.Scope, partition, existing.Account.ClientId, cancellationToken).ConfigureAwait(false);
        if (escalationFailure is not null)
            return await RefuseAsync<IssuedApiKey>(actor, AccessAuditKind.ApiKeyCreated, requiredPermission, targetResource, escalationFailure, cancellationToken: cancellationToken).ConfigureAwait(false);

        var (keyPrefix, plaintextKey, keyHashHex) = GenerateApiKey();
        var keyId = ApiKeyId.NewId();
        var actorId = FormatActorId(actor);
        var createResult = await apiKeyStore.CreateAsync(
            keyId,
            partition,
            existing.Account.ClientId,
            request.Name,
            keyPrefix,
            keyHashHex,
            actorId,
            request.ExpiresAtUtc,
            cancellationToken).ConfigureAwait(false);
        if (createResult.TryGetValue(out TicketFailure failure))
            return await RefuseAsync<IssuedApiKey>(actor, AccessAuditKind.ApiKeyCreated, requiredPermission, targetResource, failure, cancellationToken: cancellationToken).ConfigureAwait(false);

        createResult.TryGetValue(out TicketValue<StoredApiKey> ok);

        // TOCTOU guard: verify the service account was not deleted, recreated, disabled, or re-scoped concurrently.
        var currentAccount = await serviceAccountStore.FindAsync(partition, existing.Account.ClientId, cancellationToken).ConfigureAwait(false);
        if (currentAccount is null
            || !currentAccount.IsEnabled
            || currentAccount.CreatedAtUtc != existing.CreatedAtUtc
            || !currentAccount.Account.Scope.Equals(existing.Account.Scope))
        {
            await apiKeyStore.RevokeAsync(partition, ok.Value.Id, actorId, "Service account changed concurrently during API key issuance.", expectedVersion: ok.Value.Version, CancellationToken.None).ConfigureAwait(false);
            var toctouFailure = currentAccount is null
                ? TicketFailure.NotFound
                : !currentAccount.IsEnabled
                    ? TicketFailure.Conflict(currentAccount.Version, ["Cannot issue an API key because the service account was disabled concurrently."], code: "service-account-disabled")
                    : TicketFailure.Conflict(currentAccount.Version, ["Service account changed concurrently during API key issuance."], code: "concurrency-conflict");
            return await RefuseAsync<IssuedApiKey>(actor, AccessAuditKind.ApiKeyCreated, requiredPermission, targetResource, toctouFailure, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }

        var keyResource = TargetForAudit(actor.Scope, existing.Account.Partition, existing.Account.Scope, ok.Value.Id.Value);
        // Never log plaintext key or hash; audit carries only the opaque key ID and non-secret prefix.
        var auditEvent = await RecordAuditAsync(actor, AccessAuditKind.ApiKeyCreated, AccessAuditOutcome.Allowed, requiredPermission, keyResource,
            justification: $"prefix:{ok.Value.KeyPrefix}", cancellationToken: cancellationToken).ConfigureAwait(false);
        return TicketResult.Ok(new AccessChangeApplied<IssuedApiKey>(new IssuedApiKey(ok.Value, plaintextKey), auditEvent.Id));
    }

    public async ValueTask<TicketResult<AccessChangeApplied<StoredApiKey>>> RevokeApiKeyAsync(
        PrincipalRef actor,
        ApiKeyId keyId,
        string? reason = null,
        long? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        RequireActor(actor);
        if (!keyId.IsInitialized)
            return TicketFailure.Invalid("An API key identifier is required.");
        if (!string.IsNullOrWhiteSpace(reason) && !AccessText.IsValidText(reason, AccessGrant.MaximumJustificationLength))
            return TicketFailure.Invalid("Revocation reason must be at most 1024 non-control characters.");

        var safeReason = string.IsNullOrWhiteSpace(reason) ? null : reason;
        var fallbackResource = new AccessResource(actor.Scope, resourceId: keyId.Value);
        var (baseFailure, context) = await AuthorizeBaseAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        if (baseFailure is not null)
            return await RefuseAsync<StoredApiKey>(actor, AccessAuditKind.ApiKeyRevoked, AccessPermissions.AccessManage, fallbackResource, baseFailure, safeReason, cancellationToken).ConfigureAwait(false);

        if (expectedVersion is < 0)
            return await RefuseAsync<StoredApiKey>(actor, AccessAuditKind.ApiKeyRevoked, AccessPermissions.AccessManage, fallbackResource,
                TicketFailure.Invalid("Expected version cannot be negative."), safeReason, cancellationToken).ConfigureAwait(false);

        var partition = AccessPartition.From(actor.Scope);
        var existingKey = await apiKeyStore.FindByIdAsync(partition, keyId, cancellationToken).ConfigureAwait(false);
        if (existingKey is null)
            return await RefuseAsync<StoredApiKey>(actor, AccessAuditKind.ApiKeyRevoked, AccessPermissions.AccessManage, fallbackResource, TicketFailure.NotFound, safeReason, cancellationToken).ConfigureAwait(false);

        var owningAccount = await serviceAccountStore.FindAsync(partition, existingKey.ClientId, cancellationToken).ConfigureAwait(false);
        var targetScope = owningAccount?.Account.Scope ?? TenantGrantScope.Instance;
        var requiredPermission = GetRequiredAdminPermission(targetScope);

        var (scopeFailure, _) = await AuthorizeScopeManagementAsync(actor, partition, targetScope, requiredPermission, context, cancellationToken).ConfigureAwait(false);
        if (scopeFailure is not null)
            return await RefuseAsync<StoredApiKey>(actor, AccessAuditKind.ApiKeyRevoked, AccessPermissions.AccessManage, fallbackResource,
                AccessFailureSanitizer.ToOpaqueNotFound(scopeFailure), safeReason, cancellationToken).ConfigureAwait(false);

        var targetResource = TargetForAudit(actor.Scope, partition, targetScope, keyId.Value);

        if (ValidateExpectedVersion(expectedVersion, existingKey.Version, $"API key '{keyId.Value}'") is { } versionFailure)
            return await RefuseAsync<StoredApiKey>(actor, AccessAuditKind.ApiKeyRevoked, requiredPermission, targetResource, versionFailure, safeReason, cancellationToken).ConfigureAwait(false);

        var revokeResult = await apiKeyStore.RevokeAsync(partition, keyId, FormatActorId(actor), safeReason, expectedVersion ?? existingKey.Version, cancellationToken).ConfigureAwait(false);
        if (revokeResult.TryGetValue(out TicketFailure failure))
            return await RefuseAsync<StoredApiKey>(actor, AccessAuditKind.ApiKeyRevoked, requiredPermission, targetResource, failure, safeReason, cancellationToken).ConfigureAwait(false);

        revokeResult.TryGetValue(out TicketValue<StoredApiKey> ok);
        var auditEvent = await RecordAuditAsync(actor, AccessAuditKind.ApiKeyRevoked, AccessAuditOutcome.Allowed, requiredPermission, targetResource, justification: safeReason, cancellationToken: cancellationToken).ConfigureAwait(false);
        return TicketResult.Ok(new AccessChangeApplied<StoredApiKey>(ok.Value, auditEvent.Id));
    }

    public async ValueTask<ApiKeyAuthenticationResult> AuthenticateApiKeyAsync(
        string plaintextKey,
        TicketScope targetScope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetScope);

        if (!TryExtractPrefix(plaintextKey, out var prefix))
            return ApiKeyAuthenticationResult.Failed("API key format is invalid.");

        var candidates = await apiKeyStore.FindByPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
        var matched = FindMatchingCandidate(candidates, plaintextKey);
        if (matched is null)
            return ApiKeyAuthenticationResult.Failed("Invalid API key.");

        var now = engine.Now;
        if (matched.Metadata.IsRevoked)
            return ApiKeyAuthenticationResult.Failed("API key has been revoked.");
        if (matched.Metadata.IsExpiredAt(now))
            return ApiKeyAuthenticationResult.Failed("API key has expired.");

        var serviceAccount = await serviceAccountStore.FindAsync(matched.Metadata.Partition, matched.Metadata.ClientId, cancellationToken).ConfigureAwait(false);
        if (serviceAccount is null)
            return ApiKeyAuthenticationResult.Failed("Service account was not found.");
        if (!serviceAccount.IsEnabled)
            return ApiKeyAuthenticationResult.Failed("Service account is disabled.");
        if (!serviceAccount.Account.AppliesTo(targetScope))
            return ApiKeyAuthenticationResult.Failed("Service account is outside its permitted scope.");

        await apiKeyStore.RecordUsageAsync(matched.Metadata.Partition, matched.Metadata.Id, now, cancellationToken).ConfigureAwait(false);

        var updatedLastUsed = matched.Metadata.LastUsedAtUtc is { } prior && prior >= now ? prior : now;
        var updatedMetadata = new StoredApiKey(
            matched.Metadata.Id,
            matched.Metadata.Partition,
            matched.Metadata.ClientId,
            matched.Metadata.Name,
            matched.Metadata.KeyPrefix,
            matched.Metadata.Version,
            matched.Metadata.CreatedAtUtc,
            matched.Metadata.CreatedByPrincipalId,
            matched.Metadata.ExpiresAtUtc,
            lastUsedAtUtc: updatedLastUsed,
            matched.Metadata.RevokedAtUtc,
            matched.Metadata.RevokedByPrincipalId,
            matched.Metadata.RevocationReason);

        var principal = new ApiClientPrincipal(targetScope, serviceAccount.Account.ClientId);
        return ApiKeyAuthenticationResult.Authenticated(principal, serviceAccount, updatedMetadata);
    }

    private async Task<(TicketFailure? Failure, AccessContext? Context)> AuthorizeBaseAdminAsync(PrincipalRef actor, CancellationToken cancellationToken)
    {
        if (engine.Precheck(actor, AccessPermissions.AccessManage, actor.Scope) is { } precheck)
            return (new TicketFailure(TicketFailureKind.Forbidden, ["The actor is not authorized."], Code: precheck.ToString()), null);

        var workspaceTarget = new AccessResource(actor.Scope);
        var (saDenial, sa) = await engine.CheckServiceAccountAsync(actor, actor.Scope, workspaceTarget, cancellationToken).ConfigureAwait(false);
        if (saDenial is { } saReason)
            return (new TicketFailure(TicketFailureKind.Forbidden, ["The actor is not authorized."], Code: saReason.ToString()), null);

        var context = await engine.LoadAsync(actor, actor.Scope, cancellationToken, forAdministration: true).ConfigureAwait(false);

        var manage = AccessEngine.EvaluateSimple(context, AccessPermissions.AccessManage, workspaceTarget, includeBreakGlass: false, conditionMode: ConditionEvaluationMode.ConservativeResources);
        if (manage.Allowed)
            return (null, context);
        if (manage.Denial == AccessDenialReason.ExplicitDeny)
            return (new TicketFailure(TicketFailureKind.Forbidden, ["The actor is explicitly denied administrative permission."], Code: nameof(AccessDenialReason.ExplicitDeny)), context);

        var canManageTenantScope = sa is null || AccessEngine.ScopeContains(sa.Account.Scope, TenantGrantScope.Instance);
        if (canManageTenantScope)
        {
            var manageTenant = AccessEngine.EvaluateSimple(context, AccessPermissions.AccessManageTenant, workspaceTarget, includeBreakGlass: false, tenantAllowsOnly: true, ConditionEvaluationMode.ConservativeResources);
            if (manageTenant.Allowed)
                return (null, context);
            if (manageTenant.Denial == AccessDenialReason.ExplicitDeny)
                return (new TicketFailure(TicketFailureKind.Forbidden, ["The actor is explicitly denied administrative permission."], Code: nameof(AccessDenialReason.ExplicitDeny)), context);
        }

        var viaBreakGlass = AccessEngine.EvaluateSimple(context, AccessPermissions.AccessManage, workspaceTarget, includeBreakGlass: true, conditionMode: ConditionEvaluationMode.ConservativeResources).Allowed
            || (canManageTenantScope
                && AccessEngine.EvaluateSimple(context, AccessPermissions.AccessManageTenant, workspaceTarget, includeBreakGlass: true, tenantAllowsOnly: true, ConditionEvaluationMode.ConservativeResources).Allowed);
        if (viaBreakGlass)
            return (new TicketFailure(TicketFailureKind.Forbidden, ["Break-glass elevation cannot be used for service account administration."], Code: "break-glass-not-allowed"), context);

        return (new TicketFailure(TicketFailureKind.Forbidden, ["The actor lacks required administrative permission."], Code: "forbidden"), context);
    }

    private async Task<(TicketFailure? Failure, AccessContext? Context)> AuthorizeScopeManagementAsync(
        PrincipalRef actor,
        AccessPartition targetPartition,
        GrantScope targetGrantScope,
        Permission requiredPermission,
        AccessContext? context,
        CancellationToken cancellationToken)
    {
        var actorPartition = AccessPartition.From(actor.Scope);
        if (targetPartition != actorPartition)
            return (new TicketFailure(TicketFailureKind.Forbidden, ["The target partition is outside the actor's scope."], Code: "out-of-scope"), context);

        if (AccessEngine.WorkspaceOf(targetGrantScope) is { } targetWorkspace && targetWorkspace != actor.Scope.WorkspaceId)
            return (new TicketFailure(TicketFailureKind.Forbidden, ["The target workspace is outside the actor's scope."], Code: "out-of-scope"), context);

        if (engine.Precheck(actor, requiredPermission, actor.Scope) is { } precheck)
            return (new TicketFailure(TicketFailureKind.Forbidden, ["The actor is not authorized."], Code: precheck.ToString()), context);

        var (saDenial, _) = await engine.CheckServiceAccountForGrantScopeAsync(actor, actor.Scope, targetGrantScope, cancellationToken).ConfigureAwait(false);
        if (saDenial is { } saReason)
            return (new TicketFailure(TicketFailureKind.Forbidden, ["The actor is not authorized."], Code: saReason.ToString()), context);

        var targetResource = AccessEngine.Target(actor.Scope, targetGrantScope);
        context ??= await engine.LoadAsync(actor, actor.Scope, cancellationToken, forAdministration: true).ConfigureAwait(false);
        var tenantOnly = targetGrantScope is TenantGrantScope;
        var standard = AccessEngine.EvaluateSimple(context, requiredPermission, targetResource, includeBreakGlass: false, tenantAllowsOnly: tenantOnly, ConditionEvaluationMode.ConservativeResources);
        if (standard.Allowed)
            return (null, context);
        if (standard.Denial == AccessDenialReason.ExplicitDeny)
            return (new TicketFailure(TicketFailureKind.Forbidden, [$"The actor is explicitly denied '{requiredPermission}' on the target scope."], Code: nameof(AccessDenialReason.ExplicitDeny)), context);

        var withBreakGlass = AccessEngine.EvaluateSimple(context, requiredPermission, targetResource, includeBreakGlass: true, tenantAllowsOnly: tenantOnly, ConditionEvaluationMode.ConservativeResources);
        if (withBreakGlass.Allowed)
            return (new TicketFailure(TicketFailureKind.Forbidden, ["Break-glass elevation cannot be used for service account administration."], Code: "break-glass-not-allowed"), context);

        return (new TicketFailure(TicketFailureKind.Forbidden, [$"The actor lacks standard permission '{requiredPermission}' on the target scope."], Code: "forbidden"), context);
    }

    private static TicketFailure ServiceAccountCreateConflict(ApiClientId clientId) =>
        TicketFailure.Conflict(
            currentRevision: null,
            errors: [$"Service account '{clientId.Value}' cannot be created because the client identifier conflicts with existing state."],
            code: "service-account-conflict");

    private static readonly TicketFailure CannotRevokeActiveGrantsFailure = new(
        TicketFailureKind.Forbidden,
        ["Cannot delete service account because one or more active grants cannot be revoked by this actor."],
        Code: "forbidden");

    private async Task<TicketFailure?> ValidateExistingGrantsForCreateAsync(
        AccessContext context,
        TicketScope actorScope,
        ServiceAccount account,
        CancellationToken cancellationToken)
    {
        var existingGrants = await grantStore.ListAllForSubjectAsync(account.Partition, account.ClientId, actorScope.WorkspaceId, cancellationToken).ConfigureAwait(false);
        if (existingGrants.Count == 0)
            return null;

        var now = engine.Now;
        Dictionary<WorkspaceId, Dictionary<RoleId, AccessRole>>? customRolesByWorkspace = null;
        for (var i = 0; i < existingGrants.Count; i++)
        {
            var grant = existingGrants[i].Grant;
            if (grant.ValidUntil is { } until && until <= now)
                continue;

            if (grant.Partition != account.Partition || !AccessEngine.ScopeContains(account.Scope, grant.Scope))
                return ServiceAccountCreateConflict(account.ClientId);

            if (grant.Effect == GrantEffect.Deny)
                return ServiceAccountCreateConflict(account.ClientId);

            var role = await ResolveGrantRoleAsync(account.Partition, grant, customRolesByWorkspace ??= [], cancellationToken).ConfigureAwait(false);
            if (role is null)
                return ServiceAccountCreateConflict(account.ClientId);

            var tenantOnly = grant.Scope is TenantGrantScope || (grant.Workspace is { } ws && ws != actorScope.WorkspaceId);
            var target = grant.Workspace == actorScope.WorkspaceId
                ? AccessEngine.Target(actorScope, grant.Scope)
                : new AccessResource(actorScope);
            if (!ActorHoldsRolePermissions(context, role, target, tenantOnly, missing: null))
                return ServiceAccountCreateConflict(account.ClientId);
        }

        return null;
    }

    private async Task<TicketFailure?> CheckActorCanConferClientGrantsAsync(
        AccessContext context,
        TicketScope actorScope,
        AccessPartition partition,
        ApiClientId clientId,
        CancellationToken cancellationToken)
    {
        var subjectGrants = await grantStore.ListAllForSubjectAsync(partition, clientId, actorScope.WorkspaceId, cancellationToken).ConfigureAwait(false);
        if (subjectGrants.Count == 0)
            return null;

        var now = engine.Now;
        Dictionary<WorkspaceId, Dictionary<RoleId, AccessRole>>? customRolesByWorkspace = null;
        for (var i = 0; i < subjectGrants.Count; i++)
        {
            var grant = subjectGrants[i].Grant;
            if (grant.Effect != GrantEffect.Allow || (grant.ValidUntil is { } until && until <= now))
                continue;

            var role = await ResolveGrantRoleAsync(partition, grant, customRolesByWorkspace ??= [], cancellationToken).ConfigureAwait(false);
            if (role is null)
                continue;

            var tenantOnly = grant.Scope is TenantGrantScope || (grant.Workspace is { } ws && ws != actorScope.WorkspaceId);
            var target = grant.Workspace == actorScope.WorkspaceId
                ? AccessEngine.Target(actorScope, grant.Scope)
                : new AccessResource(actorScope);
            if (!ActorHoldsRolePermissions(context, role, target, tenantOnly, missing: null))
                return new TicketFailure(
                    TicketFailureKind.Forbidden,
                    ["The actor lacks permissions required to confer this service account's active grants."],
                    Code: "privilege-escalation");
        }

        return null;
    }

    private async Task<(List<StoredAccessGrant>? Deletable, TicketFailure? Failure)> ValidateGrantsForDeleteAsync(
        AccessContext context,
        TicketScope actorScope,
        StoredServiceAccount existing,
        IReadOnlyList<StoredAccessGrant> subjectGrants,
        CancellationToken cancellationToken)
    {
        if (subjectGrants.Count == 0)
            return ([], null);

        var now = engine.Now;
        var deletable = new List<StoredAccessGrant>(subjectGrants.Count);
        Dictionary<WorkspaceId, Dictionary<RoleId, AccessRole>>? customRolesByWorkspace = null;

        for (var i = 0; i < subjectGrants.Count; i++)
        {
            var stored = subjectGrants[i];
            var grant = stored.Grant;
            var isActive = grant.ValidUntil is not { } until || until > now;
            var withinAccountScope = grant.Partition == existing.Account.Partition
                && AccessEngine.ScopeContains(existing.Account.Scope, grant.Scope);

            if (!withinAccountScope)
            {
                if (isActive)
                    return (null, CannotRevokeActiveGrantsFailure);
                continue;
            }

            if (!CanManageGrantTarget(context, grant, actorScope))
            {
                if (isActive)
                    return (null, CannotRevokeActiveGrantsFailure);
                continue;
            }

            if (isActive && grant.Effect == GrantEffect.Deny)
            {
                var grantTenantOnly = grant.Scope is TenantGrantScope || (grant.Workspace is { } ws && ws != actorScope.WorkspaceId);
                var grantTarget = grant.Workspace == actorScope.WorkspaceId
                    ? AccessEngine.Target(actorScope, grant.Scope)
                    : new AccessResource(actorScope);
                var role = await ResolveGrantRoleAsync(existing.Account.Partition, grant, customRolesByWorkspace ??= [], cancellationToken).ConfigureAwait(false);
                var holdsAllDeniedPermissions = role is not null
                    ? ActorHoldsRolePermissions(context, role, grantTarget, grantTenantOnly, missing: null)
                    : ActorHoldsAllCatalogPermissions(context, grantTarget, grantTenantOnly);
                if (!holdsAllDeniedPermissions)
                    return (null, CannotRevokeActiveGrantsFailure);
            }

            deletable.Add(stored);
        }

        return (deletable, null);
    }

    private static bool CanManageGrantTarget(AccessContext context, AccessGrant grant, TicketScope actorScope)
    {
        if (grant.Scope is TenantGrantScope)
            return AccessEngine.EvaluateSimple(context, AccessPermissions.AccessManageTenant, new AccessResource(actorScope), includeBreakGlass: false, tenantAllowsOnly: true, ConditionEvaluationMode.ConservativeResources).Allowed;

        if (grant.Workspace == actorScope.WorkspaceId)
            return AccessEngine.EvaluateSimple(context, AccessPermissions.AccessManage, AccessEngine.Target(actorScope, grant.Scope), includeBreakGlass: false, tenantAllowsOnly: false, ConditionEvaluationMode.ConservativeResources).Allowed;

        // Cross-workspace non-tenant grant (only reachable on a tenant-scoped service account):
        // require tenant-scoped access:manage in addition to access:manage-tenant so an access:manage-tenant-only
        // principal cannot cascade-revoke non-tenant grants (including active break-glass grants).
        return AccessEngine.EvaluateSimple(context, AccessPermissions.AccessManage, new AccessResource(actorScope), includeBreakGlass: false, tenantAllowsOnly: true, ConditionEvaluationMode.ConservativeResources).Allowed
            && AccessEngine.EvaluateSimple(context, AccessPermissions.AccessManageTenant, new AccessResource(actorScope), includeBreakGlass: false, tenantAllowsOnly: true, ConditionEvaluationMode.ConservativeResources).Allowed;
    }

    private async Task<AccessRole?> ResolveGrantRoleAsync(
        AccessPartition partition,
        AccessGrant grant,
        Dictionary<WorkspaceId, Dictionary<RoleId, AccessRole>> cache,
        CancellationToken cancellationToken)
    {
        if (BuiltInRoles.Find(grant.Role) is { } builtIn)
            return builtIn;
        if (grant.Scope is TenantGrantScope || grant.Workspace is not { } workspaceId)
            return null;

        if (!cache.TryGetValue(workspaceId, out var workspaceRoles))
        {
            var listed = await roleStore.ListAsync(partition.InWorkspace(workspaceId), cancellationToken).ConfigureAwait(false);
            workspaceRoles = new Dictionary<RoleId, AccessRole>(listed.Count);
            for (var i = 0; i < listed.Count; i++)
                workspaceRoles[listed[i].Role.Id] = listed[i].Role;
            cache[workspaceId] = workspaceRoles;
        }

        return workspaceRoles.GetValueOrDefault(grant.Role);
    }

    private bool ActorHoldsRolePermissions(AccessContext context, AccessRole role, AccessResource target, bool tenantOnly, SortedSet<string>? missing)
    {
        var allHeld = true;
        if (role.IncludesAllPermissions)
        {
            var defs = engine.Catalog.Definitions;
            for (var i = 0; i < defs.Count; i++)
            {
                var permission = defs[i].Permission;
                if (!AccessEngine.EvaluateSimple(context, permission, target, includeBreakGlass: false, tenantAllowsOnly: tenantOnly, ConditionEvaluationMode.ConservativeAll).Allowed)
                {
                    allHeld = false;
                    if (missing is null)
                        return false;
                    missing.Add(permission.Value);
                }
            }
            return allHeld;
        }

        foreach (var permission in role.Permissions)
            if (!AccessEngine.EvaluateSimple(context, permission, target, includeBreakGlass: false, tenantAllowsOnly: tenantOnly, ConditionEvaluationMode.ConservativeAll).Allowed)
            {
                allHeld = false;
                if (missing is null)
                    return false;
                missing.Add(permission.Value);
            }

        return allHeld;
    }

    private bool ActorHoldsAllCatalogPermissions(AccessContext context, AccessResource target, bool tenantOnly)
    {
        var defs = engine.Catalog.Definitions;
        for (var i = 0; i < defs.Count; i++)
            if (!AccessEngine.EvaluateSimple(context, defs[i].Permission, target, includeBreakGlass: false, tenantAllowsOnly: tenantOnly, ConditionEvaluationMode.ConservativeAll).Allowed)
                return false;
        return true;
    }

    private async Task<TicketResult<AccessChangeApplied<T>>> RefuseAsync<T>(
        PrincipalRef actor,
        AccessAuditKind kind,
        Permission permission,
        AccessResource resource,
        TicketFailure failure,
        string? justification = null,
        CancellationToken cancellationToken = default)
    {
        var denialReason = failure.Code switch
        {
            "out-of-scope" or nameof(AccessDenialReason.ScopeMismatch) => AccessDenialReason.ScopeMismatch,
            nameof(AccessDenialReason.ExplicitDeny) => AccessDenialReason.ExplicitDeny,
            nameof(AccessDenialReason.ServiceAccountDisabled) => AccessDenialReason.ServiceAccountDisabled,
            nameof(AccessDenialReason.UnsupportedPrincipal) => AccessDenialReason.UnsupportedPrincipal,
            nameof(AccessDenialReason.UnknownPermission) => AccessDenialReason.UnknownPermission,
            _ when failure.Kind == TicketFailureKind.Forbidden => AccessDenialReason.NoMatchingGrant,
            _ => (AccessDenialReason?)null,
        };
        await RecordAuditAsync(actor, kind, AccessAuditOutcome.Denied, permission, resource, denialReason, justification, cancellationToken).ConfigureAwait(false);
        return failure;
    }

    private async Task<AccessAuditEvent> RecordAuditAsync(
        PrincipalRef actor,
        AccessAuditKind kind,
        AccessAuditOutcome outcome,
        Permission permission,
        AccessResource resource,
        AccessDenialReason? denialReason = null,
        string? justification = null,
        CancellationToken cancellationToken = default)
    {
        var auditEvent = AccessEngine.AuditEvent(
            engine.Now,
            actor,
            kind,
            outcome,
            permission,
            resource,
            denialReason: denialReason,
            justification: justification);
        await auditSink.RecordAsync(auditEvent, cancellationToken).ConfigureAwait(false);
        return auditEvent;
    }

    private static bool IsVisibleInWorkspace(ServiceAccount account, TicketScope actorScope) =>
        account.Partition == AccessPartition.From(actorScope)
        && (account.Workspace is not { } workspace || workspace == actorScope.WorkspaceId);

    private static Permission GetRequiredAdminPermission(GrantScope scope) =>
        scope is TenantGrantScope ? AccessPermissions.AccessManageTenant : AccessPermissions.AccessManage;

    private static AccessResource TargetForAudit(TicketScope actorScope, AccessPartition targetPartition, GrantScope grantScope, string resourceId) =>
        targetPartition == AccessPartition.From(actorScope)
            ? grantScope switch
            {
                TeamGrantScope team when team.Workspace == actorScope.WorkspaceId => new(actorScope, resourceId: resourceId, team: team.Team),
                InboxGrantScope inbox when inbox.Workspace == actorScope.WorkspaceId => new(actorScope, resourceId: resourceId, inbox: inbox.Inbox),
                _ => new(actorScope, resourceId: resourceId),
            }
            : new(actorScope, resourceId: resourceId);

    private static string FormatActorId(PrincipalRef actor)
    {
        var accessActor = AccessActor.From(actor);
        var kind = accessActor.Kind switch
        {
            AccessActorKind.User => "user",
            AccessActorKind.ApiClient => "client",
            AccessActorKind.Automation => "automation",
            AccessActorKind.System => "system",
            _ => "actor",
        };
        var formatted = $"{kind}:{accessActor.Id}";
        return formatted.Length <= TicketScope.MaximumIdentifierLength ? formatted : accessActor.Id;
    }

    private static TicketFailure? ValidateExpectedVersion(long? expectedVersion, long actualVersion, string label)
    {
        if (expectedVersion is not { } expected)
            return null;
        if (expected < 0)
            return TicketFailure.Invalid("Expected version cannot be negative.");
        if (actualVersion != expected)
            return TicketFailure.Conflict(actualVersion, [$"{label} is at version {actualVersion}, expected {expected}."], code: "concurrency-conflict");
        return null;
    }

    private static void RequireActor(PrincipalRef actor)
    {
        if (actor is null)
            throw new ArgumentException("An actor is required.", nameof(actor));
    }

    private static StoredApiKeySecret? FindMatchingCandidate(IReadOnlyList<StoredApiKeySecret> candidates, string plaintextKey)
    {
        Span<byte> providedHashBytes = stackalloc byte[SHA256.HashSizeInBytes];
        HashApiKey(plaintextKey, providedHashBytes);

        Span<byte> storedHashBytes = stackalloc byte[SHA256.HashSizeInBytes];
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (candidate.KeyHashHex is { Length: SHA256.HashSizeInBytes * 2 } hex
                && Convert.FromHexString(hex, storedHashBytes, out _, out var written) == OperationStatus.Done
                && written == SHA256.HashSizeInBytes
                && CryptographicOperations.FixedTimeEquals(providedHashBytes, storedHashBytes))
                return candidate;
        }

        return null;
    }

    private static void HashApiKey(string plaintextKey, Span<byte> destination)
    {
        var maxByteCount = Encoding.UTF8.GetMaxByteCount(plaintextKey.Length);
        byte[]? rented = null;
        Span<byte> utf8Buffer = maxByteCount <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(maxByteCount));
        try
        {
            var written = Encoding.UTF8.GetBytes(plaintextKey, utf8Buffer);
            SHA256.HashData(utf8Buffer[..written], destination);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            else
                CryptographicOperations.ZeroMemory(utf8Buffer);
        }
    }

    private static (string KeyPrefix, string PlaintextKey, string KeyHashHex) GenerateApiKey()
    {
        var keyPrefix = $"{KeyPrefixMarker}{RandomNumberGenerator.GetHexString(8, lowercase: true)}";
        Span<byte> secretBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(secretBytes);
        string secret;
        try
        {
            secret = Base64Url.EncodeToString(secretBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }

        var plaintextKey = $"{keyPrefix}.{secret}";
        Span<byte> hashBytes = stackalloc byte[SHA256.HashSizeInBytes];
        HashApiKey(plaintextKey, hashBytes);
        var keyHashHex = Convert.ToHexStringLower(hashBytes);
        return (keyPrefix, plaintextKey, keyHashHex);
    }

    private static bool TryExtractPrefix(string? plaintextKey, out string prefix)
    {
        prefix = string.Empty;
        if (string.IsNullOrEmpty(plaintextKey) || plaintextKey.Length > IssuedApiKey.MaximumPlaintextLength)
            return false;
        if (!plaintextKey.StartsWith(KeyPrefixMarker, StringComparison.Ordinal))
            return false;

        var dotIndex = plaintextKey.IndexOf('.');
        if (dotIndex <= KeyPrefixMarker.Length
            || dotIndex > StoredApiKey.MaximumKeyPrefixLength
            || dotIndex >= plaintextKey.Length - 1
            || plaintextKey.IndexOf('.', dotIndex + 1) >= 0)
            return false;

        for (var i = 0; i < plaintextKey.Length; i++)
            if (char.IsWhiteSpace(plaintextKey[i]) || char.IsControl(plaintextKey[i]))
                return false;

        prefix = plaintextKey[..dotIndex];
        return true;
    }
}
