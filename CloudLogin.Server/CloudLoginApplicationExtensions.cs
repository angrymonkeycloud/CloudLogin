using AngryMonkey.CloudLogin;
using AngryMonkey.CloudLogin.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Microsoft.AspNetCore.Builder;

public static class CloudLoginApplicationExtensions
{
    /// <summary>
    /// Enables CloudLogin rate limiting, security headers, origin checks, and
    /// no-store handling. Call after <c>UseRouting</c> and before endpoint mapping.
    /// </summary>
    /// <remarks>
    /// Called before <c>UseRouting</c>, the rate limit does not apply: it is not known yet that a request is a sign-in.
    /// Behind Cloudflare's proxy, visitors are told apart by the address Cloudflare gives for them.
    /// </remarks>
    public static IApplicationBuilder UseCloudLoginSecurity(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Bearer-only paths a module (such as the MCP server) registered: they never read the cookie,
        // so the cross-site form check below has nothing to protect there.
        AngryMonkey.CloudLogin.Server.CloudLoginCrossSiteExemptions? exemptions =
            app.ApplicationServices.GetService(typeof(AngryMonkey.CloudLogin.Server.CloudLoginCrossSiteExemptions))
                as AngryMonkey.CloudLogin.Server.CloudLoginCrossSiteExemptions;

        CloudLoginOldAddresses? oldAddresses = app.ApplicationServices.GetService(typeof(IActionDescriptorCollectionProvider)) is IActionDescriptorCollectionProvider actions
            && app.ApplicationServices.GetService(typeof(ILoggerFactory)) is ILoggerFactory loggers
            ? new CloudLoginOldAddresses(actions, loggers.CreateLogger("AngryMonkey.CloudLogin.OldAddresses"))
            : null;

        app.UseForwardedHeaders(CloudflareVisitors.Options());
        app.UseRateLimiter();
        app.Use(async (context, next) =>
        {
            IHeaderDictionary headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
            headers["Content-Security-Policy"] = "frame-ancestors 'none'; object-src 'none'; base-uri 'self'";

            PathString path = context.Request.Path;
            if (IsCloudLoginAction(context) ||
                path.StartsWithSegments("/CloudLogin") ||
                path.StartsWithSegments("/Account") ||
                path.StartsWithSegments("/device") ||
                path.StartsWithSegments("/qr") ||
                path.StartsWithSegments("/auth"))
            {
                headers.CacheControl = "no-store, no-cache, max-age=0";
                headers.Pragma = "no-cache";
            }

            oldAddresses?.Mark(context);

            if (!IsRemoteAuthenticationCallback(path) &&
                exemptions?.Covers(path) != true &&
                (HttpMethods.IsPost(context.Request.Method) ||
                 HttpMethods.IsPut(context.Request.Method) ||
                 HttpMethods.IsPatch(context.Request.Method) ||
                 HttpMethods.IsDelete(context.Request.Method)))
            {
                string? fetchSite = context.Request.Headers["Sec-Fetch-Site"].FirstOrDefault();
                if (string.Equals(fetchSite, "cross-site", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                // The browser's own verdict comes first. The no-referrer policy above makes browsers
                // send "Origin: null" on an ordinary same-origin form post, so rejecting on Origin
                // alone blocked every HTML form behind this middleware. Sec-Fetch-Site cannot be set
                // by page script, so it is at least as trustworthy as the Origin it overrides.
                bool sameOrigin = string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase);
                string? origin = context.Request.Headers.Origin.FirstOrDefault();
                string requestOrigin = $"{context.Request.Scheme}://{context.Request.Host}";
                if (!sameOrigin &&
                    !string.IsNullOrWhiteSpace(origin) &&
                    !CloudLoginShared.IsSameOrigin(origin, requestOrigin))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }

            await next(context);
        });

        return app;
    }

    /// <summary>Whether the request reached one of CloudLogin's own controllers, whatever its address.</summary>
    internal static bool IsCloudLoginAction(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo.Assembly.GetName().Name?.StartsWith("AngryMonkey.CloudLogin", StringComparison.Ordinal) == true;

    /// <summary>
    /// Whether the path is a remote authentication callback such as <c>/signin-microsoft</c>.
    /// </summary>
    /// <remarks>
    /// An identity provider posts the authorization code back from its own origin, so these are
    /// cross-site POSTs by design - a certificate-backed Microsoft app registration has no client
    /// secret, which puts sign-in on the OpenID Connect handler and its <c>form_post</c> response
    /// mode. The cross-site checks below would reject that with a bare 403 before the
    /// authentication middleware ever runs. The callbacks are not left unprotected: the remote
    /// handler validates the OAuth state parameter against a correlation cookie it set itself.
    /// </remarks>
    private static bool IsRemoteAuthenticationCallback(PathString path)
    {
        if (!path.HasValue)
            return false;

        ReadOnlySpan<char> remaining = path.Value.AsSpan(1);
        int separator = remaining.IndexOf('/');
        ReadOnlySpan<char> segment = separator < 0 ? remaining : remaining[..separator];

        return segment.StartsWith("signin-", StringComparison.OrdinalIgnoreCase)
            || segment.StartsWith("signout-callback-", StringComparison.OrdinalIgnoreCase);
    }
}
