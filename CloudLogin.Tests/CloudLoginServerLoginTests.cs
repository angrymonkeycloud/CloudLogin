using AngryMonkey.CloudLogin.Sever.Providers;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Web;

namespace AngryMonkey.CloudLogin.Tests;

public class CloudLoginServerLoginTests
{
    [Fact]
    public async Task PasswordLogin_WithValidPassword_SignsInAndUpdatesUser()
    {
        LoginTestFixture fixture = new();
        CloudUser user = await fixture.AddPasswordUserAsync();
        DateTimeOffset beforeLogin = DateTimeOffset.UtcNow;

        bool result = await fixture.Server.PasswordLogin(
            CloudLoginPasswordLoginRequest.Create("  PERSON@EXAMPLE.COM ", "Valid#123456", true));

        Assert.True(result);
        Assert.Equal(1, fixture.Authentication.SignInCount);
        Assert.Equal(1, fixture.Store.UpdateCount);
        Assert.NotNull(fixture.Authentication.SignedInPrincipal);
        Assert.Equal(user.Id.ToString(), fixture.Authentication.SignedInPrincipal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal("person@example.com", fixture.Authentication.SignedInPrincipal.FindFirstValue(ClaimTypes.Email));
        Assert.True(fixture.Authentication.SignedInProperties!.IsPersistent);
        Assert.InRange(
            fixture.Authentication.SignedInProperties.ExpiresUtc!.Value,
            beforeLogin.Add(fixture.Configuration.LoginDuration).AddSeconds(-1),
            DateTimeOffset.UtcNow.Add(fixture.Configuration.LoginDuration));
        Assert.True(user.LastSignedIn >= beforeLogin);
    }

    [Fact]
    public async Task PasswordLogin_WithWrongPassword_DoesNotSignIn()
    {
        LoginTestFixture fixture = new();
        await fixture.AddPasswordUserAsync();

        bool result = await fixture.Server.PasswordLogin(
            CloudLoginPasswordLoginRequest.Create("person@example.com", "Wrong#123456"));

        Assert.False(result);
        Assert.Equal(0, fixture.Authentication.SignInCount);
        Assert.Equal(0, fixture.Store.UpdateCount);
    }

    [Fact]
    public async Task PasswordLogin_LockedAccount_DoesNotSignIn()
    {
        LoginTestFixture fixture = new();
        CloudUser user = await fixture.AddPasswordUserAsync();
        user.IsLocked = true;

        bool result = await fixture.Server.PasswordLogin(
            CloudLoginPasswordLoginRequest.Create("person@example.com", "Valid#123456"));

        Assert.False(result);
        Assert.Equal(0, fixture.Authentication.SignInCount);
    }

    [Fact]
    public async Task PasswordLogin_WithBlankCredentials_RejectsInvalidRequest()
    {
        LoginTestFixture fixture = new();

        await Assert.ThrowsAnyAsync<ArgumentException>(() => fixture.Server.PasswordLogin(
            CloudLoginPasswordLoginRequest.Create("person@example.com", "")));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => fixture.Server.PasswordLogin(
            CloudLoginPasswordLoginRequest.Create("", "Valid#123456")));
        Assert.Equal(0, fixture.Authentication.SignInCount);
    }

    [Fact]
    public async Task PasswordLogin_DoesNotAuthenticateTestAccount()
    {
        LoginTestFixture fixture = new(testModeEnabled: true);
        CloudUser user = await fixture.AddPasswordUserAsync(isTest: true);
        user.Inputs[0].Providers.Add(new CloudLoginProvider
        {
            Code = "Password",
            PasswordHash = await fixture.Server.HashPassword("Valid#123456")
        });

        bool result = await fixture.Server.PasswordLogin(
            CloudLoginPasswordLoginRequest.Create("person@example.com", "Valid#123456"));

        Assert.False(result);
        Assert.Equal(0, fixture.Authentication.SignInCount);
    }

