using AngryMonkey.Cloud;
using AngryMonkey.CloudLogin.API.Controllers;
using AngryMonkey.CloudLogin.Interfaces;
using AngryMonkey.CloudLogin.Server;
using AngryMonkey.CloudLogin.Server.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace AngryMonkey.CloudLogin.Tests;

/// <summary>
/// The whole controller exists so a trusted backend caller (CDM) can read and write CloudLogin
/// data without ever holding an end-user session - authenticated by the ServiceKey scheme, not by
/// being a CloudLogin global admin. That distinction is what these tests check for the write
/// endpoints (the whitelist: nothing here should let a caller write a field its own UI would never
/// let a user touch directly - identifiers, lock state, ownership) and for the lookups added
/// alongside them (GetUsersByDisplayName, GetUserByEmail): each answers with no session at all,
/// which is the point - the interactive equivalents either require the caller to already be a
/// global admin or are the deliberately-anonymous discovery endpoint, and neither fits a backend
/// with its own separate notion of "admin".
/// </summary>
public class ServiceControllerTests
{
    [Fact]
    public async Task UpdateWorkspace_updates_the_whitelisted_fields_and_returns_the_updated_workspace()
    {
        InMemoryCloudLoginAccountStore store = new();
        WorkspaceRegistry registry = new(store);
        CloudWorkspace workspace = await registry.CreateAsync("Original Name", Guid.NewGuid());
        ServiceController controller = CreateController(workspaceRegistry: registry);

        ActionResult<CloudWorkspace> result = await controller.UpdateWorkspace(workspace.Id, Values(new
        {
            Name = "New Name",
            AdditionalBillingInformation = "Attn: Dana Haddad",
            BillingEmail = "billing@acme.test"
        }));

        CloudWorkspace updated = Assert.IsType<CloudWorkspace>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal("New Name", updated.Name);
        Assert.Equal("Attn: Dana Haddad", updated.AdditionalBillingInformation);
        Assert.Equal("billing@acme.test", updated.BillingEmail);
    }

    [Fact]
    public async Task UpdateWorkspace_rejects_a_field_outside_the_whitelist()
    {
        InMemoryCloudLoginAccountStore store = new();
        WorkspaceRegistry registry = new(store);
        CloudWorkspace workspace = await registry.CreateAsync("Original Name", Guid.NewGuid());
        ServiceController controller = CreateController(workspaceRegistry: registry);

        ActionResult<CloudWorkspace> result = await controller.UpdateWorkspace(workspace.Id, Values(new
        {
            OwnerUserId = Guid.NewGuid()
        }));

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal("Original Name", (await registry.GetAsync(workspace.Id))!.Name);
    }

    [Fact]
    public async Task UpdateWorkspace_returns_NotFound_for_an_unknown_id()
    {
        ServiceController controller = CreateController(workspaceRegistry: new WorkspaceRegistry(new InMemoryCloudLoginAccountStore()));

        ActionResult<CloudWorkspace> result = await controller.UpdateWorkspace(Guid.NewGuid(), Values(new { Name = "Anything" }));

        Assert.IsType<NotFoundResult>(result.Result);
    }

    [Fact]
    public async Task UpdateUser_updates_the_whitelisted_fields_and_returns_the_updated_user()
    {
        InMemoryCloudLoginStore users = new();
        CloudUser user = LoginTestFixture.CreateUser();
        users.Users[user.Id] = user;
        ServiceController controller = CreateController(cloudLoginStore: users);

        ActionResult<CloudUser> result = await controller.UpdateUser(user.Id, Values(new
        {
            FirstName = "Karim",
            LastName = "Nasr",
            DisplayName = "Karim Nasr",
            Country = "LB",
            Locale = "ar-LB"
        }));

        CloudUser updated = Assert.IsType<CloudUser>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal("Karim", updated.FirstName);
        Assert.Equal("Nasr", updated.LastName);
        Assert.Equal("Karim Nasr", updated.DisplayName);
        Assert.Equal("LB", updated.Country);
        Assert.Equal("ar-LB", updated.Locale);
    }

