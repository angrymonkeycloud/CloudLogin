using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Domain;
using Azure.Data.Tables;

namespace AngryMonkey.CloudLogin.Server.Core.Azure;

/// <summary>Applications in the <c>LoginApplications</c> table, one partition each.</summary>
public sealed class TableApplicationRepository(TableCoreDatabase database) : IApplicationRepository
{
    private const string Row = "application";

    private readonly TableDocuments<ApplicationDocument> _applications = new(database, CloudLoginCoreTables.Applications, application => (application.Id, Row));

    public Task<ApplicationDocument?> GetAsync(string clientId, CancellationToken cancellationToken = default) => _applications.GetAsync(clientId, Row, cancellationToken);

    public Task<List<ApplicationDocument>> GetAllAsync(CancellationToken cancellationToken = default) => _applications.GetAllAsync(cancellationToken);

    public Task CreateAsync(ApplicationDocument application, CancellationToken cancellationToken = default) => _applications.CreateAsync(application, cancellationToken);

    public Task ReplaceAsync(ApplicationDocument application, CancellationToken cancellationToken = default) => _applications.ReplaceAsync(application, cancellationToken);

    public Task<bool> TryReplaceAsync(ApplicationDocument application, CancellationToken cancellationToken = default) => _applications.TryReplaceAsync(application, cancellationToken);

    public Task DeleteAsync(string clientId, CancellationToken cancellationToken = default) => _applications.DeleteAsync(clientId, Row, cancellationToken);
}

/// <summary>Secret keys in the <c>LoginSecretKeys</c> table, one partition each. Only their hashes are stored.</summary>
public sealed class TableSecretKeyRepository(TableCoreDatabase database) : ISecretKeyRepository
{
    private const string Row = "key";

    private readonly TableDocuments<SecretKeyDocument> _keys = new(database, CloudLoginCoreTables.SecretKeys, key => (key.Id, Row));

    public Task<SecretKeyDocument?> GetAsync(string id, CancellationToken cancellationToken = default) => _keys.GetAsync(id, Row, cancellationToken);

    public Task<List<SecretKeyDocument>> GetAllAsync(CancellationToken cancellationToken = default) => _keys.GetAllAsync(cancellationToken);

    public Task CreateAsync(SecretKeyDocument key, CancellationToken cancellationToken = default) => _keys.CreateAsync(key, cancellationToken);

    public Task<bool> TryReplaceAsync(SecretKeyDocument key, CancellationToken cancellationToken = default) => _keys.TryReplaceAsync(key, cancellationToken);
}

/// <summary>Access codes in the <c>LoginAccessCodes</c> table, one partition each, with the owner in a column so a person's codes can be listed.</summary>
public sealed class TableAccessCodeRepository(TableCoreDatabase database) : IAccessCodeRepository
{
    private const string Row = "code";
    private const string UserIdColumn = nameof(AccessCodeDocument.UserId);

    private readonly TableDocuments<AccessCodeDocument> _codes = new(database, CloudLoginCoreTables.AccessCodes, code => (code.Id, Row), (code, row) => row[UserIdColumn] = code.UserId);

    public Task<AccessCodeDocument?> GetAsync(string id, CancellationToken cancellationToken = default) => _codes.GetAsync(id, Row, cancellationToken);

    public async Task<List<AccessCodeDocument>> GetForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        List<AccessCodeDocument> codes = [];

        await foreach (AccessCodeDocument code in _codes.QueryAsync(TableClient.CreateQueryFilter($"UserId eq {userId.ToString()}"), cancellationToken))
            codes.Add(code);

        return codes;
    }

    public Task CreateAsync(AccessCodeDocument code, CancellationToken cancellationToken = default) => _codes.CreateAsync(code, cancellationToken);

    public Task<bool> TryReplaceAsync(AccessCodeDocument code, CancellationToken cancellationToken = default) => _codes.TryReplaceAsync(code, cancellationToken);
}

/// <summary>Signing keys in the <c>LoginSigningKeys</c> table. Data Protection wraps their private half before it gets here.</summary>
public sealed class TableSigningKeyRepository(TableCoreDatabase database) : ISigningKeyRepository
{
    public async Task<IReadOnlyList<CloudLoginSigningKey>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        TableClient table = await database.GetTableAsync(CloudLoginCoreTables.SigningKeys, cancellationToken);
        List<CloudLoginSigningKey> keys = [];

        await foreach (TableEntity row in table.QueryAsync<TableEntity>(cancellationToken: cancellationToken))
            keys.Add(TableRows.Read<CloudLoginSigningKey>(row));

        return keys;
    }

    public async Task SaveAsync(CloudLoginSigningKey key, CancellationToken cancellationToken = default)
    {
        TableClient table = await database.GetTableAsync(CloudLoginCoreTables.SigningKeys, cancellationToken);
        TableEntity row = TableRows.Write(key, key.PartitionKeyValue, key.id, key.PublishExpiresOn.AddDays(1));

        await table.UpsertEntityAsync(row, TableUpdateMode.Replace, cancellationToken);
    }
}
