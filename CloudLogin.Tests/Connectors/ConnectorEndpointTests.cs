using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngryMonkey.CloudLogin.Connectors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static CloudLogin.Tests.Connectors.ConnectorTestKit;

namespace CloudLogin.Tests.Connectors;

/// <summary>
/// The connector sign-in as an app meets it over HTTP: the discovery documents, registering, the person being sent to be asked,
/// trading codes and refresh tokens, Angry Monkey's own apps connecting, and letting go - with every refusal an app can be given.
/// </summary>
public sealed class ConnectorEndpointTests : IAsyncLifetime
{
    private readonly ManualClock _clock = new();
    private WebApplication? _app;
    private HttpClient _http = default!;
    private IConnectionStore _store = default!;
    private readonly Guid _person = Guid.NewGuid();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
    }

    private async Task StartAsync(Action<SignInSettings>? configure = null, int maximumPerOwner = 50)
    {
        SignInSettings options = new();
        configure?.Invoke(options);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddSingleton<IConnectionStore>(new ConnectionStore(new InMemoryConnectionRows(), Tokens(maximumPerOwner), _clock));

        _app = builder.Build();
        _app.MapConnectorSignIn(options.Build());
        _app.MapGet("/mcp", () => "the resource");
        await _app.StartAsync();

        _http = _app.GetTestClient();
        _store = _app.Services.GetRequiredService<IConnectionStore>();
    }

    private async Task<string> RegisterAsync(params string[] redirects)
    {
        HttpResponseMessage registered = await _http.PostAsJsonAsync(ConnectorPaths.Register, new { client_name = "Claude", redirect_uris = redirects.Length == 0 ? [Callback] : redirects });
        return (await registered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;
    }

    private Task<HttpResponseMessage> AuthorizeAsync(string clientId, string challenge, string redirect = Callback, string? extra = null) =>
        _http.GetAsync($"{ConnectorPaths.Authorize}?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(redirect)}&state=s1&code_challenge={challenge}&code_challenge_method=S256{extra}");

    private Task<HttpResponseMessage> TokenAsync(Dictionary<string, string> form) => _http.PostAsync(ConnectorPaths.Token, new FormUrlEncodedContent(form));

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task AssertOAuthErrorAsync(HttpResponseMessage response, HttpStatusCode status, string error)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(error, (await JsonAsync(response)).GetProperty("error").GetString());
    }

    /// <summary>Through the endpoints, the way an app does it: registered, asked, allowed by the person, code traded.</summary>
    private async Task<(string ClientId, JsonElement Tokens)> ConnectAsync(string scope = "things:read things:write")
    {
        string clientId = await RegisterAsync();
        (string verifier, string challenge) = Pkce();

        HttpResponseMessage asked = await AuthorizeAsync(clientId, challenge, extra: $"&scope={Uri.EscapeDataString(scope)}");
        string requestId = QueryValue(asked.Headers.Location!.ToString(), "request")!;
        string code = QueryValue((await _store.ApproveAsync(requestId, _person, ConnectionAccess.Write))!.RedirectUrl, "code")!;

        HttpResponseMessage traded = await TokenAsync(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["client_id"] = clientId, ["redirect_uri"] = Callback, ["code_verifier"] = verifier });
        Assert.Equal(HttpStatusCode.OK, traded.StatusCode);
        return (clientId, await JsonAsync(traded));
    }

    // ---------------------------------------------------------------- settings refused on startup

    public static TheoryData<string, string, int> RefusedSettings => new()
    {
        { "", "/mcp", 30 },
        { "  ", "/mcp", 30 },
        { "Example", "mcp", 30 },
        { "Example", "/", 30 },
        { "Example", "/mcp/", 30 },
        { "Example", "//mcp", 30 },
        { "Example", "", 30 },
        { "Example", "/mcp", 0 },
        { "Example", "/mcp", -1 }
    };

    [Theory]
    [MemberData(nameof(RefusedSettings))]
    public void A_service_with_settings_an_app_could_not_use_does_not_start(string serviceName, string resourcePath, int registrationsPerMinute)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        WebApplication app = builder.Build();

        Assert.ThrowsAny<ArgumentException>(() => app.MapConnectorSignIn(new ConnectorSignInOptions
        {
            ServiceName = serviceName,
            ResourcePath = resourcePath,
            RegistrationsPerMinute = registrationsPerMinute,
            ConsentAddress = (_, _) => "/consent"
        }));
    }

    // ---------------------------------------------------------------- discovery

    [Theory]
    [InlineData(ConnectorPaths.ResourceMetadata)]
    [InlineData(ConnectorPaths.ResourceMetadata + "/mcp")]
    public async Task The_resource_says_where_people_sign_in_from_both_places_an_app_looks(string path)
    {
        await StartAsync();

        JsonElement resource = await _http.GetFromJsonAsync<JsonElement>(path);

        Assert.Equal("https://mcp.example.test/mcp", resource.GetProperty("resource").GetString());
        Assert.Equal(["https://mcp.example.test"], resource.GetProperty("authorization_servers").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(["things:read", "things:write"], resource.GetProperty("scopes_supported").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(["header"], resource.GetProperty("bearer_methods_supported").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal("Example", resource.GetProperty("resource_name").GetString());
    }

    [Theory]
    [InlineData(ConnectorPaths.ServerMetadata)]
    [InlineData(ConnectorPaths.ServerMetadata + "/mcp")]
    [InlineData("/.well-known/openid-configuration")]
    public async Task The_sign_in_says_what_it_offers_from_every_place_an_app_looks(string path)
    {
        await StartAsync();

        JsonElement server = await _http.GetFromJsonAsync<JsonElement>(path);

        Assert.Equal("https://mcp.example.test", server.GetProperty("issuer").GetString());
        Assert.Equal("https://mcp.example.test/oauth/authorize", server.GetProperty("authorization_endpoint").GetString());
        Assert.Equal("https://mcp.example.test/oauth/token", server.GetProperty("token_endpoint").GetString());
        Assert.Equal("https://mcp.example.test/oauth/register", server.GetProperty("registration_endpoint").GetString());
        Assert.Equal("https://mcp.example.test/oauth/revoke", server.GetProperty("revocation_endpoint").GetString());
        Assert.Equal(["S256"], server.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(["code"], server.GetProperty("response_types_supported").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(["none"], server.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(["authorization_code", "refresh_token"], server.GetProperty("grant_types_supported").EnumerateArray().Select(value => value.GetString()));
    }

    [Fact]
    public async Task A_host_answering_openid_configuration_itself_keeps_it()
    {
        await StartAsync(options => options.OpenIdConfiguration = false);

        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/.well-known/openid-configuration")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync(ConnectorPaths.ServerMetadata)).StatusCode);
    }

    [Fact]
    public async Task What_the_service_left_empty_is_left_out_not_sent_as_null()
    {
        await StartAsync();

        string resource = await _http.GetStringAsync(ConnectorPaths.ResourceMetadata);
        string server = await _http.GetStringAsync(ConnectorPaths.ServerMetadata);

        Assert.DoesNotContain("resource_documentation", resource);
        Assert.DoesNotContain("service_documentation", server);
        Assert.DoesNotContain("null", resource);
        Assert.DoesNotContain("null", server);
    }

    [Fact]
    public async Task A_documentation_address_is_given_when_the_service_has_one()
    {
        await StartAsync(options => options.DocumentationUrl = "https://docs.example.test/connect");

        Assert.Equal("https://docs.example.test/connect", (await _http.GetFromJsonAsync<JsonElement>(ConnectorPaths.ResourceMetadata)).GetProperty("resource_documentation").GetString());
        Assert.Equal("https://docs.example.test/connect", (await _http.GetFromJsonAsync<JsonElement>(ConnectorPaths.ServerMetadata)).GetProperty("service_documentation").GetString());
    }

    [Fact]
    public async Task Without_a_public_address_the_address_asked_at_is_used_and_a_trailing_slash_never_doubles()
    {
        await StartAsync(options => options.PublicOrigin = null);
        Assert.Equal("http://localhost/mcp", (await _http.GetFromJsonAsync<JsonElement>(ConnectorPaths.ResourceMetadata)).GetProperty("resource").GetString());

        await _app!.DisposeAsync();
        await StartAsync(options => options.PublicOrigin = _ => "https://mcp.example.test/");
        Assert.Equal("https://mcp.example.test/oauth/token", (await _http.GetFromJsonAsync<JsonElement>(ConnectorPaths.ServerMetadata)).GetProperty("token_endpoint").GetString());
    }

    [Fact]
    public async Task A_resource_at_another_path_is_described_there()
    {
        await StartAsync(options => options.ResourcePath = "/api/mcp");

        JsonElement resource = await _http.GetFromJsonAsync<JsonElement>(ConnectorPaths.ResourceMetadata + "/api/mcp");

        Assert.Equal("https://mcp.example.test/api/mcp", resource.GetProperty("resource").GetString());
    }

    [Theory]
    [InlineData(ConnectorPaths.ResourceMetadata)]
    [InlineData(ConnectorPaths.Register)]
    [InlineData(ConnectorPaths.Token)]
    [InlineData(ConnectorPaths.Revoke)]
    public async Task An_app_running_in_a_browser_may_read_and_call_the_sign_in_from_its_own_address(string path)
    {
        await StartAsync();

        using HttpRequestMessage preflight = new(HttpMethod.Options, path);
        preflight.Headers.Add("Origin", "https://claude.ai");
        HttpResponseMessage answer = await _http.SendAsync(preflight);

        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        Assert.Equal("*", answer.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("POST", answer.Headers.GetValues("Access-Control-Allow-Methods").Single());
        Assert.Contains("Authorization", answer.Headers.GetValues("Access-Control-Allow-Headers").Single());
    }

    [Fact]
    public async Task Where_the_person_is_sent_and_the_resource_itself_are_not_opened_to_every_site()
    {
        await StartAsync();

        HttpResponseMessage resource = await _http.GetAsync("/mcp");
        HttpResponseMessage authorize = await _http.GetAsync(ConnectorPaths.Authorize);

        Assert.False(resource.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(authorize.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public void An_unsigned_call_is_told_where_to_sign_in_with_or_without_why()
    {
        ConnectorSignInOptions options = new SignInSettings().Build();

        Assert.Equal("Bearer resource_metadata=\"https://mcp.example.test/.well-known/oauth-protected-resource\"", ConnectorSignIn.Challenge(new DefaultHttpContext(), options));
    }

    [Theory]
    [InlineData("/.well-known/oauth-protected-resource", true)]
    [InlineData("/.well-known/oauth-authorization-server/mcp", true)]
    [InlineData("/oauth/token", true)]
    [InlineData("/oauth", true)]
    [InlineData("/mcp", false)]
    [InlineData("/oauthx", false)]
    [InlineData("/api/oauth/token", false)]
    public void Only_the_ways_of_connecting_are_open_without_a_token(string path, bool open) =>
        Assert.Equal(open, ConnectorSignIn.IsOpen(path));

    // ---------------------------------------------------------------- registering

    [Fact]
    public async Task An_app_registers_and_is_told_how_it_will_be_treated()
    {
        await StartAsync();

        HttpResponseMessage registered = await _http.PostAsJsonAsync(ConnectorPaths.Register, new { client_name = "Claude", redirect_uris = new[] { Callback } });
        JsonElement client = await JsonAsync(registered);

        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        Assert.StartsWith("exa_", client.GetProperty("client_id").GetString());
        Assert.Equal("Claude", client.GetProperty("client_name").GetString());
        Assert.Equal([Callback], client.GetProperty("redirect_uris").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal("none", client.GetProperty("token_endpoint_auth_method").GetString());
        Assert.Equal(_clock.GetUtcNow().ToUnixTimeSeconds(), client.GetProperty("client_id_issued_at").GetInt64());
        Assert.False(client.TryGetProperty("client_secret", out _));
    }

    [Theory]
    [InlineData("{\"client_name\":\"Claude\"}")]
    [InlineData("{\"client_name\":\"Claude\",\"redirect_uris\":[]}")]
    [InlineData("{\"client_name\":\"Claude\",\"redirect_uris\":[\"javascript:alert(1)\"]}")]
    [InlineData("{\"client_name\":\"Claude\",\"redirect_uris\":[\"http://example.com/cb\"]}")]
    public async Task An_app_with_no_safe_address_to_be_sent_back_to_is_not_registered(string body)
    {
        await StartAsync();

        HttpResponseMessage response = await _http.PostAsync(ConnectorPaths.Register, new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        await AssertOAuthErrorAsync(response, HttpStatusCode.BadRequest, "invalid_redirect_uri");
    }

    [Fact]
    public async Task One_place_registers_only_so_many_apps_a_minute()
    {
        await StartAsync(options => options.RegistrationsPerMinute = 2);

        Assert.Equal(HttpStatusCode.Created, (await _http.PostAsJsonAsync(ConnectorPaths.Register, new { redirect_uris = new[] { Callback } })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await _http.PostAsJsonAsync(ConnectorPaths.Register, new { redirect_uris = new[] { Callback } })).StatusCode);
        await AssertOAuthErrorAsync(await _http.PostAsJsonAsync(ConnectorPaths.Register, new { redirect_uris = new[] { Callback } }), HttpStatusCode.TooManyRequests, "temporarily_unavailable");

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.Created, (await _http.PostAsJsonAsync(ConnectorPaths.Register, new { redirect_uris = new[] { Callback } })).StatusCode);
    }

    [Fact]
    public async Task Two_services_in_one_process_count_registrations_on_their_own()
    {
        await StartAsync(options => options.RegistrationsPerMinute = 1);
        HttpClient first = _http;
        WebApplication firstApp = _app!;

        await StartAsync(options => options.RegistrationsPerMinute = 1);

        Assert.Equal(HttpStatusCode.Created, (await first.PostAsJsonAsync(ConnectorPaths.Register, new { redirect_uris = new[] { Callback } })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await _http.PostAsJsonAsync(ConnectorPaths.Register, new { redirect_uris = new[] { Callback } })).StatusCode);

        await firstApp.DisposeAsync();
    }

    // ---------------------------------------------------------------- the person is sent to be asked

    [Fact]
    public async Task The_person_is_sent_to_the_services_page_with_what_the_app_asked_for()
    {
        await StartAsync();
        string clientId = await RegisterAsync();
        (_, string challenge) = Pkce();

        HttpResponseMessage asked = await AuthorizeAsync(clientId, challenge, extra: "&scope=things:read");

        Assert.Equal(HttpStatusCode.Redirect, asked.StatusCode);
        ConnectionRequest request = (await _store.FindRequestAsync(QueryValue(asked.Headers.Location!.ToString(), "request")))!;
        Assert.Equal((clientId, "Claude", Callback, "s1", challenge, ConnectionAccess.Read), (request.ClientId, request.ClientName, request.RedirectUri, request.State, request.CodeChallenge, request.Access));
    }

    [Fact]
    public async Task An_app_that_did_not_register_or_asks_to_be_sent_elsewhere_sends_the_person_nowhere()
    {
        await StartAsync(options => options.ServiceName = "Example <b>Bold</b>");
        string clientId = await RegisterAsync();
        (_, string challenge) = Pkce();

        HttpResponseMessage unknown = await AuthorizeAsync("exa_ffffffffffffffffffffffff", challenge);
        HttpResponseMessage elsewhere = await AuthorizeAsync(clientId, challenge, "https://evil.example/cb");

        foreach (HttpResponseMessage page in new[] { unknown, elsewhere })
        {
            Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
            Assert.Null(page.Headers.Location);
            Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);

            string html = await page.Content.ReadAsStringAsync();
            Assert.Contains("Example &lt;b&gt;Bold&lt;/b&gt;", html);
            Assert.DoesNotContain("<b>Bold</b>", html);
            Assert.Contains("noindex", html);
        }
    }

    [Theory]
    [InlineData("token", "unsupported_response_type")]
    [InlineData("", "unsupported_response_type")]
    public async Task An_app_asking_for_anything_but_a_code_is_sent_back_told_so(string responseType, string error)
    {
        await StartAsync();
        string clientId = await RegisterAsync();
        (_, string challenge) = Pkce();

        HttpResponseMessage asked = await _http.GetAsync($"{ConnectorPaths.Authorize}?response_type={responseType}&client_id={clientId}&redirect_uri={Uri.EscapeDataString(Callback)}&state=s1&code_challenge={challenge}");

        Assert.Equal(HttpStatusCode.Redirect, asked.StatusCode);
        Assert.StartsWith(Callback, asked.Headers.Location!.ToString());
        Assert.Equal(error, QueryValue(asked.Headers.Location.ToString(), "error"));
        Assert.Equal("s1", QueryValue(asked.Headers.Location.ToString(), "state"));
    }

    public static TheoryData<string> ChallengesRefused => new()
    {
        "",
        "&code_challenge=",
        "&code_challenge=" + new string('a', 42),
        "&code_challenge=" + new string('a', 44),
        "&code_challenge=" + new string('a', 42) + "%2B",
        "&code_challenge=" + new string('a', 42) + "%3D",
        "&code_challenge=" + new string('a', 43) + "&code_challenge_method=plain",
        "&code_challenge=" + new string('a', 43) + "&code_challenge_method=s256"
    };

    [Theory]
    [MemberData(nameof(ChallengesRefused))]
    public async Task An_app_that_does_not_prove_itself_with_s256_is_sent_back_told_so(string challengeQuery)
    {
        await StartAsync();
        string clientId = await RegisterAsync();

        HttpResponseMessage asked = await _http.GetAsync($"{ConnectorPaths.Authorize}?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(Callback)}&state=s1{challengeQuery}");

        Assert.Equal(HttpStatusCode.Redirect, asked.StatusCode);
        Assert.Equal("invalid_request", QueryValue(asked.Headers.Location!.ToString(), "error"));
        Assert.Equal("s1", QueryValue(asked.Headers.Location.ToString(), "state"));
    }

    [Fact]
    public async Task A_challenge_without_a_method_is_taken_as_s256()
    {
        await StartAsync();
        string clientId = await RegisterAsync();
        (_, string challenge) = Pkce();

        HttpResponseMessage asked = await _http.GetAsync($"{ConnectorPaths.Authorize}?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(Callback)}&code_challenge={challenge}");

        Assert.StartsWith("https://app.example.test/connect", asked.Headers.Location!.ToString());
    }

    [Fact]
    public async Task A_state_too_long_to_be_one_is_not_kept()
    {
        await StartAsync();
        string clientId = await RegisterAsync();
        (_, string challenge) = Pkce();

        HttpResponseMessage asked = await _http.GetAsync($"{ConnectorPaths.Authorize}?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(Callback)}&state={new string('s', 2001)}&code_challenge={challenge}");

        Assert.Null((await _store.FindRequestAsync(QueryValue(asked.Headers.Location!.ToString(), "request")))!.State);
    }

    [Fact]
    public async Task An_app_on_this_machine_is_asked_for_on_whatever_port_it_listens_on_now()
    {
        await StartAsync();
        string clientId = await RegisterAsync("http://127.0.0.1:3000/callback");
        (_, string challenge) = Pkce();

        HttpResponseMessage asked = await AuthorizeAsync(clientId, challenge, "http://127.0.0.1:52011/callback");

        Assert.StartsWith("https://app.example.test/connect", asked.Headers.Location!.ToString());
    }

    // ---------------------------------------------------------------- tokens

    [Fact]
    public async Task Tokens_are_never_kept_by_a_cache_on_the_way()
    {
        await StartAsync();

        HttpResponseMessage refused = await TokenAsync(new() { ["grant_type"] = "authorization_code", ["code"] = "nothing" });
        (_, JsonElement tokens) = await ConnectAsync();

        Assert.Equal("no-store", refused.Headers.CacheControl!.ToString());
        Assert.Equal("no-cache", refused.Headers.Pragma.ToString());
        Assert.Equal("Bearer", tokens.GetProperty("token_type").GetString());
        Assert.Equal(3600, tokens.GetProperty("expires_in").GetInt32());
        Assert.Equal("things:read things:write", tokens.GetProperty("scope").GetString());
        Assert.False(tokens.TryGetProperty("issued_token_type", out _));
    }

    [Fact]
    public async Task Tokens_are_asked_for_with_a_form()
    {
        await StartAsync();

        HttpResponseMessage response = await _http.PostAsJsonAsync(ConnectorPaths.Token, new { grant_type = "authorization_code", code = "x" });

        await AssertOAuthErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request");
    }

    [Theory]
    [InlineData("client_credentials")]
    [InlineData("password")]
    [InlineData("")]
    public async Task Only_codes_and_refresh_tokens_are_traded(string grant)
    {
        await StartAsync();

        await AssertOAuthErrorAsync(await TokenAsync(new() { ["grant_type"] = grant }), HttpStatusCode.BadRequest, "unsupported_grant_type");
    }

    [Theory]
    [InlineData("authorization_code")]
    [InlineData("refresh_token")]
    public async Task A_code_or_refresh_token_that_is_not_good_is_refused_alike(string grant)
    {
        await StartAsync();

        await AssertOAuthErrorAsync(await TokenAsync(new() { ["grant_type"] = grant, ["code"] = "exc_x", ["refresh_token"] = "exr_x", ["client_id"] = "exa_x" }), HttpStatusCode.BadRequest, "invalid_grant");
    }

    [Fact]
    public async Task An_app_renews_its_tokens_and_the_refresh_token_it_used_is_spent()
    {
        await StartAsync();
        (string clientId, JsonElement first) = await ConnectAsync();
        string refresh = first.GetProperty("refresh_token").GetString()!;

        HttpResponseMessage renewed = await TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = clientId });
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        Assert.NotEqual(refresh, (await JsonAsync(renewed)).GetProperty("refresh_token").GetString());

        await AssertOAuthErrorAsync(await TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = clientId }), HttpStatusCode.BadRequest, "invalid_grant");
    }

    [Fact]
    public async Task A_person_with_too_many_connections_is_not_connected_again()
    {
        await StartAsync(maximumPerOwner: 1);
        await ConnectAsync();

        string clientId = await RegisterAsync();
        (string verifier, string challenge) = Pkce();
        string requestId = QueryValue((await AuthorizeAsync(clientId, challenge)).Headers.Location!.ToString(), "request")!;
        string code = QueryValue((await _store.ApproveAsync(requestId, _person, ConnectionAccess.Write))!.RedirectUrl, "code")!;

        await AssertOAuthErrorAsync(await TokenAsync(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["client_id"] = clientId, ["redirect_uri"] = Callback, ["code_verifier"] = verifier }), HttpStatusCode.BadRequest, "invalid_grant");
    }

    // ---------------------------------------------------------------- Angry Monkey's own apps

    private Task StartTrustingAsync(Guid owner, int maximumPerOwner = 50) => StartAsync(options => options.SignedInApps = (_, token, _) =>
        Task.FromResult(token == "good-token" ? new SignedInApp(owner, "ExampleStudio", "Example Studio") : null), maximumPerOwner);

    private Task<HttpResponseMessage> ExchangeAsync(string token, string? type = TokenExchange.AccessTokenType, string? scope = null)
    {
        Dictionary<string, string> form = new() { ["grant_type"] = TokenExchange.GrantType, ["subject_token"] = token };

        if (type is not null)
            form["subject_token_type"] = type;

        if (scope is not null)
            form["scope"] = scope;

        return TokenAsync(form);
    }

    [Fact]
    public async Task An_angry_monkey_app_connects_with_what_it_asked_for_and_is_told_the_token_type()
    {
        await StartTrustingAsync(_person);

        HttpResponseMessage response = await ExchangeAsync("good-token", scope: "things:read");
        JsonElement tokens = await JsonAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("things:read", tokens.GetProperty("scope").GetString());
        Assert.Equal(TokenExchange.AccessTokenType, tokens.GetProperty("issued_token_type").GetString());
        Assert.False((await _store.ResolveAsync(tokens.GetProperty("access_token").GetString()))!.CanWrite);
    }

    [Fact]
    public async Task A_subject_token_type_need_not_be_named_but_must_be_an_access_token_when_it_is()
    {
        await StartTrustingAsync(_person);

        Assert.Equal(HttpStatusCode.OK, (await ExchangeAsync("good-token", type: null)).StatusCode);
        await AssertOAuthErrorAsync(await ExchangeAsync("good-token", type: "urn:ietf:params:oauth:token-type:id_token"), HttpStatusCode.BadRequest, "invalid_request");
    }

    [Fact]
    public async Task An_exchange_without_a_token_or_with_one_too_long_to_be_one_is_refused_unread()
    {
        int asked = 0;
        await StartAsync(options => options.SignedInApps = (_, _, _) =>
        {
            asked++;
            return Task.FromResult<SignedInApp?>(null);
        });

        await AssertOAuthErrorAsync(await ExchangeAsync(""), HttpStatusCode.BadRequest, "invalid_request");
        await AssertOAuthErrorAsync(await ExchangeAsync(new string('a', 8193)), HttpStatusCode.BadRequest, "invalid_request");
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task An_app_the_service_does_not_trust_or_that_names_nobody_is_refused()
    {
        await StartTrustingAsync(Guid.Empty);

        await AssertOAuthErrorAsync(await ExchangeAsync("someone-elses-token"), HttpStatusCode.BadRequest, "invalid_grant");
        await AssertOAuthErrorAsync(await ExchangeAsync("good-token"), HttpStatusCode.BadRequest, "invalid_grant");
    }

    [Fact]
    public async Task An_angry_monkey_app_is_refused_when_the_person_has_as_many_connections_as_they_may()
    {
        await StartTrustingAsync(_person, maximumPerOwner: 1);
        await ConnectAsync();

        await AssertOAuthErrorAsync(await ExchangeAsync("good-token"), HttpStatusCode.BadRequest, "invalid_grant");
    }

    // ---------------------------------------------------------------- letting go

    [Fact]
    public async Task An_app_lets_go_and_its_tokens_stop_working()
    {
        await StartAsync();
        (_, JsonElement tokens) = await ConnectAsync();
        string access = tokens.GetProperty("access_token").GetString()!;

        HttpResponseMessage revoked = await _http.PostAsync(ConnectorPaths.Revoke, new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = access, ["token_type_hint"] = "access_token" }));

        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Null(await _store.ResolveAsync(access));
    }

    [Fact]
    public async Task Letting_go_is_answered_the_same_whether_there_was_anything_to_let_go_of()
    {
        await StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync(ConnectorPaths.Revoke, new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = "nothing" }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync(ConnectorPaths.Revoke, new StringContent("{}", System.Text.Encoding.UTF8, "application/json"))).StatusCode);
    }
}
