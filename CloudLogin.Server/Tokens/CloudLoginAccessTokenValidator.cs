using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace AngryMonkey.CloudLogin.Server.Tokens;

/// <summary>Who an Angry Monkey access token is for, and the app that holds it when one asked on their behalf.</summary>
/// <param name="UserId">The person: their Angry Monkey account.</param>
/// <param name="Actor">The app acting for them (the token's <c>act</c> claim): its Angry Monkey client id; null when the person holds it.</param>
public sealed record CloudLoginAccessTokenIdentity(Guid UserId, string? Actor, string? Name, string? Email);

/// <summary>
/// Checks an Angry Monkey access token presented to a service that is not itself a CloudLogin web app - an API, an MCP server:
/// signed by the authority (its published keys), issued by it, made for this service's audience, and not expired. It needs only
/// public key material, so the service can never make a token. One instance for each authority and audience; it keeps the
/// authority's keys and fetches them again as they turn over.
/// </summary>
public sealed class CloudLoginAccessTokenValidator
{
    /// <summary>How often the keys are fetched at most because a token named one not seen: a stream of tokens naming keys that do not exist never becomes a stream of requests to the authority.</summary>
    private static readonly TimeSpan RefetchAtMostEvery = TimeSpan.FromSeconds(30);

    private readonly string _authority;
    private readonly string _audience;
    private readonly string _metadataAddress;
    private readonly HttpDocumentRetriever _documents;
    private readonly ConfigurationManager<OpenIdConnectConfiguration> _metadata;
    private readonly TimeProvider _time;
    private readonly JsonWebTokenHandler _handler = new();
    private readonly SemaphoreSlim _refetching = new(1, 1);

    private OpenIdConnectConfiguration? _refetched;
    private DateTimeOffset _refetchedOn = DateTimeOffset.MinValue;

    /// <param name="authority">The Angry Monkey login that issues the tokens: <c>https://login.angrymonkey.app</c>.</param>
    /// <param name="audience">This service's own audience: a token made for any other is refused.</param>
    /// <param name="http">How the authority's metadata and keys are fetched.</param>
    /// <param name="time">The clock; the system's when not given.</param>
    public CloudLoginAccessTokenValidator(string authority, string audience, HttpClient http, TimeProvider? time = null)
    {
        if (string.IsNullOrWhiteSpace(authority) || !Uri.TryCreate(authority, UriKind.Absolute, out Uri? address) || address.Scheme is not ("https" or "http"))
            throw new ArgumentException("An absolute authority address is required.", nameof(authority));

        if (string.IsNullOrWhiteSpace(audience))
            throw new ArgumentException("An audience is required: without one, a token made for any other service would be taken.", nameof(audience));

        ArgumentNullException.ThrowIfNull(http);

        _authority = authority.TrimEnd('/');
        _audience = audience;
        _time = time ?? TimeProvider.System;
        _metadataAddress = $"{_authority}/.well-known/openid-configuration";

        // Fetched over the wire, so never over plain http but on this machine.
        _documents = new HttpDocumentRetriever(http) { RequireHttps = !address.IsLoopback };
        _metadata = new ConfigurationManager<OpenIdConnectConfiguration>(_metadataAddress, new OpenIdConnectConfigurationRetriever(), _documents);
    }

    /// <summary>The person and app a token is for; null when it is not a good token for this service, for whatever reason.</summary>
    public async Task<CloudLoginAccessTokenIdentity?> ValidateAsync(string? token, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(token) || token.Length > 8192 || token.Count(character => character == '.') != 2)
            return null;

        OpenIdConnectConfiguration metadata;

        try
        {
            metadata = await _metadata.GetConfigurationAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }

        TokenValidationResult result = await Check(token, metadata);

        // Keys turn over: a token signed with one not yet seen is checked once more against keys fetched again now. Asking the
        // cached metadata to refresh is not enough on its own - it refreshes in the background and answers with the old keys.
        if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException && await RefetchAsync(cancellationToken) is { } fresh)
            result = await Check(token, fresh);

        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt || !Guid.TryParse(jwt.Subject, out Guid userId) || userId == Guid.Empty)
            return null;

        return new CloudLoginAccessTokenIdentity(
            userId,
            ActorOf(jwt),
            jwt.TryGetPayloadValue(CloudLoginClaims.Name, out string? name) ? name : null,
            jwt.TryGetPayloadValue(CloudLoginClaims.Email, out string? email) ? email : null);
    }

    /// <summary>The authority's keys as they are now, fetched at most once in <see cref="RefetchAtMostEvery"/>; null when it cannot be reached.</summary>
    private async Task<OpenIdConnectConfiguration?> RefetchAsync(CancellationToken cancellationToken)
    {
        await _refetching.WaitAsync(cancellationToken);

        try
        {
            if (_time.GetUtcNow() - _refetchedOn < RefetchAtMostEvery)
                return _refetched;

            _refetchedOn = _time.GetUtcNow();

            try
            {
                _refetched = await OpenIdConnectConfigurationRetriever.GetAsync(_metadataAddress, _documents, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return _refetched;
            }

            // The cached metadata catches up too, so later tokens find the new key without coming here.
            _metadata.RequestRefresh();
            return _refetched;
        }
        finally
        {
            _refetching.Release();
        }
    }

    private Task<TokenValidationResult> Check(string token, OpenIdConnectConfiguration metadata) => _handler.ValidateTokenAsync(token, new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidIssuer = _authority,
        ValidateAudience = true,
        ValidAudience = _audience,
        ValidateLifetime = true,
        RequireExpirationTime = true,
        RequireSignedTokens = true,
        ValidateIssuerSigningKey = true,
        IssuerSigningKeys = metadata.SigningKeys,

        // Pinned, so a token signed with something weaker - or with nothing - is never taken.
        ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
        ClockSkew = TimeSpan.FromSeconds(30)
    });

    /// <summary>
    /// The acting app's client id: <c>"act": { "sub": … }</c> as RFC 8693 writes it, or the client id alone as some issuers do;
    /// null when there is none.
    /// </summary>
    private static string? ActorOf(JsonWebToken jwt)
    {
        if (jwt.TryGetPayloadValue(CloudLoginClaims.Actor, out JsonElement actor))
            return actor.ValueKind switch
            {
                JsonValueKind.Object when actor.TryGetProperty("sub", out JsonElement subject) && subject.ValueKind == JsonValueKind.String => subject.GetString(),
                JsonValueKind.String => actor.GetString(),
                _ => null
            };

        return jwt.TryGetPayloadValue(CloudLoginClaims.Actor, out string? named) && !string.IsNullOrWhiteSpace(named) ? named : null;
    }
}
