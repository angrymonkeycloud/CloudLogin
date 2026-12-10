using System.ComponentModel;
using System.Globalization;
using AngryMonkey.CloudLogin.Connectors;
using AngryMonkey.CloudLogin.Interfaces;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AngryMonkey.CloudLogin.Mcp;

/// <summary>
/// The person's own account: who they are, their profile, and the AI apps they connected. Every call goes through
/// <see cref="ICloudLogin"/> as the person, the way the account page does.
/// </summary>
[McpServerToolType]
public sealed class AccountTools(ICloudLogin cloudLogin, McpCallerAccessor callers, IConnectionStore connections)
{
    [McpServerTool(Name = "get_account", ReadOnly = true, Title = "Who am I"), Description("The person who connected this app: their name, username, email addresses and phone numbers, country and language, and what they let this app do (read, or read and change).")]
    public async Task<object> GetAccount(CancellationToken cancellationToken = default)
    {
        McpCaller caller = callers.Required;
        CloudUser user = await Me();

        return new
        {
            user.Id,
            user.FirstName,
            user.LastName,
            user.DisplayName,
            user.Username,
            user.DateOfBirth,
            user.Country,
            user.Locale,
            user.CreatedOn,
            EmailAddresses = user.EmailAddresses.Select(email => new { Address = email.Input, email.IsPrimary }),
            PhoneNumbers = user.PhoneNumbers.Select(phone => new { Number = phone.Input, phone.IsPrimary }),
            Connection = new { App = caller.AppName, Access = caller.CanWrite ? "read and change" : "read only" }
        };
    }

    [McpServerTool(Name = "update_profile", Destructive = false, Idempotent = true, Title = "Update my profile"), Description("Changes the person's profile. Only the fields given change; leave a field out to keep it. Date of birth is YYYY-MM-DD; country is a two-letter code such as LB; locale is a language tag such as en-US.")]
    public async Task<object> UpdateProfile(
        [Description("First name.")] string? firstName = null,
        [Description("Last name.")] string? lastName = null,
        [Description("Username.")] string? username = null,
        [Description("Date of birth, YYYY-MM-DD.")] string? dateOfBirth = null,
        [Description("Country, two letters.")] string? country = null,
        [Description("Language, such as en-US.")] string? locale = null,
        CancellationToken cancellationToken = default)
    {
        _ = callers.Writer;

        // The stored record, as the account page's own update reads it: the signed-in copy carries display-ready values
        // (a profile picture's public address) that must not be written back.
        CloudUser user = await cloudLogin.GetUserById((await Me()).Id)
            ?? throw new McpException("unauthorized: The account this connection belongs to cannot sign in.");

        // Only the profile fields the account page itself edits; everything else stays server-managed.
        if (firstName is not null) user.FirstName = Text(firstName);
        if (lastName is not null) user.LastName = Text(lastName);
        if (username is not null) user.Username = Text(username);
        if (country is not null) user.Country = Text(country)?.ToUpperInvariant();
        if (locale is not null) user.Locale = Text(locale);

        if (dateOfBirth is not null)
            user.DateOfBirth = string.IsNullOrWhiteSpace(dateOfBirth)
                ? null
                : DateOnly.TryParseExact(dateOfBirth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly born)
                    ? born
                    : throw new McpException("invalid: Give the date of birth as YYYY-MM-DD.");

        await Run.Safely(() => cloudLogin.UpdateUser(user));

        return new { user.FirstName, user.LastName, user.DisplayName, user.Username, user.DateOfBirth, user.Country, user.Locale };
    }

    [McpServerTool(Name = "list_connected_apps", ReadOnly = true, Title = "My connected AI apps"), Description("The AI apps connected to the person's account, what each may do, and when it was last used.")]
    public async Task<object> ListConnectedApps(CancellationToken cancellationToken = default)
    {
        McpCaller caller = callers.Required;

        return (await connections.ListAsync(caller.UserId, cancellationToken))
            .Where(connection => !connection.IsRevoked)
            .OrderByDescending(connection => connection.CreatedOn)
            .Select(connection => new
            {
                connection.Id,
                App = connection.ClientName,
                Access = connection.CanWrite ? "read and change" : "read only",
                connection.CreatedOn,
                connection.LastUsedOn,
                IsThisApp = connection.Id == caller.ConnectionId
            });
    }

