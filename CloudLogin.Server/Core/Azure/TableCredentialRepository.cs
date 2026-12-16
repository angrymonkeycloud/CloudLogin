using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Domain;
using Azure.Data.Tables;

namespace AngryMonkey.CloudLogin.Server.Core.Azure;

/// <summary>Credentials in the <c>LoginCredentials</c> table, partitioned by user.</summary>
public sealed class TableCredentialRepository(TableCoreDatabase database) : ICredentialRepository
{
    private const string ProviderCode = nameof(CredentialDocument.ProviderCode);

    private static readonly string ExternalIdentities = TableClient.CreateQueryFilter($"Kind eq {nameof(CredentialKinds.ExternalIdentity)}");

    private readonly TableDocuments<CredentialDocument> _credentials = new(database, CloudLoginCoreTables.Credentials,
        credential => (credential.UserId, credential.Id),
        (credential, row) =>
        {
            row[nameof(CredentialDocument.Kind)] = credential.Kind.ToString();
            row[ProviderCode] = credential.ProviderCode;
        });

    public async Task<CredentialDocument?> GetAsync(Guid userId, string credentialId, CancellationToken cancellationToken = default) =>
        await _credentials.GetAsync(userId.ToString(), credentialId, cancellationToken) is { } credential && !DocumentExpiry.IsExpired(credential) ? credential : null;

    public async Task<List<CredentialDocument>> GetAllForUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        [.. (await _credentials.GetPartitionAsync(userId.ToString(), cancellationToken)).Where(credential => !DocumentExpiry.IsExpired(credential))];

    public async Task<List<CredentialDocument>> GetByKindAsync(Guid userId, CredentialKinds kind, CancellationToken cancellationToken = default) =>
        [.. (await GetAllForUserAsync(userId, cancellationToken)).Where(credential => credential.Kind == kind)];

    public Task CreateAsync(CredentialDocument credential, CancellationToken cancellationToken = default) => _credentials.CreateAsync(credential, cancellationToken);

    public Task UpsertAsync(CredentialDocument credential, CancellationToken cancellationToken = default) =>
        string.IsNullOrEmpty(credential.ETag) ? _credentials.UpsertAsync(credential, cancellationToken) : _credentials.ReplaceAsync(credential, cancellationToken);

    public Task DeleteAsync(Guid userId, string credentialId, CancellationToken cancellationToken = default) =>
        _credentials.DeleteAsync(userId.ToString(), credentialId, cancellationToken);

    public async Task DeleteAllForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        foreach (CredentialDocument credential in await _credentials.GetPartitionAsync(userId.ToString(), cancellationToken))
            await _credentials.DeleteAsync(credential.UserId, credential.Id, cancellationToken);
    }

    public async Task<List<CredentialDocument>> GetExternalIdentitiesAsync(string? providerCode, int take, CancellationToken cancellationToken = default)
    {
        string filter = providerCode is null ? ExternalIdentities : $"{ExternalIdentities} and {TableClient.CreateQueryFilter($"ProviderCode eq {providerCode}")}";
        int wanted = Math.Clamp(take, 1, 1000);
        List<CredentialDocument> identities = [];

        await foreach (CredentialDocument identity in _credentials.QueryAsync(filter, cancellationToken))
        {
            if (!DocumentExpiry.IsExpired(identity))
                identities.Add(identity);

            if (identities.Count == wanted)
                break;
        }

        return identities;
    }

    public async Task<List<ProviderIdentityCount>> CountExternalIdentitiesByProviderAsync(CancellationToken cancellationToken = default)
    {
        Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);

        await foreach (TableEntity row in _credentials.QueryRowsAsync(ExternalIdentities, [ProviderCode], cancellationToken))
            if (row.GetString(ProviderCode) is { } code && !string.IsNullOrWhiteSpace(code))
                counts[code] = counts.GetValueOrDefault(code) + 1;

        return [.. counts.Select(count => new ProviderIdentityCount(count.Key, count.Value)).OrderBy(count => count.ProviderCode, StringComparer.OrdinalIgnoreCase)];
    }
}
