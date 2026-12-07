using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace AngryMonkey.CloudLogin.Connectors;

/// <summary>Where an app finds how to connect, on the address it was given.</summary>
public static class ConnectorPaths
{
    /// <summary>Where the protected resource says who signs people in (RFC 9728).</summary>
    public const string ResourceMetadata = "/.well-known/oauth-protected-resource";

    /// <summary>Where the sign-in says what it offers (RFC 8414).</summary>
    public const string ServerMetadata = "/.well-known/oauth-authorization-server";

    public const string Register = "/oauth/register";
    public const string Authorize = "/oauth/authorize";
    public const string Token = "/oauth/token";
    public const string Revoke = "/oauth/revoke";
}

/// <summary>Token exchange (RFC 8693): how one of Angry Monkey's own apps connects for the person signed in to it.</summary>
public static class TokenExchange
{
    public const string GrantType = "urn:ietf:params:oauth:grant-type:token-exchange";

    /// <summary>What the subject token is: an Angry Monkey access token.</summary>
    public const string AccessTokenType = "urn:ietf:params:oauth:token-type:access_token";
}

/// <summary>
/// One of Angry Monkey's own apps, connecting for the person signed in to it: who they are, by their Angry Monkey account, and
/// which app it is - its Angry Monkey client id, and the name the person sees it by.
/// </summary>
public sealed record SignedInApp(Guid OwnerId, string AppId, string AppName);

/// <summary>How a service's connector sign-in is presented, on top of how its tokens are written (<see cref="ConnectorTokens"/>).</summary>
public sealed class ConnectorSignInOptions
{
    /// <summary>The service's name as people read it: "Melon Cut", "Cutlin".</summary>
    public required string ServiceName { get; init; }

    /// <summary>The path apps call with their token: the MCP endpoint.</summary>
    public string ResourcePath { get; init; } = "/mcp";

    /// <summary>Where a person reads about connecting.</summary>
    public string? DocumentationUrl { get; init; }

    /// <summary>This host's own public address; null for the address the request came to.</summary>
    public Func<HttpContext, string?>? PublicOrigin { get; init; }

    /// <summary>
    /// The service's own page where the person, signed in with their Angry Monkey account, answers a request: what it shows
    /// them, and what it calls <see cref="IConnectionStore.ApproveAsync"/> or <see cref="IConnectionStore.DenyAsync"/> with.
    /// </summary>
    public required Func<HttpContext, ConnectionRequest, string> ConsentAddress { get; init; }

    /// <summary>How many apps may register a minute from one place.</summary>
    public int RegistrationsPerMinute { get; init; } = 30;

    /// <summary>
    /// Whether <c>/.well-known/openid-configuration</c> also says what the sign-in offers, for apps that look only there. Turn it
    /// off on a host that answers that address itself - one that is a CloudLogin sign-in too: apps find the sign-in at
    /// <c>/.well-known/oauth-authorization-server</c>, where they look first.
    /// </summary>
    public bool OpenIdConfiguration { get; init; } = true;

    /// <summary>
    /// Angry Monkey's own apps, which connect for the person signed in to them with no question asked - they signed in with the
    /// same Angry Monkey account: given the subject token of a token-exchange grant (an Angry Monkey access token made for this
    /// service on the app's behalf), the person and the app; null when it is not one, or not from an app trusted so. Null: no
    /// app connects this way.
    /// </summary>
    public Func<HttpContext, string, CancellationToken, Task<SignedInApp?>>? SignedInApps { get; init; }

    internal string[] GrantTypes => SignedInApps is null
        ? ["authorization_code", "refresh_token"]
        : ["authorization_code", "refresh_token", TokenExchange.GrantType];

    public string OriginOf(HttpContext context) =>
        PublicOrigin?.Invoke(context) is { Length: > 0 } configured ? configured.TrimEnd('/') : $"{context.Request.Scheme}://{context.Request.Host}";
}

/// <summary>What an app sends to register itself (RFC 7591); only what is read of it.</summary>
public sealed class RegisterAppRequest
{
    [JsonPropertyName("client_name")] public string? ClientName { get; set; }
    [JsonPropertyName("redirect_uris")] public List<string>? RedirectUris { get; set; }
}

/// <summary>
/// Connecting an app to a person's account on a service by sign-in, the way connectors do (Claude, ChatGPT, editors): OAuth 2.1
/// with PKCE, an app that registers itself, and the two documents an app finds all of it from - all at the service's own address.
/// The app's first call to the resource is refused with where to look (<see cref="Challenge"/>); it registers, sends the person
/// to <c>/oauth/authorize</c>, which hands them to the service's consent page; they come back to the app with a code, which it
/// trades at <c>/oauth/token</c> for the token it then calls with. The store (<see cref="IConnectionStore"/>) comes from the
/// host's services.
/// </summary>
public static class ConnectorSignIn
{
    /// <summary>
    /// How many apps registered from each place this minute. One for each mapping, so two services in one process, or two test
    /// servers, never share a count. Counts of earlier minutes are let go once a minute, so it keeps only callers of the last one.
    /// </summary>
    private sealed class RegistrationWindow(int perMinute, TimeProvider time)
    {
        private readonly ConcurrentDictionary<string, (long Minute, int Count)> _counts = new();
        private long _sweptMinute;

