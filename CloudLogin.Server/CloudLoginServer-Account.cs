using AngryMonkey.CloudLogin.Interfaces;

namespace AngryMonkey.CloudLogin.Server;

public partial class CloudLoginServer : Interfaces.ICloudLogin
{
    public async Task<List<CloudWorkspace>> GetMyWorkspaces()
    {
        if (_workspaceRegistry == null)
            return [];

        CloudUser? user = await CurrentUser();

        if (user == null)
            return [];

        return [.. await _workspaceRegistry.GetWorkspacesForUserAsync(user.Id)];
    }

    public async Task<CloudWorkspaceQuota> GetMyWorkspaceQuota()
    {
        WorkspaceConfiguration options = _configuration.Workspace ?? new WorkspaceConfiguration();

        // An unconfigured registry or a signed-out caller still reports the configured caps, so
        // the account UI describes the same allowance it would enforce.
        CloudWorkspaceQuota empty = new()
        {
            Owned = 0,
            MaxOwned = options.EffectiveMaxOwnedPerUser,
            Total = 0,
            MaxTotal = options.EffectiveMaxPerUser
        };

        if (_workspaceRegistry == null)
            return empty;

        CloudUser? user = await CurrentUser();

        return user == null ? empty : await _workspaceRegistry.GetQuotaAsync(user.Id);
    }

    public async Task<CloudWorkspace> CreateWorkspace(string name)
    {
        if (_workspaceRegistry == null)
            throw new InvalidOperationException("The account registry is not configured on this host.");

        CloudUser user = await CurrentUser() ?? throw new UnauthorizedAccessException("Sign-in is required.");

        return await _workspaceRegistry.CreateAsync(name, user.Id);
    }

    public async Task<CloudWorkspaceInvitation> InviteToWorkspace(Guid workspaceId, string recipient, IReadOnlyList<string>? roles = null)
    {
        if (_workspaceRegistry == null)
            throw new InvalidOperationException("The account registry is not configured on this host.");

        CloudUser user = await CurrentUser() ?? throw new UnauthorizedAccessException("Sign-in is required.");

        await RequireWorkspaceManagerAsync(workspaceId, user.Id);

        return await _workspaceRegistry.InviteAsync(workspaceId, recipient, user.Id, DateTimeOffset.UtcNow.AddDays(7), roles);
    }

    public async Task<CloudWorkspace> UpdateWorkspace(CloudWorkspace workspace)
    {
        if (_workspaceRegistry == null)
            throw new InvalidOperationException("The account registry is not configured on this host.");

        CloudUser user = await CurrentUser() ?? throw new UnauthorizedAccessException("Sign-in is required.");

        return await _workspaceRegistry.UpdateAsync(workspace, user.Id);
    }

    /// <summary>
    /// Updates a workspace's profile fields on behalf of a trusted backend caller rather than a
    /// signed-in end-user - <see cref="UpdateWorkspace"/> requires <see cref="CurrentUser"/>, which
    /// a service-to-service request (e.g. CDM's ServiceKey-authenticated field sync) never carries.
    /// One of the workspace's active owners (the longest-standing) stands in as the audit actor: not a
    /// synthetic "system" id, because the caller's ServiceKey credential is itself the trust boundary
    /// this bypasses, and <see cref="ICloudLoginWorkspaceRegistry.UpdateAsync"/> only re-checks that
    /// the actor still owns (or manages) the workspace being updated - which its own owner trivially
    /// satisfies.
    /// </summary>
    public async Task<CloudWorkspace> UpdateWorkspaceAsService(CloudWorkspace workspace)
    {
        ICloudLoginWorkspaceRegistry registry = RequireWorkspaceRegistry();

        CloudWorkspaceMember owner = (await registry.GetMembersAsync(workspace.Id))
            .Where(member => member.IsOwner)
            .OrderBy(member => member.JoinedOn)
            .ThenBy(member => member.UserId)
            .FirstOrDefault()
            ?? throw new InvalidOperationException($"Workspace '{workspace.Id}' has no active owner.");

        return await registry.UpdateAsync(workspace, owner.UserId);
    }

