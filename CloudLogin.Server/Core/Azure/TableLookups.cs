using Azure.Data.Tables;

namespace AngryMonkey.CloudLogin.Server.Core.Azure;

internal enum LookupKinds
{
    Token,
    Session,
    UserSessions,
    UserCode,
    UserMemberships
}

/// <summary>Finds records by a value that is not their key, with one partition read instead of a table scan.</summary>
/// <remarks>
/// A lookup and the record it points at are in different partitions, so they cannot be written together. The lookup is always
/// written first and every reader checks the record it leads to: an interrupted write can leave a lookup leading nowhere, never a
/// record that cannot be found.
/// </remarks>
internal sealed class TableLookups(TableCoreDatabase database)
{
    private const string Partition = "RecordPartition";
    private const string Row = "RecordRow";

    private static string KeyOf(LookupKinds kind, string value) => TableKeys.Encode($"{kind}|{value}");

    private static string TargetOf(string partition, string row) => TableKeys.Encode($"{partition}|{row}");

    public async Task SaveAsync(LookupKinds kind, string value, string partition, string row, DateTimeOffset? expiresOn, CancellationToken cancellationToken)
    {
        TableClient table = await database.GetTableAsync(CloudLoginCoreTables.Lookups, cancellationToken);
        TableEntity lookup = new(KeyOf(kind, value), TargetOf(partition, row)) { [Partition] = partition, [Row] = row };
        TableRows.SetDate(lookup, TableRows.ExpiresOn, expiresOn);

        await table.UpsertEntityAsync(lookup, TableUpdateMode.Replace, cancellationToken);
    }

    public async Task<List<(string Partition, string Row)>> FindAsync(LookupKinds kind, string value, CancellationToken cancellationToken)
    {
        TableClient table = await database.GetTableAsync(CloudLoginCoreTables.Lookups, cancellationToken);
        string key = KeyOf(kind, value);
        List<(string Partition, string Row)> targets = [];

        await foreach (TableEntity lookup in table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {key}"), cancellationToken: cancellationToken))
            targets.Add((lookup.GetString(Partition), lookup.GetString(Row)));

        return targets;
    }

    public async Task DeleteAsync(LookupKinds kind, string value, string partition, string row, CancellationToken cancellationToken)
    {
        TableClient table = await database.GetTableAsync(CloudLoginCoreTables.Lookups, cancellationToken);
        await table.DeleteEntityAsync(KeyOf(kind, value), TargetOf(partition, row), cancellationToken: cancellationToken);
    }
}
