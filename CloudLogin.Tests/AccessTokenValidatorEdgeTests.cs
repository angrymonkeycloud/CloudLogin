using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AngryMonkey.CloudLogin;
using AngryMonkey.CloudLogin.Server.Tokens;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace CloudLogin.Tests;

/// <summary>
/// Everything a service that is not a CloudLogin web app must refuse when it is handed an Angry Monkey access token, and the
/// few things it must still take: keys that turn over, a clock a little off, an app named either way RFC 8693 allows.
/// </summary>
public sealed class AccessTokenValidatorEdgeTests
{
    private const string Authority = "https://login.example.test";
    private const string Audience = "ExampleApi";

    /// <summary>The authority's two documents, serving whichever keys it has now; or failing, when it is down.</summary>
    private sealed class FakeAuthority : HttpMessageHandler
    {
        public List<ECDsaSecurityKey> Keys { get; } = [];
        public bool Down { get; set; }
        public int Fetches { get; private set; }
        public string Issuer { get; set; } = Authority;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Fetches++;

            if (Down)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            string body = request.RequestUri!.AbsolutePath switch
            {
                "/.well-known/openid-configuration" => JsonSerializer.Serialize(new { issuer = Issuer, jwks_uri = $"{request.RequestUri.GetLeftPart(UriPartial.Authority)}/jwks" }),
                "/jwks" => JsonSerializer.Serialize(new { keys = Keys.Select(Jwk).ToArray() }),
                _ => "{}"
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }

        private static object Jwk(ECDsaSecurityKey key)
        {
            JsonWebKey jwk = JsonWebKeyConverter.ConvertFromECDsaSecurityKey(key);
            return new { kty = jwk.Kty, crv = jwk.Crv, x = jwk.X, y = jwk.Y, kid = jwk.Kid, use = "sig" };
        }
    }

    private static ECDsaSecurityKey NewKey(string id, ECCurve? curve = null) => new(ECDsa.Create(curve ?? ECCurve.NamedCurves.nistP256)) { KeyId = id };

