using System.Collections.Concurrent;
using AngryMonkey.CloudLogin.Interfaces;

namespace AngryMonkey.CloudLogin.Server.Services;

public sealed class InMemoryCloudLoginAccountStore : ICloudLoginAccountStore
{
    private readonly ConcurrentDictionary<Guid, CloudWorkspace> _workspaces = new();
    private readonly ConcurrentDictionary<(Guid WorkspaceId, Guid UserId), CloudWorkspaceMember> _members = new();
    private readonly ConcurrentDictionary<Guid, CloudWorkspaceInvitation> _invitations = new();

    public Task<CloudWorkspace?> GetWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default) => Task.FromResult(_workspaces.TryGetValue(workspaceId, out CloudWorkspace? workspace) ? workspace : null);
    public Task SaveWorkspaceAsync(CloudWorkspace workspace, CancellationToken cancellationToken = default) { _workspaces[workspace.Id] = workspace; return Task.CompletedTask; }
    public Task<IReadOnlyList<CloudWorkspace>> GetWorkspacesForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        IEnumerable<Guid> workspaceIds = _members.Values.Where(member => member.UserId == userId).Select(member => member.WorkspaceId).Distinct();
        return Task.FromResult<IReadOnlyList<CloudWorkspace>>([.. workspaceIds.Select(id => _workspaces.TryGetValue(id, out CloudWorkspace? workspace) ? workspace : null).OfType<CloudWorkspace>()]);
    }
    public Task<IReadOnlyList<CloudWorkspace>> GetAllWorkspacesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<CloudWorkspace>>([.. _workspaces.Values]);
    public Task<IReadOnlyList<CloudWorkspaceMember>> GetMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<CloudWorkspaceMember>>([.. _members.Values.Where(member => member.WorkspaceId == workspaceId)]);
    public Task SaveMemberAsync(CloudWorkspaceMember member, CancellationToken cancellationToken = default) { _members[(member.WorkspaceId, member.UserId)] = member; return Task.CompletedTask; }
    public Task SaveInvitationAsync(CloudWorkspaceInvitation invitation, CancellationToken cancellationToken = default) { _invitations[invitation.Id] = invitation; return Task.CompletedTask; }
    public Task<IReadOnlyList<CloudWorkspaceInvitation>> GetInvitationsAsync(Guid workspaceId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<CloudWorkspaceInvitation>>([.. _invitations.Values.Where(invitation => invitation.WorkspaceId == workspaceId)]);

    public Task DeleteWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default) { _workspaces.TryRemove(workspaceId, out _); return Task.CompletedTask; }
    public Task DeleteMemberAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken = default) { _members.TryRemove((workspaceId, userId), out _); return Task.CompletedTask; }
    public Task DeleteInvitationAsync(Guid invitationId, CancellationToken cancellationToken = default) { _invitations.TryRemove(invitationId, out _); return Task.CompletedTask; }
}

