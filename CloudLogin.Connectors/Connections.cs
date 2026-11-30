using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Data.Tables;

namespace AngryMonkey.CloudLogin.Connectors;

/// <summary>What a connection may do with a person's account on the service.</summary>
public static class ConnectionAccess
{
    /// <summary>See what is theirs.</summary>
    public const string Read = "read";

    /// <summary>Also make and change things.</summary>
    public const string Write = "write";

    public static bool IsOne(string? access) => access is Read or Write;
}

/// <summary>
/// How a service writes its connections: what its tokens start with, the two scopes they are granted as, and how long each
/// lasts. One service keeps the same settings for as long as connections made with them are in use: a token is read back by
/// its prefix.
/// </summary>
/// <param name="Prefix">
/// Two or three lower-case letters naming the service: its access tokens start <c>{prefix}t_</c>, refresh tokens
/// <c>{prefix}r_</c>, codes <c>{prefix}c_</c> and registered apps <c>{prefix}a_</c>.
/// </param>
/// <param name="ReadScope">The OAuth scope that grants <see cref="ConnectionAccess.Read"/>.</param>
/// <param name="WriteScope">The OAuth scope that grants <see cref="ConnectionAccess.Write"/>.</param>
public sealed record ConnectorTokens(string Prefix, string ReadScope, string WriteScope)
{
    public string AccessPrefix => $"{Prefix}t_";
    public string RefreshPrefix => $"{Prefix}r_";
    public string CodePrefix => $"{Prefix}c_";
    public string ClientPrefix => $"{Prefix}a_";

