using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngryMonkey.Cloud;
using AngryMonkey.CloudLogin.Connectors;
using AngryMonkey.CloudLogin.Interfaces;
using AngryMonkey.CloudLogin.Mcp;
using AngryMonkey.CloudLogin.Server;
using AngryMonkey.CloudLogin.Server.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AngryMonkey.CloudLogin.Tests;

/// <summary>
/// A CloudLogin site with its MCP server switched on, whole and in memory: CloudLoginServer over an in-memory user store and
/// workspace registry, the connector sign-in, the consent page, and the site's own security middleware. The browser's
/// sign-in is stood in for by a header (<see cref="McpTestHost.BrowserUserHeader"/>); everything else is the real thing.
/// </summary>
internal sealed class McpTestHost : IAsyncDisposable
{
    public const string BrowserUserHeader = "X-Test-Browser-User";

    private McpTestHost(WebApplication app, InMemoryCloudLoginStore users, WorkspaceRegistry registry)
    {
        App = app;
        Users = users;
        Registry = registry;
    }

    public WebApplication App { get; }
    public InMemoryCloudLoginStore Users { get; }
    public WorkspaceRegistry Registry { get; }
    public IConnectionStore Connections => App.Services.GetRequiredService<IConnectionStore>();

    public static async Task<McpTestHost> StartAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        CloudLoginWebConfiguration configuration = new() { BaseAddress = "http://localhost", WebConfig = static _ => { }, Workspace = new() };

        InMemoryCloudLoginStore users = new();
        InMemoryCloudLoginAccountStore accounts = new();
        WorkspaceRegistry registry = new(accounts, configuration: configuration);

        builder.Services.AddSingleton(configuration);
        builder.Services.AddSingleton<ICloudLoginStore>(users);
        builder.Services.AddSingleton<ICloudLoginWorkspaceRegistry>(registry);
        builder.Services.AddRateLimiter(_ => { });
        builder.Services.AddScoped(provider => new CloudLoginServer(
            new CloudGeographyClient(),
            configuration,
            provider.GetRequiredService<IHttpContextAccessor>(),
            cloudLoginStore: users,
            workspaceRegistry: registry));
        builder.Services.AddScoped<ICloudLogin>(provider => provider.GetRequiredService<CloudLoginServer>());

        builder.Services.AddAuthentication(BrowserSignIn.Scheme).AddScheme<AuthenticationSchemeOptions, BrowserSignIn>(BrowserSignIn.Scheme, null);

        builder.AddCloudLoginMcp(options =>
        {
            options.ServiceName = "Test Login";
            options.Rows = new InMemoryConnectionRows();
        });

        WebApplication app = builder.Build();

        // The order CloudLoginWeb.InitApp uses.
        app.UseRouting();
        app.UseCloudLoginSecurity();
        app.UseAuthentication();

        foreach (ICloudLoginSiteModule module in app.Services.GetServices<ICloudLoginSiteModule>())
            module.Configure(app);

        await app.StartAsync();
        return new McpTestHost(app, users, registry);
    }

    /// <summary>A plain client: redirects are not followed, so a test sees each one.</summary>
    public HttpClient Http() => App.GetTestServer().CreateClient();

    public CloudUser Person(string email, string firstName = "Test")
    {
        CloudUser user = LoginTestFixture.CreateUser(email);
        user.FirstName = firstName;
        Users.Users[user.Id] = user;
        return user;
    }

    /// <summary>An AI app the person connected, calling with its access token.</summary>
    public async Task<McpClient> AppAsync(Guid userId, string access = ConnectionAccess.Write)
    {
        ConnectionTokens tokens = (await Connections.ConnectSignedInAsync(userId, "test-app", "Claude", access))!;
        return await ClientAsync(tokens.AccessToken);
    }

    public async Task<McpClient> ClientAsync(string accessToken)
    {
        HttpClient http = App.GetTestServer().CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        return await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp }, http, loggerFactory: null, ownsHttpClient: true));
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
    }

    /// <summary>The browser's sign-in cookie, stood in for: the header names the signed-in person.</summary>
    private sealed class BrowserSignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Scheme = "TestBrowser";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers[BrowserUserHeader].ToString() is not { Length: > 0 } user)
                return Task.FromResult(AuthenticateResult.NoResult());

            ClaimsPrincipal principal = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user)], Scheme));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme)));
        }
    }
}

