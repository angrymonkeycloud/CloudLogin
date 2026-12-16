using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Domain;
using AngryMonkey.CloudLogin.Server.Serialization;
using Azure;
using Azure.Data.Tables;

namespace AngryMonkey.CloudLogin.Server.Core.Azure;

/// <summary>
/// How a record becomes a table row: the same JSON Cosmos stores, in one or more <c>Document</c> columns, beside the few columns
/// the repositories filter on.
/// </summary>
internal static class TableRows
{
    public const string ExpiresOn = nameof(IExpiringDocument.ExpiresOn);

    private const string Document = "Document";

    /// <summary>A text column holds 64 KB, which is 32,768 characters.</summary>
    private const int ChunkLength = 32_000;

    /// <summary>The earliest date a table column can hold.</summary>
    private static readonly DateTimeOffset EarliestDate = new(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions Options = CreateOptions();

    /// <summary>The row's own ETag and ExpiresOn replace <c>_etag</c> and <c>ttl</c>, which only mean something to Cosmos.</summary>
    private static JsonSerializerOptions CreateOptions() => new(ConfigurableCosmosSerializer.CreateDefaultOptions())
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                type =>
                {
                    if (!typeof(CloudLoginCoreDocument).IsAssignableFrom(type.Type))
                        return;

                    for (int index = type.Properties.Count - 1; index >= 0; index--)
                        if (type.Properties[index].Name is "_etag" or "ttl")
                            type.Properties.RemoveAt(index);
                }
            }
        }
    };

    public static TableEntity Write<T>(T document, string partitionKey, string rowKey, DateTimeOffset? expiresOn)
    {
        TableEntity row = new(partitionKey, rowKey);

        // The serializer escapes everything outside ASCII, so a chunk never ends inside a character.
        string json = JsonSerializer.Serialize(document, Options);

        for (int index = 0; index * ChunkLength < json.Length; index++)
            row[ChunkName(index)] = json.Substring(index * ChunkLength, Math.Min(ChunkLength, json.Length - (index * ChunkLength)));

        SetDate(row, ExpiresOn, expiresOn);
        return row;
    }

    public static T Read<T>(TableEntity row)
    {
        string json = row.GetString(Document) ?? throw new InvalidOperationException($"Row '{row.PartitionKey}' / '{row.RowKey}' holds no record.");

        for (int index = 1; row.GetString(ChunkName(index)) is { } chunk; index++)
            json += chunk;

        return JsonSerializer.Deserialize<T>(json, Options)!;
    }

    /// <summary>Sets a date column. A date never set (year 1) is left out, because the service refuses it.</summary>
    public static void SetDate(TableEntity row, string column, DateTimeOffset? value)
    {
        if (value is { } date)
            if (date >= EarliestDate)
                row[column] = date.ToUniversalTime();
            else if (column == ExpiresOn)
                row[column] = EarliestDate;
    }

    private static string ChunkName(int index) => index == 0 ? Document : $"{Document}{index}";
}

/// <summary>One step of a transaction: the record, and the row it becomes.</summary>
internal sealed record TableChange(TableTransactionActionType Type, CloudLoginCoreDocument Document, TableEntity Row);

