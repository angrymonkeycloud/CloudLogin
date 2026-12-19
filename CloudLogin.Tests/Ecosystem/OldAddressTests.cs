using System.Net;

namespace AngryMonkey.CloudLogin.Tests.Ecosystem;

/// <summary>Apps and packages already out there call the old addresses: sign-in and sign-out keep working through them.</summary>
public class OldAddressTests
{
    private const string AuthorityHostName = "login.test";

    [Fact]
    public async Task Signing_in_and_out_through_the_old_addresses_still_works()
    {
        await using AuthEcosystem ecosystem = await AuthEcosystem.CreateAsync();
        TestBrowser browser = ecosystem.NewBrowser();

        BrowserResponse signedIn = await browser.NavigateAsync(
            $"{AuthorityHost.Origin}/CloudLogin/Login/PasswordSignIn",
            HttpMethod.Post,
            new Dictionary<string, string> { ["email"] = AuthEcosystem.AuthorityEmail, ["password"] = AuthEcosystem.Password },
            initiatorHost: AuthorityHostName);
        Assert.Equal(HttpStatusCode.OK, signedIn.Status);

        Assert.Equal(HttpStatusCode.OK, (await browser.NavigateAsync($"{AuthorityHost.Origin}/CloudLogin/Login/Complete?referer=/account", initiatorHost: AuthorityHostName)).Status);
        Assert.Equal(HttpStatusCode.OK, (await browser.NavigateAsync($"{AuthorityHost.Origin}/CloudLogin/User/IsAuthenticated", initiatorHost: AuthorityHostName)).Status);

        await browser.NavigateAsync($"{AuthorityHost.Origin}/CloudLogin/Logout", initiatorHost: AuthorityHostName);

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.NavigateAsync($"{AuthorityHost.Origin}/api/sign-in/complete?referer=/account", initiatorHost: AuthorityHostName)).Status);
    }
}