    /// <summary>
    /// The signed-in user's own membership in each workspace they belong to (their roles, whether
    /// they own it, and its state), so the account UI can label each workspace without reading
    /// anyone else's membership.
    /// </summary>
    public async Task<List<CloudWorkspaceMember>> GetMyWorkspaceMemberships()
    {
        if (_workspaceRegistry == null)
            return [];

        CloudUser? user = await CurrentUser();

        if (user == null)
            return [];

        List<CloudWorkspaceMember> memberships = [];

        foreach (CloudWorkspace workspace in await _workspaceRegistry.GetWorkspacesForUserAsync(user.Id))
            if ((await _workspaceRegistry.GetMembersAsync(workspace.Id)).FirstOrDefault(member => member.UserId == user.Id) is { } membership)
                memberships.Add(membership);

        return memberships;
    }

    /// <summary>
    /// Creates a workspace on behalf of a trusted backend caller - the counterpart of a record that
    /// was born in another system (a CDM Business) rather than on the account page. There is no
    /// signed-in user to own it, so the caller names the owner: a workspace without one would be
    /// reachable from nobody's account. The owner's workspace allowance is enforced exactly as it
    /// is for a self-service creation.
    /// </summary>
    public async Task<CloudWorkspace> CreateWorkspaceAsService(string name, Guid ownerUserId)
    {
        if (_workspaceRegistry == null)
            throw new InvalidOperationException("The account registry is not configured on this host.");

        return await _workspaceRegistry.CreateAsync(name, ownerUserId);
    }

    public async Task DeleteWorkspace(Guid workspaceId)
    {
        if (_workspaceRegistry == null)
            throw new InvalidOperationException("The account registry is not configured on this host.");

        CloudUser user = await CurrentUser() ?? throw new UnauthorizedAccessException("Sign-in is required.");

        await _workspaceRegistry.DeleteAsync(workspaceId, user.Id);
    }

    public async Task<CloudWorkspaceMember> AddWorkspaceOwner(Guid workspaceId, Guid userId)
    {
        ICloudLoginWorkspaceRegistry registry = RequireWorkspaceRegistry();
        CloudUser user = await CurrentUser() ?? throw new UnauthorizedAccessException("Sign-in is required.");

        return await registry.AddOwnerAsync(workspaceId, userId, user.Id);
    }

    public async Task<CloudWorkspaceMember> RemoveWorkspaceOwner(Guid workspaceId, Guid userId)
    {
        ICloudLoginWorkspaceRegistry registry = RequireWorkspaceRegistry();
        CloudUser user = await CurrentUser() ?? throw new UnauthorizedAccessException("Sign-in is required.");

        return await registry.RemoveOwnerAsync(workspaceId, userId, user.Id);
    }

    public async Task RemoveWorkspaceMember(Guid workspaceId, Guid userId)
    {
        ICloudLoginWorkspaceRegistry registry = RequireWorkspaceRegistry();
        CloudUser user = await CurrentUser() ?? throw new UnauthorizedAccessException("Sign-in is required.");

        await registry.RemoveMemberAsync(workspaceId, userId, user.Id);
    }

    public async Task LeaveWorkspace(Guid workspaceId)
    {
        ICloudLoginWorkspaceRegistry registry = RequireWorkspaceRegistry();
        CloudUser user = await CurrentUser() ?? throw new UnauthorizedAccessException("Sign-in is required.");

        await registry.RemoveMemberAsync(workspaceId, user.Id, user.Id);
    }

    /// <summary>
    /// Makes a member an owner on behalf of a trusted backend caller. The backend names the user it acts
    /// for (<paramref name="callerUserId"/>), and the ownership rules apply to that user exactly as they
    /// do on the account page: only an active owner may grant ownership, and only to an active member.
    /// </summary>
    public Task<CloudWorkspaceMember> AddWorkspaceOwnerAsService(Guid workspaceId, Guid userId, Guid callerUserId)
        => RequireWorkspaceRegistry().AddOwnerAsync(workspaceId, userId, callerUserId);

