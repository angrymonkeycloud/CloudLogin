using System.Net;
using System.Net.Http.Json;
using System.Text;

namespace AngryMonkey.CloudLogin.Tests;

/// <summary>
/// Apps build <see cref="CloudLoginClient"/> from the same sources as the login, and a login can be updated after its apps. Against a
/// login without the current addresses the client falls back to the older ones.
/// </summary>
public class OlderAddressFallbackTests
{
    private static readonly Guid UserId = Guid.Parse("6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b");

    [Fact]
    public async Task Against_a_login_without_the_current_addresses_the_client_uses_the_older_ones()
    {
        OlderLogin login = new();
        CloudLoginClient client = Client(login);

        CloudUser? me = await client.CurrentUser();
        CloudUser? byId = await client.GetUserById(UserId);
        bool signedIn = await client.IsAuthenticated();
        await client.UpdateUser(new CloudUser { Id = UserId });

        Assert.Equal(UserId, me?.Id);
        Assert.Equal(UserId, byId?.Id);
        Assert.True(signedIn);
        Assert.Equal(
            [
                "GET /api/users/me",
                "GET /CloudLogin/User/CurrentUser",
                $"GET /CloudLogin/User/GetUserById?id={UserId}",
                "GET /CloudLogin/User/IsAuthenticated",
                "POST /CloudLogin/User/Update",
            ],
            login.Requests);
        Assert.Contains(UserId.ToString(), login.UpdateBody);
    }

    [Fact]
    public async Task Against_a_current_login_a_missing_user_is_not_asked_for_again_at_an_older_address()
    {
        List<string> requests = [];
        CloudLoginClient client = Client(new Handler(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"title\":\"Not Found\"}", Encoding.UTF8, "application/problem+json") };
        }));

        await client.GetUserById(UserId);

        Assert.Equal([$"/api/users/{UserId}"], requests);
    }

    [Fact]
    public async Task An_address_that_both_logins_lack_answers_as_the_current_one_did_and_changes_nothing_after()
    {
        List<string> requests = [];
        CloudLoginClient client = Client(new Handler(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.AbsolutePath == "/api/users/me"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new CloudUser { Id = UserId }, options: CloudLoginSerialization.Options) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        bool signedIn = await client.IsAuthenticated();
        CloudUser? me = await client.CurrentUser();

        Assert.False(signedIn);
        Assert.Equal(UserId, me?.Id);
        Assert.Equal(["/api/session/signed-in", "/CloudLogin/User/IsAuthenticated", "/api/users/me"], requests);
    }

    [Theory]
    [InlineData("GET", "api/users/search?displayName=ada", "GET", "CloudLogin/User/GetUsersByDisplayName?displayName=ada")]
    [InlineData("PUT", "api/users", "POST", "CloudLogin/User/Update")]
    [InlineData("POST", "api/qr-sign-in/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/approve?userId=1", "POST", "CloudLogin/Request/CreateRequest?requestId=6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b&userId=1")]
    [InlineData("POST", "api/admin/users/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/locked?locked=true", "POST", "CloudLogin/User/Admin/SetLocked?userId=6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b&locked=true")]
    [InlineData("GET", "api/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b", "GET", "CloudLogin/Account/Workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/Detail")]
    [InlineData("DELETE", "api/devices/abc", "DELETE", "CloudLogin/Security/Devices/abc")]
    public void A_current_address_has_its_older_form(string method, string current, string olderMethod, string older)
    {
        (HttpMethod Method, string Address)? found = CloudLoginOlderAddresses.Older(new HttpMethod(method), current);

        Assert.Equal((olderMethod, older), (found?.Method.Method, found?.Address));
    }

    [Fact]
    public void An_address_with_no_older_form_has_none()
    {
        Assert.Null(CloudLoginOlderAddresses.Older(HttpMethod.Get, "api/providers"));
        Assert.Null(CloudLoginOlderAddresses.Older(HttpMethod.Get, "account"));
    }

    private static CloudLoginClient Client(HttpMessageHandler handler) => new()
    {
        HttpServer = new HttpClient(handler) { BaseAddress = new Uri("https://login.example/") }
    };

    /// <summary>A login built before the current addresses: those answer an empty 404.</summary>
    private sealed class OlderLogin : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public string UpdateBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            if (request.Content is not null)
                UpdateBody = await request.Content.ReadAsStringAsync(cancellationToken);

            return (request.Method.Method, request.RequestUri.AbsolutePath) switch
            {
                ("GET", "/CloudLogin/User/CurrentUser") or ("GET", "/CloudLogin/User/GetUserById") => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new CloudUser { Id = UserId }, options: CloudLoginSerialization.Options) },
                ("GET", "/CloudLogin/User/IsAuthenticated") => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(true, options: CloudLoginSerialization.Options) },
                ("POST", "/CloudLogin/User/Update") => new HttpResponseMessage(HttpStatusCode.OK),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
