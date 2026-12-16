using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Domain;
using Azure.Data.Tables;

namespace AngryMonkey.CloudLogin.Server.Core.Azure;

/// <summary>
/// Security events in the <c>LoginAuditEvents</c> table. Keys start with the month, then the moment, both counted backwards, so
/// reading from the top of the table reads the newest events.
/// </summary>
public sealed class TableAuditEventRepository(TableCoreDatabase database) : IAuditEventRepository
{
    private const string EventType = nameof(AuditEventDocument.EventType);

    private readonly TableDocuments<AuditEventDocument> _events = new(database, CloudLoginCoreTables.AuditEvents,
        auditEvent => (PartitionOf(auditEvent.PartitionKey), $"{DateTimeOffset.MaxValue.Ticks - auditEvent.OccurredOn.UtcTicks:D19}|{auditEvent.Id}"),
        (auditEvent, row) =>
        {
            TableRows.SetDate(row, nameof(AuditEventDocument.OccurredOn), auditEvent.OccurredOn);
            row[EventType] = auditEvent.EventType;
            row[nameof(AuditEventDocument.ClientId)] = auditEvent.ClientId;
            row[nameof(AuditEventDocument.UserId)] = auditEvent.UserId;
            row[nameof(AuditEventDocument.ActorUserId)] = auditEvent.ActorUserId;
            row[nameof(AuditEventDocument.Result)] = auditEvent.Result;
        });

    public Task AppendAsync(AuditEventDocument auditEvent, CancellationToken cancellationToken = default) => _events.CreateAsync(auditEvent, cancellationToken);

    public async Task<List<AuditEventDocument>> GetPartitionAsync(string partitionKey, int maxCount = 100, CancellationToken cancellationToken = default)
    {
        string partition = TableKeys.Encode(PartitionOf(partitionKey));
        List<AuditEventDocument> events = [];

        await foreach (AuditEventDocument auditEvent in _events.QueryAsync(TableClient.CreateQueryFilter($"PartitionKey eq {partition}"), cancellationToken))
        {
            if (events.Count >= maxCount)
                break;

            if (!DocumentExpiry.IsExpired(auditEvent))
                events.Add(auditEvent);
        }

        return events;
    }

    public async Task<List<AuditEventDocument>> QueryAsync(AuditEventQuery query, CancellationToken cancellationToken = default)
    {
        int take = Math.Clamp(query.Take, 1, AuditEventQuery.MaxTake);
        PriorityQueue<AuditEventDocument, DateTimeOffset> newest = new();
        string? month = null;

        await foreach (AuditEventDocument auditEvent in _events.QueryAsync(FilterFor(query), cancellationToken))
        {
            string eventMonth = MonthOf(auditEvent.PartitionKey);

            // Every month still to come is older than what is already held.
            if (month is not null && month != eventMonth && newest.Count >= take)
                break;

            month = eventMonth;

            if (DocumentExpiry.IsExpired(auditEvent) || !IsWanted(query, auditEvent.EventType))
                continue;

            newest.Enqueue(auditEvent, auditEvent.OccurredOn);

            if (newest.Count > take)
                newest.Dequeue();
        }

        return [.. newest.UnorderedItems.Select(item => item.Element).OrderByDescending(auditEvent => auditEvent.OccurredOn)];
    }

    public async Task<int> CountAsync(AuditEventQuery query, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        int count = 0;

        await foreach (TableEntity row in _events.QueryRowsAsync(FilterFor(query), [EventType, TableRows.ExpiresOn], cancellationToken))
            if (IsWanted(query, row.GetString(EventType)) && (row.GetDateTimeOffset(TableRows.ExpiresOn) is not { } expiresOn || expiresOn > now))
                count++;

        return count;
    }

    /// <summary>The <c>yyyyMM</c> that ends <c>{realm}|{subject}|{yyyyMM}</c>.</summary>
    private static string MonthOf(string partitionKey) => partitionKey[^6..];

    private static string PartitionOf(string partitionKey) => $"{MonthKey(int.Parse(MonthOf(partitionKey)))}|{partitionKey}";

    private static string MonthKey(int yearAndMonth) => (999999 - yearAndMonth).ToString("D6");

    private static string MonthKey(DateTimeOffset moment) => MonthKey((moment.UtcDateTime.Year * 100) + moment.UtcDateTime.Month);

    /// <summary>Event types are compared here rather than in the filter, which the service limits to 15 comparisons.</summary>
    private static bool IsWanted(AuditEventQuery query, string eventType) =>
        (query.EventTypes.Count == 0 || query.EventTypes.Contains(eventType, StringComparer.Ordinal))
        && (string.IsNullOrWhiteSpace(query.EventTypePrefix) || eventType.StartsWith(query.EventTypePrefix, StringComparison.Ordinal));

    private static string? FilterFor(AuditEventQuery query)
    {
        List<string> conditions = [];

        if (query.To is { } to)
            conditions.Add(TableClient.CreateQueryFilter($"PartitionKey ge {MonthKey(to)} and OccurredOn lt {to.ToUniversalTime()}"));

        if (query.From is { } from)
        {
            // The character after "|", which separates the month from the rest of the key.
            string end = MonthKey(from) + '}';
            conditions.Add(TableClient.CreateQueryFilter($"PartitionKey lt {end} and OccurredOn ge {from.ToUniversalTime()}"));
        }

        if (!string.IsNullOrWhiteSpace(query.ClientId))
            conditions.Add(TableClient.CreateQueryFilter($"ClientId eq {query.ClientId}"));

        if (!string.IsNullOrWhiteSpace(query.UserId))
            conditions.Add(TableClient.CreateQueryFilter($"UserId eq {query.UserId}"));

        if (!string.IsNullOrWhiteSpace(query.ActorUserId))
            conditions.Add(TableClient.CreateQueryFilter($"ActorUserId eq {query.ActorUserId}"));

        if (!string.IsNullOrWhiteSpace(query.Result))
            conditions.Add(TableClient.CreateQueryFilter($"Result eq {query.Result}"));

        return conditions.Count == 0 ? null : string.Join(" and ", conditions);
    }
}
