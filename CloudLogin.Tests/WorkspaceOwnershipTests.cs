using AngryMonkey.Cloud;
using AngryMonkey.CloudLogin.API.Controllers;
using AngryMonkey.CloudLogin.Interfaces;
using AngryMonkey.CloudLogin.Models;
using AngryMonkey.CloudLogin.Server;
using AngryMonkey.CloudLogin.Server.Core;
using AngryMonkey.CloudLogin.Server.Core.Application;
using AngryMonkey.CloudLogin.Server.Core.Domain;
using AngryMonkey.CloudLogin.Server.Services;
using AngryMonkey.CloudLogin.Tests.Core;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Reflection;

namespace AngryMonkey.CloudLogin.Tests;

/// <summary>
/// Several owners per workspace, managed in CloudLogin so every application reading the service
/// channel sees the same owners. The rules: any active owner can make another active member an
/// owner; admins and members can't grant or remove ownership; an owner can step down, leave, or
/// remove another owner only while another active owner remains (invited ones don't count); and
/// the workspace record has no owner field: owners are the members whose IsOwner is true.
/// </summary>
public class WorkspaceOwnershipTests
{
    private readonly InMemoryCloudLoginAccountStore _store = new();
    private readonly RecordingPublisher _events = new();
    private readonly Guid _owner = Guid.NewGuid();

    private WorkspaceRegistry Registry(int? maxOwned = null) => new(_store, _events, Configuration(maxOwned));

    private static CloudLoginWebConfiguration Configuration(int? maxOwned = null) => new()
    {
        BaseAddress = "https://login.example:443",
        LoginDuration = TimeSpan.FromDays(14),
        WebConfig = static _ => { },
        Workspace = new WorkspaceConfiguration { MaxOwnedPerUser = maxOwned }
    };

    private async Task<(WorkspaceRegistry Registry, CloudWorkspace Workspace)> WorkspaceAsync(int? maxOwned = null)
    {
        WorkspaceRegistry registry = Registry(maxOwned);
        return (registry, await registry.CreateAsync("Acme", _owner));
    }

    private Task SaveMemberAsync(Guid workspaceId, Guid userId, CloudWorkspaceMembershipStates state, params string[] roles)
        => _store.SaveMemberAsync(new CloudWorkspaceMember
        {
            WorkspaceId = workspaceId,
            UserId = userId,
            State = state,
            Roles = roles,
            IsOwner = roles.Contains("Owner"),
            JoinedOn = DateTimeOffset.UtcNow.AddMinutes(1)
        });

    private async Task<CloudWorkspaceMember> MemberAsync(WorkspaceRegistry registry, Guid workspaceId, Guid userId)
        => (await registry.GetMembersAsync(workspaceId)).Single(member => member.UserId == userId);

    /// <summary>The workspace's owners, read the only way there is: from its members.</summary>
    private static async Task<HashSet<Guid>> OwnersAsync(ICloudLoginWorkspaceRegistry registry, Guid workspaceId)
        => [.. (await registry.GetMembersAsync(workspaceId)).Where(member => member.IsOwner).Select(member => member.UserId)];

    [Fact]
    public void The_workspace_record_has_no_owner_field()
        => Assert.Null(typeof(CloudWorkspace).GetProperty("OwnerUserId"));

    // ── Granting ownership ────────────────────────────────────────────────────

    [Fact]
    public async Task Owner_can_make_an_active_member_an_owner()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid member = Guid.NewGuid();
        await registry.AddMemberAsync(workspace.Id, member, ["Developer"]);

        CloudWorkspaceMember owner = await registry.AddOwnerAsync(workspace.Id, member, _owner);

