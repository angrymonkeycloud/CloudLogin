using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Domain;

namespace AngryMonkey.CloudLogin.Tests.Core;

/// <summary>
/// What every database has to do, whichever one it is. Each test runs against all of them, so a new database is finished when it
/// passes here, and the in-memory doubles the other tests rely on are held to the same rules.
/// </summary>
public sealed class CoreDatabaseContractTests
{
    public static TheoryData<TestDatabases> Databases => CoreDatabaseFixture.Available;

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static string NewId() => Guid.NewGuid().ToString();

    // ── Users ────────────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Databases))]
    public async Task A_user_comes_back_as_it_was_saved(TestDatabases database)
    {
        IUserRepository users = CoreDatabaseFixture.For(database).Users;
        UserDocument user = User("Nour", "Haddad نور 🌸");
        user.DateOfBirth = new(1990, 2, 28);
        user.AdminRoles = [AdminRoles.AuditReader];
        user.Contacts = [new() { Value = "Nour@Example.com", NormalizedValue = $"{user.Id}@example.com", IsPrimary = true, ProviderCodes = ["password"] }];

        await users.CreateAsync(user);
        UserDocument saved = (await users.GetAsync(Guid.Parse(user.Id)))!;

        Assert.Equal(user.LastName, saved.LastName);
        Assert.Equal(user.DateOfBirth, saved.DateOfBirth);
        Assert.Equal(user.AdminRoles, saved.AdminRoles);
        Assert.Equal(user.CreatedOn, saved.CreatedOn);
        Assert.Equal(user.Contacts[0].ContactId, saved.Contacts[0].ContactId);
        Assert.Equal(["password"], saved.Contacts[0].ProviderCodes);
        Assert.False(string.IsNullOrEmpty(saved.ETag));
        Assert.Equal(user.Id, Assert.Single(await users.GetByNormalizedContactAsync($"{user.Id}@example.com")).Id);
        Assert.Null(await users.GetAsync(Guid.NewGuid()));
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task A_user_is_created_once_and_replaced_only_as_it_was_read(TestDatabases database)
    {
        IUserRepository users = CoreDatabaseFixture.For(database).Users;
        UserDocument user = User("Maya", "Saad");
        Guid id = Guid.Parse(user.Id);
        await users.CreateAsync(user);

        await Assert.ThrowsAsync<CoreConflictException>(() => users.CreateAsync(User("Other", "Person", user.Id)));

        UserDocument first = (await users.GetAsync(id))!;
        UserDocument second = (await users.GetAsync(id))!;
        first.FirstName = "Maya Rose";
        second.FirstName = "Lost";

        await users.ReplaceAsync(first);
        await Assert.ThrowsAsync<CoreConcurrencyException>(() => users.ReplaceAsync(second));

        Assert.Equal("Maya Rose", (await users.GetAsync(id))!.FirstName);

        await users.DeleteAsync(id);
        await users.DeleteAsync(id);
        Assert.Null(await users.GetAsync(id));
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Recording_a_sign_in_changes_nothing_else(TestDatabases database)
    {
        IUserRepository users = CoreDatabaseFixture.For(database).Users;
        UserDocument user = User("Rami", "Khoury");
        Guid id = Guid.Parse(user.Id);
        await users.CreateAsync(user);

        await users.UpdateLastSignedInAsync(id, Now.AddHours(1));
        UserDocument signedIn = (await users.GetAsync(id))!;

        Assert.Equal(Now.AddHours(1), signedIn.LastSignedInOn);
        Assert.Equal("Rami", signedIn.FirstName);

        signedIn.FirstName = "Ramy";
        await users.ReplaceAsync(signedIn);
        Assert.Equal(Now.AddHours(1), (await users.GetAsync(id))!.LastSignedInOn);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Users_are_found_by_part_of_a_name_newest_first(TestDatabases database)
    {
        IUserRepository users = CoreDatabaseFixture.For(database).Users;
        string family = $"Family{Guid.NewGuid():N}";
        UserDocument older = User("Lea", family, createdOn: Now.AddDays(-2));
        UserDocument newer = User("Tia", family, createdOn: Now.AddDays(-1));
        UserDocument deleted = User("Gone", family);
        deleted.State = UserStates.Deleted;
        newer.IsGlobalAdmin = true;

        foreach (UserDocument user in new[] { older, newer, deleted })
            await users.CreateAsync(user);

        Assert.Equal([newer.Id, older.Id], (await users.SearchAsync(family.ToUpperInvariant(), 0, 10)).Select(user => user.Id));
        Assert.Equal([older.Id], (await users.SearchAsync(family, 1, 1)).Select(user => user.Id));
        Assert.Equal(older.Id, Assert.Single(await users.GetByDisplayNameAsync($" lea {family.ToLowerInvariant()} ")).Id);
        Assert.Contains(await users.GetAdministratorsAsync(), user => user.Id == newer.Id);
        Assert.DoesNotContain(await users.GetAdministratorsAsync(), user => user.Id == older.Id);
        Assert.True(await users.CountAsync() >= 3);
    }

    // ── Credentials ──────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Databases))]
    public async Task Credentials_belong_to_their_user_and_stop_at_their_expiry(TestDatabases database)
    {
        ICredentialRepository credentials = CoreDatabaseFixture.For(database).Credentials;
        Guid userId = Guid.NewGuid();
        string provider = $"provider{Guid.NewGuid():N}";
        CredentialDocument password = Credential(userId, CredentialDocument.PasswordId(Guid.NewGuid()), CredentialKinds.Password);
        CredentialDocument external = Credential(userId, CredentialDocument.ExternalIdentityId("https://issuer.example/v2?a=1#x", "sub/ject\\%"), CredentialKinds.ExternalIdentity);
        external.ProviderCode = provider;
        CredentialDocument expired = Credential(userId, CredentialDocument.RecoveryId("reset", Guid.NewGuid()), CredentialKinds.Recovery);
        expired.ExpiresOn = Now.AddMinutes(-1);

        foreach (CredentialDocument credential in new[] { password, external, expired })
            await credentials.CreateAsync(credential);

        await Assert.ThrowsAsync<CoreConflictException>(() => credentials.CreateAsync(Credential(userId, password.Id, CredentialKinds.Password)));
        Assert.Equal(external.Id, (await credentials.GetAsync(userId, external.Id))!.Id);
        Assert.Null(await credentials.GetAsync(Guid.NewGuid(), password.Id));
        Assert.Null(await credentials.GetAsync(userId, expired.Id));
        Assert.Equal(2, (await credentials.GetAllForUserAsync(userId)).Count);
        Assert.Equal(password.Id, Assert.Single(await credentials.GetByKindAsync(userId, CredentialKinds.Password)).Id);
        Assert.Equal(external.Id, Assert.Single(await credentials.GetExternalIdentitiesAsync(provider, 10)).Id);
        Assert.Equal(1, (await credentials.CountExternalIdentitiesByProviderAsync()).Single(count => count.ProviderCode == provider).Count);

        await credentials.DeleteAllForUserAsync(userId);
        Assert.Empty(await credentials.GetAllForUserAsync(userId));
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task A_credential_read_earlier_does_not_overwrite_a_newer_one(TestDatabases database)
    {
        ICredentialRepository credentials = CoreDatabaseFixture.For(database).Credentials;
        Guid userId = Guid.NewGuid();
        CredentialDocument passkey = Credential(userId, CredentialDocument.PasskeyId(new string('a', 1300)), CredentialKinds.Passkey);
        await credentials.UpsertAsync(passkey);

        CredentialDocument first = (await credentials.GetAsync(userId, passkey.Id))!;
        CredentialDocument second = (await credentials.GetAsync(userId, passkey.Id))!;
        first.PasskeySignCount = 2;
        second.PasskeySignCount = 1;

        await credentials.UpsertAsync(first);
        await Assert.ThrowsAsync<CoreConcurrencyException>(() => credentials.UpsertAsync(second));
        Assert.Equal(2u, (await credentials.GetAsync(userId, passkey.Id))!.PasskeySignCount);
    }

    // ── Workspaces ───────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Databases))]
    public async Task A_workspace_too_large_for_one_column_comes_back_whole(TestDatabases database)
    {
        IWorkspaceRepository workspaces = CoreDatabaseFixture.For(database).Workspaces;
        WorkspaceDocument workspace = new() { Id = NewId(), Name = "Large", AdditionalBillingInformation = string.Concat(Enumerable.Repeat("é🌸x", 12_000)), CreatedOn = Now, UpdatedOn = Now };
        await workspaces.CreateAsync(workspace);

        WorkspaceDocument saved = (await workspaces.GetAsync(Guid.Parse(workspace.Id)))!;
        Assert.Equal(workspace.AdditionalBillingInformation, saved.AdditionalBillingInformation);

        // A shorter version leaves nothing of the longer one behind.
        saved.AdditionalBillingInformation = "short";
        await workspaces.ReplaceAsync(saved);
        Assert.Equal("short", (await workspaces.GetAsync(Guid.Parse(workspace.Id)))!.AdditionalBillingInformation);
        Assert.Contains(await workspaces.GetAllAsync(), candidate => candidate.Id == workspace.Id);

        await workspaces.DeleteAsync(Guid.Parse(workspace.Id));
        Assert.Null(await workspaces.GetAsync(Guid.Parse(workspace.Id)));
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task A_membership_is_found_from_the_workspace_and_from_the_user(TestDatabases database)
    {
        IWorkspaceAccessRepository access = CoreDatabaseFixture.For(database).Access;
        Guid userId = Guid.NewGuid();
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();

        await access.CreateAsync(Membership(first, userId));
        await access.CreateAsync(Membership(second, userId));
        await access.CreateAsync(Membership(first, Guid.NewGuid()));

        Assert.Equal(2, (await access.GetAllForWorkspaceAsync(first)).Count);
        Assert.Equal(new[] { first.ToString(), second.ToString() }.Order(), (await access.GetMembershipsForUserAsync(userId)).Select(membership => membership.WorkspaceId).Order());

        await access.DeleteAsync(first, WorkspaceAccessDocument.MembershipId(userId));
        Assert.Equal(second.ToString(), Assert.Single(await access.GetMembershipsForUserAsync(userId)).WorkspaceId);

        // Coming back after leaving.
        await access.CreateAsync(Membership(first, userId));
        Assert.Equal(2, (await access.GetMembershipsForUserAsync(userId)).Count);

        await access.DeleteAllForWorkspaceAsync(second);
        Assert.Equal(first.ToString(), Assert.Single(await access.GetMembershipsForUserAsync(userId)).WorkspaceId);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task An_invitation_is_accepted_once(TestDatabases database)
    {
        IWorkspaceAccessRepository access = CoreDatabaseFixture.For(database).Access;
        Guid workspaceId = Guid.NewGuid();
        Guid userId = Guid.NewGuid();
        WorkspaceAccessDocument invitation = new()
        {
            Id = WorkspaceAccessDocument.InvitationId(Guid.NewGuid()), WorkspaceId = workspaceId.ToString(), Kind = WorkspaceAccessKinds.Invitation,
            State = WorkspaceAccessStates.Pending, CreatedOn = Now, UpdatedOn = Now, ExpiresOn = Now.AddDays(1)
        };
        await access.CreateAsync(invitation);

        WorkspaceAccessDocument first = (await access.GetAsync(workspaceId, invitation.Id))!;
        WorkspaceAccessDocument second = (await access.GetAsync(workspaceId, invitation.Id))!;
        first.State = second.State = WorkspaceAccessStates.Active;

        await access.AcceptInvitationAsync(first, Membership(workspaceId, userId));
        await Assert.ThrowsAsync<CoreConcurrencyException>(() => access.AcceptInvitationAsync(second, Membership(workspaceId, Guid.NewGuid())));

        Assert.Single(await access.GetMembershipsForUserAsync(userId));
        Assert.Equal(WorkspaceAccessStates.Active, (await access.GetAsync(workspaceId, invitation.Id))!.State);
        Assert.Equal(2, (await access.GetAllForWorkspaceAsync(workspaceId)).Count);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Two_owners_cannot_both_leave_at_once(TestDatabases database)
    {
        IWorkspaceAccessRepository access = CoreDatabaseFixture.For(database).Access;
        Guid workspaceId = Guid.NewGuid();
        await access.CreateAsync(Membership(workspaceId, Guid.NewGuid()));
        await access.CreateAsync(Membership(workspaceId, Guid.NewGuid()));

        // Both read the workspace while it still has two owners.
        List<WorkspaceAccessDocument> seenByFirst = await access.GetAllForWorkspaceAsync(workspaceId);
        List<WorkspaceAccessDocument> seenBySecond = await access.GetAllForWorkspaceAsync(workspaceId);

        await access.DeleteWithOwnerGuardAsync(seenByFirst[0], seenByFirst);
        await Assert.ThrowsAsync<CoreConcurrencyException>(() => access.DeleteWithOwnerGuardAsync(seenBySecond[1], seenBySecond));

        WorkspaceAccessDocument left = Assert.Single(await access.GetAllForWorkspaceAsync(workspaceId));
        left.Roles = ["Member"];
        await access.ReplaceWithOwnerGuardAsync(left, [left]);
        Assert.Equal(["Member"], Assert.Single(await access.GetAllForWorkspaceAsync(workspaceId)).Roles);
    }

    // ── Sessions ─────────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Databases))]
    public async Task A_session_is_found_by_its_user_its_id_and_its_token(TestDatabases database)
    {
        ISessionRepository sessions = CoreDatabaseFixture.For(database).Sessions;
        Guid userId = Guid.NewGuid();
        (SessionFamilyDocument family, SessionTokenDocument token) = Session(userId);
        await sessions.CreateFamilyAsync(family, token);

        Assert.Equal(family.Id, (await sessions.GetFamilyAsync(family.FamilyId))!.Id);
        Assert.Equal(family.Id, Assert.Single(await sessions.GetFamiliesForUserAsync(userId)).Id);
        Assert.Equal(family.Id, Assert.Single(await sessions.FindFamiliesBySessionIdAsync(family.SessionId)).Id);
        Assert.Equal(family.FamilyId, (await sessions.FindTokenByIdAsync(token.Id))!.FamilyId);
        Assert.Equal(token.Id, (await sessions.GetTokenAsync(family.FamilyId, token.Id))!.Id);
        Assert.Null(await sessions.FindTokenByIdAsync(NewId()));

        (SessionFamilyDocument again, SessionTokenDocument other) = Session(userId);
        again.Id = again.FamilyId = other.FamilyId = family.FamilyId;
        await Assert.ThrowsAsync<CoreConflictException>(() => sessions.CreateFamilyAsync(again, other));
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task A_refresh_token_is_exchanged_once(TestDatabases database)
    {
        ISessionRepository sessions = CoreDatabaseFixture.For(database).Sessions;
        (SessionFamilyDocument created, SessionTokenDocument token) = Session(Guid.NewGuid());
        await sessions.CreateFamilyAsync(created, token);

        async Task<string> ExchangeAsync(SessionFamilyDocument family, SessionTokenDocument consumed)
        {
            SessionTokenDocument next = Token(family);
            consumed.ConsumedOn = Now;
            consumed.ReplacedByTokenId = family.CurrentTokenId = next.Id;
            await sessions.RotateAsync(family, consumed, next);

            return next.Id;
        }

        SessionFamilyDocument firstFamily = (await sessions.GetFamilyAsync(created.FamilyId))!;
        SessionTokenDocument firstToken = (await sessions.FindTokenByIdAsync(token.Id))!;
        SessionFamilyDocument secondFamily = (await sessions.GetFamilyAsync(created.FamilyId))!;
        SessionTokenDocument secondToken = (await sessions.FindTokenByIdAsync(token.Id))!;

        string next = await ExchangeAsync(firstFamily, firstToken);
        await Assert.ThrowsAsync<CoreConcurrencyException>(() => ExchangeAsync(secondFamily, secondToken));

        Assert.Equal(next, (await sessions.GetFamilyAsync(created.FamilyId))!.CurrentTokenId);
        Assert.Equal(next, (await sessions.FindTokenByIdAsync(token.Id))!.ReplacedByTokenId);
        Assert.Null((await sessions.FindTokenByIdAsync(next))!.ConsumedOn);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Only_open_sessions_are_listed_newest_first(TestDatabases database)
    {
        ISessionRepository sessions = CoreDatabaseFixture.For(database).Sessions;
        Guid userId = Guid.NewGuid();
        string audience = $"audience-{Guid.NewGuid():N}";
        (SessionFamilyDocument older, SessionTokenDocument olderToken) = Session(userId, audience, Now.AddHours(-2));
        (SessionFamilyDocument newer, SessionTokenDocument newerToken) = Session(userId, audience, Now.AddHours(-1));
        (SessionFamilyDocument revoked, SessionTokenDocument revokedToken) = Session(userId, audience, Now);
        (SessionFamilyDocument expired, SessionTokenDocument expiredToken) = Session(userId, audience, Now, Now.AddMinutes(-1));

        await sessions.CreateFamilyAsync(older, olderToken);
        await sessions.CreateFamilyAsync(newer, newerToken);
        await sessions.CreateFamilyAsync(revoked, revokedToken);
        await sessions.CreateFamilyAsync(expired, expiredToken);

        SessionFamilyDocument toRevoke = (await sessions.GetFamilyAsync(revoked.FamilyId))!;
        toRevoke.IsRevoked = true;
        await sessions.ReplaceFamilyAsync(toRevoke);

        Assert.Equal([newer.Id, older.Id], (await sessions.GetActiveFamiliesAsync(audience, null, 10)).Select(family => family.Id));
        Assert.Equal([newer.Id, older.Id], (await sessions.GetActiveFamiliesAsync(audience, userId, 10)).Select(family => family.Id));
        Assert.Equal([newer.Id], (await sessions.GetActiveFamiliesAsync(audience, null, 1)).Select(family => family.Id));
        Assert.Empty(await sessions.GetActiveFamiliesAsync("somebody-else", userId, 10));
        Assert.Equal(3, (await sessions.GetFamiliesForUserAsync(userId)).Count);
        Assert.True(await sessions.CountActiveFamiliesAsync() >= 2);
    }

    // ── Login requests ───────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Databases))]
    public async Task A_one_time_request_is_used_once(TestDatabases database)
    {
        ILoginRequestRepository requests = CoreDatabaseFixture.For(database).Requests;
        LoginRequestDocument request = Request();
        await requests.CreateAsync(request);
        await Assert.ThrowsAsync<CoreConflictException>(() => requests.CreateAsync(Request(request.Id)));

        LoginRequestDocument first = (await requests.GetAsync(request.Id))!;
        LoginRequestDocument second = (await requests.GetAsync(request.Id))!;
        first.AttemptCount = 1;

        Assert.True(await requests.TryReplaceAsync(first));
        Assert.False(await requests.TryReplaceAsync(second));
        Assert.False(await requests.TryDeleteAsync(second));
        Assert.True(await requests.TryDeleteAsync(first));
        Assert.False(await requests.TryDeleteAsync(first));
        Assert.False(await requests.TryReplaceAsync(first));
        Assert.Null(await requests.GetAsync(request.Id));
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task A_device_is_found_by_the_code_its_user_types(TestDatabases database)
    {
        ILoginRequestRepository requests = CoreDatabaseFixture.For(database).Requests;
        LoginRequestDocument waiting = Request();
        LoginRequestDocument expired = Request();
        waiting.UserCodeHash = $"hash-{Guid.NewGuid():N}";
        expired.UserCodeHash = $"hash-{Guid.NewGuid():N}";
        expired.ExpiresOn = Now.AddMinutes(-1);
        await requests.CreateAsync(waiting);
        await requests.CreateAsync(expired);

        Assert.Equal(waiting.Id, (await requests.FindByUserCodeHashAsync(waiting.UserCodeHash))!.Id);
        Assert.Null(await requests.FindByUserCodeHashAsync(expired.UserCodeHash));
        Assert.Null(await requests.FindByUserCodeHashAsync("unknown"));
    }

    // ── Audit events ─────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Databases))]
    public async Task Security_events_are_read_newest_first_across_months_and_users(TestDatabases database)
    {
        IAuditEventRepository events = CoreDatabaseFixture.For(database).AuditEvents;
        string client = $"client-{Guid.NewGuid():N}";
        string user = NewId();
        DateTimeOffset start = new(2026, 1, 31, 23, 0, 0, TimeSpan.Zero);

        AuditEventDocument[] saved =
        [
            Event(user, client, "signin.succeeded", start),
            Event(NewId(), client, "signin.failed", start.AddHours(2), "Denied"),
            Event(user, client, "password.changed", start.AddHours(3)),
            Event(NewId(), client, "signin.succeeded", start.AddDays(40))
        ];

        foreach (AuditEventDocument auditEvent in saved.Reverse())
            await events.AppendAsync(auditEvent);

        async Task<string[]> FindAsync(AuditEventQuery query) => [.. (await events.QueryAsync(query)).Select(auditEvent => auditEvent.Id)];
        string[] ids = [.. saved.Select(auditEvent => auditEvent.Id)];

        Assert.Equal([ids[3], ids[2], ids[1], ids[0]], await FindAsync(new() { ClientId = client }));
        Assert.Equal([ids[3], ids[2]], await FindAsync(new() { ClientId = client, Take = 2 }));
        Assert.Equal([ids[2], ids[0]], await FindAsync(new() { ClientId = client, UserId = user }));
        Assert.Equal([ids[3], ids[1], ids[0]], await FindAsync(new() { ClientId = client, EventTypePrefix = "signin." }));
        Assert.Equal([ids[2]], await FindAsync(new() { ClientId = client, EventTypes = ["password.changed", "other"] }));
        Assert.Equal([ids[1]], await FindAsync(new() { ClientId = client, Result = "Denied" }));
        Assert.Equal([ids[2], ids[1]], await FindAsync(new() { ClientId = client, From = start.AddHours(2), To = start.AddDays(40) }));
        Assert.Equal([ids[0]], await FindAsync(new() { ClientId = client, From = start, To = start.AddHours(1) }));
        Assert.Equal(4, await events.CountAsync(new() { ClientId = client, Take = 1 }));
        Assert.Equal(1, await events.CountAsync(new() { ClientId = client, EventTypes = ["signin.failed"] }));

        Assert.Equal([ids[0]], (await events.GetPartitionAsync(saved[0].PartitionKey)).Select(auditEvent => auditEvent.Id));
        Assert.Equal("value", (await events.QueryAsync(new() { ClientId = client, Take = 1 }))[0].Data!["key"]);
    }

    // ── Applications and keys ────────────────────────────────────────────────

    [Theory, MemberData(nameof(Databases))]
    public async Task Applications_and_secret_keys_are_changed_only_as_they_were_read(TestDatabases database)
    {
        CoreDatabaseFixture fixture = CoreDatabaseFixture.For(database);
        string clientId = $"app-{Guid.NewGuid():N}";
        await fixture.Applications.CreateAsync(new() { Id = clientId, ClientId = clientId, Origins = ["https://shop.example"], FirstSeenOn = Now, LastSeenOn = Now });

        ApplicationDocument first = (await fixture.Applications.GetAsync(clientId))!;
        ApplicationDocument second = (await fixture.Applications.GetAsync(clientId))!;
        first.IsBlocked = true;
        Assert.True(await fixture.Applications.TryReplaceAsync(first));
        Assert.False(await fixture.Applications.TryReplaceAsync(second));
        await Assert.ThrowsAsync<CoreConcurrencyException>(() => fixture.Applications.ReplaceAsync(second));
        Assert.True((await fixture.Applications.GetAllAsync()).Single(application => application.Id == clientId).IsBlocked);
        await fixture.Applications.DeleteAsync(clientId);
        Assert.Null(await fixture.Applications.GetAsync(clientId));

        SecretKeyDocument key = new() { Id = NewId(), Label = "Website", SecretHash = "hash", CreatedOn = Now, ExpiresOn = Now.AddDays(-1) };
        await fixture.SecretKeys.CreateAsync(key);
        await Assert.ThrowsAsync<CoreConflictException>(() => fixture.SecretKeys.CreateAsync(new() { Id = key.Id }));

        SecretKeyDocument read = (await fixture.SecretKeys.GetAsync(key.Id))!;
        read.RevokedOn = Now;
        Assert.True(await fixture.SecretKeys.TryReplaceAsync(read));

        // An expired key stays listed: administrators see when it stopped working.
        Assert.Equal(Now, (await fixture.SecretKeys.GetAllAsync()).Single(candidate => candidate.Id == key.Id).RevokedOn);
    }

    [Theory, MemberData(nameof(Databases))]
    public async Task Access_codes_are_created_once_replaced_guarded_and_listed_by_account(TestDatabases database)
    {
        IAccessCodeRepository codes = CoreDatabaseFixture.For(database).AccessCodes;
        Guid owner = Guid.NewGuid();
        Guid someoneElse = Guid.NewGuid();
        string id = NewId()[..8].ToUpperInvariant();

        AccessCodeDocument code = new() { Id = id, UserId = owner.ToString(), Description = "Store review", SecretHash = "hash", CreatedOn = Now, MaximumUses = 2 };
        await codes.CreateAsync(code);
        await codes.CreateAsync(new() { Id = NewId()[..8].ToUpperInvariant(), UserId = someoneElse.ToString(), Description = "Other", SecretHash = "hash", CreatedOn = Now });
        await Assert.ThrowsAsync<CoreConflictException>(() => codes.CreateAsync(new() { Id = id, UserId = owner.ToString() }));

        AccessCodeDocument read = (await codes.GetAsync(id))!;
        Assert.Equal("Store review", read.Description);
        Assert.Equal(2, read.MaximumUses);

        AccessCodeDocument stale = (await codes.GetAsync(id))!;
        read.UseCount = 1;
        Assert.True(await codes.TryReplaceAsync(read));
        stale.UseCount = 5;
        Assert.False(await codes.TryReplaceAsync(stale));

        AccessCodeDocument listed = Assert.Single(await codes.GetForUserAsync(owner));
        Assert.Equal(1, listed.UseCount);
    }

    // ── Builders ─────────────────────────────────────────────────────────────

    private static UserDocument User(string firstName, string lastName, string? id = null, DateTimeOffset? createdOn = null) =>
        new() { Id = id ?? NewId(), FirstName = firstName, LastName = lastName, CreatedOn = createdOn ?? Now, UpdatedOn = Now, LastSignedInOn = Now };

    private static CredentialDocument Credential(Guid userId, string id, CredentialKinds kind) =>
        new() { Id = id, UserId = userId.ToString(), Kind = kind, CreatedOn = Now, UpdatedOn = Now };

    private static WorkspaceAccessDocument Membership(Guid workspaceId, Guid userId) => new()
    {
        Id = WorkspaceAccessDocument.MembershipId(userId), WorkspaceId = workspaceId.ToString(), UserId = userId.ToString(),
        Kind = WorkspaceAccessKinds.Membership, Roles = [WorkspaceRoles.Owner], CreatedOn = Now, UpdatedOn = Now
    };

    private static (SessionFamilyDocument Family, SessionTokenDocument Token) Session(Guid userId, string? audience = null, DateTimeOffset? createdOn = null, DateTimeOffset? expiresOn = null)
    {
        string familyId = NewId();
        SessionFamilyDocument family = new()
        {
            Id = familyId, FamilyId = familyId, UserId = userId.ToString(), SessionId = NewId(), Audience = audience ?? "tests",
            CreatedOn = createdOn ?? Now, ExpiresOn = expiresOn ?? Now.AddDays(1)
        };
        SessionTokenDocument token = Token(family);
        family.CurrentTokenId = token.Id;

        return (family, token);
    }

    private static SessionTokenDocument Token(SessionFamilyDocument family) =>
        new() { Id = NewId(), FamilyId = family.FamilyId, UserId = family.UserId, CreatedOn = Now, ExpiresOn = family.ExpiresOn };

    private static LoginRequestDocument Request(string? id = null) => new() { Id = id ?? NewId(), CreatedOn = Now, ExpiresOn = Now.AddMinutes(10) };

    private static AuditEventDocument Event(string userId, string clientId, string eventType, DateTimeOffset occurredOn, string result = "Success") => new()
    {
        Id = NewId(), PartitionKey = AuditEventDocument.BuildPartitionKey("tests", userId, occurredOn), Realm = "tests", UserId = userId, ClientId = clientId,
        EventType = eventType, Result = result, OccurredOn = occurredOn, Data = new() { ["key"] = "value" }, ExpiresOn = Now.AddDays(30)
    };
}
