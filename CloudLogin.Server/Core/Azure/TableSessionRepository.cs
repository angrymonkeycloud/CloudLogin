using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Domain;
using Azure;
using Azure.Data.Tables;

namespace AngryMonkey.CloudLogin.Server.Core.Azure;

/// <summary>
/// Refresh-token families and their tokens in the <c>LoginSessions</c> table, partitioned by family, so a rotation is one
/// transaction. Lookups find a family by its user, its session or one of its tokens.
/// </summary>
public sealed class TableSessionRepository(TableCoreDatabase database) : ISessionRepository
{
    private static readonly string ActiveFamilies = TableClient.CreateQueryFilter($"Kind eq {nameof(SessionRecordKinds.Family)} and IsRevoked eq {false}");

    private readonly TableDocuments<SessionFamilyDocument> _families = new(database, CloudLoginCoreTables.Sessions,
        family => (family.FamilyId, family.Id),
        (family, row) =>
        {
            row[nameof(SessionFamilyDocument.Kind)] = family.Kind.ToString();
            row[nameof(SessionFamilyDocument.IsRevoked)] = family.IsRevoked;
            row[nameof(SessionFamilyDocument.Audience)] = family.Audience;
        });

    private readonly TableDocuments<SessionTokenDocument> _tokens = new(database, CloudLoginCoreTables.Sessions,
        token => (token.FamilyId, token.Id),
        (token, row) => row[nameof(SessionTokenDocument.Kind)] = token.Kind.ToString());

    private readonly TableLookups _lookups = new(database);

    public Task<SessionFamilyDocument?> GetFamilyAsync(string familyId, CancellationToken cancellationToken = default) => _families.GetAsync(familyId, familyId, cancellationToken);

    public Task<SessionTokenDocument?> GetTokenAsync(string familyId, string tokenId, CancellationToken cancellationToken = default) =>
        _tokens.GetAsync(familyId, tokenId, cancellationToken);

    public async Task CreateFamilyAsync(SessionFamilyDocument family, SessionTokenDocument firstToken, CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(
            _lookups.SaveAsync(LookupKinds.UserSessions, family.UserId, family.FamilyId, family.Id, family.ExpiresOn, cancellationToken),
            _lookups.SaveAsync(LookupKinds.Session, family.SessionId, family.FamilyId, family.Id, family.ExpiresOn, cancellationToken),
            SaveTokenLookupAsync(firstToken, cancellationToken));

        try
        {
            await _families.SubmitAsync([
                new(TableTransactionActionType.Add, family, _families.ToRow(family)),
                new(TableTransactionActionType.Add, firstToken, _tokens.ToRow(firstToken))], cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status == 409)
        {
            throw new CoreConflictException("The session family already exists.");
        }
    }

    public async Task RotateAsync(SessionFamilyDocument family, SessionTokenDocument consumedToken, SessionTokenDocument newToken, CancellationToken cancellationToken = default)
    {
        await SaveTokenLookupAsync(newToken, cancellationToken);

        try
        {
            // Consume the old token, create the new one and advance the family together. The ETags read beforehand guard each
            // step, so two exchanges of one token can never both succeed.
            await _families.SubmitAsync([
                new(TableTransactionActionType.UpdateReplace, consumedToken, _tokens.ToRow(consumedToken)),
                new(TableTransactionActionType.Add, newToken, _tokens.ToRow(newToken)),
                new(TableTransactionActionType.UpdateReplace, family, _families.ToRow(family))], cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status is 404 or 409 or 412)
        {
            throw new CoreConcurrencyException($"Refresh rotation lost a concurrency race (status {exception.Status}).");
        }
    }

    public Task ReplaceFamilyAsync(SessionFamilyDocument family, CancellationToken cancellationToken = default) => _families.ReplaceAsync(family, cancellationToken);

    public async Task<List<SessionFamilyDocument>> GetFamiliesForUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        [.. (await FindFamiliesAsync(LookupKinds.UserSessions, userId.ToString(), cancellationToken)).Where(family => !DocumentExpiry.IsExpired(family))];

    public async Task<SessionTokenDocument?> FindTokenByIdAsync(string tokenId, CancellationToken cancellationToken = default)
    {
        foreach ((string familyId, string id) in await _lookups.FindAsync(LookupKinds.Token, tokenId, cancellationToken))
            if (await _tokens.GetAsync(familyId, id, cancellationToken) is { } token)
                return token;

        return null;
    }

    public Task<List<SessionFamilyDocument>> FindFamiliesBySessionIdAsync(string sessionId, CancellationToken cancellationToken = default) =>
        FindFamiliesAsync(LookupKinds.Session, sessionId, cancellationToken);

    public async Task UpsertTokenAsync(SessionTokenDocument token, CancellationToken cancellationToken = default)
    {
        await SaveTokenLookupAsync(token, cancellationToken);
        await _tokens.UpsertAsync(token, cancellationToken);
    }

    public async Task<List<SessionFamilyDocument>> GetActiveFamiliesAsync(string? audience, Guid? userId, int take, CancellationToken cancellationToken = default)
    {
        List<SessionFamilyDocument> families = [];

        if (userId is { } id)
            families = [.. (await GetFamiliesForUserAsync(id, cancellationToken)).Where(family => !family.IsRevoked && (audience is null || family.Audience == audience))];
        else
        {
            string filter = audience is null ? ActiveFamilies : $"{ActiveFamilies} and {TableClient.CreateQueryFilter($"Audience eq {audience}")}";

            await foreach (SessionFamilyDocument family in _families.QueryAsync(filter, cancellationToken))
                if (!DocumentExpiry.IsExpired(family))
                    families.Add(family);
        }

        return [.. families.OrderByDescending(family => family.CreatedOn).Take(Math.Clamp(take, 1, 500))];
    }

    public async Task<int> CountActiveFamiliesAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        int count = 0;

        await foreach (TableEntity row in _families.QueryRowsAsync(ActiveFamilies, [TableRows.ExpiresOn], cancellationToken))
            if (row.GetDateTimeOffset(TableRows.ExpiresOn) is not { } expiresOn || expiresOn > now)
                count++;

        return count;
    }

    private Task SaveTokenLookupAsync(SessionTokenDocument token, CancellationToken cancellationToken) =>
        _lookups.SaveAsync(LookupKinds.Token, token.Id, token.FamilyId, token.Id, token.ExpiresOn, cancellationToken);

    private async Task<List<SessionFamilyDocument>> FindFamiliesAsync(LookupKinds kind, string value, CancellationToken cancellationToken)
    {
        List<SessionFamilyDocument> families = [];

        foreach ((string familyId, string id) in await _lookups.FindAsync(kind, value, cancellationToken))
            if (await _families.GetAsync(familyId, id, cancellationToken) is { } family && (kind == LookupKinds.Session ? family.SessionId : family.UserId) == value)
                families.Add(family);

        return families;
    }
}