    /// <summary>
    /// Lock state is server-managed everywhere else in CloudLogin - a dedicated admin-only endpoint
    /// - so a backend field-sync caller does not get a back door to it here.
    /// </summary>
    [Fact]
    public async Task UpdateUser_rejects_lock_state()
    {
        InMemoryCloudLoginStore users = new();
        CloudUser user = LoginTestFixture.CreateUser();
        users.Users[user.Id] = user;
        ServiceController controller = CreateController(cloudLoginStore: users);

        ActionResult<CloudUser> result = await controller.UpdateUser(user.Id, Values(new { IsLocked = true }));

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.False(users.Users[user.Id].IsLocked);
    }

    /// <summary>
    /// Identifiers (email/phone) are deliberately excluded too - see UserController.Update's own
    /// comment on the same restriction - because they are how a person signs in, not a profile
    /// detail a backend field sync should be able to move.
    /// </summary>
    [Fact]
    public async Task UpdateUser_rejects_a_field_outside_the_whitelist()
    {
        InMemoryCloudLoginStore users = new();
        CloudUser user = LoginTestFixture.CreateUser();
        users.Users[user.Id] = user;
        ServiceController controller = CreateController(cloudLoginStore: users);

        ActionResult<CloudUser> result = await controller.UpdateUser(user.Id, Values(new { Username = "hijacked" }));

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task UpdateUser_returns_NotFound_for_an_unknown_id()
    {
        ServiceController controller = CreateController(cloudLoginStore: new InMemoryCloudLoginStore());

        ActionResult<CloudUser> result = await controller.UpdateUser(Guid.NewGuid(), Values(new { FirstName = "Anyone" }));

        Assert.IsType<NotFoundResult>(result.Result);
    }

    /// <summary>
    /// This is the lookup a trusted backend uses to resolve "who is this" for its own
    /// access-grant UI - the whole point of it existing here rather than pointing the caller at
    /// the interactive route, which requires the caller to already be a CloudLogin global admin.
    /// A backend with its own, separate notion of admin would 403 there even though it holds a
    /// perfectly valid service credential.
    /// </summary>
    [Fact]
    public async Task GetUsersByDisplayName_finds_a_match_with_no_end_user_session_at_all()
    {
        InMemoryCloudLoginStore users = new();
        CloudUser user = LoginTestFixture.CreateUser();
        users.Users[user.Id] = user;
        ServiceController controller = CreateController(cloudLoginStore: users);

        ActionResult<List<CloudUser>> result = await controller.GetUsersByDisplayName(user.DisplayName!);

        List<CloudUser> found = Assert.IsType<List<CloudUser>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(user.Id, Assert.Single(found).Id);
    }

    [Fact]
    public async Task GetUsersByDisplayName_returnsEmpty_forNoMatch()
    {
        ServiceController controller = CreateController(cloudLoginStore: new InMemoryCloudLoginStore());

        ActionResult<List<CloudUser>> result = await controller.GetUsersByDisplayName("Nobody Here");

        Assert.Empty(Assert.IsType<List<CloudUser>>(Assert.IsType<OkObjectResult>(result.Result).Value));
    }

    [Fact]
    public async Task GetUserByEmail_returns_the_matching_user()
    {
        InMemoryCloudLoginStore users = new();
        CloudUser user = LoginTestFixture.CreateUser(email: "dana@example.com");
        users.Users[user.Id] = user;
        ServiceController controller = CreateController(cloudLoginStore: users);

        ActionResult<CloudUser> result = await controller.GetUserByEmail("dana@example.com");

        Assert.Equal(user.Id, Assert.IsType<CloudUser>(Assert.IsType<OkObjectResult>(result.Result).Value).Id);
    }

    [Fact]
    public async Task GetUserByEmail_returns_NotFound_for_an_unknown_address()
    {
        ServiceController controller = CreateController(cloudLoginStore: new InMemoryCloudLoginStore());

        ActionResult<CloudUser> result = await controller.GetUserByEmail("nobody@example.com");

        Assert.IsType<NotFoundResult>(result.Result);
    }

    private static Dictionary<string, JsonElement> Values(object fields) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(fields))!;