    [Fact]
    public async Task PasswordLogin_WithoutPersistence_CreatesSessionCookie()
    {
        LoginTestFixture fixture = new();
        await fixture.AddPasswordUserAsync();

        Assert.True(await fixture.Server.PasswordLogin(
            CloudLoginPasswordLoginRequest.Create("person@example.com", "Valid#123456")));

        Assert.False(fixture.Authentication.SignedInProperties!.IsPersistent);
        Assert.Null(fixture.Authentication.SignedInProperties.ExpiresUtc);
    }

    [Fact]
    public async Task TestLogin_WhenEnabled_SignsInOnlyTestUser()
    {
        LoginTestFixture fixture = new(testModeEnabled: true);
        CloudUser testUser = await fixture.AddPasswordUserAsync(isTest: true);

        bool result = await fixture.Server.TestLogin(testUser.Id, keepMeSignedIn: true);

        Assert.True(result);
        Assert.Equal("TestMode", fixture.Authentication.SignedInPrincipal!.Identity!.AuthenticationType);
        Assert.Equal(testUser.Id.ToString(), fixture.Authentication.SignedInPrincipal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.True(fixture.Authentication.SignedInProperties!.IsPersistent);
        Assert.Equal(1, fixture.Store.UpdateCount);
    }

    [Fact]
    public async Task TestLogin_WhenDisabled_IsRejected()
    {
        LoginTestFixture fixture = new();
        CloudUser testUser = await fixture.AddPasswordUserAsync(isTest: true);

        Assert.False(await fixture.Server.TestLogin(testUser.Id));
        Assert.Equal(0, fixture.Authentication.SignInCount);
    }

    [Fact]
    public async Task GetProviders_WhenTestModeEnabled_IncludesTestMode()
    {
        LoginTestFixture fixture = new(testModeEnabled: true);

        List<CloudLoginProviderDefinition> providers = await fixture.Server.GetProviders();

        Assert.Contains(providers,
            provider => provider.Code.Equals("testmode", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetProviders_WhenTestModeDisabled_HidesTestMode()
    {
        IConfiguration configurationValues = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TestMode:IsEnabled"] = "false"
            })
            .Build();
        LoginTestFixture fixture = new();
        fixture.Configuration.Providers.Add(new LoginTestProviders.TestModeConfiguration(
            configurationValues.GetSection("TestMode")));

        List<CloudLoginProviderDefinition> providers = await fixture.Server.GetProviders();

        Assert.DoesNotContain(providers,
            provider => provider.Code.Equals("testmode", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TestLogin_RejectsRegularAndUnknownUsers()
    {
        LoginTestFixture fixture = new(testModeEnabled: true);
        CloudUser regularUser = await fixture.AddPasswordUserAsync();

        Assert.False(await fixture.Server.TestLogin(regularUser.Id));
        Assert.False(await fixture.Server.TestLogin(Guid.NewGuid()));
        Assert.False(await fixture.Server.TestLogin(Guid.Empty));
        Assert.Equal(0, fixture.Authentication.SignInCount);
    }

    [Fact]
    public async Task TestLogin_EndToEnd_CompletesExternalRedirectOnFirstAttempt()
    {
        LoginTestFixture fixture = new(
            testModeEnabled: true,
            allowedOrigins: ["https://portal.example:7443"]);
        CloudUser testUser = await fixture.AddPasswordUserAsync(isTest: true);

        Assert.True(await fixture.Server.TestLogin(testUser.Id));
        fixture.AuthenticateAs(testUser);

        string redirect = await fixture.Server.CompleteLoginRedirect(
            "https://portal.example:7443/auth/login?returnUrl=%2F");

        Uri uri = new(redirect);
        string? requestId = HttpUtility.ParseQueryString(uri.Query)["requestId"];
        Assert.True(Guid.TryParse(requestId, out Guid parsedRequestId));
        Assert.Equal(testUser.Id, fixture.Store.Requests[parsedRequestId]);
        Assert.Equal(1, fixture.Store.CreateRequestCount);
    }

    [Fact]
    public async Task CompleteLoginRedirect_RequiresAuthenticatedUser()
    {
        LoginTestFixture fixture = new(allowedOrigins: ["https://portal.example"]);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            fixture.Server.CompleteLoginRedirect("https://portal.example/auth/login"));
    }

    [Theory]
    [InlineData("//attacker.example/callback")]
    [InlineData("javascript:alert(1)")]
    public async Task CompleteLoginRedirect_AlwaysRejectsDangerousSchemes(string destination)
    {
        // These never identify a website or a mobile app, so no allowlist
        // (configured or not) makes them safe — they must stay rejected even
        // when no allowlist is configured at all.
        LoginTestFixture fixture = new();
        CloudUser user = await fixture.AddPasswordUserAsync();
        fixture.AuthenticateAs(user);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Server.CompleteLoginRedirect(destination));
        Assert.Equal(0, fixture.Store.CreateRequestCount);
    }

    [Theory]
    [InlineData("https://attacker.example/callback")]
    [InlineData("unknownapp://auth/callback")]
    public async Task CompleteLoginRedirect_RejectsUnlistedDestination_WhenAllowlistConfigured(string destination)
    {
        LoginTestFixture fixture = new(
            allowedOrigins: ["https://portal.example"],
            allowedMobileSchemes: ["blusky"]);
        CloudUser user = await fixture.AddPasswordUserAsync();
        fixture.AuthenticateAs(user);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Server.CompleteLoginRedirect(destination));
        Assert.Equal(0, fixture.Store.CreateRequestCount);
    }

    [Theory]
    [InlineData("https://anywebsite.example/callback")]
    [InlineData("unknownapp://auth/callback")]
    public async Task CompleteLoginRedirect_NoAllowlistConfigured_RefusesEveryExternalDestination(string destination)
    {
        // Fail closed: an empty allowlist is an unconfigured deployment, not a permissive one.
        // This endpoint hands out a freshly authenticated session, so a forgotten configuration
        // entry must break the redirect visibly rather than work for anyone who asks.
        LoginTestFixture fixture = new();
        CloudUser user = await fixture.AddPasswordUserAsync();
        fixture.AuthenticateAs(user);

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Server.CompleteLoginRedirect(destination));
        Assert.Equal(0, fixture.Store.CreateRequestCount);
    }

    [Fact]
    public async Task CompleteLoginRedirect_SameOrigin_DoesNotCreateRequest()
    {
        LoginTestFixture fixture = new();
        CloudUser user = await fixture.AddPasswordUserAsync();
        fixture.AuthenticateAs(user);

        string redirect = await fixture.Server.CompleteLoginRedirect(
            "https://login.example/Account?tab=security#passwords");

        Assert.Equal("https://login.example/Account?tab=security#passwords", redirect);
        Assert.Equal(0, fixture.Store.CreateRequestCount);
    }

    [Fact]
    public async Task CompleteLoginRedirect_SameHostDifferentPort_CreatesRequest()
    {
        LoginTestFixture fixture = new(allowedOrigins: ["https://login.example:51671"]);
        CloudUser user = await fixture.AddPasswordUserAsync();
        fixture.AuthenticateAs(user);

        string redirect = await fixture.Server.CompleteLoginRedirect(
            "https://login.example:51671/auth/login?returnUrl=%2F#fragment");

        Assert.Contains("requestId=", redirect);
        Assert.EndsWith("#fragment", redirect);
        Assert.Equal(1, fixture.Store.CreateRequestCount);
    }

    [Fact]
    public async Task CompleteLoginRedirect_AllowedMobileScheme_AddsRequestAndMobileFlag()
    {
        LoginTestFixture fixture = new(allowedMobileSchemes: ["blusky"]);
        CloudUser user = await fixture.AddPasswordUserAsync();
        fixture.AuthenticateAs(user);

        string redirect = await fixture.Server.CompleteLoginRedirect(
            "blusky://auth/callback?state=abc",
            isMobileApp: true);

        Uri uri = new(redirect);
        System.Collections.Specialized.NameValueCollection query = HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal("abc", query["state"]);
        Assert.True(Guid.TryParse(query["requestId"], out _));
        Assert.Equal("true", query["isMobileApp"]);
        Assert.Equal(1, fixture.Store.CreateRequestCount);
    }

    [Fact]
    public async Task TheMauiLegacyHandoff_IsRefusedByDefault_AndWorksOnlyWhenTheDeploymentEnablesIt()
    {
        LoginTestFixture fixture = new(allowedMobileSchemes: ["blusky"]);
        CloudUser user = await fixture.AddPasswordUserAsync();
        fixture.AuthenticateAs(user);
        fixture.Configuration.AllowLegacyRedirectHandoff = false;

        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Server.CompleteLoginRedirect("blusky://auth/callback?state=abc", isMobileApp: true));
        Assert.Equal(0, fixture.Store.CreateRequestCount);

        fixture.Configuration.AllowLegacyRedirectHandoff = true;
        string redirect = await fixture.Server.CompleteLoginRedirect("blusky://auth/callback?state=abc", isMobileApp: true);

        Assert.True(Guid.TryParse(HttpUtility.ParseQueryString(new Uri(redirect).Query)["requestId"], out _));
    }

