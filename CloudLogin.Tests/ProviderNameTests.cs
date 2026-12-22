using AngryMonkey.CloudLogin.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;

namespace AngryMonkey.CloudLogin.Tests;

/// <summary>
/// A provider sign-in names the account from what the provider says. A sign-in without a name leaves
/// the account without one, and the login page asks for it; the "User" it used to be called counts as
/// none. The picture travels with the sign-in so the site can show who is signed in.
/// </summary>
public class ProviderNameTests
{
    private static ClaimsPrincipal Google(string email, params Claim[] claims) =>
        new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, "google-1"), new(ClaimTypes.Email, email), .. claims], "Google"));

    [Fact]
    public void Given_and_family_names_are_the_name()
    {
        (string? first, string? last) = CloudLoginAuthenticationService.ProviderNames(
            Google("sara@example.com", new(ClaimTypes.GivenName, "Sara"), new(ClaimTypes.Surname, "Khoury"), new(ClaimTypes.Name, "Someone Else")));

        Assert.Equal(("Sara", "Khoury"), (first, last));
    }

    [Theory]
    [InlineData("Sara Khoury", "Sara", "Khoury")]
    [InlineData("Sara", "Sara", null)]
    [InlineData("Sara  Maria Khoury", "Sara", "Maria Khoury")]
    public void The_full_name_is_split_when_that_is_all_there_is(string full, string first, string? last) =>
        Assert.Equal((first, last), CloudLoginAuthenticationService.ProviderNames(Google("sara@example.com", new Claim(ClaimTypes.Name, full))));

    [Fact]
    public void An_address_in_the_name_is_not_a_name() =>
        Assert.Equal((null, null), CloudLoginAuthenticationService.ProviderNames(Google("sara@example.com", new Claim(ClaimTypes.Name, "sara@example.com"))));

    [Fact]
    public async Task A_new_account_takes_the_provider_name_and_picture()
    {
        (LoginTestFixture fixture, CloudLoginAuthenticationService service, HttpContext context) = Create();

        ClaimsPrincipal signedIn = await service.HandleSignIn(
            Google("sara@example.com", new(ClaimTypes.Name, "Sara Khoury"), new("picture", "https://lh3.googleusercontent.com/a/sara")), context);

        CloudUser user = Assert.Single(fixture.Store.Users.Values);
        Assert.Equal(("Sara", "Khoury"), (user.FirstName, user.LastName));
        Assert.Equal("Sara Khoury", signedIn.Identity?.Name);
        Assert.Equal("https://lh3.googleusercontent.com/a/sara", signedIn.FindFirstValue(CloudLoginAuthenticationClaims.Picture));
    }

    [Fact]
    public async Task A_new_account_without_a_name_is_not_called_anything()
    {
        (LoginTestFixture fixture, CloudLoginAuthenticationService service, HttpContext context) = Create();

        await service.HandleSignIn(Google("sara@example.com"), context);

        CloudUser user = Assert.Single(fixture.Store.Users.Values);
        Assert.Null(user.DisplayName);
        Assert.True(CloudLoginDisplayName.IsMissing(user.FirstName, user.LastName));
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("", " ", true)]
    [InlineData("User", "", true)]
    [InlineData("User", "Khoury", false)]
    [InlineData("Sara", null, false)]
    [InlineData(null, "Khoury", false)]
    public void Only_nothing_and_the_old_placeholder_are_a_missing_name(string? first, string? last, bool isMissing) =>
        Assert.Equal(isMissing, CloudLoginDisplayName.IsMissing(first, last));

    [Theory]
    [InlineData("User", "", "https://login.example/login?referer=%2Fcheckout")]
    [InlineData("Sara", "Khoury", "/checkout?")]
    public async Task A_provider_sign_in_stops_at_the_login_page_only_for_a_missing_name(string first, string last, string next)
    {
        LoginTestFixture fixture = new();
        fixture.Configuration.LoginPath = "/login";
        CloudUser user = LoginTestFixture.CreateUser("sara@example.com");
        (user.FirstName, user.LastName) = (first, last);
        fixture.Store.Users[user.Id] = user;
        fixture.HttpContext.User = Google("sara@example.com");
        fixture.HttpContext.Request.QueryString = new("?referer=%2Fcheckout");

        RedirectResult result = Assert.IsType<RedirectResult>(await fixture.Server.LoginResult(false, true));

        Assert.StartsWith(next, result.Url.Replace(":443", ""));
        Assert.Equal(user.Id.ToString(), fixture.Authentication.SignedInPrincipal?.FindFirstValue(ClaimTypes.NameIdentifier));
    }

    /// <summary>Every page that greets someone reads the name from their cookie, so a new name has to reach it.</summary>
    [Theory]
    [InlineData(true, "Sara", 1)]
    [InlineData(true, "Test", 0)]
    [InlineData(false, "Sara", 0)]
    public async Task A_changed_name_renews_the_cookie_it_is_read_from(bool hasCookie, string firstName, int renewals)
    {
        LoginTestFixture fixture = new();
        CloudUser user = LoginTestFixture.CreateUser("sara@example.com");
        fixture.Store.Users[user.Id] = user;
        fixture.HttpContext.User = new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, user.Id.ToString()), new(ClaimTypes.Name, "Test Person"),
            new(ClaimTypes.GivenName, "Test"), new(ClaimTypes.Surname, "Person")], "CloudLogin"));
        fixture.Authentication.HasCookie = hasCookie;

        user.FirstName = firstName;
        await fixture.Server.UpdateUser(user);

        Assert.Equal(renewals, fixture.Authentication.SignInCount);
        Assert.Equal(renewals == 0 ? "Test Person" : "Sara Person", fixture.HttpContext.User.Identity?.Name);
    }

    [Fact]
    public async Task An_account_called_User_takes_the_name_the_provider_brings()
    {
        (LoginTestFixture fixture, CloudLoginAuthenticationService service, HttpContext context) = Create();
        CloudUser nameless = LoginTestFixture.CreateUser("sara@example.com");
        nameless.FirstName = "User";
        nameless.LastName = "";
        fixture.Store.Users[nameless.Id] = nameless;

        ClaimsPrincipal signedIn = await service.HandleSignIn(
            Google("sara@example.com", new(ClaimTypes.GivenName, "Sara"), new(ClaimTypes.Surname, "Khoury")), context);

        Assert.Equal(("Sara", "Khoury"), (fixture.Store.Users[nameless.Id].FirstName, fixture.Store.Users[nameless.Id].LastName));
        Assert.Equal("Sara Khoury", signedIn.Identity?.Name);
    }

    [Fact]
    public async Task A_name_the_person_has_is_kept()
    {
        (LoginTestFixture fixture, CloudLoginAuthenticationService service, HttpContext context) = Create();
        CloudUser named = LoginTestFixture.CreateUser("sara@example.com");
        fixture.Store.Users[named.Id] = named;

        await service.HandleSignIn(Google("sara@example.com", new(ClaimTypes.GivenName, "Sara"), new(ClaimTypes.Surname, "Khoury")), context);

        Assert.Equal(("Test", "Person"), (fixture.Store.Users[named.Id].FirstName, fixture.Store.Users[named.Id].LastName));
    }

    private static (LoginTestFixture Fixture, CloudLoginAuthenticationService Service, HttpContext Context) Create()
    {
        LoginTestFixture fixture = new();
        ServiceProvider services = new ServiceCollection().AddSingleton<ICloudLoginStore>(fixture.Store).BuildServiceProvider();
        DefaultHttpContext context = new() { RequestServices = services };

        return (fixture, new CloudLoginAuthenticationService(services), context);
    }
}