        Assert.True(owner.IsOwner);
        Assert.Equal(["Owner", "Developer"], owner.Roles);
        Assert.True((await MemberAsync(registry, workspace.Id, member)).IsOwner);
        Assert.Equal(new HashSet<Guid> { _owner, member }, await OwnersAsync(registry, workspace.Id));
        Assert.Contains(_events.Events, cloudEvent => cloudEvent.EventType == "Workspace.OwnerAdded");
    }

    [Fact]
    public async Task Admin_cannot_grant_or_remove_ownership()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid admin = Guid.NewGuid();
        Guid member = Guid.NewGuid();
        await registry.AddMemberAsync(workspace.Id, admin, ["Admin"]);
        await registry.AddMemberAsync(workspace.Id, member, ["Member"]);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.AddOwnerAsync(workspace.Id, member, admin));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.AddOwnerAsync(workspace.Id, admin, admin));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.RemoveOwnerAsync(workspace.Id, _owner, admin));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.RemoveMemberAsync(workspace.Id, _owner, admin));
        Assert.False((await MemberAsync(registry, workspace.Id, member)).IsOwner);
    }

    [Fact]
    public async Task Invited_member_cannot_become_an_owner()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid invited = Guid.NewGuid();
        await SaveMemberAsync(workspace.Id, invited, CloudWorkspaceMembershipStates.Invited, "Member");

        CloudWorkspaceOwnershipException refused = await Assert.ThrowsAsync<CloudWorkspaceOwnershipException>(
            () => registry.AddOwnerAsync(workspace.Id, invited, _owner));

        Assert.Equal(CloudWorkspaceOwnershipFailures.NotActiveMember, refused.Failure);
        Assert.False((await MemberAsync(registry, workspace.Id, invited)).IsOwner);
    }

    [Fact]
    public async Task Making_an_owner_respects_the_new_owners_ownership_limit()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync(maxOwned: 1);
        Guid member = Guid.NewGuid();
        await registry.CreateAsync("Member's own", member);
        await registry.AddMemberAsync(workspace.Id, member, ["Member"]);

        CloudWorkspaceLimitReachedException refused = await Assert.ThrowsAsync<CloudWorkspaceLimitReachedException>(
            () => registry.AddOwnerAsync(workspace.Id, member, _owner));

        Assert.Equal(CloudWorkspaceLimitKinds.Owned, refused.Kind);
        Assert.False((await MemberAsync(registry, workspace.Id, member)).IsOwner);
    }

    [Fact]
    public async Task Quota_counts_every_workspace_the_user_co_owns()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid member = Guid.NewGuid();
        await registry.AddMemberAsync(workspace.Id, member, ["Member"]);

        Assert.Equal(0, (await registry.GetQuotaAsync(member)).Owned);

        await registry.AddOwnerAsync(workspace.Id, member, _owner);

        Assert.Equal(1, (await registry.GetQuotaAsync(member)).Owned);
        Assert.Equal(1, (await registry.GetQuotaAsync(_owner)).Owned);
    }

    // ── Last active owner ─────────────────────────────────────────────────────

    [Fact]
    public async Task Last_active_owner_cannot_step_down_or_leave()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();

        CloudWorkspaceOwnershipException stepDown = await Assert.ThrowsAsync<CloudWorkspaceOwnershipException>(
            () => registry.RemoveOwnerAsync(workspace.Id, _owner, _owner));
        CloudWorkspaceOwnershipException leave = await Assert.ThrowsAsync<CloudWorkspaceOwnershipException>(
            () => registry.RemoveMemberAsync(workspace.Id, _owner, _owner));

        Assert.Equal(CloudWorkspaceOwnershipFailures.LastActiveOwner, stepDown.Failure);
        Assert.Equal(CloudWorkspaceOwnershipFailures.LastActiveOwner, leave.Failure);
        Assert.True((await MemberAsync(registry, workspace.Id, _owner)).IsOwner);
    }

    [Fact]
    public async Task Last_active_owner_cannot_be_demoted_by_re_saving_roles()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();

        await Assert.ThrowsAsync<CloudWorkspaceOwnershipException>(() => registry.AddMemberAsync(workspace.Id, _owner, ["Admin"]));
    }

    [Fact]
    public async Task With_a_second_active_owner_an_owner_can_step_down_and_stays_an_admin()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid second = Guid.NewGuid();
        await registry.AddMemberAsync(workspace.Id, second, ["Member"]);
        await registry.AddOwnerAsync(workspace.Id, second, _owner);

        CloudWorkspaceMember steppedDown = await registry.RemoveOwnerAsync(workspace.Id, _owner, _owner);

        Assert.False(steppedDown.IsOwner);
        Assert.Equal(CloudWorkspaceMembershipStates.Active, steppedDown.State);
        Assert.Contains("Admin", steppedDown.Roles);
        Assert.DoesNotContain("Owner", steppedDown.Roles);
        Assert.Contains(_events.Events, cloudEvent => cloudEvent.EventType == "Workspace.OwnerRemoved");

        // The remaining owner is now the last one and is protected in turn.
        await Assert.ThrowsAsync<CloudWorkspaceOwnershipException>(() => registry.RemoveOwnerAsync(workspace.Id, second, second));
    }

    [Fact]
    public async Task With_a_second_active_owner_an_owner_can_leave()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid second = Guid.NewGuid();
        await registry.AddMemberAsync(workspace.Id, second, ["Member"]);
        await registry.AddOwnerAsync(workspace.Id, second, _owner);

        await registry.RemoveMemberAsync(workspace.Id, _owner, _owner);

        Assert.DoesNotContain(await registry.GetMembersAsync(workspace.Id), member => member.UserId == _owner);
        Assert.Contains(_events.Events, cloudEvent => cloudEvent.EventType == "Workspace.MemberRemoved");
    }

    [Fact]
    public async Task An_owner_can_remove_another_owner_while_one_remains()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid second = Guid.NewGuid();
        await registry.AddMemberAsync(workspace.Id, second, ["Member"]);
        await registry.AddOwnerAsync(workspace.Id, second, _owner);

        await registry.RemoveOwnerAsync(workspace.Id, _owner, second);

        Assert.False((await MemberAsync(registry, workspace.Id, _owner)).IsOwner);
        Assert.True((await MemberAsync(registry, workspace.Id, second)).IsOwner);
    }

    [Fact]
    public async Task An_invited_co_owner_does_not_count_as_another_owner()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid invitedOwner = Guid.NewGuid();
        await SaveMemberAsync(workspace.Id, invitedOwner, CloudWorkspaceMembershipStates.Invited, "Owner");

        Assert.False((await MemberAsync(registry, workspace.Id, invitedOwner)).IsOwner);
        await Assert.ThrowsAsync<CloudWorkspaceOwnershipException>(() => registry.RemoveOwnerAsync(workspace.Id, _owner, _owner));
        await Assert.ThrowsAsync<CloudWorkspaceOwnershipException>(() => registry.RemoveMemberAsync(workspace.Id, _owner, _owner));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.RemoveOwnerAsync(workspace.Id, _owner, invitedOwner));
    }

    [Fact]
    public async Task Admin_can_remove_a_member_but_not_an_owner()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid admin = Guid.NewGuid();
        Guid member = Guid.NewGuid();
        await registry.AddMemberAsync(workspace.Id, admin, ["Admin"]);
        await registry.AddMemberAsync(workspace.Id, member, ["Member"]);

        await registry.RemoveMemberAsync(workspace.Id, member, admin);

        Assert.DoesNotContain(await registry.GetMembersAsync(workspace.Id), entry => entry.UserId == member);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.RemoveMemberAsync(workspace.Id, _owner, admin));
    }

    // ── Owners live on the members ────────────────────────────────────────────

    [Fact]
    public async Task Only_the_remaining_owner_is_an_owner_after_the_original_steps_down()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid second = Guid.NewGuid();
        await registry.AddMemberAsync(workspace.Id, second, ["Member"]);
        await registry.AddOwnerAsync(workspace.Id, second, _owner);
        Assert.Equal(new HashSet<Guid> { _owner, second }, await OwnersAsync(registry, workspace.Id));

        await registry.RemoveOwnerAsync(workspace.Id, _owner, _owner);

        Assert.Equal(new HashSet<Guid> { second }, await OwnersAsync(registry, workspace.Id));
    }

    [Fact]
    public async Task Remaining_owners_stay_owners_when_the_original_leaves()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid earlier = Guid.NewGuid();
        Guid later = Guid.NewGuid();
        await SaveMemberAsync(workspace.Id, later, CloudWorkspaceMembershipStates.Active, "Member");
        await _store.SaveMemberAsync(new CloudWorkspaceMember { WorkspaceId = workspace.Id, UserId = earlier, Roles = ["Member"], JoinedOn = DateTimeOffset.UtcNow.AddSeconds(30) });
        await registry.AddOwnerAsync(workspace.Id, later, _owner);
        await registry.AddOwnerAsync(workspace.Id, earlier, _owner);

        await registry.RemoveMemberAsync(workspace.Id, _owner, _owner);

        Assert.Equal(new HashSet<Guid> { earlier, later }, await OwnersAsync(registry, workspace.Id));
    }

    [Fact]
    public async Task A_former_owner_can_no_longer_grant_ownership()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid second = Guid.NewGuid();
        Guid member = Guid.NewGuid();
        await registry.AddMemberAsync(workspace.Id, second, ["Member"]);
        await registry.AddMemberAsync(workspace.Id, member, ["Member"]);
        await registry.AddOwnerAsync(workspace.Id, second, _owner);
        await registry.RemoveOwnerAsync(workspace.Id, _owner, _owner);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.AddOwnerAsync(workspace.Id, member, _owner));
    }

    // ── Core (Cosmos) adapter ─────────────────────────────────────────────────

    private sealed class CoreHarness
    {
        public readonly InMemoryWorkspaceAccessRepository Access = new();
        public readonly WorkspaceAccessService Service;
        public readonly CoreWorkspaceRegistryAdapter Registry;
        public readonly RecordingPublisher Events = new();

        public CoreHarness(int? maxOwned = null)
        {
            InMemoryWorkspaceRepository workspaces = new();
            CloudLoginCoreConfiguration core = new();
            Service = new WorkspaceAccessService(workspaces, Access, new InMemoryUserWorkspaceIndexStore(), core,
                new AuditLogger(new InMemoryAuditEventRepository(), core));
            Registry = new CoreWorkspaceRegistryAdapter(Service, workspaces, Access,
                new IdentityNormalization(new CloudGeographyClient()), Configuration(maxOwned), Events);
        }
    }

    [Fact]
    public async Task Core_owner_can_add_and_remove_owners()
    {
        CoreHarness core = new();
        Guid owner = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        CloudWorkspace workspace = await core.Registry.CreateAsync("Acme", owner);
        await core.Registry.AddMemberAsync(workspace.Id, second, ["Member"]);

        CloudWorkspaceMember added = await core.Registry.AddOwnerAsync(workspace.Id, second, owner);
        Assert.True(added.IsOwner);
        Assert.Equal(2, (await core.Registry.GetMembersAsync(workspace.Id)).Count(member => member.IsOwner));

        CloudWorkspaceMember removed = await core.Registry.RemoveOwnerAsync(workspace.Id, owner, owner);
        Assert.False(removed.IsOwner);
        Assert.Contains("Admin", removed.Roles);
        Assert.Equal(new HashSet<Guid> { second }, await OwnersAsync(core.Registry, workspace.Id));
        Assert.Contains(core.Events.Events, cloudEvent => cloudEvent.EventType == "Workspace.OwnerAdded");
        Assert.Contains(core.Events.Events, cloudEvent => cloudEvent.EventType == "Workspace.OwnerRemoved");
    }

    [Fact]
    public async Task Core_admin_cannot_grant_ownership_and_last_owner_cannot_step_down_or_leave()
    {
        CoreHarness core = new();
        Guid owner = Guid.NewGuid();
        Guid admin = Guid.NewGuid();
        CloudWorkspace workspace = await core.Registry.CreateAsync("Acme", owner);
        await core.Registry.AddMemberAsync(workspace.Id, admin, [WorkspaceRoles.Admin]);

        await Assert.ThrowsAsync<WorkspacePermissionException>(() => core.Registry.AddOwnerAsync(workspace.Id, admin, admin));
        await Assert.ThrowsAsync<LastOwnerProtectionException>(() => core.Registry.RemoveOwnerAsync(workspace.Id, owner, owner));
        await Assert.ThrowsAsync<LastOwnerProtectionException>(() => core.Registry.RemoveMemberAsync(workspace.Id, owner, owner));
    }

    [Fact]
    public async Task Core_disabled_member_cannot_become_an_owner()
    {
        CoreHarness core = new();
        Guid owner = Guid.NewGuid();
        Guid member = Guid.NewGuid();
        CloudWorkspace workspace = await core.Registry.CreateAsync("Acme", owner);
        await core.Registry.AddMemberAsync(workspace.Id, member, ["Member"]);
        await core.Service.SetMemberStateAsync(workspace.Id, member, WorkspaceAccessStates.Disabled, owner);

        CloudWorkspaceOwnershipException refused = await Assert.ThrowsAsync<CloudWorkspaceOwnershipException>(
            () => core.Registry.AddOwnerAsync(workspace.Id, member, owner));

        Assert.Equal(CloudWorkspaceOwnershipFailures.NotActiveMember, refused.Failure);
        Assert.Equal(CloudWorkspaceMembershipStates.Suspended,
            (await core.Registry.GetMembersAsync(workspace.Id)).Single(entry => entry.UserId == member).State);
        await Assert.ThrowsAsync<CloudWorkspaceOwnershipException>(
            () => core.Service.UpdateMemberRolesAsync(workspace.Id, member, [WorkspaceRoles.Owner], owner));
    }

    [Fact]
    public async Task Core_making_an_owner_respects_the_ownership_limit()
    {
        CoreHarness core = new(maxOwned: 1);
        Guid owner = Guid.NewGuid();
        Guid member = Guid.NewGuid();
        CloudWorkspace workspace = await core.Registry.CreateAsync("Acme", owner);
        await core.Registry.CreateAsync("Member's own", member);
        await core.Registry.AddMemberAsync(workspace.Id, member, ["Member"]);

        await Assert.ThrowsAsync<CloudWorkspaceLimitReachedException>(() => core.Registry.AddOwnerAsync(workspace.Id, member, owner));
    }

    // ── Endpoints ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Service_channel_grants_and_removes_ownership_with_the_rules_applied_to_the_caller()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid admin = Guid.NewGuid();
        Guid member = Guid.NewGuid();
        Guid invited = Guid.NewGuid();
        await registry.AddMemberAsync(workspace.Id, admin, ["Admin"]);
        await registry.AddMemberAsync(workspace.Id, member, ["Member"]);
        await SaveMemberAsync(workspace.Id, invited, CloudWorkspaceMembershipStates.Invited, "Member");
        ServiceController controller = ServiceControllerFor(registry);

        Assert.Equal(403, Assert.IsType<ObjectResult>((await controller.AddWorkspaceOwner(workspace.Id, new(member, admin))).Result).StatusCode);
        Assert.IsType<ConflictObjectResult>((await controller.AddWorkspaceOwner(workspace.Id, new(invited, _owner))).Result);
        Assert.IsType<ConflictObjectResult>((await controller.RemoveWorkspaceOwner(workspace.Id, _owner, _owner)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.RemoveWorkspaceOwner(workspace.Id, _owner, Guid.Empty)).Result);

        CloudWorkspaceMember granted = Assert.IsType<CloudWorkspaceMember>(
            Assert.IsType<OkObjectResult>((await controller.AddWorkspaceOwner(workspace.Id, new(member, _owner))).Result).Value);
        Assert.True(granted.IsOwner);

        List<CloudWorkspaceMember> members = Assert.IsType<List<CloudWorkspaceMember>>(
            Assert.IsType<OkObjectResult>((await controller.GetWorkspaceMembers(workspace.Id)).Result).Value);
        Assert.Equal(new HashSet<Guid> { _owner, member }, members.Where(entry => entry.IsOwner).Select(entry => entry.UserId).ToHashSet());
        Assert.DoesNotContain(members, entry => entry.UserId == invited && entry.IsOwner);

        Assert.IsType<OkObjectResult>((await controller.RemoveWorkspaceOwner(workspace.Id, _owner, member)).Result);
        Assert.Equal(new HashSet<Guid> { member }, await OwnersAsync(registry, workspace.Id));
    }

    private static ServiceController ServiceControllerFor(ICloudLoginWorkspaceRegistry registry)
    {
        CloudLoginWebConfiguration configuration = Configuration();
        DefaultHttpContext httpContext = new();
        CloudLoginServer server = new(new CloudGeographyClient(), configuration, new HttpContextAccessor { HttpContext = httpContext },
            workspaceRegistry: registry);

        return new ServiceController(configuration, server)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    // ── Account UI ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Members_list_offers_owner_actions_and_blocks_the_last_owner_with_a_reason()
    {
        Guid me = Guid.NewGuid();
        Guid member = Guid.NewGuid();
        Guid invited = Guid.NewGuid();

        string html = await RenderWorkspaceAsync(new CloudWorkspaceDetailModel
        {
            Workspace = new CloudWorkspaceModel { Id = Guid.NewGuid(), Name = "Acme"},
            CurrentUserId = me,
            IsOwner = true,
            CanManage = true,
            Roles = ["Owner"],
            Members =
            [
                new() { UserId = me, DisplayName = "Dana", IsOwner = true, Roles = ["Owner"] },
                new() { UserId = member, DisplayName = "Sami", Roles = ["Member"] },
                new() { UserId = invited, DisplayName = "Rita", Roles = ["Member"], State = CloudWorkspaceMembershipStates.Invited }
            ]
        });

        // One "Make owner": the active member only, never the invited one.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, ">\\s*Make owner\\s*<"));
        Assert.Contains("the only owner. Make another active member an owner first.", html);
        Assert.Matches("disabled[^>]*>\\s*Leave workspace", html);
        Assert.Matches("disabled[^>]*>\\s*Step down as owner", html);
    }

    [Fact]
    public async Task Members_list_lets_an_owner_leave_when_another_active_owner_remains()
    {
        Guid me = Guid.NewGuid();

        string html = await RenderWorkspaceAsync(new CloudWorkspaceDetailModel
        {
            Workspace = new CloudWorkspaceModel { Id = Guid.NewGuid(), Name = "Acme"},
            CurrentUserId = me,
            IsOwner = true,
            CanManage = true,
            Members =
            [
                new() { UserId = me, DisplayName = "Dana", IsOwner = true, Roles = ["Owner"] },
                new() { UserId = Guid.NewGuid(), DisplayName = "Sami", IsOwner = true, Roles = ["Owner"] }
            ]
        });

        Assert.DoesNotMatch("disabled[^>]*>\\s*Leave workspace", html);
        Assert.Contains("Leave workspace", html);
        Assert.DoesNotContain("only owner", html);
    }

    [Fact]
    public async Task Members_list_shows_no_ownership_actions_to_an_admin()
    {
        Guid me = Guid.NewGuid();

        string html = await RenderWorkspaceAsync(new CloudWorkspaceDetailModel
        {
            Workspace = new CloudWorkspaceModel { Id = Guid.NewGuid(), Name = "Acme" },
            CurrentUserId = me,
            CanManage = true,
            Members =
            [
                new() { UserId = Guid.NewGuid(), DisplayName = "Dana", IsOwner = true, Roles = ["Owner"] },
                new() { UserId = me, DisplayName = "Ali", Roles = ["Admin"] },
                new() { UserId = Guid.NewGuid(), DisplayName = "Sami", Roles = ["Member"] }
            ]
        });

        Assert.DoesNotContain("Make owner", html);
        Assert.DoesNotContain("Remove as owner", html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, ">\\s*Remove\\s*<")); // Sami only
    }

    private static async Task<string> RenderWorkspaceAsync(CloudWorkspaceDetailModel workspace)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(DispatchProxy.Create<ICloudLogin, UnusedCloudLogin>());
        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, provider.GetRequiredService<ILoggerFactory>());

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<AccountComponent_Workspace>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Workspace"] = workspace
            }));
            return root.ToHtmlString();
        });
    }

    public class UnusedCloudLogin : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new NotSupportedException($"{targetMethod?.Name} isn't expected while rendering.");
    }

    private sealed class RecordingPublisher : ICloudLoginEventPublisher
    {
        public List<CloudLoginEvent> Events { get; } = [];

        public Task PublishAsync(CloudLoginEvent cloudEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(cloudEvent);
            return Task.CompletedTask;
        }
    }
}
