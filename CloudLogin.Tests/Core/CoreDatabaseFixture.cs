using AngryMonkey.CloudLogin.Server;
using AngryMonkey.CloudLogin.Server.Core;
using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngryMonkey.CloudLogin.Tests.Core;

public enum TestDatabases
{
    InMemory,
    TableStorage,
    Cosmos
}

/// <summary>
/// The databases the contract tests run against. The in-memory doubles always; a real one when a connection string for it is in
/// the environment, which is how the workflow passes its Azurite service.
/// </summary>
/// <remarks>
/// Locally: <c>docker run -d -p 10002:10002 mcr.microsoft.com/azure-storage/azurite azurite-table --tableHost 0.0.0.0</c> and
/// <c>CLOUDLOGIN_TEST_STORAGE=UseDevelopmentStorage=true</c>.
/// </remarks>
internal sealed class CoreDatabaseFixture
{
    public const string StorageVariable = "CLOUDLOGIN_TEST_STORAGE";
    public const string CosmosVariable = "CLOUDLOGIN_TEST_COSMOS";

    /// <summary>One realm for the run, so a run never meets the records of another.</summary>
    private static readonly CloudLoginCoreConfiguration Configuration = new() { RealmId = $"tests-{Guid.NewGuid():N}" };

    private static readonly Dictionary<TestDatabases, CoreDatabaseFixture> Databases = [];

    public required IUserRepository Users { get; init; }
    public required ICredentialRepository Credentials { get; init; }
    public required IWorkspaceRepository Workspaces { get; init; }
    public required IWorkspaceAccessRepository Access { get; init; }
    public required ISessionRepository Sessions { get; init; }
    public required ILoginRequestRepository Requests { get; init; }
    public required IAuditEventRepository AuditEvents { get; init; }
    public required IApplicationRepository Applications { get; init; }
    public required ISecretKeyRepository SecretKeys { get; init; }
    public required IAccessCodeRepository AccessCodes { get; init; }
    public ISigningKeyRepository? SigningKeys { get; init; }

    public static string? StorageConnection => Value(StorageVariable);

    public static string? CosmosConnection => Value(CosmosVariable);

    private static string? Value(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value : null;

    public static TheoryData<TestDatabases> Available
    {
        get
        {
            TheoryData<TestDatabases> databases = [TestDatabases.InMemory, .. Real];
            return databases;
        }
    }

    public static IEnumerable<TestDatabases> Real
    {
        get
        {
            if (StorageConnection is not null)
                yield return TestDatabases.TableStorage;

            if (CosmosConnection is not null)
                yield return TestDatabases.Cosmos;
        }
    }

    public static CoreDatabaseFixture For(TestDatabases database)
    {
        lock (Databases)
            return Databases.TryGetValue(database, out CoreDatabaseFixture? fixture) ? fixture : Databases[database] = Create(database);
    }

    public static TableCoreDatabase Tables(string? realm = null) =>
        new(new TableServiceClient(StorageConnection), realm is null ? Configuration : new CloudLoginCoreConfiguration { RealmId = realm });

    public static TableExpiredRowCleaner Cleaner(TableCoreDatabase database, TimeProvider time) => new(database, NullLogger<TableExpiredRowCleaner>.Instance, time);

    private static CoreDatabaseFixture Create(TestDatabases database) => database switch
    {
        TestDatabases.TableStorage => OverTables(Tables()),
        TestDatabases.Cosmos => OverCosmos(new(new CosmosConfiguration { ConnectionString = CosmosConnection, GatewayMode = true }.CreateClient(), Configuration)),
        _ => new()
        {
            Users = new InMemoryUserRepository(),
            Credentials = new InMemoryCredentialRepository(),
            Workspaces = new InMemoryWorkspaceRepository(),
            Access = new InMemoryWorkspaceAccessRepository(),
            Sessions = new InMemorySessionRepository(),
            Requests = new InMemoryLoginRequestRepository(),
            AuditEvents = new InMemoryAuditEventRepository(),
            Applications = new InMemoryApplicationRepository(),
            SecretKeys = new InMemorySecretKeyRepository(),
            AccessCodes = new InMemoryAccessCodeRepository()
        }
    };

    private static CoreDatabaseFixture OverTables(TableCoreDatabase tables) => new()
    {
        Users = new TableUserRepository(tables),
        Credentials = new TableCredentialRepository(tables),
        Workspaces = new TableWorkspaceRepository(tables),
        Access = new TableWorkspaceAccessRepository(tables),
        Sessions = new TableSessionRepository(tables),
        Requests = new TableLoginRequestRepository(tables),
        AuditEvents = new TableAuditEventRepository(tables),
        Applications = new TableApplicationRepository(tables),
        SecretKeys = new TableSecretKeyRepository(tables),
        AccessCodes = new TableAccessCodeRepository(tables),
        SigningKeys = new TableSigningKeyRepository(tables)
    };

    private static CoreDatabaseFixture OverCosmos(CosmosCoreDatabase cosmos) => new()
    {
        Users = new CosmosUserRepository(cosmos),
        Credentials = new CosmosCredentialRepository(cosmos),
        Workspaces = new CosmosWorkspaceRepository(cosmos),
        Access = new CosmosWorkspaceAccessRepository(cosmos),
        Sessions = new CosmosSessionRepository(cosmos),
        Requests = new CosmosLoginRequestRepository(cosmos),
        AuditEvents = new CosmosAuditEventRepository(cosmos),
        Applications = new CosmosApplicationRepository(cosmos),
        SecretKeys = new CosmosSecretKeyRepository(cosmos),
        AccessCodes = new CosmosAccessCodeRepository(cosmos),
        SigningKeys = new CosmosSigningKeyRepository(cosmos)
    };
}

/// <summary>A test that needs a real Table Storage, and says so when there is none.</summary>
public sealed class StorageFactAttribute : FactAttribute
{
    public StorageFactAttribute()
    {
        if (CoreDatabaseFixture.StorageConnection is null)
            Skip = $"Set {CoreDatabaseFixture.StorageVariable} to a storage connection string to run this against Table Storage.";
    }
}