    /// <summary>
    /// The whitelist is the whole profile: everything a workspace carries about itself, the
    /// billing address included - a backend mirroring the workspace (CDM's Business) has every
    /// one of these fields, and an edit to any of them must be able to come back.
    /// </summary>
    [Fact]
    public async Task UpdateWorkspace_accepts_every_profile_field_including_the_billing_address()
    {
        WorkspaceRegistry registry = new(new InMemoryCloudLoginAccountStore());
        CloudWorkspace workspace = await registry.CreateAsync("ACME", Guid.NewGuid());
        ServiceController controller = CreateController(workspaceRegistry: registry);

        ActionResult<CloudWorkspace> result = await controller.UpdateWorkspace(workspace.Id, Values(new
        {
            LegalName = "ACME Holdings SAL",
            AdditionalBillingInformation = "Attn: Accounts Payable",
            BillingPhone = "+961 1 234567",
            Website = "https://acme.test",
            TaxNumber = "LB-123",
            BillingAddress = new { Line1 = "1 Main St", City = "Beirut", State = "Beirut", PostalCode = "1100", Country = "LB" }
        }));

        CloudWorkspace updated = Assert.IsType<CloudWorkspace>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal("ACME Holdings SAL", updated.LegalName);
        Assert.Equal("Attn: Accounts Payable", updated.AdditionalBillingInformation);
        Assert.Equal("+961 1 234567", updated.BillingPhone);
        Assert.Equal("https://acme.test", updated.Website);
        Assert.Equal("LB-123", updated.TaxNumber);
        Assert.Equal("1 Main St", updated.BillingAddress.Line1);
        Assert.Equal("Beirut", updated.BillingAddress.State);
        Assert.Equal("LB", updated.BillingAddress.Country);
    }