    public TimeSpan RequestLifetime { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan CodeLifetime { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan AccessLifetime { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan RefreshLifetime { get; init; } = TimeSpan.FromDays(180);

    /// <summary>The most connections one person keeps at once, ended ones not counted.</summary>
    public int MaximumPerOwner { get; init; } = 50;

    public IReadOnlyList<string> Scopes => [ReadScope, WriteScope];

    /// <summary>The most a space-separated scope asks for: write when it names it or names nothing, read when it names only that.</summary>
    public string AccessOf(string? scope)
    {
        string[] asked = (scope ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return asked.Length > 0 && !asked.Contains(WriteScope, StringComparer.Ordinal) && asked.Contains(ReadScope, StringComparer.Ordinal) ? ConnectionAccess.Read : ConnectionAccess.Write;
    }

    /// <summary>The scope an access is granted as.</summary>
    public string ScopeOf(string access) => access == ConnectionAccess.Write ? $"{ReadScope} {WriteScope}" : ReadScope;
}

/// <summary>An app that connects to the service for people: Claude, another assistant, an editor. It registers itself.</summary>
public sealed class ConnectionClient
{
    public string ClientId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<string> RedirectUris { get; set; } = [];
    public DateTimeOffset CreatedOn { get; set; }
}

/// <summary>An app asking a person for a connection: kept from the moment it asks until they answer, a few minutes at most.</summary>
public sealed class ConnectionRequest
{
    public string Id { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientName { get; set; } = string.Empty;
    public string RedirectUri { get; set; } = string.Empty;
    public string? State { get; set; }

    /// <summary>The S256 challenge the app must answer when it trades the code for tokens.</summary>
    public string CodeChallenge { get; set; } = string.Empty;

    /// <summary>The most the app asked for: <see cref="ConnectionAccess.Read"/> or <see cref="ConnectionAccess.Write"/>.</summary>
    public string Access { get; set; } = ConnectionAccess.Write;

    public DateTimeOffset ExpiresOn { get; set; }
}

/// <summary>A person's connection to an app as listed: never its tokens.</summary>
public sealed class ConnectionInfo
{
    public string Id { get; set; } = string.Empty;
    public Guid OwnerId { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public string ClientName { get; set; } = string.Empty;
    public string Access { get; set; } = ConnectionAccess.Read;
    public DateTimeOffset CreatedOn { get; set; }
    public DateTimeOffset? LastUsedOn { get; set; }
    public DateTimeOffset? RevokedOn { get; set; }

    public bool IsRevoked => RevokedOn is not null;
    public bool CanWrite => Access == ConnectionAccess.Write;
}

/// <summary>The tokens a connection is used with: shown to the app once, kept only as hashes.</summary>
public sealed record ConnectionTokens(ConnectionInfo Connection, string AccessToken, string RefreshToken, int ExpiresInSeconds);

/// <summary>What answering a request came to: where to send the person back to, with the code or the refusal.</summary>
public sealed record ConnectionAnswer(string RedirectUrl);

/// <summary>
/// People's connections to apps that work with what is theirs on the service. An app registers, asks (the person is sent to
/// the service's own consent page, signed in with their Angry Monkey account), the person allows it to read or to read and
/// write, and the app trades the code it is sent back with for tokens. The person sees and ends their connections on the
/// service.
/// </summary>
public interface IConnectionStore
{
    /// <summary>How the service's tokens are written.</summary>
    ConnectorTokens Tokens { get; }

    Task<ConnectionClient> RegisterAsync(string? name, IEnumerable<string> redirectUris, CancellationToken cancellationToken = default);

    Task<ConnectionClient?> FindClientAsync(string? clientId, CancellationToken cancellationToken = default);

    /// <summary>Keeps an app's request until the person answers it.</summary>
    Task<ConnectionRequest> BeginAsync(ConnectionRequest request, CancellationToken cancellationToken = default);

    /// <summary>A request still waiting for its answer; null once answered or expired.</summary>
    Task<ConnectionRequest?> FindRequestAsync(string? id, CancellationToken cancellationToken = default);

    /// <summary>The person allows it, to read or to write: where to send them back, with the code. Null when the request is gone.</summary>
    Task<ConnectionAnswer?> ApproveAsync(string id, Guid ownerId, string access, CancellationToken cancellationToken = default);

    /// <summary>The person refuses: where to send them back, saying so. Null when the request is gone.</summary>
    Task<ConnectionAnswer?> DenyAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Trades a code for a connection and its tokens, once, by the app it was given to, proving it asked (PKCE).</summary>
    Task<ConnectionTokens?> RedeemAsync(string? code, string? clientId, string? redirectUri, string? codeVerifier, CancellationToken cancellationToken = default);

    /// <summary>New tokens for a connection, in exchange for its refresh token, which is spent.</summary>
    Task<ConnectionTokens?> RefreshAsync(string? refreshToken, string? clientId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Connects one of Angry Monkey's own apps for a person signed in to it with their Angry Monkey account, asking them nothing:
    /// the connection the app has already, with new tokens, or a new one. Null when the person has as many connections as they may.
    /// </summary>
    Task<ConnectionTokens?> ConnectSignedInAsync(Guid ownerId, string appId, string appName, string access, CancellationToken cancellationToken = default);

    /// <summary>The connection an access token opens, when it is one, not expired and not ended; null otherwise.</summary>
    Task<ConnectionInfo?> ResolveAsync(string? accessToken, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ConnectionInfo>> ListAsync(Guid ownerId, CancellationToken cancellationToken = default);

    /// <summary>Ends one of the person's connections; false when they have none by that id.</summary>
    Task<bool> RevokeAsync(Guid ownerId, string id, CancellationToken cancellationToken = default);

    /// <summary>Ends the connection a token (access or refresh) belongs to, when the app itself lets go of it.</summary>
    Task<bool> RevokeTokenAsync(string? token, CancellationToken cancellationToken = default);
}

/// <summary>How tokens and codes are written and checked: <c>{kind}_{id}_{secret}</c>, kept only as a hash.</summary>
public static class ConnectionFormat
{
    public static string NewId(int bytes = 8) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));

    public static string NewSecret() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string value) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static bool Matches(string presented, string? hash)
    {
        if (string.IsNullOrEmpty(hash))
            return false;

        try
        {
            return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(presented)), Convert.FromBase64String(hash));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>The id inside a token of this kind, when it has the shape of one; null otherwise.</summary>
    public static string? IdOf(string? presented, string prefix)
    {
        if (string.IsNullOrWhiteSpace(presented) || presented.Length > 200 || !presented.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        string rest = presented[prefix.Length..];
        int separator = rest.IndexOf('_');

        return separator is >= 8 and <= 40 && rest.Length > separator + 20 && rest[..separator].All(Uri.IsHexDigit) ? rest[..separator] : null;
    }

    /// <summary>Whether a verifier answers an S256 challenge (RFC 7636).</summary>
    public static bool AnswersChallenge(string? verifier, string challenge) =>
        verifier is { Length: >= 43 and <= 128 }
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))), Encoding.ASCII.GetBytes(challenge));

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// An app's name, cleaned: short, on one line, and read the way it is written - with no hidden characters that would turn
    /// text around or hide part of it on the consent page.
    /// </summary>
    public static string CleanName(string? name)
    {
        string plain = new([.. (name ?? string.Empty).Select(letter => char.IsControl(letter) || char.GetUnicodeCategory(letter) == UnicodeCategory.Format ? ' ' : letter)]);
        string single = string.Join(' ', plain.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        if (single.Length == 0)
            return "An app";

        if (single.Length <= 80)
            return single;

        // Cut between characters, never inside one written as two.
        return single[..(char.IsHighSurrogate(single[79]) ? 79 : 80)].TrimEnd();
    }

    /// <summary>
    /// Whether an app may be sent back to an address: https anywhere, http only on this machine (an editor or a command-line
    /// tool listening there), or an app's own scheme (cursor://…). Never a scheme a browser would run.
    /// </summary>
    public static bool IsRedirect(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Length > 400 || !Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || !string.IsNullOrEmpty(uri.Fragment))
            return false;

        return uri.Scheme switch
        {
            "https" => true,
            "http" => uri.IsLoopback,
            "javascript" or "data" or "file" or "vbscript" or "blob" or "about" or "ftp" or "ws" or "wss" => false,
            _ => uri.Scheme.Length >= 3
        };
    }

    /// <summary>
    /// Whether an address an app asks to be sent back to is one it registered: the same address, or - on this machine - the
    /// same but for the port, which such an app picks each time (RFC 8252).
    /// </summary>
    public static bool IsRegistered(ConnectionClient client, string? address)
    {
        if (!IsRedirect(address))
            return false;

        Uri asked = new(address!);

        return client.RedirectUris.Any(registered =>
            string.Equals(registered, address, StringComparison.Ordinal)
            || (asked.Scheme == "http" && asked.IsLoopback && Uri.TryCreate(registered, UriKind.Absolute, out Uri? kept) && kept.Scheme == "http" && kept.IsLoopback
                && string.Equals(kept.AbsolutePath, asked.AbsolutePath, StringComparison.Ordinal)));
    }

    /// <summary>An address with more of a query: what a person is sent back to an app with.</summary>
    public static string WithQuery(string address, params (string Name, string? Value)[] values)
    {
        StringBuilder url = new(address);
        char separator = address.Contains('?') ? '&' : '?';

        foreach ((string name, string? value) in values)
        {
            if (value is null)
                continue;

            url.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }

        return url.ToString();
    }
}

/// <summary>One kept row: where it is, and its values as text.</summary>
public sealed record ConnectionRow(string Partition, string Key, Dictionary<string, string> Values)
{
    /// <summary>
    /// The version of the row as it was read, so writing it back succeeds only if nobody changed or removed it since. Null for a
    /// row that was not read from storage: a new one, written whatever is there.
    /// </summary>
    public string? Version { get; init; }

    public string? Text(string name) => Values.GetValueOrDefault(name) is { Length: > 0 } value ? value : null;

    public DateTimeOffset? Time(string name) =>
        DateTimeOffset.TryParse(Text(name), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset value) ? value : null;
}

/// <summary>Where rows are kept: a table, or memory.</summary>
public interface IConnectionRows
{
    /// <summary>A row with its <see cref="ConnectionRow.Version"/>; null when there is none.</summary>
    Task<ConnectionRow?> GetAsync(string partition, string key, CancellationToken cancellationToken);

    /// <summary>
    /// Writes a row. One read from storage is written only as it was read: false when someone changed or removed it since, and
    /// nothing is written. A row with no <see cref="ConnectionRow.Version"/> is written whatever is there.
    /// </summary>
    Task<bool> PutAsync(ConnectionRow row, CancellationToken cancellationToken);

    /// <summary>Removes a row; false when it was not there - someone else took it first.</summary>
    Task<bool> RemoveAsync(string partition, string key, CancellationToken cancellationToken);

    Task<IReadOnlyList<ConnectionRow>> ListAsync(string partition, CancellationToken cancellationToken);
}

/// <summary>The rows in memory: for tests, and for a run with no storage.</summary>
public sealed class InMemoryConnectionRows : IConnectionRows
{
    private readonly Dictionary<(string Partition, string Key), (Dictionary<string, string> Values, long Version)> _rows = [];
    private readonly Lock _gate = new();
    private long _lastVersion;

    private static ConnectionRow Copy((string Partition, string Key) at, (Dictionary<string, string> Values, long Version) kept) =>
        new(at.Partition, at.Key, new(kept.Values)) { Version = kept.Version.ToString(CultureInfo.InvariantCulture) };

    public Task<ConnectionRow?> GetAsync(string partition, string key, CancellationToken cancellationToken)
    {
        lock (_gate)
            return Task.FromResult(_rows.TryGetValue((partition, key), out var kept) ? Copy((partition, key), kept) : null);
    }

    public Task<bool> PutAsync(ConnectionRow row, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (row.Version is not null
                && (!_rows.TryGetValue((row.Partition, row.Key), out var current) || current.Version.ToString(CultureInfo.InvariantCulture) != row.Version))
                return Task.FromResult(false);

            _rows[(row.Partition, row.Key)] = (new(row.Values), ++_lastVersion);
            return Task.FromResult(true);
        }
    }

    public Task<bool> RemoveAsync(string partition, string key, CancellationToken cancellationToken)
    {
        lock (_gate)
            return Task.FromResult(_rows.Remove((partition, key)));
    }

    public Task<IReadOnlyList<ConnectionRow>> ListAsync(string partition, CancellationToken cancellationToken)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ConnectionRow>>([.. _rows.Where(entry => entry.Key.Partition == partition).Select(entry => Copy(entry.Key, entry.Value))]);
    }
}