    /// <summary>The service-channel counterpart of <see cref="RemoveWorkspaceOwner"/>; see <see cref="AddWorkspaceOwnerAsService"/>.</summary>
    public Task<CloudWorkspaceMember> RemoveWorkspaceOwnerAsService(Guid workspaceId, Guid userId, Guid callerUserId)
        => RequireWorkspaceRegistry().RemoveOwnerAsync(workspaceId, userId, callerUserId);

    public async Task<CloudWorkspace> ArchiveWorkspace(Guid workspaceId)
    {
        ICloudLoginWorkspaceRegistry registry = RequireWorkspaceRegistry();
        CloudUser user = await CurrentUser() ?? throw new UnauthorizedAccessException("Sign-in is required.");

        return await registry.ArchiveAsync(workspaceId, user.Id);
    }

    public async Task<CloudWorkspace> UnarchiveWorkspace(Guid workspaceId)
    {
        ICloudLoginWorkspaceRegistry registry = RequireWorkspaceRegistry();
        CloudUser user = await CurrentUser() ?? throw new UnauthorizedAccessException("Sign-in is required.");

        return await registry.UnarchiveAsync(workspaceId, user.Id);
    }

    /// <summary>
    /// Whether a workspace can be deleted now, for a trusted backend that has no signed-in owner to ask
    /// on behalf of. <see cref="CloudWorkspaceDeletionReport.OtherMemberCount"/> counts every member.
    /// Null when the workspace doesn't exist.
    /// </summary>
    public async Task<CloudWorkspaceDeletionReport?> GetWorkspaceDeletionReportAsService(Guid workspaceId)
    {
        ICloudLoginWorkspaceRegistry registry = RequireWorkspaceRegistry();
        CloudWorkspace? workspace = await registry.GetAsync(workspaceId);

        if (workspace == null)
            return null;

        IReadOnlyList<CloudWorkspaceMember> members = await registry.GetMembersAsync(workspaceId);
        WorkspaceConfiguration options = _configuration.Workspace ?? new WorkspaceConfiguration();

        return CloudWorkspaceArchivePolicy.Evaluate(workspace.Id, workspace.ArchivedOn, members.Count, DateTimeOffset.UtcNow, options.SingularLabel);
    }

    private ICloudLoginWorkspaceRegistry RequireWorkspaceRegistry()
        => _workspaceRegistry ?? throw new InvalidOperationException("The account registry is not configured on this host.");

    /// <summary>
    /// Everything the account UI renders for one workspace the caller belongs to: its profile,
    /// the caller's standing, and the members list. Returns null when the caller isn't a member,
    /// so a guessed identifier can't confirm a workspace exists. Commercial state (subscriptions,
    /// orders, payments) lives in the owning applications, never here.
    /// </summary>
    public async Task<CloudWorkspaceDetail?> GetWorkspaceDetail(Guid workspaceId)
    {
        if (_workspaceRegistry == null)
            return null;

        CloudUser? user = await CurrentUser();

        if (user == null)
            return null;

        CloudWorkspace? workspace = await _workspaceRegistry.GetAsync(workspaceId);

        if (workspace == null)
            return null;

        IReadOnlyList<CloudWorkspaceMember> members = await _workspaceRegistry.GetMembersAsync(workspaceId);
        CloudWorkspaceMember? membership = members.FirstOrDefault(member => member.UserId == user.Id);

        if (membership == null)
            return null;

        // Ownership lives on the membership: the registry reports IsOwner only for active owners.
        bool isActive = membership.State == CloudWorkspaceMembershipStates.Active;
        bool isOwner = membership.IsOwner;
        bool canManage = isOwner || (isActive && HasRole(membership, "Admin"));

        CloudWorkspaceDeletionReport? deletion = isOwner
            ? await _workspaceRegistry.GetDeletionReportAsync(workspaceId, user.Id)
            : null;

        return new CloudWorkspaceDetail
        {
            Workspace = workspace,
            CurrentUserId = user.Id,
            IsOwner = isOwner,
            CanManage = canManage,
            Roles = membership.Roles,
            Members = await DescribeMembersAsync(workspace, members),
            Deletion = deletion
        };
    }

