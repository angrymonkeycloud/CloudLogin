using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace CloudLogin.Tests;

/// <summary>
/// The token authority's own addresses - OpenID discovery and its keys, <c>/CloudLogin/Token</c>, <c>/CloudLogin/Authorize</c> -
/// are served by a host that issues tokens, and are not there at all on one that only signs people in: there they had no
/// signing keys behind them, and each answered 500.
/// </summary>
public sealed class TokenAuthorityControllersTests
{
    private static readonly string[] AuthorityRoutes =
    [
        ".well-known/openid-configuration",
        ".well-known/jwks.json",
        "CloudLogin/Token/Refresh",
        "CloudLogin/Authorize"
    ];

    private static List<string> Routes(bool issuesTokens, bool issuerFirst = false)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        void Issuer() => builder.Services.AddCloudLoginTokenIssuer(options =>
        {
            options.Issuer = "https://login.example.test";
            options.SecretKeys = [new string('k', 48)];
        });

        if (issuesTokens && issuerFirst)
            Issuer();

        builder.Services.AddCloudLoginServer("https://login.example.test");

        if (issuesTokens && !issuerFirst)
            Issuer();

        WebApplication app = builder.Build();
        app.MapControllers();

        return [.. ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => (endpoint.RoutePattern.RawText ?? string.Empty).TrimStart('/'))];
    }

    [Fact]
    public void A_host_that_only_signs_people_in_has_none_of_the_token_authoritys_addresses()
    {
        List<string> routes = Routes(issuesTokens: false);

        Assert.Contains(routes, route => route.StartsWith("auth", StringComparison.OrdinalIgnoreCase));

        foreach (string authority in AuthorityRoutes)
            Assert.DoesNotContain(routes, route => route.StartsWith(authority, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("GET", "/.well-known/openid-configuration")]
    [InlineData("GET", "/.well-known/jwks.json")]
    [InlineData("POST", "/CloudLogin/Token/Refresh")]
    public async Task Found_without_AddCloudLoginServer_they_answer_not_found_rather_than_fail(string method, string path)
    {
        // MVC finds the controllers of a referenced assembly by itself: a host can carry them without registering CloudLogin.
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().AddApplicationPart(typeof(AngryMonkey.CloudLogin.Server.Controllers.TokenController).Assembly);

        await using WebApplication app = builder.Build();
        app.MapControllers();
        await app.StartAsync();

        using HttpRequestMessage request = new(new HttpMethod(method), path) { Content = method == "POST" ? JsonContent.Create(new { }) : null };
        HttpResponseMessage response = await app.GetTestClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_token_authority_keeps_them_whichever_it_registered_first(bool issuerFirst)
    {
        List<string> routes = Routes(issuesTokens: true, issuerFirst);

        foreach (string authority in AuthorityRoutes)
            Assert.True(routes.Any(route => route.StartsWith(authority, StringComparison.OrdinalIgnoreCase)), $"{authority} not in: {string.Join(", ", routes)}");
    }
}