/// <summary>The rows in a table of their own, created when first used.</summary>
public sealed class TableConnectionRows(TableServiceClient tables, string tableName) : IConnectionRows
{
    private TableClient? _table;

    private async Task<TableClient> TableAsync(CancellationToken cancellationToken)
    {
        if (_table is not null)
            return _table;

        TableClient table = tables.GetTableClient(tableName);
        await table.CreateIfNotExistsAsync(cancellationToken);
        return _table = table;
    }

    public async Task<ConnectionRow?> GetAsync(string partition, string key, CancellationToken cancellationToken)
    {
        NullableResponse<TableEntity> found = await (await TableAsync(cancellationToken)).GetEntityIfExistsAsync<TableEntity>(partition, key, cancellationToken: cancellationToken);
        return found.HasValue && found.Value is { } entity ? Row(entity) : null;
    }

    public async Task<bool> PutAsync(ConnectionRow row, CancellationToken cancellationToken)
    {
        TableEntity entity = new(row.Partition, row.Key);

        foreach ((string name, string value) in row.Values)
            entity[name] = value;

        TableClient table = await TableAsync(cancellationToken);

        if (row.Version is null)
        {
            await table.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
            return true;
        }

        try
        {
            await table.UpdateEntityAsync(entity, new ETag(row.Version), TableUpdateMode.Replace, cancellationToken);
            return true;
        }
        catch (RequestFailedException exception) when (exception.Status is 404 or 412)
        {
            return false;
        }
    }

