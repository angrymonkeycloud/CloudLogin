using AngryMonkey.CloudLogin.Interfaces;
using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Domain;

namespace AngryMonkey.CloudLogin.Server.Core.Application;

/// <summary>Workspace registry contract projected over the shared multi-owner core.</summary>
public sealed class CoreWorkspaceRegistryAdapter(
    WorkspaceAccessService service,
    IWorkspaceRepository workspaces,
    IWorkspaceAccessRepository access,
    IdentityNormalization normalization,
    CloudLoginWebConfiguration configuration,
    ICloudLoginEventPublisher? eventPublisher = null) : ICloudLoginWorkspaceRegistry
{
    private WorkspaceConfiguration Options => configuration.Workspace ?? new WorkspaceConfiguration();

    public async Task<CloudWorkspace> CreateAsync(
        string name, Guid ownerUserId, CancellationToken cancellationToken = default)
    {
        CloudWorkspaceQuota quota = await GetQuotaAsync(ownerUserId, cancellationToken);
        if (!quota.CanCreate)
            throw new CloudWorkspaceLimitReachedException(
                quota.RemainingOwned <= 0 ? CloudWorkspaceLimitKinds.Owned : CloudWorkspaceLimitKinds.Membership,
                quota.RemainingOwned <= 0 ? quota.MaxOwned : quota.MaxTotal,
                Options.SingularLabel, Options.PluralLabel);

        WorkspaceDocument workspace =
            await service.CreateWorkspaceAsync(ownerUserId, name, cancellationToken);
        return await ToLegacyAsync(workspace, cancellationToken);
    }

    public async Task<CloudWorkspace?> GetAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        WorkspaceDocument? workspace = await workspaces.GetAsync(workspaceId, cancellationToken);
        return workspace is null || workspace.State == WorkspaceStates.Deleted
            ? null
            : await ToLegacyAsync(workspace, cancellationToken);
    }

    public async Task<IReadOnlyList<CloudWorkspace>> GetWorkspacesForUserAsync(
        Guid userId, CancellationToken cancellationToken = default)
    {
        List<CloudWorkspace> result = [];
        foreach (WorkspaceAccessDocument membership in
                 await access.GetMembershipsForUserAsync(userId, cancellationToken))
        {
            if (!WorkspaceRolePolicy.IsActiveMember(membership) ||
                !Guid.TryParse(membership.WorkspaceId, out Guid workspaceId))
                continue;

            CloudWorkspace? workspace = await GetAsync(workspaceId, cancellationToken);
            if (workspace is not null)
                result.Add(workspace);
        }
        return result;
    }

    public async Task<IReadOnlyList<CloudWorkspace>> GetAllAsync(
        CancellationToken cancellationToken = default)
    {
        List<CloudWorkspace> result = [];
        foreach (WorkspaceDocument workspace in await workspaces.GetAllAsync(cancellationToken))
            if (workspace.State != WorkspaceStates.Deleted)
                result.Add(await ToLegacyAsync(workspace, cancellationToken));
        return result;
    }

    public async Task<IReadOnlyList<CloudWorkspaceMember>> GetMembersAsync(
        Guid workspaceId, CancellationToken cancellationToken = default) =>
        [.. (await access.GetAllForWorkspaceAsync(workspaceId, cancellationToken))
            .Where(item => item.Kind == WorkspaceAccessKinds.Membership)
            .Select(ToLegacy)];

    public async Task<CloudWorkspaceMember> AddMemberAsync(
        Guid workspaceId, Guid userId, IReadOnlyList<string>? roles = null,
        CancellationToken cancellationToken = default)
    {
        CloudWorkspaceQuota quota = await GetQuotaAsync(userId, cancellationToken);
        if (!quota.CanJoin)
            throw new CloudWorkspaceLimitReachedException(
                CloudWorkspaceLimitKinds.Membership, quota.MaxTotal,
                Options.SingularLabel, Options.PluralLabel);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        WorkspaceAccessDocument membership = new()
        {
            Id = WorkspaceAccessDocument.MembershipId(userId),
            WorkspaceId = workspaceId.ToString(),
            Kind = WorkspaceAccessKinds.Membership,
            State = WorkspaceAccessStates.Active,
            UserId = userId.ToString(),
            Roles = roles is { Count: > 0 } ? [.. roles] : [WorkspaceRoles.Member],
            CreatedOn = now,
            UpdatedOn = now
        };
        await access.CreateAsync(membership, cancellationToken);
        return ToLegacy(membership);
    }

    public async Task<CloudWorkspaceInvitation> InviteAsync(
        Guid workspaceId, string recipient, Guid invitedByUserId, DateTimeOffset expiresOn,
        IReadOnlyList<string>? roles = null, CancellationToken cancellationToken = default)
    {
        string recipientKey = recipient.Contains('@')
            ? IdentityNormalization.NormalizeEmail(recipient)
            : normalization.NormalizePhone(recipient);
        WorkspaceAccessDocument invitation = await service.InviteAsync(
            workspaceId, recipientKey, recipient.Trim(), roles ?? [], invitedByUserId, cancellationToken);

        return new CloudWorkspaceInvitation
        {
            Id = ParseInvitationId(invitation.Id),
            WorkspaceId = workspaceId,
            Recipient = invitation.RecipientDisplay ?? recipient,
            Roles = invitation.Roles,
            ExpiresOn = invitation.ExpiresOn ?? expiresOn,
            CreatedOn = invitation.CreatedOn,
            InvitedByUserId = invitedByUserId
        };
    }

    public async Task<CloudWorkspace> UpdateAsync(
        CloudWorkspace workspace, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        WorkspaceDocument current = await workspaces.GetAsync(workspace.Id, cancellationToken)
            ?? throw new KeyNotFoundException($"Workspace '{workspace.Id}' was not found.");
        current.Name = workspace.Name;
        current.LegalName = workspace.LegalName;
        current.AdditionalBillingInformation = workspace.AdditionalBillingInformation;
        current.BillingEmail = workspace.BillingEmail;
        current.BillingPhone = workspace.BillingPhone;
        current.Website = workspace.Website;
        current.TaxNumber = workspace.TaxNumber;
        current.BillingAddress = ToDocument(workspace.BillingAddress);
        WorkspaceDocument updated = await service.UpdateWorkspaceAsync(
            workspace.Id, current, callerUserId, cancellationToken);
        return await ToLegacyAsync(updated, cancellationToken);
    }

    public async Task<CloudWorkspaceQuota> GetQuotaAsync(
        Guid userId, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<CloudWorkspace> mine =
            await GetWorkspacesForUserAsync(userId, cancellationToken);
        IReadOnlyList<CloudWorkspaceMember> owned = [];
        int ownerCount = 0;
        foreach (CloudWorkspace workspace in mine)
        {
            owned = await GetMembersAsync(workspace.Id, cancellationToken);
            if (owned.Any(member => member.UserId == userId && member.IsOwner))
                ownerCount++;
        }

        return new CloudWorkspaceQuota
        {
            Owned = ownerCount,
            MaxOwned = Options.EffectiveMaxOwnedPerUser,
            Total = mine.Count,
            MaxTotal = Options.EffectiveMaxPerUser
        };
    }

    public async Task<CloudWorkspaceDeletionReport> GetDeletionReportAsync(
        Guid workspaceId, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        WorkspaceAccessDocument membership =
            await service.GetMembershipAsync(workspaceId, callerUserId, cancellationToken)
            ?? throw new UnauthorizedAccessException();
        if (!WorkspaceRolePolicy.IsActiveOwner(membership))
            throw new UnauthorizedAccessException("Only an owner may delete this workspace.");

        WorkspaceDocument workspace = await workspaces.GetAsync(workspaceId, cancellationToken)
            ?? throw new KeyNotFoundException($"Workspace '{workspaceId}' was not found.");
        IReadOnlyList<CloudWorkspaceMember> members =
            await GetMembersAsync(workspaceId, cancellationToken);
        return service.GetDeletionReport(workspace, members.Count(member => member.UserId != callerUserId));
    }

    public Task DeleteAsync(
        Guid workspaceId, Guid callerUserId, CancellationToken cancellationToken = default) =>
        service.DeleteWorkspaceAsync(workspaceId, callerUserId, cancellationToken);

    public Task<CloudWorkspace> ArchiveAsync(Guid workspaceId, Guid callerUserId, CancellationToken cancellationToken = default)
        => SetArchivedAsync(workspaceId, callerUserId, archive: true, cancellationToken);

    public Task<CloudWorkspace> UnarchiveAsync(Guid workspaceId, Guid callerUserId, CancellationToken cancellationToken = default)
        => SetArchivedAsync(workspaceId, callerUserId, archive: false, cancellationToken);

    private async Task<CloudWorkspace> SetArchivedAsync(Guid workspaceId, Guid callerUserId, bool archive, CancellationToken cancellationToken)
    {
        (WorkspaceDocument workspace, bool changed) =
            await service.SetArchivedAsync(workspaceId, archive, callerUserId, cancellationToken);

        if (changed && eventPublisher is not null)
            await eventPublisher.PublishAsync(CloudLoginEvent.Create(
                archive ? "Workspace.Archived" : "Workspace.Unarchived", "Workspace", workspaceId,
                archive ? "Archived" : "Unarchived",
                new { WorkspaceId = workspaceId, workspace.ArchivedOn, ChangedByUserId = callerUserId }),
                cancellationToken);

        return await ToLegacyAsync(workspace, cancellationToken);
    }

    public async Task<CloudWorkspaceMember> AddOwnerAsync(
        Guid workspaceId, Guid userId, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        WorkspaceAccessDocument? target = await service.GetMembershipAsync(workspaceId, userId, cancellationToken);
        bool wasOwner = target is not null && WorkspaceRolePolicy.IsActiveOwner(target);

        // The ownership cap is checked only for a real change by an allowed caller, so a refusal
        // the service raises anyway (not an owner, not an active member) is never reported as a limit.
        if (target is not null && !wasOwner && WorkspaceRolePolicy.IsActiveMember(target)
            && await service.GetMembershipAsync(workspaceId, callerUserId, cancellationToken) is { } caller
            && WorkspaceRolePolicy.CanManageOwners(caller))
        {
            CloudWorkspaceQuota quota = await GetQuotaAsync(userId, cancellationToken);
            if (quota.RemainingOwned <= 0)
                throw new CloudWorkspaceLimitReachedException(
                    CloudWorkspaceLimitKinds.Owned, quota.MaxOwned, Options.SingularLabel, Options.PluralLabel);
        }

        WorkspaceAccessDocument owner = await service.AddOwnerAsync(workspaceId, userId, callerUserId, cancellationToken);

        if (!wasOwner)
            await PublishAsync("Workspace.OwnerAdded", "OwnerAdded", workspaceId, userId, callerUserId, cancellationToken);

        return ToLegacy(owner);
    }

    public async Task<CloudWorkspaceMember> RemoveOwnerAsync(
        Guid workspaceId, Guid userId, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        WorkspaceAccessDocument? target = await service.GetMembershipAsync(workspaceId, userId, cancellationToken);
        bool wasOwner = target?.Roles.Contains(WorkspaceRoles.Owner, StringComparer.OrdinalIgnoreCase) == true;

        WorkspaceAccessDocument member = await service.RemoveOwnerAsync(workspaceId, userId, callerUserId, cancellationToken);

        if (wasOwner)
            await PublishAsync("Workspace.OwnerRemoved", "OwnerRemoved", workspaceId, userId, callerUserId, cancellationToken);

        return ToLegacy(member);
    }

    public async Task RemoveMemberAsync(
        Guid workspaceId, Guid userId, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        await service.RemoveMemberAsync(workspaceId, userId, callerUserId, cancellationToken);
        await PublishAsync("Workspace.MemberRemoved", "MemberRemoved", workspaceId, userId, callerUserId, cancellationToken);
    }

    private async Task PublishAsync(
        string eventType, string action, Guid workspaceId, Guid userId, Guid callerUserId, CancellationToken cancellationToken)
    {
        if (eventPublisher is null)
            return;

        await eventPublisher.PublishAsync(CloudLoginEvent.Create(
            eventType, "Workspace", workspaceId, action,
            new { WorkspaceId = workspaceId, UserId = userId, ChangedByUserId = callerUserId }),
            cancellationToken);
    }

    /// <summary>
    /// The workspace profile only. Owners are not projected onto it: they are members holding the
    /// Owner role in the <c>WorkspaceAccess</c> container, read through <see cref="GetMembersAsync"/>.
    /// </summary>
    private static Task<CloudWorkspace> ToLegacyAsync(
        WorkspaceDocument workspace, CancellationToken cancellationToken) => Task.FromResult(ToContract(workspace));

    private static CloudWorkspace ToContract(WorkspaceDocument workspace)
    {
        return new CloudWorkspace
        {
            Id = Guid.Parse(workspace.Id),
            Name = workspace.Name,
            CreatedOn = workspace.CreatedOn,
            UpdatedOn = workspace.UpdatedOn,
            ArchivedOn = workspace.ArchivedOn,
            ArchivedByUserId = Guid.TryParse(workspace.ArchivedByUserId, out Guid archivedBy) ? archivedBy : null,
            LegalName = workspace.LegalName,
            AdditionalBillingInformation = workspace.AdditionalBillingInformation,
            BillingEmail = workspace.BillingEmail,
            BillingPhone = workspace.BillingPhone,
            Website = workspace.Website,
            TaxNumber = workspace.TaxNumber,
            BillingAddress = ToContract(workspace.BillingAddress)
        };
    }

    private static CloudWorkspaceAddress ToContract(WorkspaceAddress? address) => new()
    {
        Line1 = address?.Line1,
        Line2 = address?.Line2,
        City = address?.City,
        State = address?.State,
        PostalCode = address?.PostalCode,
        Country = address?.Country
    };

    private static WorkspaceAddress ToDocument(CloudWorkspaceAddress? address) => new()
    {
        Line1 = address?.Line1,
        Line2 = address?.Line2,
        City = address?.City,
        State = address?.State,
        PostalCode = address?.PostalCode,
        Country = address?.Country
    };

    private static CloudWorkspaceMember ToLegacy(WorkspaceAccessDocument membership) => new()
    {
        WorkspaceId = Guid.Parse(membership.WorkspaceId),
        UserId = Guid.Parse(membership.UserId!),
        State = membership.State switch
        {
            WorkspaceAccessStates.Active => CloudWorkspaceMembershipStates.Active,
            WorkspaceAccessStates.Pending => CloudWorkspaceMembershipStates.Invited,
            WorkspaceAccessStates.Disabled => CloudWorkspaceMembershipStates.Suspended,
            _ => CloudWorkspaceMembershipStates.Removed
        },
        Roles = membership.Roles,
        IsOwner = WorkspaceRolePolicy.IsActiveOwner(membership),
        JoinedOn = membership.CreatedOn
    };

    private static Guid ParseInvitationId(string id) =>
        Guid.TryParse(id.Split('|').LastOrDefault(), out Guid value) ? value : Guid.Empty;
}