    /// <summary>
    /// A workspace nobody owns is reachable from nobody's account, so a backend creating one names
    /// the owner - and it has to be a real user, not an id that happens to parse.
    /// </summary>
    [Fact]
    public async Task CreateWorkspace_needs_an_existing_owner()
    {
        WorkspaceRegistry registry = new(new InMemoryCloudLoginAccountStore());
        ServiceController controller = CreateController(cloudLoginStore: new InMemoryCloudLoginStore(), workspaceRegistry: registry);

        Assert.IsType<BadRequestObjectResult>((await controller.CreateWorkspace(Values(new { Name = "ACME" }))).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.CreateWorkspace(Values(new { Name = "ACME", OwnerUserId = Guid.NewGuid() }))).Result);
        Assert.Empty(await registry.GetAllAsync());
    }

    [Fact]
    public async Task CreateWorkspace_creates_it_for_the_owner_with_the_profile_it_was_sent()
    {
        InMemoryCloudLoginStore users = new();
        CloudUser owner = LoginTestFixture.CreateUser();
        users.Users[owner.Id] = owner;
        WorkspaceRegistry registry = new(new InMemoryCloudLoginAccountStore());
        ServiceController controller = CreateController(cloudLoginStore: users, workspaceRegistry: registry);

        ActionResult<CloudWorkspace> result = await controller.CreateWorkspace(Values(new
        {
            Name = "ACME",
            OwnerUserId = owner.Id,
            BillingEmail = "billing@acme.test",
            BillingAddress = new { City = "Beirut", Country = "LB" }
        }));

        CloudWorkspace created = Assert.IsType<CloudWorkspace>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal("ACME", created.Name);
        CloudWorkspaceMember firstOwner = Assert.Single(await registry.GetMembersAsync(created.Id));
        Assert.Equal(owner.Id, firstOwner.UserId);
        Assert.True(firstOwner.IsOwner);
        Assert.Equal("billing@acme.test", created.BillingEmail);
        Assert.Equal("Beirut", created.BillingAddress.City);
        Assert.Equal(created.Id, Assert.Single(await registry.GetAllAsync()).Id);
    }

    /// <summary>A rejected field must not leave a half-made workspace behind.</summary>
    [Fact]
    public async Task CreateWorkspace_rejects_a_field_outside_the_whitelist_before_creating_anything()
    {
        InMemoryCloudLoginStore users = new();
        CloudUser owner = LoginTestFixture.CreateUser();
        users.Users[owner.Id] = owner;
        WorkspaceRegistry registry = new(new InMemoryCloudLoginAccountStore());
        ServiceController controller = CreateController(cloudLoginStore: users, workspaceRegistry: registry);

        ActionResult<CloudWorkspace> result = await controller.CreateWorkspace(Values(new
        {
            Name = "ACME",
            OwnerUserId = owner.Id,
            Metadata = "not a profile field"
        }));

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Empty(await registry.GetAllAsync());
    }

    /// <summary>A user with nothing to sign in with is not a user.</summary>
    [Fact]
    public async Task CreateUser_needs_an_identifier_to_sign_in_with()
    {
        InMemoryCloudLoginStore users = new();
        ServiceController controller = CreateController(cloudLoginStore: users);

        ActionResult<CloudUser> result = await controller.CreateUser(Values(new { DisplayName = "Nobody" }));

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Empty(users.Users);
    }

    [Fact]
    public async Task CreateUser_creates_the_user_with_the_email_as_primary_input_and_the_profile()
    {
        InMemoryCloudLoginStore users = new();
        ServiceController controller = CreateController(cloudLoginStore: users);

        ActionResult<CloudUser> result = await controller.CreateUser(Values(new
        {
            PrimaryEmail = "dana@acme.test",

            // Sent, and deliberately disagreeing with the two names: a display name is composed,
            // never stored, so what comes back is "Dana Haddad" because of the names below - not
            // because this was accepted.
            DisplayName = "Someone Else",
            FirstName = "Dana",
            LastName = "Haddad",
            Country = "LB",
            DateOfBirth = "1990-05-17"
        }));

        CloudUser created = Assert.IsType<CloudUser>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal("Dana Haddad", created.DisplayName);
        Assert.Equal("Dana", created.FirstName);
        Assert.Equal("Haddad", created.LastName);
        Assert.Equal("LB", created.Country);
        Assert.Equal(new DateOnly(1990, 5, 17), created.DateOfBirth);
        Assert.Equal("dana@acme.test", created.PrimaryEmailAddress?.Input);
        Assert.False(created.IsGlobalAdmin);
        Assert.False(created.IsLocked);
        Assert.Single(users.Users);
    }

    /// <summary>An identifier that belongs to someone is a conflict, never a silent merge.</summary>
    [Fact]
    public async Task CreateUser_refuses_an_email_that_already_belongs_to_someone()
    {
        InMemoryCloudLoginStore users = new();
        CloudUser existing = LoginTestFixture.CreateUser(email: "dana@acme.test");
        users.Users[existing.Id] = existing;
        ServiceController controller = CreateController(cloudLoginStore: users);

        ActionResult<CloudUser> result = await controller.CreateUser(Values(new { PrimaryEmail = "dana@acme.test" }));

        Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Single(users.Users);
    }

    [Fact]
    public async Task UpdateUser_accepts_a_date_of_birth()
    {
        InMemoryCloudLoginStore users = new();
        CloudUser user = LoginTestFixture.CreateUser();
        users.Users[user.Id] = user;
        ServiceController controller = CreateController(cloudLoginStore: users);

        ActionResult<CloudUser> result = await controller.UpdateUser(user.Id, Values(new { DateOfBirth = "1990-05-17" }));

        CloudUser updated = Assert.IsType<CloudUser>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(new DateOnly(1990, 5, 17), updated.DateOfBirth);
    }

    private static ServiceController CreateController(
        ICloudLoginStore? cloudLoginStore = null,
        ICloudLoginWorkspaceRegistry? workspaceRegistry = null)
    {
        CloudLoginWebConfiguration configuration = new()
        {
            BaseAddress = "https://login.example:443",
            LoginDuration = TimeSpan.FromDays(14),
            WebConfig = static _ => { }
        };

        DefaultHttpContext httpContext = new();
        HttpContextAccessor accessor = new() { HttpContext = httpContext };

        CloudLoginServer server = new(
            new CloudGeographyClient(),
            configuration,
            accessor,
            cloudLoginStore: cloudLoginStore,
            workspaceRegistry: workspaceRegistry);

        return new ServiceController(configuration, server)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }
}
