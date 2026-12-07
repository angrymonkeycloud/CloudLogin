using System.Security.Cryptography;
using System.Text;
using AngryMonkey.CloudLogin.Connectors;

namespace CloudLogin.Tests.Connectors;

/// <summary>A clock the tests move by hand, so lifetimes are checked without waiting.</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public ManualClock() : this(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero)) { }

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>
/// Rows that let a test step in just before the next write, to play out a race exactly: someone else changes the row between
/// when it was read and when it is written back.
/// </summary>
internal sealed class RacingRows : IConnectionRows
{
    public InMemoryConnectionRows Inner { get; } = new();

    /// <summary>Runs once, before the next write that matches; the write then goes ahead as it was.</summary>
    public Func<ConnectionRow, Task>? BeforeNextPut { get; set; }

    public Func<ConnectionRow, bool> When { get; set; } = _ => true;

    public int Puts { get; private set; }

    public Task<ConnectionRow?> GetAsync(string partition, string key, CancellationToken cancellationToken) => Inner.GetAsync(partition, key, cancellationToken);

    public async Task<bool> PutAsync(ConnectionRow row, CancellationToken cancellationToken)
    {
        if (BeforeNextPut is { } before && When(row))
        {
            BeforeNextPut = null;
            await before(row);
        }

        Puts++;
        return await Inner.PutAsync(row, cancellationToken);
    }

    public Task<bool> RemoveAsync(string partition, string key, CancellationToken cancellationToken) => Inner.RemoveAsync(partition, key, cancellationToken);

    public Task<IReadOnlyList<ConnectionRow>> ListAsync(string partition, CancellationToken cancellationToken) => Inner.ListAsync(partition, cancellationToken);
}

/// <summary>A service's sign-in settings as a test changes them, with the example service's defaults.</summary>
internal sealed class SignInSettings
{
    public string ServiceName { get; set; } = "Example";
    public string ResourcePath { get; set; } = "/mcp";
    public string? DocumentationUrl { get; set; }
    public Func<Microsoft.AspNetCore.Http.HttpContext, string?>? PublicOrigin { get; set; } = _ => "https://mcp.example.test";
    public int RegistrationsPerMinute { get; set; } = 30;
    public bool OpenIdConfiguration { get; set; } = true;
    public Func<Microsoft.AspNetCore.Http.HttpContext, string, CancellationToken, Task<SignedInApp?>>? SignedInApps { get; set; }

    public ConnectorSignInOptions Build() => new()
    {
        ServiceName = ServiceName,
        ResourcePath = ResourcePath,
        DocumentationUrl = DocumentationUrl,
        PublicOrigin = PublicOrigin,
        RegistrationsPerMinute = RegistrationsPerMinute,
        OpenIdConfiguration = OpenIdConfiguration,
        SignedInApps = SignedInApps,
        ConsentAddress = (_, request) => $"https://app.example.test/connect?request={request.Id}"
    };
}

internal static class ConnectorTestKit
{
    public const string Callback = "https://claude.ai/api/mcp/auth_callback";

    public static ConnectorTokens Tokens(int maximumPerOwner = 50) => new("ex", "things:read", "things:write") { MaximumPerOwner = maximumPerOwner };

    public static (string Verifier, string Challenge) Pkce()
    {
        string verifier = ConnectionFormat.Base64Url(RandomNumberGenerator.GetBytes(48));
        return (verifier, ConnectionFormat.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    public static string? QueryValue(string url, string name) => System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)[name];

    /// <summary>An app registered, asking, approved by the person: the code it is sent back with, and what it needs to trade it.</summary>
    public static async Task<(string ClientId, string Code, string Verifier, string RequestId)> ApprovedAsync(
        IConnectionStore store, Guid owner, string asked = ConnectionAccess.Write, string chosen = ConnectionAccess.Write, string redirect = Callback, string? state = "s1")
    {
        ConnectionClient client = await store.RegisterAsync("Claude", [redirect]);
        (string verifier, string challenge) = Pkce();

        ConnectionRequest request = await store.BeginAsync(new ConnectionRequest
        {
            ClientId = client.ClientId,
            ClientName = client.Name,
            RedirectUri = redirect,
            State = state,
            CodeChallenge = challenge,
            Access = asked
        });

        ConnectionAnswer answer = (await store.ApproveAsync(request.Id, owner, chosen))!;
        return (client.ClientId, QueryValue(answer.RedirectUrl, "code")!, verifier, request.Id);
    }

    /// <summary>A person connected to an app: its tokens.</summary>
    public static async Task<ConnectionTokens> ConnectedAsync(IConnectionStore store, Guid owner, string access = ConnectionAccess.Write)
    {
        (string clientId, string code, string verifier, _) = await ApprovedAsync(store, owner, access, access);
        return (await store.RedeemAsync(code, clientId, Callback, verifier))!;
    }
}