    public async Task<bool> RemoveAsync(string partition, string key, CancellationToken cancellationToken)
    {
        Response response = await (await TableAsync(cancellationToken)).DeleteEntityAsync(partition, key, cancellationToken: cancellationToken);
        return response.Status != 404;
    }

    public async Task<IReadOnlyList<ConnectionRow>> ListAsync(string partition, CancellationToken cancellationToken)
    {
        List<ConnectionRow> rows = [];

        await foreach (TableEntity entity in (await TableAsync(cancellationToken)).QueryAsync<TableEntity>(entity => entity.PartitionKey == partition, cancellationToken: cancellationToken))
            rows.Add(Row(entity));

        return rows;
    }

    private static ConnectionRow Row(TableEntity entity) => new(entity.PartitionKey, entity.RowKey,
        entity.Where(pair => pair.Value is string && pair.Key is not ("PartitionKey" or "RowKey" or "odata.etag")).ToDictionary(pair => pair.Key, pair => (string)pair.Value))
    {
        Version = entity.ETag.ToString()
    };
}

/// <summary>Connections over rows: every rule of them, whichever way the rows are kept.</summary>
public sealed class ConnectionStore : IConnectionStore
{
    private const string Clients = "client";
    private const string Requests = "request";
    private const string Index = "connection";

    /// <summary>How often a write that lost a race is tried again before giving up.</summary>
    private const int Attempts = 5;

    private readonly IConnectionRows _rows;
    private readonly ConnectorTokens _tokens;
    private readonly TimeProvider _time;

