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
/// A service that is not a CloudLogin web app takes an Angry Monkey access token only when the authority signed it, for this
/// service, and it has not run out - and reads who it is for and which app acts for them.
/// </summary>
public sealed class AccessTokenValidatorTests
{
    private const string Authority = "https://login.example.test";
    private const string Audience = "ExampleApi";

    private sealed class Authority_(ECDsaSecurityKey key) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.RequestUri!.AbsolutePath switch
            {
                "/.well-known/openid-configuration" => JsonSerializer.Serialize(new { issuer = Authority, jwks_uri = $"{Authority}/jwks" }),
                "/jwks" => JsonSerializer.Serialize(new { keys = new[] { Jwk(key) } }),
                _ => "{}"
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }

        private static object Jwk(ECDsaSecurityKey key)
        {
            JsonWebKey jwk = JsonWebKeyConverter.ConvertFromECDsaSecurityKey(key);
            return new { kty = jwk.Kty, crv = jwk.Crv, x = jwk.X, y = jwk.Y, kid = jwk.Kid, use = "sig", alg = "ES256" };
        }
    }

    private static ECDsaSecurityKey NewKey(string id) => new(ECDsa.Create(ECCurve.NamedCurves.nistP256)) { KeyId = id };

    private static string Token(ECDsaSecurityKey key, string audience, Guid subject, string? actor, DateTime? expires = null, string issuer = Authority)
    {
        Dictionary<string, object> claims = new() { [CloudLoginClaims.Subject] = subject.ToString(), [CloudLoginClaims.Name] = "Pat" };

        if (actor is not null)
            claims[CloudLoginClaims.Actor] = new Dictionary<string, object> { ["sub"] = actor };

        DateTime ends = expires ?? DateTime.UtcNow.AddMinutes(10);

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            IssuedAt = ends.AddMinutes(-15),
            NotBefore = ends.AddMinutes(-15),
            Expires = ends,
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.EcdsaSha256)
        });
    }

    [Fact]
    public async Task A_token_for_this_service_says_who_it_is_for_and_which_app_acts()
    {
        ECDsaSecurityKey key = NewKey("one");
        CloudLoginAccessTokenValidator validator = new(Authority, Audience, new HttpClient(new Authority_(key)));
        Guid person = Guid.NewGuid();

        CloudLoginAccessTokenIdentity identity = Assert.IsType<CloudLoginAccessTokenIdentity>(await validator.ValidateAsync(Token(key, Audience, person, "ExampleStudio")));

        Assert.Equal((person, "ExampleStudio", "Pat"), (identity.UserId, identity.Actor, identity.Name));
        Assert.Null((await validator.ValidateAsync(Token(key, Audience, person, actor: null)))!.Actor);
    }

    [Fact]
    public async Task A_token_for_another_service_signed_by_another_key_from_another_issuer_or_run_out_is_refused()
    {
        ECDsaSecurityKey key = NewKey("one");
        CloudLoginAccessTokenValidator validator = new(Authority, Audience, new HttpClient(new Authority_(key)));
        Guid person = Guid.NewGuid();

        Assert.Null(await validator.ValidateAsync(Token(key, "OtherApi", person, "ExampleStudio")));
        Assert.Null(await validator.ValidateAsync(Token(NewKey("one"), Audience, person, "ExampleStudio")));
        Assert.Null(await validator.ValidateAsync(Token(key, Audience, person, "ExampleStudio", issuer: "https://elsewhere.example.test")));
        Assert.Null(await validator.ValidateAsync(Token(key, Audience, person, "ExampleStudio", expires: DateTime.UtcNow.AddMinutes(-5))));
        Assert.Null(await validator.ValidateAsync("not-a-token"));
        Assert.Null(await validator.ValidateAsync(null));
    }
}
