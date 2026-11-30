using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AngryMonkey.CloudLogin.Connectors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CloudLogin.Tests;

/// <summary>
/// The shared connector sign-in, for a service of its own prefix: an app reads where to sign in, registers, asks, the person
/// answers on the service's consent page, and the app trades the code for tokens written the service's way.
/// </summary>
public sealed class ConnectorSignInTests
{
    private const string Callback = "https://claude.ai/api/mcp/auth_callback";

    private static readonly ConnectorTokens Tokens = new("ex", "things:read", "things:write");

    private static async Task<(WebApplication App, HttpClient Http, IConnectionStore Store)> StartAsync(Func<HttpContext, string, CancellationToken, Task<SignedInApp?>>? signedInApps = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IConnectionStore>(new ConnectionStore(new InMemoryConnectionRows(), Tokens));

        WebApplication app = builder.Build();
        app.MapConnectorSignIn(new ConnectorSignInOptions
        {
            ServiceName = "Example",
            PublicOrigin = _ => "https://mcp.example.test",
            ConsentAddress = (_, request) => $"https://app.example.test/connect?request={request.Id}",
            SignedInApps = signedInApps
        });

        await app.StartAsync();
        HttpClient http = app.GetTestClient();
        return (app, http, app.Services.GetRequiredService<IConnectionStore>());
    }

