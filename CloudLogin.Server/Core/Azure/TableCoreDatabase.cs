using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using Azure.Data.Tables;

namespace AngryMonkey.CloudLogin.Server.Core.Azure;

/// <summary>CloudLogin's tables in one storage account, each created the first time it is used.</summary>
public sealed class TableCoreDatabase(TableServiceClient tableService, CloudLoginCoreConfiguration configuration) : ICoreDatabase
{
    private readonly ConcurrentDictionary<string, TableClient> _tables = new(StringComparer.Ordinal);

    public string Description => $"Table Storage account '{tableService.AccountName}', realm '{configuration.RealmId}'";

    public async Task<TableClient> GetTableAsync(string table, CancellationToken cancellationToken = default)
    {
        if (_tables.TryGetValue(table, out TableClient? ready))
            return ready;

        TableClient client = tableService.GetTableClient(CloudLoginCoreTables.NameFor(table, configuration.RealmId));
        await client.CreateIfNotExistsAsync(cancellationToken);

        return _tables.GetOrAdd(table, client);
    }

    public async Task ProvisionAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (string table in CloudLoginCoreTables.All)
            await GetTableAsync(table, cancellationToken);
    }
}

/// <summary>Turns record ids into keys Table Storage accepts.</summary>
internal static class TableKeys
{
    private const char Escape = '~';

    /// <summary>The service allows 512 characters. A longer id - a large passkey id - is replaced by its hash.</summary>
    private const int MaximumLength = 480;

    /// <summary>
    /// Escapes what a key may not contain, the escape character included, so two ids never become one key. Keys are never turned
    /// back into ids: the record itself holds its id.
    /// </summary>
    public static string Encode(string id)
    {
        StringBuilder key = new(id.Length);

        foreach (char character in id)
            if (character is '/' or '\\' or '#' or '?' or '%' or '+' or Escape || char.IsControl(character) || char.IsSurrogate(character))
                key.Append(Escape).Append(((int)character).ToString("X4"));
            else
                key.Append(character);

        return key.Length <= MaximumLength ? key.ToString() : $"{Escape}sha256-{Convert.ToHexStringLower(SHA256.HashData(Encoding.Unicode.GetBytes(id)))}";
    }
}