    [Fact]
    public async Task CompleteLoginRedirect_EmptyDestination_GoesToAccount()
    {
        LoginTestFixture fixture = new();
        CloudUser user = await fixture.AddPasswordUserAsync();
        fixture.AuthenticateAs(user);

        Assert.Equal("/account", await fixture.Server.CompleteLoginRedirect());
        Assert.Equal(0, fixture.Store.CreateRequestCount);
    }

    [Fact]
    public async Task Login_ValidProvider_ReturnsChallengeWithProtectedState()
    {
        LoginTestFixture fixture = new(allowedOrigins: ["https://portal.example"]);

        IActionResult result = await fixture.Server.Login(
            "google",
            keepMeSignedIn: true,
            sameSite: false,
            referer: "https://portal.example/auth/login");

        ChallengeResult challenge = Assert.IsType<ChallengeResult>(result);
        Assert.Contains(GoogleDefaults.AuthenticationScheme, challenge.AuthenticationSchemes);
        Assert.Equal("https://portal.example/auth/login", challenge.Properties!.Items["referer"]);
        Assert.Equal("True", challenge.Properties.Items["keepMeSignedIn"]);
    }

    [Fact]
    public async Task Login_RejectsUnapprovedRefererBeforeProviderChallenge()
    {
        LoginTestFixture fixture = new(allowedOrigins: ["https://portal.example"]);

        IActionResult result = await fixture.Server.Login(
            "google", false, false, referer: "https://attacker.example/callback");

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Login_NoAllowlistConfigured_RefusesAnExternalReferer()
    {
        LoginTestFixture fixture = new();

        IActionResult result = await fixture.Server.Login(
            "google", false, false, referer: "https://anywebsite.example/callback");

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Login_UnknownProvider_ReturnsNotFound()
    {
        LoginTestFixture fixture = new();

        IActionResult result = await fixture.Server.Login("unknown", false, false);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Login_AlreadyAuthenticated_CompletesExternalHandoff()
    {
        LoginTestFixture fixture = new(allowedOrigins: ["https://portal.example"]);
        CloudUser user = await fixture.AddPasswordUserAsync();
        fixture.AuthenticateAs(user);

        IActionResult result = await fixture.Server.Login(
            "google", false, false, referer: "https://portal.example/auth/login");

        RedirectResult redirect = Assert.IsType<RedirectResult>(result);
        Assert.Contains("requestId=", redirect.Url);
        Assert.Equal(1, fixture.Store.CreateRequestCount);
    }

    [Fact]
    public async Task UpdateAuth_LegacyCallerControlledCookieEndpoint_IsGone()
    {
        LoginTestFixture fixture = new();

        IActionResult result = await fixture.Server.UpdateAuth("/Account", "untrusted-cookie");

        StatusCodeResult gone = Assert.IsType<StatusCodeResult>(result);
        Assert.Equal(410, gone.StatusCode);
    }

    [Fact]
    public async Task Logout_NeverBlocksSigningOut_AndOnlyHonoursAnAllowlistedDestination()
    {
        LoginTestFixture fixture = new(allowedOrigins: ["https://portal.example"]);

        IActionResult unlisted = await fixture.Server.Logout("https://attacker.example");
        IActionResult allowed = await fixture.Server.Logout("https://portal.example/signed-out");

        Assert.Equal("/", Assert.IsType<RedirectResult>(unlisted).Url);
        Assert.Equal("https://portal.example/signed-out", Assert.IsType<RedirectResult>(allowed).Url);
        Assert.Equal(2, fixture.Authentication.SignOutCount);
    }

    [Fact]
    public async Task Logout_MobileAuthoritySession_ReturnsToAllowedAppCallback()
    {
        LoginTestFixture fixture = new(allowedMobileSchemes: ["blusky"]);

        IActionResult result = await fixture.Server.Logout(
            "blusky://auth/callback?operation=logout#complete",
            isMobileApp: true);

        RedirectResult redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal(
            "blusky://auth/callback?operation=logout&isMobileApp=true#complete",
            redirect.Url);
        Assert.Equal(1, fixture.Authentication.SignOutCount);
    }

    [Fact]
    public async Task Logout_ConsumerSession_ReturnsAuthorityLogoutUrl()
    {
        LoginTestFixture fixture = new();
        fixture.HttpContext.Request.Scheme = "https";
        fixture.HttpContext.Request.Host = new HostString("app.example");

        string result = await fixture.Server.Logout(
            fixture.HttpContext.Request,
            fixture.HttpContext.Response);

        Assert.Equal(
            "https://login.example:443/CloudLogin/Logout?referer=https%3A%2F%2Fapp.example",
            result);
        Assert.Equal(1, fixture.Authentication.SignOutCount);
    }

    [Fact]
    public async Task PasswordRegistration_CreatesNormalizedPasswordUser()
    {
        LoginTestFixture fixture = new();
        CloudLoginVerificationChallenge challenge = await fixture.Server.SendVerificationCode(
            CloudLoginSendCodeRequest.Create(
                "  NEW@EXAMPLE.COM ",
                CloudLoginVerificationPurposes.Registration));
        CloudLoginVerificationResult verification = await fixture.Server.VerifyCode(
            CloudLoginVerifyCodeRequest.Create(
                challenge.ChallengeId,
                Assert.Single(fixture.SentCodes).Code));

        CloudUser user = await fixture.Server.PasswordRegistration(
            CloudLoginPasswordRegistrationRequest.Create(
                "  NEW@EXAMPLE.COM ",
                CloudLoginInputFormat.EmailAddress,
                "Valid#123456",
                "New",
                "Person",
                verification.VerificationToken,
                keepMeSignedIn: true));

        Assert.False(user.IsTest);
        Assert.Equal(1, fixture.Authentication.SignInCount);
        Assert.True(fixture.Authentication.SignedInProperties!.IsPersistent);
        Assert.Equal("new@example.com", user.PrimaryEmailAddress!.Input);
        CloudLoginProvider passwordProvider = Assert.Single(user.Inputs[0].Providers, provider => provider.Code == "Password");
        Assert.NotEqual("Valid#123456", passwordProvider.PasswordHash);
        Assert.True(await fixture.Server.PasswordLogin(
            CloudLoginPasswordLoginRequest.Create("new@example.com", "Valid#123456")));
    }

    [Fact]
    public async Task PasswordRegistration_WithoutAddressProof_IsRejected()
    {
        LoginTestFixture fixture = new();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            fixture.Server.PasswordRegistration(
                CloudLoginPasswordRegistrationRequest.Create(
                    "unverified@example.com",
                    CloudLoginInputFormat.EmailAddress,
                    "Valid#123456",
                    "Unverified",
                    "Person")));
    }

    [Fact]
    public async Task PasswordRegistration_WithoutAddressProof_IsAcceptedUnverifiedWhereAllowed()
    {
        LoginTestFixture fixture = new();
        fixture.Configuration.Providers.Add(new LoginProviders.PasswordProviderConfiguration(new ConfigurationBuilder().Build().GetSection("Password")) { AllowUnverifiedRegistration = true });

        CloudUser user = await fixture.Server.PasswordRegistration(CloudLoginPasswordRegistrationRequest.Create(
            "New@example.com", CloudLoginInputFormat.EmailAddress, "Valid#123456", "New", "Person"));

        Assert.Empty(fixture.SentCodes);
        Assert.False(user.IsTest);
        Assert.False(Assert.Single(user.Inputs).IsVerified);
        Assert.Equal("Password", Assert.Single(user.Inputs[0].Providers).Code);
        Assert.Equal(1, fixture.Authentication.SignInCount);
        Assert.True(await fixture.Server.PasswordLogin(CloudLoginPasswordLoginRequest.Create("new@example.com", "Valid#123456")));

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Server.PasswordRegistration(CloudLoginPasswordRegistrationRequest.Create(
            "weak@example.com", CloudLoginInputFormat.EmailAddress, "short", "Weak", "Password")));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Server.PasswordRegistration(CloudLoginPasswordRegistrationRequest.Create(
            "not an address", CloudLoginInputFormat.EmailAddress, "Valid#123456", "No", "Address")));

        // A proof that is there is still checked: a wrong one is refused, not ignored.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Server.PasswordRegistration(CloudLoginPasswordRegistrationRequest.Create(
            "other@example.com", CloudLoginInputFormat.EmailAddress, "Valid#123456", "Other", "Person", "made-up-token")));
    }

    [Fact]
    public async Task PasswordRegistration_WithoutPassword_IsOnlyAllowedInTestMode()
    {
        CloudLoginPasswordRegistrationRequest request = CloudLoginPasswordRegistrationRequest.Create(
            "test@test.cloud", CloudLoginInputFormat.EmailAddress, null, "Test", "User", "Test User");
        LoginTestFixture regularFixture = new();
        LoginTestFixture testFixture = new(testModeEnabled: true);

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            regularFixture.Server.PasswordRegistration(request));

        CloudUser testUser = await testFixture.Server.PasswordRegistration(request);
        Assert.True(testUser.IsTest);
        Assert.Empty(testUser.Inputs[0].Providers);
        Assert.True(await testFixture.Server.TestLogin(testUser.Id));
    }

    [Fact]
    public async Task PasswordHash_UsesVersionedEnterpriseWorkFactor()
    {
        LoginTestFixture fixture = new();

        string hash = await fixture.Server.HashPassword("correct horse battery staple");

        Assert.StartsWith("pbkdf2-sha256$600000$", hash);
        Assert.True(fixture.Server.IsValidPassword("correct horse battery staple"));
        Assert.False(fixture.Server.IsValidPassword("short"));
        Assert.False(fixture.Server.IsValidPassword("password123"));
    }

    [Fact]
    public async Task PasswordLogin_UpgradesLegacyHashAfterSuccessfulVerification()
    {
        const string password = "Legacy#123456";
        LoginTestFixture fixture = new();
        CloudUser user = LoginTestFixture.CreateUser();
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] legacyHash = KeyDerivation.Pbkdf2(
            password,
            salt,
            KeyDerivationPrf.HMACSHA256,
            100_000,
            32);
        CloudLoginProvider provider = new()
        {
            Code = "Password",
            PasswordHash = Convert.ToBase64String(salt.Concat(legacyHash).ToArray())
        };
        user.Inputs[0].Providers.Add(provider);
        fixture.Store.Users[user.Id] = user;

        Assert.True(await fixture.Server.PasswordLogin(
            CloudLoginPasswordLoginRequest.Create(user.PrimaryEmailAddress!.Input, password)));
        Assert.StartsWith("pbkdf2-sha256$600000$", provider.PasswordHash);
    }
}
