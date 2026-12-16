using System.Net;
using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Domain;
using Azure;
using Azure.Data.Tables;

namespace AngryMonkey.CloudLogin.Server.Core.Azure;

/// <summary>
/// Users in the <c>LoginUsers</c> table, one partition each. Signing in reads one row; searching, which only administrators do,
/// reads the table.
/// </summary>
public sealed class TableUserRepository(TableCoreDatabase database) : IUserRepository
{
    private const string Row = "user";
    private const string LastSignedInOn = nameof(UserDocument.LastSignedInOn);

    /// <summary>The last sign-in has its own column, so recording one does not rewrite the profile.</summary>
    private readonly TableDocuments<UserDocument> _users = new(database, CloudLoginCoreTables.Users,
        user => (user.Id, Row),
        (user, row) => TableRows.SetDate(row, LastSignedInOn, user.LastSignedInOn),
        (user, row) => user.LastSignedInOn = row.GetDateTimeOffset(LastSignedInOn) ?? user.LastSignedInOn);

    public Task<UserDocument?> GetAsync(Guid userId, CancellationToken cancellationToken = default) => _users.GetAsync(userId.ToString(), Row, cancellationToken);

    public Task CreateAsync(UserDocument user, CancellationToken cancellationToken = default) => _users.CreateAsync(user, cancellationToken);

    public Task ReplaceAsync(UserDocument user, CancellationToken cancellationToken = default) => _users.ReplaceAsync(user, cancellationToken);

    public Task DeleteAsync(Guid userId, CancellationToken cancellationToken = default) => _users.DeleteAsync(userId.ToString(), Row, cancellationToken);

    public async Task UpdateLastSignedInAsync(Guid userId, DateTimeOffset lastSignedIn, CancellationToken cancellationToken = default)
    {
        TableClient table = await database.GetTableAsync(CloudLoginCoreTables.Users, cancellationToken);
        TableEntity change = new(TableKeys.Encode(userId.ToString()), Row);
        TableRows.SetDate(change, LastSignedInOn, lastSignedIn);

        try
        {
            await table.UpdateEntityAsync(change, ETag.All, TableUpdateMode.Merge, cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status == (int)HttpStatusCode.NotFound)
        {
            throw new CoreConcurrencyException("The user no longer exists.");
        }
    }

    public Task<List<UserDocument>> GetAllAsync(CancellationToken cancellationToken = default) => FindAsync(_ => true, cancellationToken);

    public Task<List<UserDocument>> GetByDisplayNameAsync(string displayName, CancellationToken cancellationToken = default)
    {
        string wanted = displayName.Trim();
        return FindAsync(user => string.Equals(DisplayName(user).Trim(), wanted, StringComparison.OrdinalIgnoreCase), cancellationToken);
    }

    public Task<List<UserDocument>> GetByNormalizedContactAsync(string normalizedValue, CancellationToken cancellationToken = default) =>
        FindAsync(user => user.Contacts.Any(contact => contact.NormalizedValue == normalizedValue), cancellationToken);

    public async Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        int count = 0;

        await foreach (TableEntity _ in _users.QueryRowsAsync(null, ["PartitionKey"], cancellationToken))
            count++;

        return count;
    }

    public async Task<List<UserDocument>> SearchAsync(string? term, int skip, int take, CancellationToken cancellationToken = default)
    {
        string fragment = (term ?? string.Empty).Trim().ToLowerInvariant();

        List<UserDocument> matches = await FindAsync(user => user.State != UserStates.Deleted
            && (fragment.Length == 0
                || DisplayName(user).Contains(fragment, StringComparison.OrdinalIgnoreCase)
                || (user.Username ?? string.Empty).Contains(fragment, StringComparison.OrdinalIgnoreCase)
                || user.Contacts.Any(contact => contact.NormalizedValue.Contains(fragment, StringComparison.Ordinal))), cancellationToken);

        return [.. matches.OrderByDescending(user => user.CreatedOn).Skip(Math.Max(0, skip)).Take(Math.Clamp(take, 1, 200))];
    }

    public Task<List<UserDocument>> GetAdministratorsAsync(CancellationToken cancellationToken = default) =>
        FindAsync(user => user.State != UserStates.Deleted && (user.IsGlobalAdmin || user.AdminRoles.Count > 0), cancellationToken);

    private static string DisplayName(UserDocument user) => $"{user.FirstName} {user.LastName}";

    private async Task<List<UserDocument>> FindAsync(Func<UserDocument, bool> matches, CancellationToken cancellationToken)
    {
        List<UserDocument> users = [];

        await foreach (UserDocument user in _users.QueryAsync(null, cancellationToken))
            if (matches(user))
                users.Add(user);

        return users;
    }
}
