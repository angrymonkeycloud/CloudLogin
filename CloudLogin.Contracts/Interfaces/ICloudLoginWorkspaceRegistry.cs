namespace AngryMonkey.CloudLogin.Interfaces;

public interface ICloudLoginWorkspaceRegistry
{
    Task<CloudWorkspace> CreateAsync(string name, Guid ownerUserId, CancellationToken cancellationToken = default);
    Task<CloudWorkspace?> GetAsync(Guid workspaceId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CloudWorkspace>> GetWorkspacesForUserAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CloudWorkspace>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CloudWorkspaceMember>> GetMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default);
    Task<CloudWorkspaceMember> AddMemberAsync(Guid workspaceId, Guid userId, IReadOnlyList<string>? roles = null, CancellationToken cancellationToken = default);
    Task<CloudWorkspaceInvitation> InviteAsync(Guid workspaceId, string recipient, Guid invitedByUserId, DateTimeOffset expiresAt, IReadOnlyList<string>? roles = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates workspace profile fields (Name, contact details, and billing information).
    /// Throws <see cref="UnauthorizedAccessException"/> if <paramref name="callerUserId"/> is not the workspace's owner.
    /// </summary>
    Task<CloudWorkspace> UpdateAsync(CloudWorkspace workspace, Guid callerUserId, CancellationToken cancellationToken = default);

    /// <summary>How many workspaces the user owns and belongs to, against the configured caps.</summary>
    Task<CloudWorkspaceQuota> GetQuotaAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the workspace can be deleted now (see <see cref="CloudWorkspaceArchivePolicy"/>), and who
    /// else would lose access. Throws <see cref="UnauthorizedAccessException"/> unless the caller owns the workspace.
    /// </summary>
    Task<CloudWorkspaceDeletionReport> GetDeletionReportAsync(Guid workspaceId, Guid callerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a workspace along with its memberships and invitations. Workspaces are archived rather than
    /// deleted, so this is refused with <see cref="CloudWorkspaceDeletionBlockedException"/> unless the workspace
    /// has stayed archived for <see cref="CloudWorkspaceArchivePolicy.YearsBeforeDeletion"/> years. Throws
    /// <see cref="UnauthorizedAccessException"/> unless the caller owns it.
    /// </summary>
    Task DeleteAsync(Guid workspaceId, Guid callerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes an active member an owner. Ownership is recorded on the membership
    /// (<see cref="CloudWorkspaceMember.IsOwner"/> and the "Owner" role); the workspace record itself has no owner field
    /// (owners are read from the members). Throws <see cref="UnauthorizedAccessException"/> unless
    /// <paramref name="callerUserId"/> is an active owner, <see cref="CloudWorkspaceOwnershipException"/> when the
    /// user isn't an active member, and <see cref="CloudWorkspaceLimitReachedException"/> when the user already
    /// owns as many workspaces as allowed. Making an existing owner an owner again changes nothing.
    /// </summary>
    Task<CloudWorkspaceMember> AddOwnerAsync(Guid workspaceId, Guid userId, Guid callerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes ownership away from an owner, who stays an active member with the Admin role. An owner may remove
    /// their own ownership or another owner's, but only while at least one other active owner remains (invited
    /// owners don't count). Throws <see cref="UnauthorizedAccessException"/> unless <paramref name="callerUserId"/>
    /// is an active owner, and <see cref="CloudWorkspaceOwnershipException"/> when no other active owner would remain.
    /// </summary>
    Task<CloudWorkspaceMember> RemoveOwnerAsync(Guid workspaceId, Guid userId, Guid callerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a member, or lets the caller leave when <paramref name="userId"/> equals <paramref name="callerUserId"/>.
    /// Owners may remove anyone; admins may remove members who aren't owners. An active owner can only be removed
    /// (or leave) while another active owner remains; otherwise <see cref="CloudWorkspaceOwnershipException"/>.
    /// </summary>
    Task RemoveMemberAsync(Guid workspaceId, Guid userId, Guid callerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Archives a workspace: it stays readable and keeps its members, and can be restored at any time.
    /// Archiving starts the <see cref="CloudWorkspaceArchivePolicy.YearsBeforeDeletion"/>-year wait before it
    /// can be deleted. Archiving an archived workspace changes nothing. Owners only
    /// (<see cref="UnauthorizedAccessException"/> otherwise). Publishes <c>Workspace.Archived</c>.
    /// </summary>
    Task<CloudWorkspace> ArchiveAsync(Guid workspaceId, Guid callerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores an archived workspace, clearing <see cref="CloudWorkspace.ArchivedOn"/> (a later archive starts
    /// the wait again). Owners only. Publishes <c>Workspace.Unarchived</c>.
    /// </summary>
    Task<CloudWorkspace> UnarchiveAsync(Guid workspaceId, Guid callerUserId, CancellationToken cancellationToken = default);
}
