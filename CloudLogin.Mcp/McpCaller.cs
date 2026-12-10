using System.Security.Claims;
using AngryMonkey.CloudLogin.Connectors;
using AngryMonkey.CloudLogin.Server;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;

namespace AngryMonkey.CloudLogin.Mcp;

/// <summary>Who is calling: the person who connected the app, which app, and whether they let it change anything.</summary>
public sealed record McpCaller(Guid UserId, bool CanWrite, string AppName, string ConnectionId);

/// <summary>The caller of the request being handled, kept on the request so the tools see it.</summary>
public sealed class McpCallerAccessor(IHttpContextAccessor http)
{
    private const string Key = "cloudlogin:mcp-caller";

    public McpCaller? Current
    {
        get => http.HttpContext?.Items[Key] as McpCaller;
        internal set
        {
            if (http.HttpContext is { } context)
                context.Items[Key] = value;
        }
    }

    /// <summary>The caller; never null once <see cref="McpCallerMiddleware"/> let the request in.</summary>
    public McpCaller Required => Current ?? throw new McpException("unauthorized: Connect your CloudLogin account first.");

    /// <summary>The caller, for a tool that changes something: refused when the person let the app read only.</summary>
    public McpCaller Writer => Required is { CanWrite: true } caller
        ? caller
        : throw new McpException("read_only: The person let this app read their account only. They can connect it again and allow changes.");
}

/// <summary>
/// Settles who is calling before any tool runs, for the MCP path only. The app's access token names the connection the person
/// made; the request then runs as that person - the same principal CloudLogin builds from their sign-in cookie, with their
/// current security stamp - so every tool goes through <see cref="ICloudLogin"/> exactly as the account page does and is
/// allowed exactly what the person is. A sign-in cookie on the request is ignored: only the app's token counts here.
/// </summary>
public sealed class McpCallerMiddleware(RequestDelegate next, CloudLoginMcpOptions options)
{
    /// <summary>How a principal made from an app's connection names its sign-in.</summary>
    public const string AuthenticationType = "CloudLoginConnector";

    public async Task InvokeAsync(HttpContext context, McpCallerAccessor callers, IConnectionStore connections, ICloudLoginStore? users = null)
    {
        // Whatever the cookie said, this request is not the browser's.
        context.User = new ClaimsPrincipal(new ClaimsIdentity());

        string authorization = context.Request.Headers.Authorization.ToString();
        string? token = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim() : null;

        if (token is null || !token.StartsWith(connections.Tokens.AccessPrefix, StringComparison.Ordinal))
        {
            await RefuseAsync(context, null, $"Connect your {options.ServiceName} account by signing in: an app that supports it is sent to sign in.");
            return;
        }

        if (await connections.ResolveAsync(token, context.RequestAborted) is not { } connection)
        {
            await RefuseAsync(context, "error=\"invalid_token\", error_description=\"The access token expired or the connection was ended.\"",
                "That connection's access token expired, or the connection was ended.");
            return;
        }

        // The person must still be someone who can sign in: a deleted or locked account ends what its apps can do too.
        CloudUser? user = users is null ? null : await users.GetUserById(connection.OwnerId);

        if (user is null || user.IsLocked)
        {
            await RefuseAsync(context, "error=\"invalid_token\", error_description=\"The account this connection belongs to cannot sign in.\"",
                "The account this connection belongs to cannot sign in.");
            return;
        }

        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.DisplayName ?? $"{user.FirstName} {user.LastName}".Trim()),
            new(CloudLoginAuthenticationClaims.AuthenticationMethod, AuthenticationType)
        ];

        if (await users!.GetSecurityStamp(user.Id) is { Length: > 0 } stamp)
            claims.Add(new Claim(CloudLoginAuthenticationClaims.SecurityStamp, stamp));

        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, AuthenticationType));
        callers.Current = new McpCaller(user.Id, connection.CanWrite, connection.ClientName, connection.Id);

        await next(context);
    }

    private Task RefuseAsync(HttpContext context, string? error, string detail)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = ConnectorSignIn.Challenge(context, CloudLoginMcp.SignIn(options), error);
        return context.Response.WriteAsJsonAsync(new { title = "Not signed in", status = 401, code = "unauthorized", detail }, context.RequestAborted);
    }
}

/// <summary>Runs a CloudLogin call for a tool, saying a refusal the way an AI app reads it: <c>code: words</c>.</summary>
internal static class Run
{
    public static async Task<T> Safely<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (McpException)
        {
            throw;
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new McpException($"forbidden: {exception.Message}");
        }
        catch (KeyNotFoundException exception)
        {
            throw new McpException($"not_found: {exception.Message}");
        }
        catch (CloudWorkspaceOwnershipException exception)
        {
            throw new McpException($"conflict: {exception.Message}");
        }
        catch (CloudWorkspaceLimitReachedException exception)
        {
            throw new McpException($"limit_reached: {exception.Message}");
        }
        catch (CloudWorkspaceDeletionBlockedException exception)
        {
            throw new McpException($"not_yet: {exception.Message}");
        }
        catch (ArgumentException exception)
        {
            throw new McpException($"invalid: {exception.Message}");
        }
        catch (InvalidOperationException exception)
        {
            throw new McpException($"unavailable: {exception.Message}");
        }
    }

    public static async Task Safely(Func<Task> call) => await Safely(async () =>
    {
        await call();
        return true;
    });
}