    public ConnectionStore(IConnectionRows rows, ConnectorTokens tokens, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(tokens);

        if (tokens.Prefix is not { Length: 2 or 3 } prefix || !prefix.All(char.IsAsciiLetterLower))
            throw new ArgumentException("The prefix is two or three lower-case letters, so a token is read back by it.", nameof(tokens));

        if (string.IsNullOrWhiteSpace(tokens.ReadScope) || string.IsNullOrWhiteSpace(tokens.WriteScope) || tokens.ReadScope == tokens.WriteScope
            || tokens.ReadScope.Contains(' ') || tokens.WriteScope.Contains(' '))
            throw new ArgumentException("The read and write scopes are two different words with no spaces.", nameof(tokens));

        if (tokens.RequestLifetime <= TimeSpan.Zero || tokens.CodeLifetime <= TimeSpan.Zero || tokens.AccessLifetime <= TimeSpan.Zero
            || tokens.RefreshLifetime < tokens.AccessLifetime || tokens.MaximumPerOwner < 1)
            throw new ArgumentException("Every lifetime is positive, a refresh token outlives its access token, and a person may keep at least one connection.", nameof(tokens));

        _rows = rows;
        _tokens = tokens;
        _time = time ?? TimeProvider.System;
    }

    public ConnectorTokens Tokens => _tokens;

    private DateTimeOffset Now => _time.GetUtcNow();

    private static string Stamp(DateTimeOffset when) => when.ToString("O", CultureInfo.InvariantCulture);

    private static string Owner(Guid ownerId) => ownerId.ToString("N");

    private static bool IsHexId(string? id, int maximum) => !string.IsNullOrWhiteSpace(id) && id.Length <= maximum && id.All(Uri.IsHexDigit);

    // ---------------------------------------------------------------- apps

    public async Task<ConnectionClient> RegisterAsync(string? name, IEnumerable<string> redirectUris, CancellationToken cancellationToken = default)
    {
        List<string> addresses = [.. (redirectUris ?? []).Where(address => !string.IsNullOrWhiteSpace(address)).Select(address => address.Trim()).Distinct(StringComparer.Ordinal)];

        if (addresses.Count is 0 or > 10 || !addresses.All(ConnectionFormat.IsRedirect))
            throw new InvalidOperationException("An app registers one to ten addresses to be sent back to: https, http on this machine, or the app's own scheme.");

        ConnectionClient client = new()
        {
            ClientId = $"{_tokens.ClientPrefix}{ConnectionFormat.NewId(12)}",
            Name = ConnectionFormat.CleanName(name),
            RedirectUris = addresses,
            CreatedOn = Now
        };

        await _rows.PutAsync(new ConnectionRow(Clients, client.ClientId, new()
        {
            ["Name"] = client.Name,
            ["RedirectUris"] = string.Join('\n', client.RedirectUris),
            ["CreatedOn"] = Stamp(client.CreatedOn)
        }), cancellationToken);

        return client;
    }

    public async Task<ConnectionClient?> FindClientAsync(string? clientId, CancellationToken cancellationToken = default)
    {
        // Only the shape this service gives out is looked up: anything else could not be one, and is never sent to storage.
        if (clientId is null || !clientId.StartsWith(_tokens.ClientPrefix, StringComparison.Ordinal) || !IsHexId(clientId[_tokens.ClientPrefix.Length..], 64)
            || await _rows.GetAsync(Clients, clientId, cancellationToken) is not { } row)
            return null;

        return new ConnectionClient
        {
            ClientId = row.Key,
            Name = row.Text("Name") ?? "An app",
            RedirectUris = [.. (row.Text("RedirectUris") ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries)],
            CreatedOn = row.Time("CreatedOn") ?? DateTimeOffset.MinValue
        };
    }

    // ---------------------------------------------------------------- asking and answering

    public async Task<ConnectionRequest> BeginAsync(ConnectionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        request.Id = ConnectionFormat.NewId(16);
        request.ExpiresOn = Now + _tokens.RequestLifetime;
        request.Access = ConnectionAccess.IsOne(request.Access) ? request.Access : ConnectionAccess.Write;

        await _rows.PutAsync(new ConnectionRow(Requests, request.Id, new()
        {
            ["ClientId"] = request.ClientId,
            ["ClientName"] = request.ClientName,
            ["RedirectUri"] = request.RedirectUri,
            ["State"] = request.State ?? string.Empty,
            ["CodeChallenge"] = request.CodeChallenge,
            ["Access"] = request.Access,
            ["ExpiresOn"] = Stamp(request.ExpiresOn)
        }), cancellationToken);

        return request;
    }

