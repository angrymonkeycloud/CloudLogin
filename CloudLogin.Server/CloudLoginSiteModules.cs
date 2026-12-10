using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AngryMonkey.CloudLogin.Server;

/// <summary>
/// A feature a CloudLogin site switches on from its services, such as the MCP server in
/// <c>AngryMonkey.CloudLogin.Mcp</c>. <c>CloudLoginWeb.InitApp</c> hands each one the application once
/// routing and authentication are in place, so it can add its own middleware and endpoints without the
/// site's Program.cs changing.
/// </summary>
public interface ICloudLoginSiteModule
{
    void Configure(WebApplication app);
}

/// <summary>
/// Paths that never read the sign-in cookie: they are called with a bearer token, or take none at all
/// (an OAuth token endpoint, an MCP endpoint). <c>UseCloudLoginSecurity</c>'s cross-site check guards
/// cookie-authenticated forms against cross-site requests; it has nothing to protect on these, and
/// would refuse an AI app that calls them from a browser.
/// </summary>
public sealed class CloudLoginCrossSiteExemptions
{
    private readonly List<PathString> _paths = [];

    public IReadOnlyList<PathString> Paths => _paths;

    public CloudLoginCrossSiteExemptions Add(PathString path)
    {
        if (!path.HasValue || path.Value == "/")
            throw new ArgumentException("Exempt a specific path, never the whole site.", nameof(path));

        _paths.Add(path);
        return this;
    }

    public bool Covers(PathString path) => _paths.Any(exempt => path.StartsWithSegments(exempt, StringComparison.OrdinalIgnoreCase));
}
