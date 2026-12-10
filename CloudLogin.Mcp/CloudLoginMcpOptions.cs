using AngryMonkey.CloudLogin.Connectors;

namespace AngryMonkey.CloudLogin.Mcp;

/// <summary>How a CloudLogin site offers its MCP server.</summary>
public sealed class CloudLoginMcpOptions
{
    /// <summary>The configuration section <c>AddCloudLoginMcp</c> reads when no options are given in code.</summary>
    public const string Section = "CloudLoginMcp";

    /// <summary>The name a person sees on the consent page and in their AI app: "Coconut Sharp Login".</summary>
    public string ServiceName { get; set; } = "CloudLogin";

    /// <summary>Where AI apps call the tools.</summary>
    public string Path { get; set; } = "/mcp";

    /// <summary>The page where the person, signed in, allows or refuses an app.</summary>
    public string ConsentPath { get; set; } = "/connect-ai";

    /// <summary>This site's public address, named in what it tells apps; empty for the address a request came to.</summary>
    public string PublicUrl { get; set; } = string.Empty;

    /// <summary>Where a person reads about connecting an AI app; optional.</summary>
    public string? DocumentationUrl { get; set; }

    /// <summary>
    /// The storage table holding connections (only hashes of their tokens), in the site's CloudLogin storage account. A named
    /// realm gets its own table, suffixed the way the identity table is.
    /// </summary>
    public string TableName { get; set; } = "LoginAiConnections";

    /// <summary>
    /// How tokens are written - <c>clt_</c> access, <c>clr_</c> refresh - and the two scopes: reading the account, and
    /// changing it. Never changed once a site has connections: every connection was written with them.
    /// </summary>
    public ConnectorTokens Tokens { get; set; } = new("cl", "cloudlogin:read", "cloudlogin:write");

    /// <summary>Rows for the connections, overriding table storage; tests and sites without storage use memory.</summary>
    public IConnectionRows? Rows { get; set; }
}
