using AngryMonkey.Cloud;
using AngryMonkey.CloudLogin.API.Controllers;
using AngryMonkey.CloudLogin.Interfaces;
using AngryMonkey.CloudLogin.Models;
using AngryMonkey.CloudLogin.Server;
using AngryMonkey.CloudLogin.Server.Core;
using AngryMonkey.CloudLogin.Server.Core.Application;
using AngryMonkey.CloudLogin.Server.Services;
using AngryMonkey.CloudLogin.Tests.Core;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Reflection;
using System.Text.Json;

namespace AngryMonkey.CloudLogin.Tests;

/// <summary>
/// Workspaces are archived, not deleted. An archived workspace stays readable, keeps its members,
/// and can be restored at any time; it can be deleted only after staying archived for
/// <see cref="CloudWorkspaceArchivePolicy.YearsBeforeDeletion"/> years (something paid for ahead,
/// like a domain renewed for two years, can outlive day-to-day use).
/// </summary>
public class WorkspaceArchiveTests
{
    private readonly InMemoryCloudLoginAccountStore _store = new();
    private readonly RecordingPublisher _events = new();
    private readonly TestTimeProvider _clock = new(new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly Guid _owner = Guid.NewGuid();

    private static CloudLoginWebConfiguration Configuration() => new()
    {
        BaseAddress = "https://login.example:443",
        LoginDuration = TimeSpan.FromDays(14),
        WebConfig = static _ => { },
        Workspace = new WorkspaceConfiguration()
    };

    private async Task<(WorkspaceRegistry Registry, CloudWorkspace Workspace)> WorkspaceAsync()
    {
        WorkspaceRegistry registry = new(_store, _events, Configuration(), _clock);
        return (registry, await registry.CreateAsync("Acme", _owner));
    }

    // ── Deletion requires an aged archive ─────────────────────────────────────

    [Fact]
    public async Task An_active_workspace_cannot_be_deleted()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();

        CloudWorkspaceDeletionReport report = await registry.GetDeletionReportAsync(workspace.Id, _owner);
        CloudWorkspaceDeletionBlockedException refused = await Assert.ThrowsAsync<CloudWorkspaceDeletionBlockedException>(
            () => registry.DeleteAsync(workspace.Id, _owner));

        Assert.False(report.CanDelete);
        Assert.Equal(CloudWorkspaceDeletionBlockers.NotArchived, report.Blockers);
        Assert.Null(report.DeletableOn);
        Assert.StartsWith("Archive the workspace first.", Assert.Single(report.Reasons));
        Assert.Equal(CloudWorkspaceDeletionBlockers.NotArchived, refused.Report.Blockers);
        Assert.NotNull(await registry.GetAsync(workspace.Id));
    }

    [Fact]
    public async Task A_workspace_archived_for_less_than_two_years_cannot_be_deleted()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        await registry.ArchiveAsync(workspace.Id, _owner);
        _clock.Advance(TimeSpan.FromDays(729));

        CloudWorkspaceDeletionReport report = await registry.GetDeletionReportAsync(workspace.Id, _owner);