    private async Task<ConnectionRow?> WaitingAsync(string? id, CancellationToken cancellationToken)
    {
        if (!IsHexId(id, 64) || await _rows.GetAsync(Requests, id!, cancellationToken) is not { } row)
            return null;

        // Left too long, answered or not: let go of it now rather than keep it.
        if (row.Time("ExpiresOn") is not DateTimeOffset expires || expires <= Now)
        {
            await _rows.RemoveAsync(Requests, row.Key, cancellationToken);
            return null;
        }

        // Answered already: it carries a code.
        return row.Text("CodeHash") is null ? row : null;
    }

    private static ConnectionRequest Request(ConnectionRow row) => new()
    {
        Id = row.Key,
        ClientId = row.Text("ClientId") ?? string.Empty,
        ClientName = row.Text("ClientName") ?? "An app",
        RedirectUri = row.Text("RedirectUri") ?? string.Empty,
        State = row.Text("State"),
        CodeChallenge = row.Text("CodeChallenge") ?? string.Empty,
        Access = row.Text("Access") ?? ConnectionAccess.Write,
        ExpiresOn = row.Time("ExpiresOn") ?? DateTimeOffset.MinValue
    };

    public async Task<ConnectionRequest?> FindRequestAsync(string? id, CancellationToken cancellationToken = default) =>
        await WaitingAsync(id, cancellationToken) is { } row ? Request(row) : null;

    public async Task<ConnectionAnswer?> ApproveAsync(string id, Guid ownerId, string access, CancellationToken cancellationToken = default)
    {
        if (ownerId == Guid.Empty || await WaitingAsync(id, cancellationToken) is not { } row)
            return null;

        ConnectionRequest request = Request(row);

        // Never more than the app asked for; less when the person chose so.
        string granted = request.Access == ConnectionAccess.Read || access != ConnectionAccess.Write ? ConnectionAccess.Read : ConnectionAccess.Write;
        string code = $"{_tokens.CodePrefix}{request.Id}_{ConnectionFormat.NewSecret()}";

        row.Values["CodeHash"] = ConnectionFormat.Hash(code);
        row.Values["OwnerId"] = Owner(ownerId);
        row.Values["Granted"] = granted;
        row.Values["ExpiresOn"] = Stamp(Now + _tokens.CodeLifetime);

        // Answered once: when it was answered (or refused) meanwhile, this answer is not the one that counts.
        if (!await _rows.PutAsync(row, cancellationToken))
            return null;

        return new ConnectionAnswer(ConnectionFormat.WithQuery(request.RedirectUri, ("code", code), ("state", request.State)));
    }

    public async Task<ConnectionAnswer?> DenyAsync(string id, CancellationToken cancellationToken = default)
    {
        if (await WaitingAsync(id, cancellationToken) is not { } row || !await _rows.RemoveAsync(Requests, row.Key, cancellationToken))
            return null;

        ConnectionRequest request = Request(row);

        return new ConnectionAnswer(ConnectionFormat.WithQuery(request.RedirectUri,
            ("error", "access_denied"), ("error_description", "The person did not allow the connection."), ("state", request.State)));
    }

    // ---------------------------------------------------------------- tokens

    public async Task<ConnectionTokens?> RedeemAsync(string? code, string? clientId, string? redirectUri, string? codeVerifier, CancellationToken cancellationToken = default)
    {
        if (ConnectionFormat.IdOf(code, _tokens.CodePrefix) is not string id
            || await _rows.GetAsync(Requests, id, cancellationToken) is not { } row
            || !ConnectionFormat.Matches(code!, row.Text("CodeHash")))
            return null;

        // The code itself, so it is spent now: whoever takes the row first has it, and a second try finds nothing. Only the code
        // spends it - a guess at the request's id alone leaves a request waiting for its person untouched.
        if (!await _rows.RemoveAsync(Requests, id, cancellationToken))
            return null;

        if (row.Time("ExpiresOn") is not DateTimeOffset expires || expires <= Now
            || !string.Equals(row.Text("ClientId"), clientId, StringComparison.Ordinal)
            || !string.Equals(row.Text("RedirectUri"), redirectUri, StringComparison.Ordinal)
            || !ConnectionFormat.AnswersChallenge(codeVerifier, row.Text("CodeChallenge") ?? string.Empty)
            || !Guid.TryParseExact(row.Text("OwnerId"), "N", out Guid ownerId))
            return null;

        if ((await ListAsync(ownerId, cancellationToken)).Count(connection => !connection.IsRevoked) >= _tokens.MaximumPerOwner)
            return null;

        return await CreateAsync(ownerId, row.Text("ClientId") ?? string.Empty, row.Text("ClientName") ?? "An app", row.Text("Granted") ?? ConnectionAccess.Read, cancellationToken);
    }