public sealed class WorkspaceRegistry(
    ICloudLoginAccountStore store,
    ICloudLoginEventPublisher? eventPublisher = null,
    CloudLoginWebConfiguration? configuration = null,
    TimeProvider? timeProvider = null) : ICloudLoginWorkspaceRegistry
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private WorkspaceConfiguration Options => configuration?.Workspace ?? new WorkspaceConfiguration();
    private string SingularLabel => Options.SingularLabel.ToLowerInvariant();
    private string PluralLabel => Options.PluralLabel.ToLowerInvariant();

    public async Task<CloudWorkspace> CreateAsync(string name, Guid ownerUserId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        CloudWorkspaceQuota quota = await GetQuotaAsync(ownerUserId, cancellationToken);

        if (quota.RemainingOwned <= 0)
            throw new CloudWorkspaceLimitReachedException(CloudWorkspaceLimitKinds.Owned, quota.MaxOwned, SingularLabel, PluralLabel);

        if (quota.RemainingTotal <= 0)
            throw new CloudWorkspaceLimitReachedException(CloudWorkspaceLimitKinds.Membership, quota.MaxTotal, SingularLabel, PluralLabel);

        CloudWorkspace workspace = new() { Name = name.Trim() };
        CloudWorkspaceMember owner = new() { WorkspaceId = workspace.Id, UserId = ownerUserId, IsOwner = true, Roles = ["Owner"] };
        await store.SaveWorkspaceAsync(workspace, cancellationToken);
        await store.SaveMemberAsync(owner, cancellationToken);
        if (eventPublisher != null)
            await eventPublisher.PublishAsync(CloudLoginEvent.Create(
                "Workspace.Created",
                "Workspace",
                workspace.Id,
                "Created",
                new { workspace.Id, CreatedByUserId = ownerUserId }),
                cancellationToken);
        return workspace;
    }

    public Task<CloudWorkspace?> GetAsync(Guid workspaceId, CancellationToken cancellationToken = default) => store.GetWorkspaceAsync(workspaceId, cancellationToken);
    public Task<IReadOnlyList<CloudWorkspace>> GetWorkspacesForUserAsync(Guid userId, CancellationToken cancellationToken = default) => store.GetWorkspacesForUserAsync(userId, cancellationToken);
    public Task<IReadOnlyList<CloudWorkspace>> GetAllAsync(CancellationToken cancellationToken = default) => store.GetAllWorkspacesAsync(cancellationToken);
    /// <summary>
    /// The workspace's members, with <see cref="CloudWorkspaceMember.IsOwner"/> true exactly for active
    /// owners: a member holding the Owner role (or flag) while invited or suspended isn't reported as one.
    /// </summary>
    public async Task<IReadOnlyList<CloudWorkspaceMember>> GetMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default)
        => [.. (await store.GetMembersAsync(workspaceId, cancellationToken)).Select(Normalize)];

    public async Task<CloudWorkspaceQuota> GetQuotaAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<CloudWorkspace> workspaces = await store.GetWorkspacesForUserAsync(userId, cancellationToken);
        WorkspaceConfiguration options = Options;

        // Owned counts every workspace the user is an active owner of, whoever created it.
        int owned = 0;

        foreach (CloudWorkspace workspace in workspaces)
            if ((await store.GetMembersAsync(workspace.Id, cancellationToken)).Any(member => member.UserId == userId && IsActiveOwner(member)))
                owned++;

        return new CloudWorkspaceQuota
        {
            Owned = owned,
            MaxOwned = options.EffectiveMaxOwnedPerUser,
            Total = workspaces.Count,
            MaxTotal = options.EffectiveMaxPerUser
        };
    }

    public async Task<CloudWorkspaceMember> AddMemberAsync(Guid workspaceId, Guid userId, IReadOnlyList<string>? roles = null, CancellationToken cancellationToken = default)
    {
        _ = await store.GetWorkspaceAsync(workspaceId, cancellationToken) ?? throw new KeyNotFoundException($"Workspace '{workspaceId}' was not found.");

        // Joining counts against the member's own membership cap. An existing member being
        // re-saved with new roles isn't a new membership, so it never trips the cap.
        IReadOnlyList<CloudWorkspaceMember> existingMembers = await store.GetMembersAsync(workspaceId, cancellationToken);
        CloudWorkspaceMember? existing = existingMembers.FirstOrDefault(member => member.UserId == userId);
        IReadOnlyList<string> newRoles = roles ?? [];
        bool grantsOwner = newRoles.Contains(OwnerRole, StringComparer.OrdinalIgnoreCase);
        CloudWorkspaceQuota? quota = null;

        if (existing == null)
        {
            quota = await GetQuotaAsync(userId, cancellationToken);

            if (!quota.CanJoin)
                throw new CloudWorkspaceLimitReachedException(CloudWorkspaceLimitKinds.Membership, quota.MaxTotal, SingularLabel, PluralLabel);
        }

        // Re-saving roles goes through the same ownership rules as the explicit owner calls: a new
        // owner counts against their ownership cap, and the last active owner can't be demoted.
        if (grantsOwner && (existing == null || !IsActiveOwner(existing)))
        {
            quota ??= await GetQuotaAsync(userId, cancellationToken);

            if (quota.RemainingOwned <= 0)
                throw new CloudWorkspaceLimitReachedException(CloudWorkspaceLimitKinds.Owned, quota.MaxOwned, SingularLabel, PluralLabel);
        }

        if (existing != null && IsActiveOwner(existing) && !grantsOwner)
            EnsureAnotherActiveOwner(existingMembers, userId);

        CloudWorkspaceMember member = new() { WorkspaceId = workspaceId, UserId = userId, Roles = newRoles, IsOwner = grantsOwner, JoinedOn = existing?.JoinedOn ?? DateTimeOffset.UtcNow };
        await store.SaveMemberAsync(member, cancellationToken);
        if (eventPublisher != null)
            await eventPublisher.PublishAsync(CloudLoginEvent.Create(
                "Workspace.MembershipUpdated",
                "Workspace",
                workspaceId,
                "MembershipUpdated",
                new { member.WorkspaceId, member.UserId, member.State }),
                cancellationToken);
        return member;
    }

    public async Task<CloudWorkspaceInvitation> InviteAsync(Guid workspaceId, string recipient, Guid invitedByUserId, DateTimeOffset expiresOn, IReadOnlyList<string>? roles = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recipient);
        if (expiresOn <= DateTimeOffset.UtcNow)
            throw new ArgumentOutOfRangeException(nameof(expiresOn));
        _ = await store.GetWorkspaceAsync(workspaceId, cancellationToken) ?? throw new KeyNotFoundException($"Workspace '{workspaceId}' was not found.");
        CloudWorkspaceInvitation invitation = new() { WorkspaceId = workspaceId, Recipient = recipient.Trim(), InvitedByUserId = invitedByUserId, ExpiresOn = expiresOn, Roles = roles ?? [] };
        await store.SaveInvitationAsync(invitation, cancellationToken);
        if (eventPublisher != null)
            await eventPublisher.PublishAsync(CloudLoginEvent.Create(
                "Workspace.InvitationCreated",
                "Workspace",
                workspaceId,
                "InvitationCreated",
                new { invitation.Id, invitation.WorkspaceId }),
                cancellationToken);
        return invitation;
    }

    public async Task<CloudWorkspace> UpdateAsync(CloudWorkspace workspace, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        CloudWorkspace existing = await store.GetWorkspaceAsync(workspace.Id, cancellationToken)
            ?? throw new KeyNotFoundException($"Workspace '{workspace.Id}' was not found.");

        if (!await CanManageAsync(existing, callerUserId, cancellationToken))
            throw new UnauthorizedAccessException("Only the workspace's owner or an admin member may update its profile.");

        ArgumentException.ThrowIfNullOrWhiteSpace(workspace.Name);
        existing.Name = workspace.Name.Trim();
        existing.LegalName = Clean(workspace.LegalName);
        existing.AdditionalBillingInformation = Clean(workspace.AdditionalBillingInformation);
        existing.BillingEmail = Clean(workspace.BillingEmail);
        existing.BillingPhone = Clean(workspace.BillingPhone);
        existing.Website = Clean(workspace.Website);
        existing.TaxNumber = Clean(workspace.TaxNumber);
        existing.BillingAddress = new CloudWorkspaceAddress
        {
            Line1 = Clean(workspace.BillingAddress?.Line1),
            Line2 = Clean(workspace.BillingAddress?.Line2),
            City = Clean(workspace.BillingAddress?.City),
            State = Clean(workspace.BillingAddress?.State),
            PostalCode = Clean(workspace.BillingAddress?.PostalCode),
            Country = Clean(workspace.BillingAddress?.Country)
        };
        existing.UpdatedOn = DateTimeOffset.UtcNow;

        await store.SaveWorkspaceAsync(existing, cancellationToken);
        if (eventPublisher != null)
            await eventPublisher.PublishAsync(CloudLoginEvent.Create(
                "Workspace.Updated",
                "Workspace",
                existing.Id,
                "Updated",
                new { existing.Id, UpdatedByUserId = callerUserId }),
                cancellationToken);
        return existing;
    }

    public async Task<CloudWorkspaceDeletionReport> GetDeletionReportAsync(Guid workspaceId, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        CloudWorkspace workspace = await store.GetWorkspaceAsync(workspaceId, cancellationToken)
            ?? throw new KeyNotFoundException($"Workspace '{workspaceId}' was not found.");

        if (!await IsOwnerAsync(workspace, callerUserId, cancellationToken))
            throw new UnauthorizedAccessException("Only the workspace's owner may delete it.");

        // Workspaces are archived, not deleted: deletion opens only after the archive has aged.
        IReadOnlyList<CloudWorkspaceMember> members = await store.GetMembersAsync(workspaceId, cancellationToken);

        return CloudWorkspaceArchivePolicy.Evaluate(workspaceId, workspace.ArchivedOn,
            members.Count(member => member.UserId != callerUserId), _clock.GetUtcNow(), SingularLabel);
    }

    public async Task<CloudWorkspace> ArchiveAsync(Guid workspaceId, Guid callerUserId, CancellationToken cancellationToken = default)
        => await SetArchivedAsync(workspaceId, callerUserId, archive: true, cancellationToken);

    public async Task<CloudWorkspace> UnarchiveAsync(Guid workspaceId, Guid callerUserId, CancellationToken cancellationToken = default)
        => await SetArchivedAsync(workspaceId, callerUserId, archive: false, cancellationToken);

    private async Task<CloudWorkspace> SetArchivedAsync(Guid workspaceId, Guid callerUserId, bool archive, CancellationToken cancellationToken)
    {
        CloudWorkspace workspace = await store.GetWorkspaceAsync(workspaceId, cancellationToken)
            ?? throw new KeyNotFoundException($"Workspace '{workspaceId}' was not found.");

        if (!await IsOwnerAsync(workspace, callerUserId, cancellationToken))
            throw new UnauthorizedAccessException($"Only an owner can {(archive ? "archive" : "restore")} the {SingularLabel}.");

        if ((workspace.ArchivedOn != null) == archive)
            return workspace;

        DateTimeOffset now = _clock.GetUtcNow();
        workspace.ArchivedOn = archive ? now : null;
        workspace.ArchivedByUserId = archive ? callerUserId : null;
        workspace.UpdatedOn = now;
        await store.SaveWorkspaceAsync(workspace, cancellationToken);

        if (eventPublisher != null)
            await eventPublisher.PublishAsync(CloudLoginEvent.Create(
                archive ? "Workspace.Archived" : "Workspace.Unarchived",
                "Workspace",
                workspaceId,
                archive ? "Archived" : "Unarchived",
                new { WorkspaceId = workspaceId, workspace.ArchivedOn, ChangedByUserId = callerUserId }),
                cancellationToken);

        return workspace;
    }

    public async Task DeleteAsync(Guid workspaceId, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        CloudWorkspaceDeletionReport report = await GetDeletionReportAsync(workspaceId, callerUserId, cancellationToken);

        if (!report.CanDelete)
            throw new CloudWorkspaceDeletionBlockedException(report, SingularLabel);

        // Clear the workspace's own records before the workspace itself: a store that fails
        // midway leaves a workspace the owner can retry, rather than orphaned members no one
        // can reach.
        foreach (CloudWorkspaceInvitation invitation in await store.GetInvitationsAsync(workspaceId, cancellationToken))
            await store.DeleteInvitationAsync(invitation.Id, cancellationToken);

        foreach (CloudWorkspaceMember member in await store.GetMembersAsync(workspaceId, cancellationToken))
            await store.DeleteMemberAsync(workspaceId, member.UserId, cancellationToken);

        await store.DeleteWorkspaceAsync(workspaceId, cancellationToken);

        if (eventPublisher != null)
            await eventPublisher.PublishAsync(CloudLoginEvent.Create(
                "Workspace.Deleted",
                "Workspace",
                workspaceId,
                "Deleted",
                new { Id = workspaceId, DeletedByUserId = callerUserId }),
                cancellationToken);
    }

    public async Task<CloudWorkspaceMember> AddOwnerAsync(Guid workspaceId, Guid userId, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        CloudWorkspace workspace = await store.GetWorkspaceAsync(workspaceId, cancellationToken)
            ?? throw new KeyNotFoundException($"Workspace '{workspaceId}' was not found.");

        if (!await IsOwnerAsync(workspace, callerUserId, cancellationToken))
            throw new UnauthorizedAccessException($"Only an owner of the {SingularLabel} can make another member an owner.");

        IReadOnlyList<CloudWorkspaceMember> members = await store.GetMembersAsync(workspaceId, cancellationToken);
        CloudWorkspaceMember target = members.FirstOrDefault(member => member.UserId == userId)
            ?? throw new CloudWorkspaceOwnershipException(CloudWorkspaceOwnershipFailures.NotMember);

        if (IsActiveOwner(target))
            return Normalize(target);

        if (target.State != CloudWorkspaceMembershipStates.Active)
            throw new CloudWorkspaceOwnershipException(CloudWorkspaceOwnershipFailures.NotActiveMember);

        CloudWorkspaceQuota quota = await GetQuotaAsync(userId, cancellationToken);

        if (quota.RemainingOwned <= 0)
            throw new CloudWorkspaceLimitReachedException(CloudWorkspaceLimitKinds.Owned, quota.MaxOwned, SingularLabel, PluralLabel);

        CloudWorkspaceMember owner = Copy(target, isOwner: true,
            roles: [OwnerRole, .. target.Roles.Where(role => !role.Equals(OwnerRole, StringComparison.OrdinalIgnoreCase))]);

        await store.SaveMemberAsync(owner, cancellationToken);
        await PublishOwnershipAsync("Workspace.OwnerAdded", "OwnerAdded", workspaceId, userId, callerUserId, cancellationToken);

        return owner;
    }

    public async Task<CloudWorkspaceMember> RemoveOwnerAsync(Guid workspaceId, Guid userId, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        CloudWorkspace workspace = await store.GetWorkspaceAsync(workspaceId, cancellationToken)
            ?? throw new KeyNotFoundException($"Workspace '{workspaceId}' was not found.");

        if (!await IsOwnerAsync(workspace, callerUserId, cancellationToken))
            throw new UnauthorizedAccessException($"Only an owner of the {SingularLabel} can remove an owner.");

        IReadOnlyList<CloudWorkspaceMember> members = await store.GetMembersAsync(workspaceId, cancellationToken);
        CloudWorkspaceMember target = members.FirstOrDefault(member => member.UserId == userId)
            ?? throw new CloudWorkspaceOwnershipException(CloudWorkspaceOwnershipFailures.NotMember);

        if (!HoldsOwner(target))
            return Normalize(target);

        if (IsActiveOwner(target))
            EnsureAnotherActiveOwner(members, userId);

        List<string> roles = [.. target.Roles.Where(role => !role.Equals(OwnerRole, StringComparison.OrdinalIgnoreCase))];

        if (!roles.Contains(AdminRole, StringComparer.OrdinalIgnoreCase))
            roles.Insert(0, AdminRole);

        CloudWorkspaceMember member = Copy(target, isOwner: false, roles: roles);

        await store.SaveMemberAsync(member, cancellationToken);
        await PublishOwnershipAsync("Workspace.OwnerRemoved", "OwnerRemoved", workspaceId, userId, callerUserId, cancellationToken);

        return member;
    }

    public async Task RemoveMemberAsync(Guid workspaceId, Guid userId, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        CloudWorkspace workspace = await store.GetWorkspaceAsync(workspaceId, cancellationToken)
            ?? throw new KeyNotFoundException($"Workspace '{workspaceId}' was not found.");

        IReadOnlyList<CloudWorkspaceMember> members = await store.GetMembersAsync(workspaceId, cancellationToken);
        CloudWorkspaceMember target = members.FirstOrDefault(member => member.UserId == userId)
            ?? throw new CloudWorkspaceOwnershipException(CloudWorkspaceOwnershipFailures.NotMember);

        bool leavingSelf = userId == callerUserId;

        // Anyone may leave; removing someone else takes an owner, or an admin when the target isn't an owner.
        if (!leavingSelf && !(HoldsOwner(target)
                ? await IsOwnerAsync(workspace, callerUserId, cancellationToken)
                : await CanManageAsync(workspace, callerUserId, cancellationToken)))
            throw new UnauthorizedAccessException($"Not allowed to remove this member from the {SingularLabel}.");

        if (IsActiveOwner(target))
            EnsureAnotherActiveOwner(members, userId);

        await store.DeleteMemberAsync(workspaceId, userId, cancellationToken);
        await PublishOwnershipAsync("Workspace.MemberRemoved", "MemberRemoved", workspaceId, userId, callerUserId, cancellationToken);
    }

    private const string OwnerRole = "Owner";
    private const string AdminRole = "Admin";

    private static bool HoldsOwner(CloudWorkspaceMember member)
        => member.IsOwner || member.Roles.Contains(OwnerRole, StringComparer.OrdinalIgnoreCase);

    private static bool IsActiveOwner(CloudWorkspaceMember member)
        => member.State == CloudWorkspaceMembershipStates.Active && HoldsOwner(member);

    private static bool IsActiveMember(CloudWorkspaceMember member)
        => member.State == CloudWorkspaceMembershipStates.Active;

    /// <summary>Refuses a change that would leave no active owner besides <paramref name="userId"/>.</summary>
    private void EnsureAnotherActiveOwner(IEnumerable<CloudWorkspaceMember> members, Guid userId)
    {
        if (!members.Any(member => member.UserId != userId && IsActiveOwner(member)))
            throw new CloudWorkspaceOwnershipException(CloudWorkspaceOwnershipFailures.LastActiveOwner,
                $"A {SingularLabel} must keep at least one other active owner.");
    }

    private static CloudWorkspaceMember Normalize(CloudWorkspaceMember member)
    {
        bool isOwner = IsActiveOwner(member);

        if (member.IsOwner == isOwner && (!isOwner || member.Roles.Contains(OwnerRole, StringComparer.OrdinalIgnoreCase)))
            return member;

        return Copy(member, isOwner, isOwner && !member.Roles.Contains(OwnerRole, StringComparer.OrdinalIgnoreCase)
            ? [OwnerRole, .. member.Roles]
            : member.Roles);
    }

    private static CloudWorkspaceMember Copy(CloudWorkspaceMember member, bool isOwner, IReadOnlyList<string> roles) => new()
    {
        WorkspaceId = member.WorkspaceId,
        UserId = member.UserId,
        State = member.State,
        Roles = roles,
        Permissions = member.Permissions,
        IsOwner = isOwner,
        JoinedOn = member.JoinedOn
    };

    private async Task PublishOwnershipAsync(string eventType, string action, Guid workspaceId, Guid userId, Guid callerUserId, CancellationToken cancellationToken)
    {
        if (eventPublisher != null)
            await eventPublisher.PublishAsync(CloudLoginEvent.Create(
                eventType,
                "Workspace",
                workspaceId,
                action,
                new { WorkspaceId = workspaceId, UserId = userId, ChangedByUserId = callerUserId }),
                cancellationToken);
    }

    /// <summary>The caller is an active owner. Ownership lives on the membership.</summary>
    private async Task<bool> IsOwnerAsync(CloudWorkspace workspace, Guid callerUserId, CancellationToken cancellationToken)
    {
        IReadOnlyList<CloudWorkspaceMember> members = await store.GetMembersAsync(workspace.Id, cancellationToken);
        CloudWorkspaceMember? caller = members.FirstOrDefault(member => member.UserId == callerUserId);

        return caller != null && IsActiveOwner(caller);
    }

    private async Task<bool> CanManageAsync(CloudWorkspace workspace, Guid callerUserId, CancellationToken cancellationToken)
    {
        if (await IsOwnerAsync(workspace, callerUserId, cancellationToken))
            return true;

        IReadOnlyList<CloudWorkspaceMember> members = await store.GetMembersAsync(workspace.Id, cancellationToken);
        CloudWorkspaceMember? caller = members.FirstOrDefault(member => member.UserId == callerUserId);

        return caller != null && IsActiveMember(caller) && caller.Roles.Contains(AdminRole, StringComparer.OrdinalIgnoreCase);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
