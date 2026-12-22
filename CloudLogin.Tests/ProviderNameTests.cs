using AngryMonkey.CloudLogin.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;

namespace AngryMonkey.CloudLogin.Tests;

/// <summary>
/// A provider sign-in names the account from what the provider says. An account that a nameless
/// sign-in called "User" takes the real name the next time a provider brings one, and the picture
/// travels with the sign-in so the site can show who is signed in.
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
