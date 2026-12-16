namespace AngryMonkey.CloudLogin.Server.Core.Abstractions;

/// <summary>Token signing keys kept in the database, for a deployment that does not sign through Key Vault.</summary>
public interface ISigningKeyRepository
{
    Task<IReadOnlyList<CloudLoginSigningKey>> GetAllAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(CloudLoginSigningKey key, CancellationToken cancellationToken = default);
}