/// <summary>One kind of record in one table. The Table Storage counterpart of <see cref="CosmosCoreOperations"/>.</summary>
internal sealed class TableDocuments<T>(
    TableCoreDatabase database,
    string table,
    Func<T, (string Partition, string Row)> keyOf,
    Action<T, TableEntity>? setColumns = null,
    Action<T, TableEntity>? readColumns = null) where T : CloudLoginCoreDocument
{
    private Task<TableClient> TableAsync(CancellationToken cancellationToken) => database.GetTableAsync(table, cancellationToken);

    public TableEntity ToRow(T document)
    {
        (string partition, string row) = keyOf(document);
        TableEntity entity = TableRows.Write(document, TableKeys.Encode(partition), TableKeys.Encode(row), (document as IExpiringDocument)?.ExpiresOn);
        setColumns?.Invoke(document, entity);

        return entity;
    }

    private T FromRow(TableEntity row)
    {
        T document = TableRows.Read<T>(row);
        document.ETag = row.ETag.ToString();
        readColumns?.Invoke(document, row);

        return document;
    }

    public async Task<T?> GetAsync(string partition, string row, CancellationToken cancellationToken)
    {
        TableClient client = await TableAsync(cancellationToken);
        NullableResponse<TableEntity> found = await client.GetEntityIfExistsAsync<TableEntity>(
            TableKeys.Encode(partition), TableKeys.Encode(row), cancellationToken: cancellationToken);

        return found.HasValue ? FromRow(found.Value!) : null;
    }

    public async Task CreateAsync(T document, CancellationToken cancellationToken)
    {
        TableClient client = await TableAsync(cancellationToken);

        try
        {
            SetETag(document, await client.AddEntityAsync(ToRow(document), cancellationToken));
        }
        catch (RequestFailedException exception) when (exception.Status == (int)HttpStatusCode.Conflict)
        {
            throw new CoreConflictException("A record with the same id already exists.");
        }
    }

    public async Task ReplaceAsync(T document, CancellationToken cancellationToken)
    {
        TableClient client = await TableAsync(cancellationToken);

        try
        {
            SetETag(document, await client.UpdateEntityAsync(ToRow(document), ETagOf(document), TableUpdateMode.Replace, cancellationToken));
        }
        catch (RequestFailedException exception) when (exception.Status == (int)HttpStatusCode.PreconditionFailed)
        {
            throw new CoreConcurrencyException("The record changed since it was read.");
        }
        catch (RequestFailedException exception) when (exception.Status == (int)HttpStatusCode.NotFound)
        {
            throw new CoreConcurrencyException("The record no longer exists.");
        }
    }

    public async Task<bool> TryReplaceAsync(T document, CancellationToken cancellationToken)
    {
        try
        {
            await ReplaceAsync(document, cancellationToken);
            return true;
        }
        catch (CoreConcurrencyException)
        {
            return false;
        }
    }

    public async Task UpsertAsync(T document, CancellationToken cancellationToken)
    {
        TableClient client = await TableAsync(cancellationToken);
        SetETag(document, await client.UpsertEntityAsync(ToRow(document), TableUpdateMode.Replace, cancellationToken));
    }

    public async Task DeleteAsync(string partition, string row, CancellationToken cancellationToken)
    {
        TableClient client = await TableAsync(cancellationToken);
        await client.DeleteEntityAsync(TableKeys.Encode(partition), TableKeys.Encode(row), cancellationToken: cancellationToken);
    }

    /// <summary>Deletes the record only as it was read. False when it changed, or somebody else deleted it first.</summary>
    public async Task<bool> TryDeleteAsync(T document, CancellationToken cancellationToken)
    {
        TableClient client = await TableAsync(cancellationToken);
        (string partition, string row) = keyOf(document);

        try
        {
            // The client reports a row that is already gone as a 404 response, not as an exception.
            using Response response = await client.DeleteEntityAsync(TableKeys.Encode(partition), TableKeys.Encode(row), ETagOf(document), cancellationToken);
            return !response.IsError;
        }
        catch (RequestFailedException exception) when (exception.Status is (int)HttpStatusCode.PreconditionFailed or (int)HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public Task<List<T>> GetAllAsync(CancellationToken cancellationToken) => ListAsync(null, cancellationToken);

    public Task<List<T>> GetPartitionAsync(string partition, CancellationToken cancellationToken)
    {
        string key = TableKeys.Encode(partition);
        return ListAsync(TableClient.CreateQueryFilter($"PartitionKey eq {key}"), cancellationToken);
    }

    private async Task<List<T>> ListAsync(string? filter, CancellationToken cancellationToken)
    {
        List<T> documents = [];

        await foreach (T document in QueryAsync(filter, cancellationToken))
            documents.Add(document);

        return documents;
    }

    public async IAsyncEnumerable<T> QueryAsync(string? filter, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        TableClient client = await TableAsync(cancellationToken);

        await foreach (TableEntity row in client.QueryAsync<TableEntity>(filter, cancellationToken: cancellationToken))
            yield return FromRow(row);
    }

    public async IAsyncEnumerable<TableEntity> QueryRowsAsync(string? filter, IEnumerable<string> columns, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        TableClient client = await TableAsync(cancellationToken);

        await foreach (TableEntity row in client.QueryAsync<TableEntity>(filter, select: columns, cancellationToken: cancellationToken))
            yield return row;
    }

    /// <summary>Applies every change or none. All of them must be in one partition.</summary>
    public async Task SubmitAsync(IReadOnlyList<TableChange> changes, CancellationToken cancellationToken)
    {
        TableClient client = await TableAsync(cancellationToken);

        Response<IReadOnlyList<Response>> responses = await client.SubmitTransactionAsync(
            changes.Select(change => new TableTransactionAction(change.Type, change.Row, change.Type == TableTransactionActionType.Add ? default : ETagOf(change.Document))),
            cancellationToken);

        for (int index = 0; index < changes.Count; index++)
            if (changes[index].Type != TableTransactionActionType.Delete)
                SetETag(changes[index].Document, responses.Value[index]);
    }

    private static ETag ETagOf(CloudLoginCoreDocument document) => string.IsNullOrEmpty(document.ETag) ? ETag.All : new ETag(document.ETag);

    private static void SetETag(CloudLoginCoreDocument document, Response response) => document.ETag = response.Headers.ETag?.ToString();
}