    private static (string Verifier, string Challenge) Pkce()
    {
        string verifier = ConnectionFormat.Base64Url(RandomNumberGenerator.GetBytes(48));
        return (verifier, ConnectionFormat.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    [Fact]
    public void Scopes_are_read_as_the_most_they_ask_for()
    {
        Assert.Equal(ConnectionAccess.Read, Tokens.AccessOf("things:read"));
        Assert.Equal(ConnectionAccess.Write, Tokens.AccessOf("things:read things:write"));
        Assert.Equal(ConnectionAccess.Write, Tokens.AccessOf(null));
        Assert.Equal("things:read things:write", Tokens.ScopeOf(ConnectionAccess.Write));
        Assert.Equal(("ext_", "exr_", "exc_", "exa_"), (Tokens.AccessPrefix, Tokens.RefreshPrefix, Tokens.CodePrefix, Tokens.ClientPrefix));
    }

    [Fact]
    public async Task An_app_connects_end_to_end_with_tokens_written_the_services_way()
    {
        (WebApplication app, HttpClient http, IConnectionStore store) = await StartAsync();
        await using WebApplication running = app;

        JsonElement server = await http.GetFromJsonAsync<JsonElement>(ConnectorPaths.ServerMetadata);
        Assert.Equal("https://mcp.example.test/oauth/authorize", server.GetProperty("authorization_endpoint").GetString());
        Assert.Equal("https://mcp.example.test/mcp", (await http.GetFromJsonAsync<JsonElement>(ConnectorPaths.ResourceMetadata)).GetProperty("resource").GetString());

        HttpResponseMessage registered = await http.PostAsJsonAsync(ConnectorPaths.Register, new { client_name = "Claude", redirect_uris = new[] { Callback } });
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        string clientId = (await registered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;
        Assert.StartsWith("exa_", clientId);

        (string verifier, string challenge) = Pkce();
        HttpResponseMessage asked = await http.GetAsync($"{ConnectorPaths.Authorize}?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(Callback)}&state=s1&code_challenge={challenge}&code_challenge_method=S256&scope=things:read");
        Assert.Equal(HttpStatusCode.Redirect, asked.StatusCode);
        Assert.StartsWith("https://app.example.test/connect?request=", asked.Headers.Location!.ToString());

        string requestId = asked.Headers.Location.Query.Split('=')[1];
        Assert.Equal(ConnectionAccess.Read, (await store.FindRequestAsync(requestId))!.Access);

        Uri back = new((await store.ApproveAsync(requestId, Guid.NewGuid(), ConnectionAccess.Write))!.RedirectUrl);
        string code = System.Web.HttpUtility.ParseQueryString(back.Query)["code"]!;
        Assert.StartsWith("exc_", code);

        HttpResponseMessage traded = await http.PostAsync(ConnectorPaths.Token, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = clientId,
            ["redirect_uri"] = Callback,
            ["code_verifier"] = verifier
        }));

        JsonElement tokens = await traded.Content.ReadFromJsonAsync<JsonElement>();
        Assert.StartsWith("ext_", tokens.GetProperty("access_token").GetString());
        Assert.StartsWith("exr_", tokens.GetProperty("refresh_token").GetString());

        // The app asked to read only: the person cannot give it more.
        Assert.Equal("things:read", tokens.GetProperty("scope").GetString());
        Assert.False((await store.ResolveAsync(tokens.GetProperty("access_token").GetString()))!.CanWrite);

        // A code is good once.
        HttpResponseMessage again = await http.PostAsync(ConnectorPaths.Token, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = clientId,
            ["redirect_uri"] = Callback,
            ["code_verifier"] = verifier
        }));
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
    }

    [Fact]
    public async Task An_app_that_did_not_register_is_sent_nowhere()
    {
        (WebApplication app, HttpClient http, _) = await StartAsync();
        await using WebApplication running = app;

        HttpResponseMessage asked = await http.GetAsync($"{ConnectorPaths.Authorize}?response_type=code&client_id=exa_unknown&redirect_uri={Uri.EscapeDataString("https://evil.test/")}&code_challenge={new string('a', 43)}");

        Assert.Equal(HttpStatusCode.BadRequest, asked.StatusCode);
        Assert.Contains("not known to Example", await asked.Content.ReadAsStringAsync());
    }

    [Fact]
    public void An_unsigned_call_is_told_where_to_sign_in()
    {
        Microsoft.AspNetCore.Http.DefaultHttpContext context = new();

        string challenge = ConnectorSignIn.Challenge(context, new ConnectorSignInOptions
        {
            ServiceName = "Example",
            PublicOrigin = _ => "https://mcp.example.test",
            ConsentAddress = (_, _) => string.Empty
        }, "error=\"invalid_token\"");

        Assert.Equal("Bearer resource_metadata=\"https://mcp.example.test/.well-known/oauth-protected-resource\", error=\"invalid_token\"", challenge);
    }
    [Fact]
    public async Task An_angry_monkey_app_connects_the_person_signed_in_to_it_with_nothing_to_allow()
    {
        Guid person = Guid.NewGuid();

        // Stands for the service checking the Angry Monkey token: only "good-token", from the app it trusts.
        (WebApplication app, HttpClient http, IConnectionStore store) = await StartAsync((_, token, _) =>
            Task.FromResult(token == "good-token" ? new SignedInApp(person, "ExampleStudio", "Example Studio") : null));
        await using WebApplication running = app;

        using JsonDocument metadata = JsonDocument.Parse(await http.GetStringAsync(ConnectorPaths.ServerMetadata));
        Assert.Contains(TokenExchange.GrantType, metadata.RootElement.GetProperty("grant_types_supported").EnumerateArray().Select(grant => grant.GetString()));

        Task<HttpResponseMessage> Exchange(string token) => http.PostAsync(ConnectorPaths.Token, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = TokenExchange.GrantType,
            ["subject_token"] = token,
            ["subject_token_type"] = TokenExchange.AccessTokenType,
            ["scope"] = "things:read things:write"
        }));

        using HttpResponseMessage refused = await Exchange("someone-elses-token");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        using HttpResponseMessage first = await Exchange("good-token");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using JsonDocument tokens = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        string access = tokens.RootElement.GetProperty("access_token").GetString()!;
        string refresh = tokens.RootElement.GetProperty("refresh_token").GetString()!;
        Assert.StartsWith("ext_", access);
        Assert.Equal("things:read things:write", tokens.RootElement.GetProperty("scope").GetString());

        AngryMonkey.CloudLogin.Connectors.ConnectionInfo connection = Assert.IsType<AngryMonkey.CloudLogin.Connectors.ConnectionInfo>(await store.ResolveAsync(access));
        Assert.Equal((person, "ExampleStudio", "Example Studio", true), (connection.OwnerId, connection.ClientId, connection.ClientName, connection.CanWrite));

        // It renews like any connection, by the app's own id.
        using HttpResponseMessage renewed = await http.PostAsync(ConnectorPaths.Token, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refresh,
            ["client_id"] = "ExampleStudio"
        }));
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);

        // Connecting again is the same connection, with new tokens: one for each app, however often.
        using HttpResponseMessage again = await Exchange("good-token");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Single(await store.ListAsync(person));
    }

    [Fact]
    public async Task Without_trusted_apps_a_token_exchange_is_not_offered()
    {
        (WebApplication app, HttpClient http, _) = await StartAsync();
        await using WebApplication running = app;

        using JsonDocument metadata = JsonDocument.Parse(await http.GetStringAsync(ConnectorPaths.ServerMetadata));
        Assert.DoesNotContain(TokenExchange.GrantType, metadata.RootElement.GetProperty("grant_types_supported").EnumerateArray().Select(grant => grant.GetString()));

        using HttpResponseMessage response = await http.PostAsync(ConnectorPaths.Token, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = TokenExchange.GrantType,
            ["subject_token"] = "good-token"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("unsupported_grant_type", await response.Content.ReadAsStringAsync());
    }
}
