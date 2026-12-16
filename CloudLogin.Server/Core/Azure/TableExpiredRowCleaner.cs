using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AngryMonkey.CloudLogin.Server.Core.Azure;

/// <summary>
/// Deletes expired rows every hour, because Table Storage has no expiry of its own. It only reclaims space: a record past its
/// <c>ExpiresOn</c> is already refused wherever it is read, so nothing depends on when this runs.
/// </summary>
public sealed class TableExpiredRowCleaner(TableCoreDatabase database, ILogger<TableExpiredRowCleaner> logger, TimeProvider? time = null) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRun, _time, stoppingToken);

            while (true)
            {
                await TryCleanAsync(stoppingToken);
                await Task.Delay(Interval, _time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task TryCleanAsync(CancellationToken cancellationToken)
    {
        try
        {
            int deleted = await CleanAsync(cancellationToken);

            if (deleted > 0)
                logger.LogInformation("CloudLogin deleted {Count} expired rows.", deleted);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "CloudLogin could not delete its expired rows. It tries again in an hour.");
        }
    }

    /// <summary>Deletes every row that has expired, and returns how many.</summary>
    public async Task<int> CleanAsync(CancellationToken cancellationToken = default)
    {
        string expired = TableClient.CreateQueryFilter($"ExpiresOn lt {_time.GetUtcNow()}");
        int deleted = 0;

        foreach (string name in CloudLoginCoreTables.Expiring)
        {
            TableClient table = await database.GetTableAsync(name, cancellationToken);

            await foreach (TableEntity row in table.QueryAsync<TableEntity>(expired, select: ["PartitionKey", "RowKey", "Timestamp"], cancellationToken: cancellationToken))
                try
                {
                    // Only as it was read: a row given a new life in between stays.
                    using Response response = await table.DeleteEntityAsync(row.PartitionKey, row.RowKey, row.ETag, cancellationToken);

                    if (!response.IsError)
                        deleted++;
                }
                catch (RequestFailedException exception) when (exception.Status is 404 or 412)
                {
                }
        }

        return deleted;
    }
}
