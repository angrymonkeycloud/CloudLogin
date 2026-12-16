using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Domain;
using Azure;
using Azure.Data.Tables;

namespace AngryMonkey.CloudLogin.Server.Core.Azure;

/// <summary>Workspaces in the <c>LoginWorkspaces</c> table, one partition each.</summary>
public sealed class TableWorkspaceRepository(TableCoreDatabase database) : IWorkspaceRepository
{
    private const string Row = "workspace";

    private readonly TableDocuments<WorkspaceDocument> _workspaces = new(database, CloudLoginCoreTables.Workspaces, workspace => (workspace.Id, Row));

    public Task<WorkspaceDocument?> GetAsync(Guid workspaceId, CancellationToken cancellationToken = default) => _workspaces.GetAsync(workspaceId.ToString(), Row, cancellationToken);

    public Task CreateAsync(WorkspaceDocument workspace, CancellationToken cancellationToken = default) => _workspaces.CreateAsync(workspace, cancellationToken);

    public Task ReplaceAsync(WorkspaceDocument workspace, CancellationToken cancellationToken = default) => _workspaces.ReplaceAsync(workspace, cancellationToken);

    public Task DeleteAsync(Guid workspaceId, CancellationToken cancellationToken = default) => _workspaces.DeleteAsync(workspaceId.ToString(), Row, cancellationToken);

    public Task<List<WorkspaceDocument>> GetAllAsync(CancellationToken cancellationToken = default) => _workspaces.GetAllAsync(cancellationToken);
}

/// <summary>
/// Memberships and invitations in the <c>LoginWorkspaceAccess</c> table, partitioned by workspace, so a change that guards a
/// workspace's owners is one transaction.
/// </summary>
public sealed class TableWorkspaceAccessRepository(TableCoreDatabase database) : IWorkspaceAccessRepository
{
    private readonly TableDocuments<WorkspaceAccessDocument> _access = new(database, CloudLoginCoreTables.WorkspaceAccess, access => (access.WorkspaceId, access.Id));
    private readonly TableLookups _lookups = new(database);

    public async Task<WorkspaceAccessDocument?> GetAsync(Guid workspaceId, string accessId, CancellationToken cancellationToken = default) =>
        await _access.GetAsync(workspaceId.ToString(), accessId, cancellationToken) is { } access && !DocumentExpiry.IsExpired(access) ? access : null;

    public async Task<List<WorkspaceAccessDocument>> GetAllForWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        [.. (await _access.GetPartitionAsync(workspaceId.ToString(), cancellationToken)).Where(access => !DocumentExpiry.IsExpired(access))];

    public async Task CreateAsync(WorkspaceAccessDocument access, CancellationToken cancellationToken = default)
    {
        await SaveLookupAsync(access, cancellationToken);
        await _access.CreateAsync(access, cancellationToken);
    }

    public Task ReplaceAsync(WorkspaceAccessDocument access, CancellationToken cancellationToken = default) => _access.ReplaceAsync(access, cancellationToken);

    /// <summary>Leaves the member's lookup behind: it leads nowhere until they are added again.</summary>
    public Task DeleteAsync(Guid workspaceId, string accessId, CancellationToken cancellationToken = default) =>
        _access.DeleteAsync(workspaceId.ToString(), accessId, cancellationToken);

    public async Task DeleteAllForWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        foreach (WorkspaceAccessDocument access in await _access.GetPartitionAsync(workspaceId.ToString(), cancellationToken))
            await _access.DeleteAsync(access.WorkspaceId, access.Id, cancellationToken);
    }

    public async Task<List<WorkspaceAccessDocument>> GetMembershipsForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        string id = userId.ToString();
        List<WorkspaceAccessDocument> memberships = [];

        foreach ((string workspaceId, string accessId) in await _lookups.FindAsync(LookupKinds.UserMemberships, id, cancellationToken))
            if (await _access.GetAsync(workspaceId, accessId, cancellationToken) is { Kind: WorkspaceAccessKinds.Membership } membership && membership.UserId == id)
                memberships.Add(membership);

        return memberships;
    }

    public Task ReplaceWithOwnerGuardAsync(WorkspaceAccessDocument membership, IReadOnlyList<WorkspaceAccessDocument> activeOwners, CancellationToken cancellationToken = default) =>
        SubmitAsync([.. Guards(membership, activeOwners), Change(TableTransactionActionType.UpdateReplace, membership)], "Owner update", cancellationToken);

    public Task DeleteWithOwnerGuardAsync(WorkspaceAccessDocument membership, IReadOnlyList<WorkspaceAccessDocument> activeOwners, CancellationToken cancellationToken = default) =>
        SubmitAsync([.. Guards(membership, activeOwners), Change(TableTransactionActionType.Delete, membership)], "Owner removal", cancellationToken);

    public async Task AcceptInvitationAsync(WorkspaceAccessDocument invitation, WorkspaceAccessDocument membership, CancellationToken cancellationToken = default)
    {
        await SaveLookupAsync(membership, cancellationToken);
        await SubmitAsync([Change(TableTransactionActionType.UpdateReplace, invitation), Change(TableTransactionActionType.Add, membership)], "Invitation acceptance", cancellationToken);
    }

    /// <summary>Rewrites the other owners unchanged, so the change fails if any of them stopped being an owner in the meantime.</summary>
    private IEnumerable<TableChange> Guards(WorkspaceAccessDocument membership, IReadOnlyList<WorkspaceAccessDocument> activeOwners) =>
        activeOwners.Where(owner => owner.Id != membership.Id).Select(owner => Change(TableTransactionActionType.UpdateReplace, owner));

    private TableChange Change(TableTransactionActionType type, WorkspaceAccessDocument access) => new(type, access, _access.ToRow(access));

    private async Task SubmitAsync(IReadOnlyList<TableChange> changes, string name, CancellationToken cancellationToken)
    {
        try
        {
            await _access.SubmitAsync(changes, cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status is 404 or 409 or 412)
        {
            throw new CoreConcurrencyException($"{name} lost a concurrency race (status {exception.Status}).");
        }
    }

    private Task SaveLookupAsync(WorkspaceAccessDocument access, CancellationToken cancellationToken) =>
        access is { Kind: WorkspaceAccessKinds.Membership, UserId: { } userId }
            ? _lookups.SaveAsync(LookupKinds.UserMemberships, userId, access.WorkspaceId, access.Id, null, cancellationToken)
            : Task.CompletedTask;
}
