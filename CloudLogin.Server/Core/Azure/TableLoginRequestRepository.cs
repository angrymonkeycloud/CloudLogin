using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Domain;

namespace AngryMonkey.CloudLogin.Server.Core.Azure;

/// <summary>One-time sign-in, device and verification requests in the <c>LoginRequests</c> table, one partition each.</summary>
public sealed class TableLoginRequestRepository(TableCoreDatabase database) : ILoginRequestRepository
{
    private const string Row = "request";

    private readonly TableDocuments<LoginRequestDocument> _requests = new(database, CloudLoginCoreTables.Requests, request => (request.Id, Row));
    private readonly TableLookups _lookups = new(database);

    public Task<LoginRequestDocument?> GetAsync(string requestId, CancellationToken cancellationToken = default) => _requests.GetAsync(requestId, Row, cancellationToken);

    public async Task CreateAsync(LoginRequestDocument request, CancellationToken cancellationToken = default)
    {
        if (request.UserCodeHash is { } userCode)
            await _lookups.SaveAsync(LookupKinds.UserCode, userCode, request.Id, Row, request.ExpiresOn, cancellationToken);

        await _requests.CreateAsync(request, cancellationToken);
    }

    public Task<bool> TryReplaceAsync(LoginRequestDocument request, CancellationToken cancellationToken = default) => _requests.TryReplaceAsync(request, cancellationToken);

    public Task<bool> TryDeleteAsync(LoginRequestDocument request, CancellationToken cancellationToken = default) => _requests.TryDeleteAsync(request, cancellationToken);

    public async Task<LoginRequestDocument?> FindByUserCodeHashAsync(string userCodeHash, CancellationToken cancellationToken = default)
    {
        List<LoginRequestDocument> active = [];

        foreach ((string requestId, string row) in await _lookups.FindAsync(LookupKinds.UserCode, userCodeHash, cancellationToken))
            if (await _requests.GetAsync(requestId, row, cancellationToken) is { } request && request.UserCodeHash == userCodeHash && !DocumentExpiry.IsExpired(request))
                active.Add(request);

        return active.Count == 1 ? active[0] : null;
    }
}