        Assert.Equal(CloudWorkspaceDeletionBlockers.ArchivedTooRecently, report.Blockers);
        Assert.Equal(new DateTimeOffset(2028, 3, 1, 9, 0, 0, TimeSpan.Zero), report.DeletableOn);
        Assert.Equal("This workspace can be deleted after March 1, 2028, 2 years after it was archived.", Assert.Single(report.Reasons));
        await Assert.ThrowsAsync<CloudWorkspaceDeletionBlockedException>(() => registry.DeleteAsync(workspace.Id, _owner));
        Assert.NotNull(await registry.GetAsync(workspace.Id));
    }

    [Fact]
    public async Task A_workspace_archived_for_two_years_or_more_can_be_deleted()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        CloudWorkspace archived = await registry.ArchiveAsync(workspace.Id, _owner);
        _clock.Advance(CloudWorkspaceArchivePolicy.DeletableOn(archived.ArchivedOn!.Value) - _clock.GetUtcNow());

        CloudWorkspaceDeletionReport report = await registry.GetDeletionReportAsync(workspace.Id, _owner);
        Assert.True(report.CanDelete);
        Assert.Empty(report.Reasons);

        await registry.DeleteAsync(workspace.Id, _owner);

        Assert.Null(await registry.GetAsync(workspace.Id));
        Assert.Contains(_events.Events, cloudEvent => cloudEvent.EventType == "Workspace.Deleted");
    }

    // ── Archive and restore ───────────────────────────────────────────────────

    [Fact]
    public async Task Archiving_keeps_the_workspace_readable_with_its_members()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid member = Guid.NewGuid();
        await registry.AddMemberAsync(workspace.Id, member, ["Member"]);

        CloudWorkspace archived = await registry.ArchiveAsync(workspace.Id, _owner);

        Assert.Equal(_clock.GetUtcNow(), archived.ArchivedOn);
        Assert.Equal(_owner, archived.ArchivedByUserId);
        Assert.Equal(archived.ArchivedOn, (await registry.GetAsync(workspace.Id))!.ArchivedOn);
        Assert.Equal(2, (await registry.GetMembersAsync(workspace.Id)).Count);
        Assert.Contains(await registry.GetWorkspacesForUserAsync(member), entry => entry.Id == workspace.Id);
        Assert.Contains(await registry.GetAllAsync(), entry => entry.Id == workspace.Id);
        Assert.Contains(_events.Events, cloudEvent => cloudEvent.EventType == "Workspace.Archived");
    }

    [Fact]
    public async Task Unarchiving_clears_the_archive_and_restarts_the_wait()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        await registry.ArchiveAsync(workspace.Id, _owner);
        _clock.Advance(TimeSpan.FromDays(800));

        CloudWorkspace restored = await registry.UnarchiveAsync(workspace.Id, _owner);

        Assert.Null(restored.ArchivedOn);
        Assert.Null(restored.ArchivedByUserId);
        Assert.Contains(_events.Events, cloudEvent => cloudEvent.EventType == "Workspace.Unarchived");
        Assert.Equal(CloudWorkspaceDeletionBlockers.NotArchived, (await registry.GetDeletionReportAsync(workspace.Id, _owner)).Blockers);

        await registry.ArchiveAsync(workspace.Id, _owner);
        Assert.Equal(CloudWorkspaceDeletionBlockers.ArchivedTooRecently, (await registry.GetDeletionReportAsync(workspace.Id, _owner)).Blockers);
    }

    [Fact]
    public async Task Only_owners_can_archive_or_restore()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        Guid admin = Guid.NewGuid();
        Guid member = Guid.NewGuid();
        await registry.AddMemberAsync(workspace.Id, admin, ["Admin"]);
        await registry.AddMemberAsync(workspace.Id, member, ["Member"]);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.ArchiveAsync(workspace.Id, admin));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.ArchiveAsync(workspace.Id, member));
        Assert.Null((await registry.GetAsync(workspace.Id))!.ArchivedOn);

        await registry.ArchiveAsync(workspace.Id, _owner);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => registry.UnarchiveAsync(workspace.Id, admin));
        Assert.NotNull((await registry.GetAsync(workspace.Id))!.ArchivedOn);
    }

    [Fact]
    public async Task Archiving_twice_keeps_the_original_date()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        DateTimeOffset first = (await registry.ArchiveAsync(workspace.Id, _owner)).ArchivedOn!.Value;
        _clock.Advance(TimeSpan.FromDays(30));

        Assert.Equal(first, (await registry.ArchiveAsync(workspace.Id, _owner)).ArchivedOn);
        Assert.Single(_events.Events, cloudEvent => cloudEvent.EventType == "Workspace.Archived");
    }

    // ── Core (Cosmos) path ────────────────────────────────────────────────────

    [Fact]
    public async Task Core_archive_gates_deletion_and_restore_clears_it()
    {
        InMemoryWorkspaceRepository workspaces = new();
        InMemoryWorkspaceAccessRepository access = new();
        CloudLoginCoreConfiguration core = new();
        WorkspaceAccessService service = new(workspaces, access, new InMemoryUserWorkspaceIndexStore(), core,
            new AuditLogger(new InMemoryAuditEventRepository(), core), clock: _clock);
        CoreWorkspaceRegistryAdapter registry = new(service, workspaces, access,
            new IdentityNormalization(new CloudGeographyClient()), Configuration(), _events);
        Guid admin = Guid.NewGuid();

        CloudWorkspace workspace = await registry.CreateAsync("Acme", _owner);
        await registry.AddMemberAsync(workspace.Id, admin, ["Admin"]);

        await Assert.ThrowsAsync<CloudWorkspaceDeletionBlockedException>(() => registry.DeleteAsync(workspace.Id, _owner));
        await Assert.ThrowsAsync<WorkspacePermissionException>(() => registry.ArchiveAsync(workspace.Id, admin));

        CloudWorkspace archived = await registry.ArchiveAsync(workspace.Id, _owner);
        Assert.Equal(_clock.GetUtcNow(), archived.ArchivedOn);
        Assert.Equal(_owner, (await registry.GetAsync(workspace.Id))!.ArchivedByUserId);

        _clock.Advance(TimeSpan.FromDays(365));
        await Assert.ThrowsAsync<CloudWorkspaceDeletionBlockedException>(() => registry.DeleteAsync(workspace.Id, _owner));

        CloudWorkspace restored = await registry.UnarchiveAsync(workspace.Id, _owner);
        Assert.Null(restored.ArchivedOn);

        await registry.ArchiveAsync(workspace.Id, _owner);
        _clock.Advance(TimeSpan.FromDays(366 * CloudWorkspaceArchivePolicy.YearsBeforeDeletion));
        Assert.True((await registry.GetDeletionReportAsync(workspace.Id, _owner)).CanDelete);

        await registry.DeleteAsync(workspace.Id, _owner);
        Assert.Null(await registry.GetAsync(workspace.Id));
        Assert.Contains(_events.Events, cloudEvent => cloudEvent.EventType == "Workspace.Archived");
        Assert.Contains(_events.Events, cloudEvent => cloudEvent.EventType == "Workspace.Unarchived");
    }

    // ── Service channel ───────────────────────────────────────────────────────

    [Fact]
    public async Task Service_channel_returns_archived_workspaces_with_ArchivedOn()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        await registry.ArchiveAsync(workspace.Id, _owner);
        ServiceController controller = ServiceControllerFor(registry);

        CloudWorkspace single = Assert.IsType<CloudWorkspace>(
            Assert.IsType<OkObjectResult>((await controller.GetWorkspace(workspace.Id)).Result).Value);
        List<CloudWorkspace> all = Assert.IsType<List<CloudWorkspace>>(
            Assert.IsType<OkObjectResult>((await controller.GetAllWorkspaces()).Result).Value);

        Assert.Equal(_clock.GetUtcNow(), single.ArchivedOn);
        Assert.Contains(all, entry => entry.Id == workspace.Id && entry.ArchivedOn != null);

        // ASP.NET Core's default (web) JSON, which the service channel uses, writes camelCase names.
        using JsonDocument web = JsonDocument.Parse(JsonSerializer.Serialize(single, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal(_clock.GetUtcNow(), web.RootElement.GetProperty("archivedOn").GetDateTimeOffset());
        Assert.Equal(_owner, web.RootElement.GetProperty("archivedByUserId").GetGuid());

        // CloudLogin's own client serialization keeps the C# names.
        using JsonDocument pascal = JsonDocument.Parse(JsonSerializer.Serialize(single, CloudLoginSerialization.Options));
        Assert.True(pascal.RootElement.TryGetProperty("ArchivedOn", out _));
    }

    [Fact]
    public async Task Service_channel_reports_whether_a_workspace_can_be_deleted()
    {
        (WorkspaceRegistry registry, CloudWorkspace workspace) = await WorkspaceAsync();
        ServiceController controller = ServiceControllerFor(registry);

        CloudWorkspaceDeletionReport active = Assert.IsType<CloudWorkspaceDeletionReport>(
            Assert.IsType<OkObjectResult>((await controller.GetWorkspaceDeletionReport(workspace.Id)).Result).Value);
        Assert.Equal(CloudWorkspaceDeletionBlockers.NotArchived, active.Blockers);
        Assert.Equal(1, active.OtherMemberCount);

        await registry.ArchiveAsync(workspace.Id, _owner);
        CloudWorkspaceDeletionReport archived = Assert.IsType<CloudWorkspaceDeletionReport>(
            Assert.IsType<OkObjectResult>((await controller.GetWorkspaceDeletionReport(workspace.Id)).Result).Value);
        Assert.NotNull(archived.DeletableOn);

        Assert.IsType<NotFoundResult>((await controller.GetWorkspaceDeletionReport(Guid.NewGuid())).Result);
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
    public async Task Owner_of_an_active_workspace_sees_Archive_and_no_Delete()
    {
        Guid me = Guid.NewGuid();
        Guid id = Guid.NewGuid();

        string html = await RenderAsync(new CloudWorkspaceDetailModel
        {
            Workspace = new CloudWorkspaceModel { Id = id, Name = "Acme" },
            CurrentUserId = me,
            IsOwner = true,
            CanManage = true,
            Members = [new() { UserId = me, DisplayName = "Dana", IsOwner = true, Roles = ["Owner"] }],
            Deletion = CloudWorkspaceArchivePolicy.Evaluate(id, null, 0, DateTimeOffset.UtcNow)
        });

        Assert.Contains("Archive workspace", html);
        Assert.DoesNotContain("Delete workspace", html);
        Assert.DoesNotContain("Restore workspace", html);
    }

    [Fact]
    public async Task Owner_of_a_recently_archived_workspace_sees_Restore_and_when_Delete_opens()
    {
        Guid me = Guid.NewGuid();
        Guid id = Guid.NewGuid();
        DateTimeOffset archivedOn = DateTimeOffset.UtcNow.AddDays(-10);

        string html = await RenderAsync(new CloudWorkspaceDetailModel
        {
            Workspace = new CloudWorkspaceModel { Id = id, Name = "Acme", ArchivedOn = archivedOn },
            CurrentUserId = me,
            IsOwner = true,
            CanManage = true,
            Members = [new() { UserId = me, DisplayName = "Dana", IsOwner = true, Roles = ["Owner"] }],
            Deletion = CloudWorkspaceArchivePolicy.Evaluate(id, archivedOn, 0, DateTimeOffset.UtcNow)
        });

        Assert.Contains("Restore workspace", html);
        Assert.Contains("can be deleted after", html);
        Assert.DoesNotContain("Delete workspace", html);
        Assert.Contains(">Archived<", html);
    }

    [Fact]
    public async Task Owner_of_a_long_archived_workspace_can_delete_it()
    {
        Guid me = Guid.NewGuid();
        Guid id = Guid.NewGuid();
        DateTimeOffset archivedOn = DateTimeOffset.UtcNow.AddYears(-3);

        string html = await RenderAsync(new CloudWorkspaceDetailModel
        {
            Workspace = new CloudWorkspaceModel { Id = id, Name = "Acme", ArchivedOn = archivedOn },
            CurrentUserId = me,
            IsOwner = true,
            CanManage = true,
            Members = [new() { UserId = me, DisplayName = "Dana", IsOwner = true, Roles = ["Owner"] }],
            Deletion = CloudWorkspaceArchivePolicy.Evaluate(id, archivedOn, 0, DateTimeOffset.UtcNow)
        });

        Assert.Contains("Restore workspace", html);
        Assert.Contains("Delete workspace", html);
    }

    private static async Task<string> RenderAsync(CloudWorkspaceDetailModel workspace)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(DispatchProxy.Create<ICloudLogin, WorkspaceOwnershipTests.UnusedCloudLogin>());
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