    /// <summary>
    /// Names and pictures the members of a workspace for its members list. Only the display
    /// name, primary email, and avatar cross over; a host without a user store, or a membership
    /// whose user record is gone, still renders as a row rather than failing the whole workspace.
    /// </summary>
    private async Task<List<CloudWorkspaceMemberProfile>> DescribeMembersAsync(CloudWorkspace workspace, IReadOnlyList<CloudWorkspaceMember> members)
    {
        List<CloudWorkspaceMemberProfile> profiles = [];

        foreach (CloudWorkspaceMember member in members)
        {
            CloudUser? user = null;

            if (_cosmosMethods != null)
                try
                {
                    user = await _cosmosMethods.GetUserById(member.UserId);
                }
                catch (Exception) { }

            profiles.Add(new CloudWorkspaceMemberProfile
            {
                UserId = member.UserId,
                DisplayName = user?.DisplayName,
                EmailAddress = (user?.PrimaryEmailAddress ?? user?.EmailAddresses.FirstOrDefault())?.Input,
                ProfilePicture = user?.ProfilePicture,
                Roles = member.Roles,
                IsOwner = member.IsOwner,
                State = member.State,
                JoinedOn = member.JoinedOn
            });
        }

        // Owners first, then the longest-standing members.
        return [.. profiles.OrderByDescending(profile => profile.IsOwner).ThenBy(profile => profile.JoinedOn)];
    }

    public async Task<List<CloudWorkspaceMember>> GetWorkspaceMembers(Guid workspaceId)
    {
        if (_workspaceRegistry == null)
            return [];

        return [.. await _workspaceRegistry.GetMembersAsync(workspaceId)];
    }

    public async Task<CloudWorkspace?> GetWorkspaceById(Guid workspaceId)
    {
        if (_workspaceRegistry == null)
            return null;

        return await _workspaceRegistry.GetAsync(workspaceId);
    }

    public async Task<List<CloudWorkspace>> GetAllWorkspaces()
    {
        if (_workspaceRegistry == null)
            return [];

        return [.. await _workspaceRegistry.GetAllAsync()];
    }

    /// <summary>
    /// Throws unless the user owns the workspace or holds its Admin role. Every write that
    /// targets a workspace &mdash; invitations, profile updates, deletion &mdash; passes
    /// through here, so an identifier alone never grants access to someone else's workspace.
    /// </summary>
    private async Task RequireWorkspaceManagerAsync(Guid workspaceId, Guid userId)
    {
        if (_workspaceRegistry == null)
            throw new InvalidOperationException("The account registry is not configured on this host.");

        CloudWorkspace workspace = await _workspaceRegistry.GetAsync(workspaceId)
            ?? throw new KeyNotFoundException($"Workspace '{workspaceId}' was not found.");

        IReadOnlyList<CloudWorkspaceMember> members = await _workspaceRegistry.GetMembersAsync(workspace.Id);
        CloudWorkspaceMember? membership = members.FirstOrDefault(member => member.UserId == userId);

        if (membership is { IsOwner: true }
            || (membership is { State: CloudWorkspaceMembershipStates.Active } && HasRole(membership, "Admin")))
            return;

        throw new UnauthorizedAccessException("Only the workspace's owner or an admin member may do this.");
    }

    private static bool HasRole(CloudWorkspaceMember? member, string role)
        => member?.Roles.Contains(role, StringComparer.OrdinalIgnoreCase) ?? false;
}