    public async Task<ConnectionTokens?> RefreshAsync(string? refreshToken, string? clientId, CancellationToken cancellationToken = default)
    {
        if (await OfTokenAsync(refreshToken, _tokens.RefreshPrefix, cancellationToken) is not { } connection
            || connection.Text("RevokedOn") is not null
            || !ConnectionFormat.Matches(refreshToken!, connection.Text("RefreshHash"))
            || connection.Time("RefreshExpiresOn") is not DateTimeOffset expires || expires <= Now
            || (clientId is { Length: > 0 } && !string.Equals(connection.Text("ClientId"), clientId, StringComparison.Ordinal)))
            return null;

        // Spent once: when the connection changed since it was read - renewed by a second use of the same token, or ended - this
        // renewal is refused rather than undoing that.
        return await IssueAsync(connection, cancellationToken);
    }

    public async Task<ConnectionTokens?> ConnectSignedInAsync(Guid ownerId, string appId, string appName, string access, CancellationToken cancellationToken = default)
    {
        if (ownerId == Guid.Empty || string.IsNullOrWhiteSpace(appId) || appId.Length > 80)
            return null;

        string granted = access == ConnectionAccess.Read ? ConnectionAccess.Read : ConnectionAccess.Write;

        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            IReadOnlyList<ConnectionRow> kept = await _rows.ListAsync(Owner(ownerId), cancellationToken);

            // The app's own connection, kept from before: one for each app, however often it connects.
            if (kept.Where(row => row.Text("RevokedOn") is null && string.Equals(row.Text("ClientId"), appId, StringComparison.Ordinal))
                    .OrderByDescending(row => row.Time("CreatedOn")).FirstOrDefault() is not { } existing)
                return kept.Count(row => row.Text("RevokedOn") is null) >= _tokens.MaximumPerOwner
                    ? null
                    : await CreateAsync(ownerId, appId, appName, granted, cancellationToken);

            existing.Values["ClientName"] = ConnectionFormat.CleanName(appName);
            existing.Values["Access"] = granted;

            // Changed by someone else meanwhile (ended, or renewed by the app's other half): read it again and decide again.
            if (await IssueAsync(existing, cancellationToken) is { } tokens)
                return tokens;
        }