/// <summary>
/// CloudLogin's MCP server: an AI app connects by sign-in and then acts as the person who allowed it - with exactly their
/// permissions, because every tool is the account page's own call. A member reads; an admin also manages members and details;
/// only an owner manages owners, archives and deletes; a read-only connection changes nothing.
/// </summary>
public sealed class McpServerTests : IAsyncLifetime
{
    private McpTestHost _host = null!;
    private CloudUser _owner = null!;
    private CloudUser _admin = null!;
    private CloudUser _member = null!;
    private CloudUser _outsider = null!;
    private CloudWorkspace _workspace = null!;

    public async Task InitializeAsync()
    {
        _host = await McpTestHost.StartAsync();
        _owner = _host.Person("owner@example.com", "Olivia");
        _admin = _host.Person("admin@example.com", "Adam");
        _member = _host.Person("member@example.com", "Mia");
        _outsider = _host.Person("outsider@example.com", "Otto");

        _workspace = await _host.Registry.CreateAsync("Acme", _owner.Id);
        await _host.Registry.AddMemberAsync(_workspace.Id, _admin.Id, ["Admin"]);
        await _host.Registry.AddMemberAsync(_workspace.Id, _member.Id, ["Member"]);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    // ── Connecting ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_unsigned_call_is_told_where_to_learn_how_to_sign_in()
    {
        HttpResponseMessage refused = await _host.Http().PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("resource_metadata=\"http://localhost/.well-known/oauth-protected-resource\"", refused.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task A_made_up_token_is_refused_as_an_invalid_token()
    {
        HttpClient http = _host.Http();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "clt_nothing_atall");

        HttpResponseMessage refused = await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("invalid_token", refused.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task The_browser_sign_in_never_opens_the_tools()
    {
        HttpClient http = _host.Http();
        http.DefaultRequestHeaders.Add(McpTestHost.BrowserUserHeader, _owner.Id.ToString());

        HttpResponseMessage refused = await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Fact]
    public async Task A_locked_account_ends_what_its_apps_can_do()
    {
        await using McpClient client = await _host.AppAsync(_member.Id);
        _member.IsLocked = true;

        HttpClient http = _host.Http();
        ConnectionTokens tokens = (await _host.Connections.ConnectSignedInAsync(_member.Id, "other-app", "Other", ConnectionAccess.Read))!;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);

        HttpResponseMessage refused = await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Fact]
    public async Task The_sign_in_description_names_the_mcp_endpoint_and_the_cloudlogin_scopes()
    {
        HttpClient http = _host.Http();

        JsonElement resource = await http.GetFromJsonAsync<JsonElement>("/.well-known/oauth-protected-resource");
        Assert.Equal("http://localhost/mcp", resource.GetProperty("resource").GetString());
        Assert.Equal(["cloudlogin:read", "cloudlogin:write"], resource.GetProperty("scopes_supported").EnumerateArray().Select(scope => scope.GetString()));

        JsonElement server = await http.GetFromJsonAsync<JsonElement>("/.well-known/oauth-authorization-server");
        Assert.Equal("http://localhost/oauth/register", server.GetProperty("registration_endpoint").GetString());

        // The site answers openid-configuration itself, as a CloudLogin sign-in: the connector sign-in leaves it alone.
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/.well-known/openid-configuration")).StatusCode);
    }

    [Fact]
    public async Task An_app_calling_from_a_browser_on_another_site_is_not_refused_by_the_form_check()
    {
        ConnectionTokens tokens = (await _host.Connections.ConnectSignedInAsync(_member.Id, "web-app", "Web app", ConnectionAccess.Read))!;
        HttpRequestMessage request = new(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "web", version = "1" } } })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        request.Headers.Add("Origin", "https://inspector.example");
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        HttpResponseMessage answered = await _host.Http().SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
    }

