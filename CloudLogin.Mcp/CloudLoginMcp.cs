using AngryMonkey.CloudLogin.Connectors;
using AngryMonkey.CloudLogin.Server;
using AngryMonkey.CloudLogin.Server.Core;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace AngryMonkey.CloudLogin.Mcp;

/// <summary>
/// Switches a CloudLogin site's MCP server on. <c>builder.AddCloudLoginMcp()</c> before <c>CloudLoginWeb.InitApp</c>; the site
/// then answers, on its own address:
/// <list type="bullet">
/// <item><c>/mcp</c> - the tools, called with an app's access token, acting as the person who connected it;</item>
/// <item><c>/.well-known/oauth-protected-resource</c>, <c>/.well-known/oauth-authorization-server</c> and <c>/oauth/*</c> - how an
/// app registers and has the person sign in (OAuth 2.1 with PKCE, from <c>AngryMonkey.CloudLogin.Connectors</c>);</item>
/// <item><c>/connect-ai</c> - where the person, signed in to the site, allows the app to read, or to read and change, or refuses.</item>
/// </list>
/// </summary>
public static class CloudLoginMcp
{
    public const string Instructions =
        "This is the person's CloudLogin account: their profile, the workspaces (teams, businesses) they belong to and the people in them, " +
        "and how they sign in. Start with get_account and list_workspaces. Each workspace member is an Owner, an Admin or a Member: members " +
        "read; admins also edit the workspace's details, invite and remove members; only owners make or remove owners, archive, restore and " +
        "delete. A workspace always keeps at least one active owner. Workspaces are archived rather than deleted, and can be deleted only " +
        "after two years archived. Tools refuse what the person's role does not allow, with the reason - pass it on rather than retrying. " +
        "Before removing anyone, leaving, archiving, deleting, signing a device out or disconnecting an app, say what will happen and act " +
        "only when the person agrees. Passwords, passkeys, authenticator apps and sign-in providers are changed only by the person on " +
        "their account page.";

    /// <summary>Adds the MCP server, the connector sign-in and the consent page to a CloudLogin site.</summary>
    public static IHostApplicationBuilder AddCloudLoginMcp(this IHostApplicationBuilder builder, Action<CloudLoginMcpOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        CloudLoginMcpOptions options = new();
        builder.Configuration.GetSection(CloudLoginMcpOptions.Section).Bind(options);
        configure?.Invoke(options);
        Validate(options);

        IServiceCollection services = builder.Services;

        services.AddSingleton(options);
        services.AddHttpContextAccessor();
        services.AddAntiforgery();
        services.AddScoped<McpCallerAccessor>();

        services.TryAddSingleton<IConnectionStore>(provider => new ConnectionStore(Rows(provider, options), options.Tokens, provider.GetService<TimeProvider>()));

        services.AddMcpServer(server =>
            {
                server.ServerInfo = new() { Name = options.ServiceName, Title = options.ServiceName, Version = "1.0" };
                server.ServerInstructions = Instructions;
            })
            .WithHttpTransport(transport => transport.Stateless = true)
            .WithTools<AccountTools>()
            .WithTools<WorkspaceTools>()
            .WithTools<SecurityTools>();

        // The MCP endpoint and the OAuth endpoints apps call take a bearer token or nothing, never the cookie: the site's
        // cross-site form check has nothing to guard there, and would refuse an app calling from a browser.
        CloudLoginCrossSiteExemptions exemptions = services.FirstOrDefault(service => service.ServiceType == typeof(CloudLoginCrossSiteExemptions))?.ImplementationInstance as CloudLoginCrossSiteExemptions
            ?? new CloudLoginCrossSiteExemptions();

        if (!services.Any(service => service.ServiceType == typeof(CloudLoginCrossSiteExemptions)))
            services.AddSingleton(exemptions);

        exemptions.Add(options.Path).Add(ConnectorPaths.Register).Add(ConnectorPaths.Token).Add(ConnectorPaths.Revoke);

        services.AddSingleton<ICloudLoginSiteModule, CloudLoginMcpModule>();

        return builder;
    }

    /// <summary>How the connector sign-in describes this site to apps.</summary>
    public static ConnectorSignInOptions SignIn(CloudLoginMcpOptions options) => new()
    {
        ServiceName = options.ServiceName,
        ResourcePath = options.Path,
        DocumentationUrl = options.DocumentationUrl,
        PublicOrigin = _ => options.PublicUrl,

        // The site is a CloudLogin sign-in too and answers /.well-known/openid-configuration itself; apps find the connector
        // sign-in at /.well-known/oauth-authorization-server, where they look first.
        OpenIdConfiguration = false,
        ConsentAddress = (context, request) => $"{OriginOf(context, options)}{options.ConsentPath}?request={Uri.EscapeDataString(request.Id)}"
    };

    internal static string OriginOf(HttpContext context, CloudLoginMcpOptions options) =>
        options.PublicUrl is { Length: > 0 } configured ? configured.TrimEnd('/') : $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}";

    /// <summary>
    /// Where connections are kept: the rows given, else a table in the site's CloudLogin storage account (one per realm), else memory -
    /// a site without storage keeps connections only until it restarts.
    /// </summary>
    private static IConnectionRows Rows(IServiceProvider provider, CloudLoginMcpOptions options)
    {
        if (options.Rows is { } rows)
            return rows;

        if (provider.GetService<TableServiceClient>() is not { } tables)
            return new InMemoryConnectionRows();

        string realm = provider.GetService<CloudLoginCoreConfiguration>()?.RealmId ?? CloudLoginCoreContainers.DefaultRealmId;
        string table = CloudLoginCoreContainers.IsDefaultRealm(realm) ? options.TableName : options.TableName + CloudLoginCoreContainers.RealmSuffix(realm);

        return new TableConnectionRows(tables, table);
    }

    private static void Validate(CloudLoginMcpOptions options)
    {
        static bool IsPath(string? path) => path is { Length: > 1 } && path[0] == '/' && !path.EndsWith('/') && !path.Contains("//", StringComparison.Ordinal);

        if (string.IsNullOrWhiteSpace(options.ServiceName))
            throw new ArgumentException("CloudLoginMcp:ServiceName is required: the name a person sees when an app asks to connect.");

        if (!IsPath(options.Path) || !IsPath(options.ConsentPath))
            throw new ArgumentException("CloudLoginMcp:Path and ConsentPath are site paths such as /mcp and /connect-ai.");

        if (string.Equals(options.Path, options.ConsentPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("CloudLoginMcp:Path and ConsentPath must differ.");

        if (string.IsNullOrWhiteSpace(options.TableName) || !options.TableName.All(char.IsAsciiLetterOrDigit))
            throw new ArgumentException("CloudLoginMcp:TableName must be letters and digits only (an Azure table name).");

        ArgumentNullException.ThrowIfNull(options.Tokens);
    }
}

/// <summary>What <c>CloudLoginWeb.InitApp</c> runs once authentication is in place: the caller check, the sign-in, the tools and the page.</summary>
internal sealed class CloudLoginMcpModule(CloudLoginMcpOptions options) : ICloudLoginSiteModule
{
    public void Configure(WebApplication app)
    {
        app.UseWhen(context => context.Request.Path.StartsWithSegments(options.Path, StringComparison.OrdinalIgnoreCase),
            branch => branch.UseMiddleware<McpCallerMiddleware>());

        app.MapConnectorSignIn(CloudLoginMcp.SignIn(options));
        app.MapMcp(options.Path);
        app.MapConnectAiPage(options);
    }
}
