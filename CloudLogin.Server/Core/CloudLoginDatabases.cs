namespace AngryMonkey.CloudLogin.Server.Core;

/// <summary>
/// The databases CloudLogin can keep its records in. Each one registers its own implementation of the repository contracts in
/// <c>Core/Abstractions</c>, and nothing above those contracts knows which is in use.
/// </summary>
public enum CloudLoginDatabases
{
    /// <summary>Azure Cosmos DB, with the identity index in Azure Table Storage. Both accounts are required.</summary>
    Cosmos,

    /// <summary>Azure Table Storage for everything. One storage account is all a deployment needs.</summary>
    TableStorage
}