    [McpServerTool(Name = "disconnect_app", Destructive = true, Title = "Disconnect an AI app"), Description("Ends one of the person's AI app connections, by its id from list_connected_apps. The app can no longer act for them until they connect it again. Confirm with the person first.")]
    public async Task<object> DisconnectApp([Description("The connection id from list_connected_apps.")] string connectionId, CancellationToken cancellationToken = default)
    {
        McpCaller caller = callers.Writer;

        return await connections.RevokeAsync(caller.UserId, connectionId, cancellationToken)
            ? new { Disconnected = connectionId }
            : throw new McpException("not_found: There is no such connection. list_connected_apps gives the person's connections.");
    }

    private async Task<CloudUser> Me() =>
        await cloudLogin.CurrentUser() ?? throw new McpException("unauthorized: The account this connection belongs to cannot sign in.");

    private static string? Text(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// The person's workspaces: what they belong to, the people in each, and - as their role allows - the workspace's details, its
/// members and owners, invitations, archiving and deletion. Each call is the account page's own, so a member can read, an admin
/// can also manage members and details, and only an owner can manage owners, archive, restore and delete.
/// </summary>
[McpServerToolType]
public sealed class WorkspaceTools(ICloudLogin cloudLogin, McpCallerAccessor callers)
{
    [McpServerTool(Name = "list_workspaces", ReadOnly = true, Title = "My workspaces"), Description("The workspaces the person belongs to, with their roles in each (Owner, Admin, Member), whether they are an owner, and whether the workspace is archived. Also how many more workspaces they may own or join.")]
    public async Task<object> ListWorkspaces(CancellationToken cancellationToken = default)
    {
        _ = callers.Required;

        List<CloudWorkspace> workspaces = await Run.Safely(cloudLogin.GetMyWorkspaces);
        Dictionary<Guid, CloudWorkspaceMember> memberships = (await Run.Safely(cloudLogin.GetMyWorkspaceMemberships))
            .GroupBy(member => member.WorkspaceId)
            .ToDictionary(group => group.Key, group => group.First());
        CloudWorkspaceQuota quota = await Run.Safely(cloudLogin.GetMyWorkspaceQuota);

        return new
        {
            Workspaces = workspaces.Select(workspace => new
            {
                workspace.Id,
                workspace.Name,
                IsOwner = memberships.GetValueOrDefault(workspace.Id)?.IsOwner ?? false,
                Roles = memberships.GetValueOrDefault(workspace.Id)?.Roles ?? [],
                IsArchived = workspace.ArchivedOn is not null,
                workspace.ArchivedOn,
                workspace.CreatedOn
            }),
            Quota = new { quota.Owned, quota.MaxOwned, quota.Total, quota.MaxTotal }
        };
    }

    [McpServerTool(Name = "get_workspace", ReadOnly = true, Title = "A workspace"), Description("One workspace the person belongs to: its details (legal name, billing email, phone, address, website, tax number), the person's own roles and what they may do, every member with their roles and whether they are an owner, and - for owners - whether it can be deleted yet.")]
    public async Task<object> GetWorkspace([Description("The workspace id from list_workspaces.")] string workspaceId, CancellationToken cancellationToken = default)
    {
        _ = callers.Required;
        CloudWorkspaceDetail detail = await Detail(workspaceId);

        return new
        {
            detail.Workspace,
            You = new
            {
                detail.CurrentUserId,
                detail.Roles,
                detail.IsOwner,
                CanManageMembersAndDetails = detail.CanManage,
                CanManageOwnersArchiveAndDelete = detail.IsOwner
            },
            Members = detail.Members.Select(member => new
            {
                member.UserId,
                member.DisplayName,
                member.EmailAddress,
                member.Roles,
                member.IsOwner,
                member.State,
                member.JoinedOn
            }),
            Deletion = detail.Deletion is { } deletion
                ? new { deletion.CanDelete, deletion.ArchivedOn, deletion.DeletableOn, deletion.Reasons }
                : null
        };
    }

    [McpServerTool(Name = "create_workspace", Title = "Create a workspace"), Description("Creates a workspace with the person as its owner. Refused once they own as many as they may (list_workspaces shows the quota).")]
    public async Task<object> CreateWorkspace([Description("The workspace's name.")] string name, CancellationToken cancellationToken = default)
    {
        _ = callers.Writer;

        if (string.IsNullOrWhiteSpace(name))
            throw new McpException("invalid: Give the workspace a name.");

        CloudWorkspace workspace = await Run.Safely(() => cloudLogin.CreateWorkspace(name.Trim()));
        return new { workspace.Id, workspace.Name, workspace.CreatedOn };
    }

    [McpServerTool(Name = "update_workspace", Idempotent = true, Title = "Update a workspace's details"), Description("Changes a workspace's name and billing details. Owners and admins only. Only the fields given change; give an empty string to clear one.")]
    public async Task<object> UpdateWorkspace(
        [Description("The workspace id.")] string workspaceId,
        [Description("Name.")] string? name = null,
        [Description("Legal (registered) name.")] string? legalName = null,
        [Description("Billing email address.")] string? billingEmail = null,
        [Description("Billing phone number.")] string? billingPhone = null,
        [Description("Website address.")] string? website = null,
        [Description("Tax or VAT number.")] string? taxNumber = null,
        [Description("Anything else that should appear on invoices.")] string? additionalBillingInformation = null,
        [Description("Billing address, first line.")] string? addressLine1 = null,
        [Description("Billing address, second line.")] string? addressLine2 = null,
        [Description("City.")] string? city = null,
        [Description("State or region.")] string? state = null,
        [Description("Postal code.")] string? postalCode = null,
        [Description("Country, two letters.")] string? country = null,
        CancellationToken cancellationToken = default)
    {
        _ = callers.Writer;

        // A copy: what the registry handed back may be the record it holds, and a refused update must leave that untouched.
        CloudWorkspace workspace = Copy((await Detail(workspaceId)).Workspace);

        if (name is not null)
            workspace.Name = string.IsNullOrWhiteSpace(name) ? throw new McpException("invalid: A workspace needs a name.") : name.Trim();

        Set(legalName, value => workspace.LegalName = value);
        Set(billingEmail, value => workspace.BillingEmail = value);
        Set(billingPhone, value => workspace.BillingPhone = value);
        Set(website, value => workspace.Website = value);
        Set(taxNumber, value => workspace.TaxNumber = value);
        Set(additionalBillingInformation, value => workspace.AdditionalBillingInformation = value);
        Set(addressLine1, value => workspace.BillingAddress.Line1 = value);
        Set(addressLine2, value => workspace.BillingAddress.Line2 = value);
        Set(city, value => workspace.BillingAddress.City = value);
        Set(state, value => workspace.BillingAddress.State = value);
        Set(postalCode, value => workspace.BillingAddress.PostalCode = value);
        Set(country, value => workspace.BillingAddress.Country = value?.ToUpperInvariant());

        return await Run.Safely(() => cloudLogin.UpdateWorkspace(workspace));
    }

    [McpServerTool(Name = "invite_to_workspace", Title = "Invite someone"), Description("Invites someone to a workspace by email address or phone number. Owners and admins only. Roles are the ones they will have once they accept, such as Member or Admin; leave them out for Member. Ownership is granted afterwards with add_workspace_owner, never by invitation.")]
    public async Task<object> InviteToWorkspace(
        [Description("The workspace id.")] string workspaceId,
        [Description("The email address or phone number to invite.")] string recipient,
        [Description("Roles, such as Member or Admin.")] string[]? roles = null,
        CancellationToken cancellationToken = default)
    {
        _ = callers.Writer;
        Guid id = IdOf(workspaceId, "workspace");

        if (string.IsNullOrWhiteSpace(recipient))
            throw new McpException("invalid: Give the email address or phone number to invite.");

        if (roles?.Any(role => string.Equals(role, "Owner", StringComparison.OrdinalIgnoreCase)) == true)
            throw new McpException("invalid: Ownership is not granted by invitation. Invite them, then use add_workspace_owner once they have joined.");

        CloudWorkspaceInvitation invitation = await Run.Safely(() => cloudLogin.InviteToWorkspace(id, recipient.Trim(), roles is { Length: > 0 } ? roles : null));
        return new { invitation.Id, invitation.WorkspaceId, invitation.Recipient, invitation.Roles, invitation.ExpiresOn };
    }

    [McpServerTool(Name = "add_workspace_owner", Idempotent = true, Title = "Make someone an owner"), Description("Makes an active member of the workspace an owner. Only owners can do this, and only for someone who has already joined (not an invitee).")]
    public async Task<object> AddWorkspaceOwner([Description("The workspace id.")] string workspaceId, [Description("The member's user id from get_workspace.")] string userId, CancellationToken cancellationToken = default)
    {
        _ = callers.Writer;
        return Member(await Run.Safely(() => cloudLogin.AddWorkspaceOwner(IdOf(workspaceId, "workspace"), IdOf(userId, "user"))));
    }

    [McpServerTool(Name = "remove_workspace_owner", Destructive = true, Title = "Remove someone as owner"), Description("Takes ownership away from an owner, who stays in the workspace as an admin. Owners only; an owner may also step down themselves. The last active owner can never be removed. Confirm with the person first.")]
    public async Task<object> RemoveWorkspaceOwner([Description("The workspace id.")] string workspaceId, [Description("The owner's user id.")] string userId, CancellationToken cancellationToken = default)
    {
        _ = callers.Writer;
        return Member(await Run.Safely(() => cloudLogin.RemoveWorkspaceOwner(IdOf(workspaceId, "workspace"), IdOf(userId, "user"))));
    }

    [McpServerTool(Name = "remove_workspace_member", Destructive = true, Title = "Remove someone from a workspace"), Description("Removes a member from a workspace. Owners and admins can remove members; only owners can remove another owner, and never the last active owner. Confirm with the person first.")]
    public async Task<object> RemoveWorkspaceMember([Description("The workspace id.")] string workspaceId, [Description("The member's user id.")] string userId, CancellationToken cancellationToken = default)
    {
        _ = callers.Writer;
        Guid workspace = IdOf(workspaceId, "workspace");
        Guid user = IdOf(userId, "user");

        await Run.Safely(() => cloudLogin.RemoveWorkspaceMember(workspace, user));
        return new { Removed = user, WorkspaceId = workspace };
    }

    [McpServerTool(Name = "leave_workspace", Destructive = true, Title = "Leave a workspace"), Description("The person leaves a workspace. The last active owner cannot leave until they make someone else an owner. Confirm with the person first.")]
    public async Task<object> LeaveWorkspace([Description("The workspace id.")] string workspaceId, CancellationToken cancellationToken = default)
    {
        _ = callers.Writer;
        Guid workspace = IdOf(workspaceId, "workspace");

        await Run.Safely(() => cloudLogin.LeaveWorkspace(workspace));
        return new { Left = workspace };
    }

    [McpServerTool(Name = "archive_workspace", Idempotent = true, Title = "Archive a workspace"), Description("Archives a workspace: it stays, with its members, and can be restored. Owners only. A workspace can be deleted only once it has stayed archived for two years. Confirm with the person first.")]
    public async Task<object> ArchiveWorkspace([Description("The workspace id.")] string workspaceId, CancellationToken cancellationToken = default)
    {
        _ = callers.Writer;
        CloudWorkspace workspace = await Run.Safely(() => cloudLogin.ArchiveWorkspace(IdOf(workspaceId, "workspace")));
        return new { workspace.Id, workspace.Name, workspace.ArchivedOn };
    }

    [McpServerTool(Name = "restore_workspace", Idempotent = true, Title = "Restore an archived workspace"), Description("Restores an archived workspace. Owners only.")]
    public async Task<object> RestoreWorkspace([Description("The workspace id.")] string workspaceId, CancellationToken cancellationToken = default)
    {
        _ = callers.Writer;
        CloudWorkspace workspace = await Run.Safely(() => cloudLogin.UnarchiveWorkspace(IdOf(workspaceId, "workspace")));
        return new { workspace.Id, workspace.Name, workspace.ArchivedOn };
    }

    [McpServerTool(Name = "delete_workspace", Destructive = true, Title = "Delete a workspace"), Description("Deletes a workspace for good. Owners only, and only once it has stayed archived for two years (get_workspace says when). This cannot be undone: confirm with the person first.")]
    public async Task<object> DeleteWorkspace([Description("The workspace id.")] string workspaceId, CancellationToken cancellationToken = default)
    {
        _ = callers.Writer;
        Guid workspace = IdOf(workspaceId, "workspace");

        await Run.Safely(() => cloudLogin.DeleteWorkspace(workspace));
        return new { Deleted = workspace };
    }

    /// <summary>The workspace as the account page sees it: null, and so not found, unless the person belongs to it.</summary>
    private async Task<CloudWorkspaceDetail> Detail(string workspaceId)
    {
        Guid id = IdOf(workspaceId, "workspace");

        return await Run.Safely(() => cloudLogin.GetWorkspaceDetail(id))
            ?? throw new McpException("not_found: The person belongs to no workspace with that id. list_workspaces gives theirs.");
    }

    private static CloudWorkspace Copy(CloudWorkspace source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        CreatedOn = source.CreatedOn,
        UpdatedOn = source.UpdatedOn,
        ArchivedOn = source.ArchivedOn,
        ArchivedByUserId = source.ArchivedByUserId,
        Metadata = new(source.Metadata),
        LegalName = source.LegalName,
        AdditionalBillingInformation = source.AdditionalBillingInformation,
        BillingEmail = source.BillingEmail,
        BillingPhone = source.BillingPhone,
        Website = source.Website,
        TaxNumber = source.TaxNumber,
        BillingAddress = new()
        {
            Line1 = source.BillingAddress.Line1,
            Line2 = source.BillingAddress.Line2,
            City = source.BillingAddress.City,
            State = source.BillingAddress.State,
            PostalCode = source.BillingAddress.PostalCode,
            Country = source.BillingAddress.Country
        }
    };

    private static object Member(CloudWorkspaceMember member) =>
        new { member.WorkspaceId, member.UserId, member.Roles, member.IsOwner, member.State };

    private static void Set(string? given, Action<string?> apply)
    {
        if (given is not null)
            apply(string.IsNullOrWhiteSpace(given) ? null : given.Trim());
    }

    internal static Guid IdOf(string value, string what) =>
        Guid.TryParse(value, out Guid id) ? id : throw new McpException($"invalid: Give the {what} id.");
}

/// <summary>The person's sign-in security as they see it on the account page: how they sign in, their devices and history.</summary>
[McpServerToolType]
public sealed class SecurityTools(ICloudLogin cloudLogin, McpCallerAccessor callers)
{
    [McpServerTool(Name = "get_security_overview", ReadOnly = true, Title = "How I sign in"), Description("How the person signs in: whether they have a password, an authenticator app, passkeys, and which providers (Google, Microsoft...) are connected. Changing these stays on the account page, with the person there.")]
    public async Task<object> GetSecurityOverview(CancellationToken cancellationToken = default)
    {
        _ = callers.Required;
        return await Run.Safely(cloudLogin.GetSecurityOverview);
    }

    [McpServerTool(Name = "list_devices", ReadOnly = true, Title = "My signed-in devices"), Description("The devices and browsers signed in to the person's account, with where and when they signed in and were last seen.")]
    public async Task<object> ListDevices(CancellationToken cancellationToken = default)
    {
        _ = callers.Required;
        return await Run.Safely(cloudLogin.GetMyDevices);
    }

    [McpServerTool(Name = "sign_out_device", Destructive = true, Title = "Sign a device out"), Description("Signs one of the person's devices out, by its id from list_devices. Confirm with the person first.")]
    public async Task<object> SignOutDevice([Description("The device id from list_devices.")] string deviceId, CancellationToken cancellationToken = default)
    {
        _ = callers.Writer;

        if (string.IsNullOrWhiteSpace(deviceId))
            throw new McpException("invalid: Give the device id from list_devices.");

        return await Run.Safely(() => cloudLogin.SignOutMyDevice(deviceId))
            ? new { SignedOut = deviceId }
            : throw new McpException("not_found: There is no such signed-in device. list_devices gives the person's devices.");
    }

    [McpServerTool(Name = "get_sign_in_history", ReadOnly = true, Title = "My sign-in history"), Description("The person's recent sign-ins: when, how, and from where.")]
    public async Task<object> GetSignInHistory(CancellationToken cancellationToken = default)
    {
        _ = callers.Required;
        return await Run.Safely(cloudLogin.GetMyLoginHistory);
    }
}