    private static string Token(SecurityKey key, string algorithm = SecurityAlgorithms.EcdsaSha256, string? subject = null, object? actor = null,
        DateTime? expires = null, DateTime? notBefore = null, string audience = Audience, string issuer = Authority, string? email = null)
    {
        Dictionary<string, object> claims = new() { [CloudLoginClaims.Subject] = subject ?? Guid.NewGuid().ToString(), [CloudLoginClaims.Name] = "Pat" };

        if (actor is not null)
            claims[CloudLoginClaims.Actor] = actor;

        if (email is not null)
            claims[CloudLoginClaims.Email] = email;

        DateTime ends = expires ?? DateTime.UtcNow.AddMinutes(10);

        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            IssuedAt = DateTime.UtcNow.AddMinutes(-20),
            NotBefore = notBefore ?? DateTime.UtcNow.AddMinutes(-20),
            Expires = ends,
            SigningCredentials = new SigningCredentials(key, algorithm)
        });
    }

    private static (CloudLoginAccessTokenValidator Validator, FakeAuthority Authority, ECDsaSecurityKey Key) Start(string authority = Authority)
    {
        ECDsaSecurityKey key = NewKey("one");
        FakeAuthority served = new() { Issuer = authority.TrimEnd('/') };
        served.Keys.Add(key);
        return (new CloudLoginAccessTokenValidator(authority, Audience, new HttpClient(served)), served, key);
    }

    // ---------------------------------------------------------------- what it is set up with

    [Theory]
    [InlineData("", Audience)]
    [InlineData("login.example.test", Audience)]
    [InlineData("/relative", Audience)]
    [InlineData(Authority, "")]
    [InlineData(Authority, "  ")]
    public void A_validator_needs_an_absolute_authority_and_its_own_audience(string authority, string audience) =>
        Assert.Throws<ArgumentException>(() => new CloudLoginAccessTokenValidator(authority, audience, new HttpClient()));

    [Fact]
    public void A_validator_needs_a_way_to_fetch_the_authoritys_keys() =>
        Assert.Throws<ArgumentNullException>(() => new CloudLoginAccessTokenValidator(Authority, Audience, null!));

    [Fact]
    public async Task An_authority_given_with_a_trailing_slash_is_the_same_authority()
    {
        (CloudLoginAccessTokenValidator validator, _, ECDsaSecurityKey key) = Start($"{Authority}/");

        Assert.NotNull(await validator.ValidateAsync(Token(key)));
    }

    // ---------------------------------------------------------------- what it reads

    [Fact]
    public async Task It_reads_who_the_token_is_for_and_how_to_reach_them()
    {
        (CloudLoginAccessTokenValidator validator, _, ECDsaSecurityKey key) = Start();
        Guid person = Guid.NewGuid();

        CloudLoginAccessTokenIdentity identity = (await validator.ValidateAsync(Token(key, subject: person.ToString(), email: "pat@example.test")))!;

        Assert.Equal((person, null as string, "Pat", "pat@example.test"), (identity.UserId, identity.Actor, identity.Name, identity.Email));
    }

    public static TheoryData<object, string?> Actors => new()
    {
        { new Dictionary<string, object> { ["sub"] = "ExampleStudio" }, "ExampleStudio" },
        { "ExampleStudio", "ExampleStudio" },
        { new Dictionary<string, object> { ["client_id"] = "ExampleStudio" }, null },
        { new Dictionary<string, object> { ["sub"] = 42 }, null },
        { new[] { "ExampleStudio" }, null }
    };

    [Theory]
    [MemberData(nameof(Actors))]
    public async Task The_acting_app_is_read_only_when_it_is_named(object actor, string? named)
    {
        (CloudLoginAccessTokenValidator validator, _, ECDsaSecurityKey key) = Start();

        Assert.Equal(named, (await validator.ValidateAsync(Token(key, actor: actor)))!.Actor);
    }

    // ---------------------------------------------------------------- what it refuses

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task A_token_for_no_one_is_refused(string subject)
    {
        (CloudLoginAccessTokenValidator validator, _, ECDsaSecurityKey key) = Start();

        Assert.Null(await validator.ValidateAsync(Token(key, subject: subject)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("one.two")]
    [InlineData("one.two.three.four")]
    [InlineData("one.two.three.four.five")]
    public async Task Something_without_the_shape_of_a_signed_token_is_refused_without_asking_the_authority(string token)
    {
        (CloudLoginAccessTokenValidator validator, FakeAuthority authority, _) = Start();

        Assert.Null(await validator.ValidateAsync(token));
        Assert.Equal(0, authority.Fetches);
    }

    [Fact]
    public async Task A_token_too_long_to_be_one_is_refused_without_asking_the_authority()
    {
        (CloudLoginAccessTokenValidator validator, FakeAuthority authority, _) = Start();

        Assert.Null(await validator.ValidateAsync($"{new string('a', 4000)}.{new string('b', 4000)}.{new string('c', 200)}"));
        Assert.Equal(0, authority.Fetches);
    }

    [Fact]
    public async Task An_unsigned_token_is_refused()
    {
        (CloudLoginAccessTokenValidator validator, _, _) = Start();

        string unsigned = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Authority,
            Audience = Audience,
            Claims = new Dictionary<string, object> { [CloudLoginClaims.Subject] = Guid.NewGuid().ToString() },
            Expires = DateTime.UtcNow.AddMinutes(10)
        });

        Assert.Null(await validator.ValidateAsync(unsigned));
    }

    [Fact]
    public async Task A_token_signed_with_a_shared_secret_is_refused()
    {
        (CloudLoginAccessTokenValidator validator, _, _) = Start();
        SymmetricSecurityKey secret = new(RandomNumberGenerator.GetBytes(32)) { KeyId = "one" };

        Assert.Null(await validator.ValidateAsync(Token(secret, SecurityAlgorithms.HmacSha256)));
    }

    [Fact]
    public async Task A_token_signed_with_another_curve_is_refused_even_with_the_authoritys_own_key()
    {
        (CloudLoginAccessTokenValidator validator, FakeAuthority authority, _) = Start();
        ECDsaSecurityKey stronger = NewKey("p384", ECCurve.NamedCurves.nistP384);
        authority.Keys.Add(stronger);

        Assert.Null(await validator.ValidateAsync(Token(stronger, SecurityAlgorithms.EcdsaSha384)));
    }

    [Fact]
    public async Task A_token_not_valid_yet_is_refused()
    {
        (CloudLoginAccessTokenValidator validator, _, ECDsaSecurityKey key) = Start();

        Assert.Null(await validator.ValidateAsync(Token(key, notBefore: DateTime.UtcNow.AddMinutes(5), expires: DateTime.UtcNow.AddMinutes(20))));
    }

    [Fact]
    public async Task A_clock_a_few_seconds_off_is_forgiven_but_not_a_few_minutes()
    {
        (CloudLoginAccessTokenValidator validator, _, ECDsaSecurityKey key) = Start();

        Assert.NotNull(await validator.ValidateAsync(Token(key, expires: DateTime.UtcNow.AddSeconds(-10))));
        Assert.Null(await validator.ValidateAsync(Token(key, expires: DateTime.UtcNow.AddMinutes(-2))));
    }

    [Fact]
    public async Task A_token_with_no_end_is_refused()
    {
        (CloudLoginAccessTokenValidator validator, _, ECDsaSecurityKey key) = Start();

        string endless = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Authority,
            Audience = Audience,
            Claims = new Dictionary<string, object> { [CloudLoginClaims.Subject] = Guid.NewGuid().ToString() },
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.EcdsaSha256)
        });

        Assert.Null(await validator.ValidateAsync(endless));
    }

    [Fact]
    public async Task A_token_whose_signature_was_tampered_with_or_whose_contents_were_changed_is_refused()
    {
        (CloudLoginAccessTokenValidator validator, _, ECDsaSecurityKey key) = Start();
        string token = Token(key);
        string[] parts = token.Split('.');

        string otherPayload = Base64Url(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["sub"] = Guid.NewGuid().ToString(), ["iss"] = Authority, ["aud"] = Audience, ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
        }));

        Assert.Null(await validator.ValidateAsync($"{parts[0]}.{otherPayload}.{parts[2]}"));
        Assert.Null(await validator.ValidateAsync($"{parts[0]}.{parts[1]}.{parts[2][..^2]}AA"));
    }

    private static string Base64Url(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ---------------------------------------------------------------- when the authority's keys change or it cannot be reached

    [Fact]
    public async Task A_key_added_by_the_authority_after_the_keys_were_first_read_is_found()
    {
        (CloudLoginAccessTokenValidator validator, FakeAuthority authority, ECDsaSecurityKey first) = Start();
        Assert.NotNull(await validator.ValidateAsync(Token(first)));

        ECDsaSecurityKey second = NewKey("two");
        authority.Keys.Add(second);

        Assert.NotNull(await validator.ValidateAsync(Token(second)));
    }

    [Fact]
    public async Task A_key_the_authority_rotated_to_is_found_for_every_token_signed_with_it_after()
    {
        (CloudLoginAccessTokenValidator validator, FakeAuthority authority, ECDsaSecurityKey first) = Start();
        Assert.NotNull(await validator.ValidateAsync(Token(first)));

        ECDsaSecurityKey second = NewKey("two");
        authority.Keys.Clear();
        authority.Keys.Add(second);

        for (int index = 0; index < 5; index++)
            Assert.NotNull(await validator.ValidateAsync(Token(second)));
    }

    [Fact]
    public async Task Tokens_naming_keys_that_do_not_exist_never_become_a_stream_of_requests_to_the_authority()
    {
        Connectors.ManualClock clock = new();
        ECDsaSecurityKey key = NewKey("one");
        FakeAuthority authority = new();
        authority.Keys.Add(key);
        CloudLoginAccessTokenValidator validator = new(Authority, Audience, new HttpClient(authority), clock);

        Assert.NotNull(await validator.ValidateAsync(Token(key)));

        for (int index = 0; index < 50; index++)
            Assert.Null(await validator.ValidateAsync(Token(NewKey($"made-up-{index}"))));

        // The first read, one fetch again, and the cache catching up: never one for each token.
        int fetched = authority.Fetches;
        Assert.InRange(fetched, 4, 6);

        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Null(await validator.ValidateAsync(Token(NewKey("made-up-later"))));
        Assert.InRange(authority.Fetches - fetched, 2, 4);
    }

    [Fact]
    public void An_authority_is_reached_over_https_or_http_and_nothing_else() =>
        Assert.Throws<ArgumentException>(() => new CloudLoginAccessTokenValidator("ftp://login.example.test", Audience, new HttpClient()));

    [Fact]
    public async Task When_the_authority_cannot_be_reached_no_token_is_taken_and_nothing_throws()
    {
        (CloudLoginAccessTokenValidator validator, FakeAuthority authority, ECDsaSecurityKey key) = Start();
        authority.Down = true;

        Assert.Null(await validator.ValidateAsync(Token(key)));
    }

    [Fact]
    public async Task Keys_already_read_are_kept_through_an_outage()
    {
        (CloudLoginAccessTokenValidator validator, FakeAuthority authority, ECDsaSecurityKey key) = Start();
        Assert.NotNull(await validator.ValidateAsync(Token(key)));

        authority.Down = true;

        Assert.NotNull(await validator.ValidateAsync(Token(key)));
    }

    [Fact]
    public async Task Keys_are_read_once_and_kept_not_fetched_for_every_token()
    {
        (CloudLoginAccessTokenValidator validator, FakeAuthority authority, ECDsaSecurityKey key) = Start();

        for (int index = 0; index < 20; index++)
            Assert.NotNull(await validator.ValidateAsync(Token(key)));

        Assert.Equal(2, authority.Fetches);
    }

    [Fact]
    public async Task An_authority_reached_over_plain_http_is_only_ever_on_this_machine()
    {
        (CloudLoginAccessTokenValidator remote, _, ECDsaSecurityKey remoteKey) = Start("http://login.example.test");
        Assert.Null(await remote.ValidateAsync(Token(remoteKey, issuer: "http://login.example.test")));

        (CloudLoginAccessTokenValidator local, _, ECDsaSecurityKey localKey) = Start("http://localhost:7100");
        Assert.NotNull(await local.ValidateAsync(Token(localKey, issuer: "http://localhost:7100")));
    }

    [Fact]
    public async Task A_cancelled_check_is_cancelled_not_answered()
    {
        (CloudLoginAccessTokenValidator validator, _, ECDsaSecurityKey key) = Start();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => validator.ValidateAsync(Token(key), new CancellationToken(canceled: true)));
    }
}
