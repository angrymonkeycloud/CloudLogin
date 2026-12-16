using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using Microsoft.Azure.Cosmos;

namespace AngryMonkey.CloudLogin.Server.Core.Azure;

/// <summary>Signing keys in their own <c>SigningKeys</c> container, created the first time a key is read or saved.</summary>
public sealed class CosmosSigningKeyRepository(CosmosCoreDatabase database) : ISigningKeyRepository
{
    public async Task<IReadOnlyList<CloudLoginSigningKey>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        Container container = await database.GetContainerAsync(CloudLoginCoreContainers.SigningKeysFallback, cancellationToken);

        return await CosmosCoreOperations.QueryAsync<CloudLoginSigningKey>(
            container,
            new QueryDefinition("SELECT VALUE root FROM root WHERE root.pk = 'SigningKey'"),
            new QueryRequestOptions { PartitionKey = new PartitionKey("SigningKey") },
            cancellationToken);
    }

    public async Task SaveAsync(CloudLoginSigningKey key, CancellationToken cancellationToken = default)
    {
        Container container = await database.GetContainerAsync(CloudLoginCoreContainers.SigningKeysFallback, cancellationToken);
        await container.UpsertItemAsync(key, new PartitionKey(key.PartitionKeyValue), cancellationToken: cancellationToken);
    }
}