        return null;
    }

    private async Task<ConnectionTokens?> CreateAsync(Guid ownerId, string clientId, string clientName, string access, CancellationToken cancellationToken)
    {
        ConnectionRow connection = new(Owner(ownerId), ConnectionFormat.NewId(), new()
        {
            ["ClientId"] = clientId,
            ["ClientName"] = ConnectionFormat.CleanName(clientName),
            ["Access"] = ConnectionAccess.IsOne(access) ? access : ConnectionAccess.Read,
            ["CreatedOn"] = Stamp(Now)
        });

        await _rows.PutAsync(new ConnectionRow(Index, connection.Key, new() { ["OwnerId"] = connection.Partition }), cancellationToken);
        return await IssueAsync(connection, cancellationToken);
    }

    /// <summary>New tokens for a connection, replacing the ones it had; null when it changed since it was read.</summary>
    private async Task<ConnectionTokens?> IssueAsync(ConnectionRow connection, CancellationToken cancellationToken)
    {
        string access = $"{_tokens.AccessPrefix}{connection.Key}_{ConnectionFormat.NewSecret()}";
        string refresh = $"{_tokens.RefreshPrefix}{connection.Key}_{ConnectionFormat.NewSecret()}";

        connection.Values["AccessHash"] = ConnectionFormat.Hash(access);
        connection.Values["AccessExpiresOn"] = Stamp(Now + _tokens.AccessLifetime);
        connection.Values["RefreshHash"] = ConnectionFormat.Hash(refresh);
        connection.Values["RefreshExpiresOn"] = Stamp(Now + _tokens.RefreshLifetime);

        if (!await _rows.PutAsync(connection, cancellationToken))
            return null;

        return new ConnectionTokens(Info(connection), access, refresh, (int)_tokens.AccessLifetime.TotalSeconds);
    }

    private async Task<ConnectionRow?> OfTokenAsync(string? token, string prefix, CancellationToken cancellationToken)
    {
        if (ConnectionFormat.IdOf(token, prefix) is not string id
            || await _rows.GetAsync(Index, id, cancellationToken) is not { } index
            || index.Text("OwnerId") is not string owner)
            return null;

        return await _rows.GetAsync(owner, id, cancellationToken);
    }

    public async Task<ConnectionInfo?> ResolveAsync(string? accessToken, CancellationToken cancellationToken = default)
    {
        if (await OfTokenAsync(accessToken, _tokens.AccessPrefix, cancellationToken) is not { } connection
            || connection.Text("RevokedOn") is not null
            || !ConnectionFormat.Matches(accessToken!, connection.Text("AccessHash"))
            || connection.Time("AccessExpiresOn") is not DateTimeOffset expires || expires <= Now)
            return null;

        // When it was last used, to the nearest few minutes: enough to tell a connection in use from one forgotten. Written only
        // as read, so it can never put back tokens or a connection that were replaced or ended meanwhile; when that happened, the
        // time is simply not written this once.
        if (connection.Time("LastUsedOn") is not DateTimeOffset last || Now - last > TimeSpan.FromMinutes(5))
        {
            connection.Values["LastUsedOn"] = Stamp(Now);
            await _rows.PutAsync(connection, cancellationToken);
        }

        return Info(connection);
    }

    // ---------------------------------------------------------------- the person's list

    public async Task<IReadOnlyList<ConnectionInfo>> ListAsync(Guid ownerId, CancellationToken cancellationToken = default) =>
        [.. (await _rows.ListAsync(Owner(ownerId), cancellationToken)).Select(Info).OrderByDescending(connection => connection.CreatedOn)];

    public async Task<bool> RevokeAsync(Guid ownerId, string id, CancellationToken cancellationToken = default)
    {
        if (!IsHexId(id, 40) || await _rows.GetAsync(Owner(ownerId), id.ToLowerInvariant(), cancellationToken) is not { } connection)
            return false;

        await EndAsync(connection, cancellationToken);
        return true;
    }

    public async Task<bool> RevokeTokenAsync(string? token, CancellationToken cancellationToken = default)
    {
        ConnectionRow? connection =
            await OfTokenAsync(token, _tokens.AccessPrefix, cancellationToken) is { } byAccess && ConnectionFormat.Matches(token!, byAccess.Text("AccessHash")) ? byAccess
            : await OfTokenAsync(token, _tokens.RefreshPrefix, cancellationToken) is { } byRefresh && ConnectionFormat.Matches(token!, byRefresh.Text("RefreshHash")) ? byRefresh
            : null;

        if (connection is null)
            return false;

        await EndAsync(connection, cancellationToken);
        return true;
    }

    /// <summary>Ends a connection. Ending wins over anything written meanwhile: it reads the connection again and ends that.</summary>
    private async Task EndAsync(ConnectionRow connection, CancellationToken cancellationToken)
    {
        ConnectionRow? current = connection;

        for (int attempt = 0; attempt < Attempts && current is not null; attempt++)
        {
            if (current.Text("RevokedOn") is not null)
                return;

            current.Values["RevokedOn"] = Stamp(Now);
            current.Values.Remove("AccessHash");
            current.Values.Remove("RefreshHash");

            if (await _rows.PutAsync(current, cancellationToken))
                return;

            current = await _rows.GetAsync(connection.Partition, connection.Key, cancellationToken);
        }

        if (current is not null)
            throw new InvalidOperationException("The connection kept changing while it was being ended. Try again.");
    }

    private static ConnectionInfo Info(ConnectionRow row) => new()
    {
        Id = row.Key,
        OwnerId = Guid.TryParseExact(row.Partition, "N", out Guid owner) ? owner : Guid.Empty,
        ClientId = row.Text("ClientId") ?? string.Empty,
        ClientName = row.Text("ClientName") ?? "An app",
        Access = row.Text("Access") ?? ConnectionAccess.Read,
        CreatedOn = row.Time("CreatedOn") ?? DateTimeOffset.MinValue,
        LastUsedOn = row.Time("LastUsedOn"),
        RevokedOn = row.Time("RevokedOn")
    };
}