        public bool Take(string place)
        {
            long minute = time.GetUtcNow().ToUnixTimeSeconds() / 60;

            if (Interlocked.Exchange(ref _sweptMinute, minute) != minute)
                foreach (KeyValuePair<string, (long Minute, int Count)> old in _counts)
                    if (old.Value.Minute < minute)
                        _counts.TryRemove(old);

            (long Minute, int Count) window = _counts.AddOrUpdate(place, _ => (minute, 1), (_, current) => current.Minute == minute ? (minute, current.Count + 1) : (minute, 1));
            return window.Count <= perMinute;
        }
    }

    /// <summary>
    /// What an unsigned or refused call to the resource is told (RFC 9728): where to learn how a person signs in, and why the
    /// token was not taken when it was one.
    /// </summary>
    public static string Challenge(HttpContext context, ConnectorSignInOptions options, string? error = null) =>
        $"Bearer resource_metadata=\"{options.OriginOf(context)}{ConnectorPaths.ResourceMetadata}\"{(error is null ? null : ", " + error)}";

    /// <summary>Whether a path is part of connecting, which anyone may reach without a token.</summary>
    public static bool IsOpen(PathString path) => path.StartsWithSegments("/.well-known") || path.StartsWithSegments("/oauth");

    public static WebApplication MapConnectorSignIn(this WebApplication app, ConnectorSignInOptions options)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ServiceName, nameof(options));
        ArgumentNullException.ThrowIfNull(options.ConsentAddress, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.RegistrationsPerMinute, nameof(options));

        if (options.ResourcePath is not { Length: > 1 } resourcePath || resourcePath[0] != '/' || resourcePath.EndsWith('/') || resourcePath.Contains("//", StringComparison.Ordinal))
            throw new ArgumentException("The resource path is the path apps call with their token, such as /mcp.", nameof(options));

        RegistrationWindow registrations = new(options.RegistrationsPerMinute, app.Services.GetService<TimeProvider>() ?? TimeProvider.System);

        // Read by apps running in a browser too, from their own address.
        app.Use(async (context, next) =>
        {
            PathString path = context.Request.Path;

            if (path.StartsWithSegments("/.well-known") || path.StartsWithSegments(ConnectorPaths.Register) || path.StartsWithSegments(ConnectorPaths.Token) || path.StartsWithSegments(ConnectorPaths.Revoke))
            {
                context.Response.Headers.AccessControlAllowOrigin = "*";

                if (HttpMethods.IsOptions(context.Request.Method))
                {
                    context.Response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
                    context.Response.Headers.AccessControlAllowHeaders = "Content-Type, Authorization, MCP-Protocol-Version";
                    context.Response.Headers.AccessControlMaxAge = "86400";
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }
            }

            await next(context);
        });

        // ---------------------------------------------------------------- what an app reads first

        IResult Resource(HttpContext context, IConnectionStore connections)
        {
            string origin = options.OriginOf(context);

            return Metadata(new()
            {
                ["resource"] = $"{origin}{options.ResourcePath}",
                ["authorization_servers"] = new[] { origin },
                ["scopes_supported"] = connections.Tokens.Scopes,
                ["bearer_methods_supported"] = new[] { "header" },
                ["resource_name"] = options.ServiceName,
                ["resource_documentation"] = options.DocumentationUrl
            });
        }

        IResult Server(HttpContext context, IConnectionStore connections)
        {
            string origin = options.OriginOf(context);

            return Metadata(new()
            {
                ["issuer"] = origin,
                ["authorization_endpoint"] = $"{origin}{ConnectorPaths.Authorize}",
                ["token_endpoint"] = $"{origin}{ConnectorPaths.Token}",
                ["registration_endpoint"] = $"{origin}{ConnectorPaths.Register}",
                ["revocation_endpoint"] = $"{origin}{ConnectorPaths.Revoke}",
                ["scopes_supported"] = connections.Tokens.Scopes,
                ["response_types_supported"] = new[] { "code" },
                ["response_modes_supported"] = new[] { "query" },
                ["grant_types_supported"] = options.GrantTypes,
                ["code_challenge_methods_supported"] = new[] { "S256" },
                ["token_endpoint_auth_methods_supported"] = new[] { "none" },
                ["revocation_endpoint_auth_methods_supported"] = new[] { "none" },
                ["service_documentation"] = options.DocumentationUrl
            });
        }

        // An app looks beside the address it was given, or at the root: both answer.
        foreach (string path in new[] { ConnectorPaths.ResourceMetadata, $"{ConnectorPaths.ResourceMetadata}{options.ResourcePath}" })
            app.MapGet(path, Resource).ExcludeFromDescription();

        foreach (string path in new[] { ConnectorPaths.ServerMetadata, $"{ConnectorPaths.ServerMetadata}{options.ResourcePath}" })
            app.MapGet(path, Server).ExcludeFromDescription();

        if (options.OpenIdConfiguration)
            app.MapGet("/.well-known/openid-configuration", Server).ExcludeFromDescription();

        // ---------------------------------------------------------------- an app registers itself

        app.MapPost(ConnectorPaths.Register, async (HttpContext context, RegisterAppRequest? request, IConnectionStore connections, CancellationToken cancellationToken) =>
        {
            // Anyone may register, so not without end from one place.
            if (!registrations.Take(context.Connection.RemoteIpAddress?.ToString() ?? "unknown"))
                return OAuthError(StatusCodes.Status429TooManyRequests, "temporarily_unavailable", "Too many registrations from here. Try again in a minute.");

            try
            {
                ConnectionClient client = await connections.RegisterAsync(request?.ClientName, request?.RedirectUris ?? [], cancellationToken);

                return Results.Json(new Dictionary<string, object>
                {
                    ["client_id"] = client.ClientId,
                    ["client_name"] = client.Name,
                    ["redirect_uris"] = client.RedirectUris,
                    ["grant_types"] = new[] { "authorization_code", "refresh_token" },
                    ["response_types"] = new[] { "code" },
                    ["token_endpoint_auth_method"] = "none",
                    ["client_id_issued_at"] = client.CreatedOn.ToUnixTimeSeconds()
                }, statusCode: StatusCodes.Status201Created);
            }
            catch (InvalidOperationException exception)
            {
                return OAuthError(StatusCodes.Status400BadRequest, "invalid_redirect_uri", exception.Message);
            }
        }).ExcludeFromDescription().DisableAntiforgery();

        // ---------------------------------------------------------------- the person is asked

        app.MapGet(ConnectorPaths.Authorize, async (HttpContext context, IConnectionStore connections, CancellationToken cancellationToken) =>
        {
            IQueryCollection query = context.Request.Query;
            string redirectUri = query["redirect_uri"].ToString();

            // Until the app and its address are known to be its own, nobody is sent anywhere: the person is told here.
            if (await connections.FindClientAsync(query["client_id"], cancellationToken) is not { } client)
                return Page(options, $"This app is not known to {options.ServiceName}", $"The app that sent you here has not registered with {options.ServiceName}. Remove the connection in the app and add it again.");

            if (!ConnectionFormat.IsRegistered(client, redirectUri))
                return Page(options, "This app asked to be sent somewhere it did not register", $"For your safety {options.ServiceName} did not continue. Remove the connection in the app and add it again.");

            string? state = query["state"].ToString() is { Length: > 0 and <= 2000 } given ? given : null;

            if (query["response_type"] != "code")
                return Results.Redirect(ConnectionFormat.WithQuery(redirectUri, ("error", "unsupported_response_type"), ("state", state)));

            // An S256 challenge is always 43 base64url characters; plain is never taken.
            if (query["code_challenge"].ToString() is not { Length: 43 } challenge || !challenge.All(IsBase64Url)
                || (query["code_challenge_method"].ToString() is { Length: > 0 } method && method != "S256"))
                return Results.Redirect(ConnectionFormat.WithQuery(redirectUri, ("error", "invalid_request"), ("error_description", "Send an S256 code_challenge (PKCE)."), ("state", state)));

            ConnectionRequest request = await connections.BeginAsync(new ConnectionRequest
            {
                ClientId = client.ClientId,
                ClientName = client.Name,
                RedirectUri = redirectUri,
                State = state,
                CodeChallenge = challenge,
                Access = connections.Tokens.AccessOf(query["scope"])
            }, cancellationToken);

            return Results.Redirect(options.ConsentAddress(context, request));
        }).ExcludeFromDescription();

        // ---------------------------------------------------------------- the code becomes tokens

        app.MapPost(ConnectorPaths.Token, async (HttpContext context, IConnectionStore connections, CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";

            if (!context.Request.HasFormContentType)
                return OAuthError(StatusCodes.Status400BadRequest, "invalid_request", "Send the request as a form.");

            IFormCollection form = await context.Request.ReadFormAsync(cancellationToken);

            string grant = form["grant_type"].ToString();

            // One of Angry Monkey's own apps, for the person signed in to it: connected as they are, with nothing to allow.
            if (grant == TokenExchange.GrantType && options.SignedInApps is { } signedInApps)
            {
                if (form["subject_token"].ToString() is not { Length: > 0 and <= 8192 } subject
                    || (form["subject_token_type"].ToString() is { Length: > 0 } type && type != TokenExchange.AccessTokenType))
                    return OAuthError(StatusCodes.Status400BadRequest, "invalid_request", "Send the person's Angry Monkey access token as subject_token.");

                if (await signedInApps(context, subject, cancellationToken) is not { } app || app.OwnerId == Guid.Empty)
                    return OAuthError(StatusCodes.Status400BadRequest, "invalid_grant", $"That token is not one {options.ServiceName} takes from an Angry Monkey app it trusts.");

                return await connections.ConnectSignedInAsync(app.OwnerId, app.AppId, app.AppName, connections.Tokens.AccessOf(form["scope"]), cancellationToken) is { } connected
                    ? Tokens(connections, connected, exchanged: true)
                    : OAuthError(StatusCodes.Status400BadRequest, "invalid_grant", $"The person has as many connections to {options.ServiceName} as they may.");
            }

            ConnectionTokens? tokens = grant switch
            {
                "authorization_code" => await connections.RedeemAsync(form["code"], form["client_id"], form["redirect_uri"], form["code_verifier"], cancellationToken),
                "refresh_token" => await connections.RefreshAsync(form["refresh_token"], form["client_id"], cancellationToken),
                _ => null
            };

            if (tokens is null)
                return grant is "authorization_code" or "refresh_token"
                    ? OAuthError(StatusCodes.Status400BadRequest, "invalid_grant", "That code or refresh token is not good: used already, expired, or not this app's.")
                    : OAuthError(StatusCodes.Status400BadRequest, "unsupported_grant_type", options.SignedInApps is null ? "Use authorization_code or refresh_token." : "Use authorization_code, refresh_token or token exchange.");

            return Tokens(connections, tokens);
        }).ExcludeFromDescription().DisableAntiforgery();

        static IResult Tokens(IConnectionStore connections, ConnectionTokens tokens, bool exchanged = false)
        {
            Dictionary<string, object> answer = new()
            {
                ["access_token"] = tokens.AccessToken,
                ["token_type"] = "Bearer",
                ["expires_in"] = tokens.ExpiresInSeconds,
                ["refresh_token"] = tokens.RefreshToken,
                ["scope"] = connections.Tokens.ScopeOf(tokens.Connection.Access)
            };

            if (exchanged)
                answer["issued_token_type"] = TokenExchange.AccessTokenType;

            return Results.Json(answer);
        }

        // An app letting go of its connection (RFC 7009): answered the same whether the token was one or not.
        app.MapPost(ConnectorPaths.Revoke, async (HttpContext context, IConnectionStore connections, CancellationToken cancellationToken) =>
        {
            if (context.Request.HasFormContentType)
                await connections.RevokeTokenAsync((await context.Request.ReadFormAsync(cancellationToken))["token"], cancellationToken);

            return Results.Ok();
        }).ExcludeFromDescription().DisableAntiforgery();

        return app;
    }

    private static bool IsBase64Url(char character) => char.IsAsciiLetterOrDigit(character) || character is '-' or '_';

    /// <summary>A discovery document, without the entries the service left empty: absent rather than null (RFC 8414, RFC 9728).</summary>
    private static IResult Metadata(Dictionary<string, object?> values) =>
        Results.Json(values.Where(entry => entry.Value is not null).ToDictionary(entry => entry.Key, entry => entry.Value));

    private static IResult OAuthError(int status, string error, string description) =>
        Results.Json(new Dictionary<string, object> { ["error"] = error, ["error_description"] = description }, statusCode: status);

    /// <summary>A plain page for the person, when they cannot safely be sent on.</summary>
    private static IResult Page(ConnectorSignInOptions options, string title, string message) => Results.Content($$"""
        <!doctype html>
        <html lang="en">
        <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex">
            <title>{{WebUtility.HtmlEncode(title)}} - {{WebUtility.HtmlEncode(options.ServiceName)}}</title>
            <style>
                body { margin: 0; min-height: 100vh; display: grid; place-items: center; background: #f4f6f8; color: #22303a; font: 16px/1.5 "Segoe UI", system-ui, sans-serif; }
                main { max-width: 440px; margin: 24px; padding: 32px; border-radius: 16px; background: #fff; box-shadow: 0 8px 24px rgba(15, 35, 46, .08); }
                h1 { margin: 0 0 12px; font-size: 1.3rem; }
                p { margin: 0; color: #5c6b76; }
            </style>
        </head>
        <body><main><h1>{{WebUtility.HtmlEncode(title)}}</h1><p>{{WebUtility.HtmlEncode(message)}}</p></main></body>
        </html>
        """, "text/html", statusCode: StatusCodes.Status400BadRequest);
}