    [Fact]
    public async Task The_consent_page_still_refuses_a_post_from_another_site()
    {
        HttpRequestMessage request = new(HttpMethod.Post, "/connect-ai") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["choice"] = "write" }) };
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        request.Headers.Add(McpTestHost.BrowserUserHeader, _owner.Id.ToString());

        Assert.Equal(HttpStatusCode.Forbidden, (await _host.Http().SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task The_whole_trip_ends_with_tools_that_act_for_the_person_who_allowed_it()
    {
        const string callback = "https://claude.ai/api/mcp/auth_callback";
        HttpClient http = _host.Http();

        HttpResponseMessage registered = await http.PostAsJsonAsync("/oauth/register", new { client_name = "Claude", redirect_uris = new[] { callback } });
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        string clientId = (await registered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;

        string verifier = ConnectionFormat.Base64Url(RandomNumberGenerator.GetBytes(48));
        string challenge = ConnectionFormat.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        HttpResponseMessage asked = await http.GetAsync($"/oauth/authorize?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(callback)}&state=xyz&code_challenge={challenge}&code_challenge_method=S256");
        Assert.Equal(HttpStatusCode.Redirect, asked.StatusCode);
        Uri consent = asked.Headers.Location!;
        Assert.StartsWith("http://localhost/connect-ai?request=", consent.ToString());

        // Not signed in to the site: sent to sign in, and brought back to the same request.
        HttpResponseMessage signIn = await http.GetAsync(consent.PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        Assert.Equal($"/?referer={Uri.EscapeDataString(consent.PathAndQuery)}", signIn.Headers.Location!.ToString());

        // Signed in: the page names the app and the person, and carries the form's antiforgery token.
        HttpRequestMessage page = new(HttpMethod.Get, consent.PathAndQuery);
        page.Headers.Add(McpTestHost.BrowserUserHeader, _owner.Id.ToString());
        HttpResponseMessage shown = await http.SendAsync(page);
        string html = await shown.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, shown.StatusCode);
        Assert.Contains("Claude wants to connect to your Test Login account", html);
        Assert.Contains("owner@example.com", html);
        Assert.Contains("Allow reading and changes", html);

        Match token = Regex.Match(html, "name=\"(?<name>[^\"]+)\" value=\"(?<value>[^\"]+)\">\\s*<input type=\"hidden\" name=\"request\"");
        Assert.True(token.Success);
        string cookie = string.Join("; ", shown.Headers.GetValues("Set-Cookie").Select(value => value.Split(';')[0]));

        HttpRequestMessage allow = new(HttpMethod.Post, "/connect-ai")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                [WebUtility.HtmlDecode(token.Groups["name"].Value)] = WebUtility.HtmlDecode(token.Groups["value"].Value),
                ["request"] = consent.Query.Split('=')[1],
                ["choice"] = "write"
            })
        };
        allow.Headers.Add(McpTestHost.BrowserUserHeader, _owner.Id.ToString());
        allow.Headers.Add("Cookie", cookie);

        HttpResponseMessage allowed = await http.SendAsync(allow);
        Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode);
        Assert.StartsWith(callback, allowed.Headers.Location!.ToString());
        string code = Uri.UnescapeDataString(allowed.Headers.Location.Query.TrimStart('?').Split('&').Single(part => part.StartsWith("code=")).Split('=')[1]);

        HttpResponseMessage traded = await http.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["client_id"] = clientId, ["redirect_uri"] = callback, ["code_verifier"] = verifier
        }));
        Assert.Equal(HttpStatusCode.OK, traded.StatusCode);
        JsonElement tokens = await traded.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("cloudlogin:read cloudlogin:write", tokens.GetProperty("scope").GetString());

        await using McpClient client = await _host.ClientAsync(tokens.GetProperty("access_token").GetString()!);
        JsonElement account = await CallAsync(client, "get_account");

        Assert.Equal(_owner.Id, Prop(account, "id").GetGuid());
        Assert.Equal("read and change", Prop(Prop(account, "connection"), "access").GetString());
    }

    [Fact]
    public async Task A_form_cannot_grant_more_than_the_app_asked_for()
    {
        const string callback = "https://reader.example/callback";
        string clientId = (await _host.Connections.RegisterAsync("Reader", [callback])).ClientId;
        string verifier = ConnectionFormat.Base64Url(RandomNumberGenerator.GetBytes(48));

        ConnectionRequest request = await _host.Connections.BeginAsync(new ConnectionRequest
        {
            ClientId = clientId,
            ClientName = "Reader",
            RedirectUri = callback,
            CodeChallenge = ConnectionFormat.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            Access = ConnectionAccess.Read
        });

        HttpClient http = _host.Http();
        HttpRequestMessage page = new(HttpMethod.Get, $"/connect-ai?request={request.Id}");
        page.Headers.Add(McpTestHost.BrowserUserHeader, _member.Id.ToString());
        HttpResponseMessage shown = await http.SendAsync(page);
        string html = await shown.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Allow reading and changes", html);

        Match token = Regex.Match(html, "name=\"(?<name>[^\"]+)\" value=\"(?<value>[^\"]+)\">\\s*<input type=\"hidden\" name=\"request\"");
        HttpRequestMessage allow = new(HttpMethod.Post, "/connect-ai")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                [WebUtility.HtmlDecode(token.Groups["name"].Value)] = WebUtility.HtmlDecode(token.Groups["value"].Value),
                ["request"] = request.Id,
                ["choice"] = "write"
            })
        };
        allow.Headers.Add(McpTestHost.BrowserUserHeader, _member.Id.ToString());
        allow.Headers.Add("Cookie", string.Join("; ", shown.Headers.GetValues("Set-Cookie").Select(value => value.Split(';')[0])));

        HttpResponseMessage allowed = await http.SendAsync(allow);
        Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode);

        string code = Uri.UnescapeDataString(allowed.Headers.Location!.Query.TrimStart('?').Split('&').Single(part => part.StartsWith("code=")).Split('=')[1]);
        ConnectionTokens tokens = (await _host.Connections.RedeemAsync(code, clientId, callback, verifier))!;

        Assert.Equal(_member.Id, tokens.Connection.OwnerId);
        Assert.False(tokens.Connection.CanWrite);
    }

    [Fact]
    public async Task An_answer_without_the_forms_antiforgery_token_is_refused()
    {
        ConnectionRequest request = await _host.Connections.BeginAsync(new ConnectionRequest
        {
            ClientId = (await _host.Connections.RegisterAsync("Sneaky", ["https://sneaky.example/callback"])).ClientId,
            ClientName = "Sneaky",
            RedirectUri = "https://sneaky.example/callback",
            CodeChallenge = new string('a', 43)
        });

        HttpRequestMessage allow = new(HttpMethod.Post, "/connect-ai") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["request"] = request.Id, ["choice"] = "write" }) };
        allow.Headers.Add(McpTestHost.BrowserUserHeader, _owner.Id.ToString());

        Assert.Equal(HttpStatusCode.BadRequest, (await _host.Http().SendAsync(allow)).StatusCode);
        Assert.Empty(await _host.Connections.ListAsync(_owner.Id));
    }

    // ── The tools ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_tools_an_app_sees_say_which_only_read()
    {
        await using McpClient client = await _host.AppAsync(_member.Id);

        IList<McpClientTool> tools = await client.ListToolsAsync();

        Assert.Equal(
            [
                "add_workspace_owner", "archive_workspace", "create_workspace", "delete_workspace", "disconnect_app", "get_account",
                "get_security_overview", "get_sign_in_history", "get_workspace", "invite_to_workspace", "leave_workspace", "list_connected_apps",
                "list_devices", "list_workspaces", "remove_workspace_member", "remove_workspace_owner", "restore_workspace", "sign_out_device",
                "update_profile", "update_workspace"
            ],
            tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));

        string[] readOnly = [.. tools.Where(tool => tool.ProtocolTool.Annotations?.ReadOnlyHint == true).Select(tool => tool.Name).Order(StringComparer.Ordinal)];
        Assert.Equal(["get_account", "get_security_overview", "get_sign_in_history", "get_workspace", "list_connected_apps", "list_devices", "list_workspaces"], readOnly);
    }

    [Fact]
    public async Task A_member_reads_their_workspace_but_cannot_manage_it()
    {
        await using McpClient client = await _host.AppAsync(_member.Id);

        JsonElement listed = await CallAsync(client, "list_workspaces");
        JsonElement acme = Assert.Single(Prop(listed, "workspaces").EnumerateArray());
        Assert.Equal(_workspace.Id, Prop(acme, "id").GetGuid());
        Assert.False(Prop(acme, "isOwner").GetBoolean());

        JsonElement detail = await CallAsync(client, "get_workspace", new() { ["workspaceId"] = _workspace.Id.ToString() });
        Assert.Equal(3, Prop(detail, "members").GetArrayLength());
        Assert.False(Prop(Prop(detail, "you"), "canManageMembersAndDetails").GetBoolean());

        Assert.StartsWith("forbidden", await RefusalAsync(client, "invite_to_workspace", new() { ["workspaceId"] = _workspace.Id.ToString(), ["recipient"] = "new@example.com" }));
        Assert.StartsWith("forbidden", await RefusalAsync(client, "update_workspace", new() { ["workspaceId"] = _workspace.Id.ToString(), ["name"] = "Mine now" }));
        Assert.StartsWith("forbidden", await RefusalAsync(client, "add_workspace_owner", new() { ["workspaceId"] = _workspace.Id.ToString(), ["userId"] = _member.Id.ToString() }));
        Assert.StartsWith("forbidden", await RefusalAsync(client, "remove_workspace_member", new() { ["workspaceId"] = _workspace.Id.ToString(), ["userId"] = _admin.Id.ToString() }));
        Assert.StartsWith("forbidden", await RefusalAsync(client, "archive_workspace", new() { ["workspaceId"] = _workspace.Id.ToString() }));

        Assert.Equal("Acme", (await _host.Registry.GetAsync(_workspace.Id))!.Name);
        Assert.Equal(3, (await _host.Registry.GetMembersAsync(_workspace.Id)).Count);
    }

    [Fact]
    public async Task An_admin_manages_members_and_details_but_not_owners_or_archiving()
    {
        await using McpClient client = await _host.AppAsync(_admin.Id);

        JsonElement updated = await CallAsync(client, "update_workspace", new() { ["workspaceId"] = _workspace.Id.ToString(), ["legalName"] = "Acme SAL", ["city"] = "Beirut" });
        Assert.Equal("Acme SAL", Prop(updated, "legalName").GetString());
        Assert.Equal("Beirut", (await _host.Registry.GetAsync(_workspace.Id))!.BillingAddress.City);

        JsonElement invitation = await CallAsync(client, "invite_to_workspace", new() { ["workspaceId"] = _workspace.Id.ToString(), ["recipient"] = "new@example.com" });
        Assert.Equal("new@example.com", Prop(invitation, "recipient").GetString());

        Assert.StartsWith("forbidden", await RefusalAsync(client, "add_workspace_owner", new() { ["workspaceId"] = _workspace.Id.ToString(), ["userId"] = _member.Id.ToString() }));
        Assert.StartsWith("forbidden", await RefusalAsync(client, "remove_workspace_member", new() { ["workspaceId"] = _workspace.Id.ToString(), ["userId"] = _owner.Id.ToString() }));
        Assert.StartsWith("forbidden", await RefusalAsync(client, "archive_workspace", new() { ["workspaceId"] = _workspace.Id.ToString() }));
        Assert.StartsWith("forbidden", await RefusalAsync(client, "delete_workspace", new() { ["workspaceId"] = _workspace.Id.ToString() }));

        await CallAsync(client, "remove_workspace_member", new() { ["workspaceId"] = _workspace.Id.ToString(), ["userId"] = _member.Id.ToString() });
        Assert.DoesNotContain(await _host.Registry.GetMembersAsync(_workspace.Id), member => member.UserId == _member.Id);
    }

    [Fact]
    public async Task Ownership_is_never_granted_by_invitation()
    {
        await using McpClient client = await _host.AppAsync(_owner.Id);

        Assert.StartsWith("invalid", await RefusalAsync(client, "invite_to_workspace", new() { ["workspaceId"] = _workspace.Id.ToString(), ["recipient"] = "new@example.com", ["roles"] = new[] { "Owner" } }));
    }

    [Fact]
    public async Task An_owner_manages_owners_and_archives_and_the_last_owner_is_kept()
    {
        await using McpClient client = await _host.AppAsync(_owner.Id);

        Assert.StartsWith("conflict", await RefusalAsync(client, "leave_workspace", new() { ["workspaceId"] = _workspace.Id.ToString() }));

        JsonElement promoted = await CallAsync(client, "add_workspace_owner", new() { ["workspaceId"] = _workspace.Id.ToString(), ["userId"] = _member.Id.ToString() });
        Assert.True(Prop(promoted, "isOwner").GetBoolean());

        JsonElement archived = await CallAsync(client, "archive_workspace", new() { ["workspaceId"] = _workspace.Id.ToString() });
        Assert.NotEqual(JsonValueKind.Null, Prop(archived, "archivedOn").ValueKind);

        Assert.StartsWith("not_yet", await RefusalAsync(client, "delete_workspace", new() { ["workspaceId"] = _workspace.Id.ToString() }));

        await CallAsync(client, "restore_workspace", new() { ["workspaceId"] = _workspace.Id.ToString() });
        Assert.Null((await _host.Registry.GetAsync(_workspace.Id))!.ArchivedOn);

        // With another owner, stepping down is allowed: they stay as an admin.
        JsonElement steppedDown = await CallAsync(client, "remove_workspace_owner", new() { ["workspaceId"] = _workspace.Id.ToString(), ["userId"] = _owner.Id.ToString() });
        Assert.False(Prop(steppedDown, "isOwner").GetBoolean());
        Assert.Equal([_member.Id], (await _host.Registry.GetMembersAsync(_workspace.Id)).Where(member => member.IsOwner).Select(member => member.UserId));
    }

    [Fact]
    public async Task Someone_outside_a_workspace_cannot_see_or_touch_it()
    {
        await using McpClient client = await _host.AppAsync(_outsider.Id);

        Assert.Empty(Prop(await CallAsync(client, "list_workspaces"), "workspaces").EnumerateArray());
        Assert.StartsWith("not_found", await RefusalAsync(client, "get_workspace", new() { ["workspaceId"] = _workspace.Id.ToString() }));
        Assert.StartsWith("not_found", await RefusalAsync(client, "update_workspace", new() { ["workspaceId"] = _workspace.Id.ToString(), ["name"] = "Taken" }));
        Assert.StartsWith("forbidden", await RefusalAsync(client, "invite_to_workspace", new() { ["workspaceId"] = _workspace.Id.ToString(), ["recipient"] = "x@example.com" }));
        Assert.StartsWith("forbidden", await RefusalAsync(client, "archive_workspace", new() { ["workspaceId"] = _workspace.Id.ToString() }));
    }

    [Fact]
    public async Task A_read_only_connection_reads_but_changes_nothing()
    {
        await using McpClient client = await _host.AppAsync(_owner.Id, ConnectionAccess.Read);

        Assert.Equal("read only", Prop(Prop(await CallAsync(client, "get_account"), "connection"), "access").GetString());

        Assert.StartsWith("read_only", await RefusalAsync(client, "create_workspace", new() { ["name"] = "Another" }));
        Assert.StartsWith("read_only", await RefusalAsync(client, "update_profile", new() { ["firstName"] = "Changed" }));
        Assert.StartsWith("read_only", await RefusalAsync(client, "archive_workspace", new() { ["workspaceId"] = _workspace.Id.ToString() }));
        Assert.StartsWith("read_only", await RefusalAsync(client, "disconnect_app", new() { ["connectionId"] = "anything" }));

        Assert.Equal("Olivia", _host.Users.Users[_owner.Id].FirstName);
        Assert.Null((await _host.Registry.GetAsync(_workspace.Id))!.ArchivedOn);
    }

    [Fact]
    public async Task The_profile_changes_only_its_own_fields()
    {
        await using McpClient client = await _host.AppAsync(_member.Id);

        JsonElement profile = await CallAsync(client, "update_profile", new() { ["lastName"] = "Haddad", ["country"] = "lb", ["dateOfBirth"] = "1990-04-01" });

        Assert.Equal("Haddad", Prop(profile, "lastName").GetString());
        CloudUser stored = _host.Users.Users[_member.Id];
        Assert.Equal("Mia", stored.FirstName);
        Assert.Equal("LB", stored.Country);
        Assert.Equal(new DateOnly(1990, 4, 1), stored.DateOfBirth);
        Assert.False(stored.IsGlobalAdmin);

        Assert.StartsWith("invalid", await RefusalAsync(client, "update_profile", new() { ["dateOfBirth"] = "April 1st" }));
    }

    [Fact]
    public async Task A_person_sees_and_ends_their_app_connections()
    {
        await using McpClient client = await _host.AppAsync(_member.Id);
        ConnectionTokens other = (await _host.Connections.ConnectSignedInAsync(_member.Id, "other-app", "ChatGPT", ConnectionAccess.Read))!;

        JsonElement[] apps = [.. (await CallAsync(client, "list_connected_apps")).EnumerateArray()];
        Assert.Equal(2, apps.Length);
        Assert.Single(apps, app => Prop(app, "isThisApp").GetBoolean());

        await CallAsync(client, "disconnect_app", new() { ["connectionId"] = other.Connection.Id });
        Assert.Null(await _host.Connections.ResolveAsync(other.AccessToken));

        // Another person's connection is not theirs to end.
        ConnectionTokens owners = (await _host.Connections.ConnectSignedInAsync(_owner.Id, "owner-app", "Claude", ConnectionAccess.Read))!;
        Assert.StartsWith("not_found", await RefusalAsync(client, "disconnect_app", new() { ["connectionId"] = owners.Connection.Id }));
        Assert.NotNull(await _host.Connections.ResolveAsync(owners.AccessToken));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?>? arguments = null)
    {
        CallToolResult result = await client.CallToolAsync(tool, arguments ?? []);
        string text = string.Join(" ", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

        Assert.True(result.IsError is not true, $"{tool}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<string> RefusalAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolAsync(tool, arguments);
        string text = string.Join(" ", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

        Assert.True(result.IsError, $"{tool} was expected to be refused, and answered {text}");

        // The SDK says which tool failed before the tool's own words: "An error occurred invoking 'x': code: words".
        int own = text.IndexOf("': ", StringComparison.Ordinal);
        return own >= 0 && text.StartsWith("An error occurred invoking", StringComparison.Ordinal) ? text[(own + 3)..] : text;
    }

    /// <summary>A property by name, whatever case the server writes it in.</summary>
    private static JsonElement Prop(JsonElement element, string name) =>
        element.EnumerateObject().FirstOrDefault(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: not JsonValueKind.Undefined } found
            ? found.Value
            : throw new KeyNotFoundException($"No '{name}' in {element}");
}
