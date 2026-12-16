using AngryMonkey.CloudLogin.Server;
using AngryMonkey.CloudLogin.Server.Core;
using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Azure;
using AngryMonkey.CloudLogin.Server.Core.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AngryMonkey.CloudLogin.Tests.Core;

/// <summary>A CloudLogin that keeps everything in Table Storage: how it is configured, and what only tables need.</summary>
public sealed class TableDatabaseTests
{
    private static CloudLoginWebConfiguration Configuration() => new()
    {
        Core = new() { Database = CloudLoginDatabases.TableStorage },
        AzureStorage = new() { ConnectionString = "UseDevelopmentStorage=true" },
        IdentityHmacSecret = TestIdentityHmac.Secret
    };

    private static void Validate(CloudLoginWebConfiguration configuration) => CloudLoginConfigurationValidator.Validate(configuration, isDevelopment: true);

    // ── Configuration ────────────────────────────────────────────────────────

    [Fact]
    public void Cosmos_stays_the_default() => Assert.Equal(CloudLoginDatabases.Cosmos, new CloudLoginWebConfiguration().Core.Database);

    [Fact]
    public void Table_storage_needs_no_cosmos_account() => Validate(Configuration());

    [Fact]
    public void Table_storage_without_a_storage_account_fails_startup()
    {
        CloudLoginWebConfiguration configuration = Configuration();
        configuration.AzureStorage = null;

        Assert.Contains("Azure Storage", Assert.Throws<InvalidOperationException>(() => Validate(configuration)).Message);
    }

    [Fact]
    public void Table_storage_still_needs_the_identity_secret()
    {
        CloudLoginWebConfiguration configuration = Configuration();
        configuration.IdentityHmacSecret = null;

        Assert.Throws<IdentityHmacSecretException>(() => Validate(configuration));
    }

    [Fact]
    public void Table_storage_registers_its_own_repositories_and_nothing_of_cosmos()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddCloudLoginCore(Configuration());

        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.IsType<TableCoreDatabase>(provider.GetRequiredService<ICoreDatabase>());
        Assert.IsType<TableUserRepository>(provider.GetRequiredService<IUserRepository>());
        Assert.IsType<TableCredentialRepository>(provider.GetRequiredService<ICredentialRepository>());
        Assert.IsType<TableWorkspaceRepository>(provider.GetRequiredService<IWorkspaceRepository>());
        Assert.IsType<TableWorkspaceAccessRepository>(provider.GetRequiredService<IWorkspaceAccessRepository>());
        Assert.IsType<TableSessionRepository>(provider.GetRequiredService<ISessionRepository>());
        Assert.IsType<TableLoginRequestRepository>(provider.GetRequiredService<ILoginRequestRepository>());
        Assert.IsType<TableAuditEventRepository>(provider.GetRequiredService<IAuditEventRepository>());
        Assert.IsType<TableApplicationRepository>(provider.GetRequiredService<IApplicationRepository>());
        Assert.IsType<TableSecretKeyRepository>(provider.GetRequiredService<ISecretKeyRepository>());
        Assert.IsType<TableSigningKeyRepository>(provider.GetRequiredService<ISigningKeyRepository>());
        Assert.DoesNotContain(services, service => (service.ImplementationType ?? service.ServiceType).Name.StartsWith("Cosmos", StringComparison.Ordinal));
        Assert.Contains(services, service => service.ServiceType == typeof(IHostedService) && service.ImplementationType == typeof(TableExpiredRowCleaner));
    }

    // ── Against a real Table Storage ─────────────────────────────────────────

    [StorageFact]
    public async Task Only_expired_rows_are_cleaned()
    {
        TableCoreDatabase database = CoreDatabaseFixture.Tables($"cleaning-{Guid.NewGuid():N}");
        TestTimeProvider time = new(DateTimeOffset.UtcNow);
        TableLoginRequestRepository requests = new(database);
        TableUserRepository users = new(database);
        LoginRequestDocument soon = new() { Id = "soon", UserCodeHash = "code", ExpiresOn = time.GetUtcNow().AddMinutes(10) };
        LoginRequestDocument later = new() { Id = "later", ExpiresOn = time.GetUtcNow().AddDays(10) };
        UserDocument user = new() { Id = Guid.NewGuid().ToString() };
        await requests.CreateAsync(soon);
        await requests.CreateAsync(later);
        await users.CreateAsync(user);

        TableExpiredRowCleaner cleaner = CoreDatabaseFixture.Cleaner(database, time);
        Assert.Equal(0, await cleaner.CleanAsync());

        time.Advance(TimeSpan.FromHours(1));

        // The request and the lookup that finds it by its code.
        Assert.Equal(2, await cleaner.CleanAsync());
        Assert.Null(await requests.GetAsync("soon"));
        Assert.NotNull(await requests.GetAsync("later"));
        Assert.NotNull(await users.GetAsync(Guid.Parse(user.Id)));
    }

    [StorageFact]
    public async Task Realms_in_one_account_do_not_see_each_other()
    {
        TableUserRepository first = new(CoreDatabaseFixture.Tables($"realm-{Guid.NewGuid():N}"));
        TableUserRepository second = new(CoreDatabaseFixture.Tables($"realm-{Guid.NewGuid():N}"));
        UserDocument user = new() { Id = Guid.NewGuid().ToString() };
        await first.CreateAsync(user);

        Assert.Equal(1, await first.CountAsync());
        Assert.Equal(0, await second.CountAsync());
        Assert.Null(await second.GetAsync(Guid.Parse(user.Id)));
    }

    [StorageFact]
    public async Task Ids_that_differ_only_in_characters_a_key_cannot_hold_stay_apart()
    {
        TableApplicationRepository applications = new(CoreDatabaseFixture.Tables($"keys-{Guid.NewGuid():N}"));
        string[] ids = ["a/b", "a\\b", "a#b", "a?b", "a%b", "a+b", "a b", "a~b", "a~002Fb", "a%2Fb", "a'b", "a\tb", "A/b", "نور", "🌸", new('x', 600), new('x', 601)];

        foreach (string id in ids)
            await applications.CreateAsync(new() { Id = id, ClientId = id });

        foreach (string id in ids)
            Assert.Equal(id, (await applications.GetAsync(id))!.ClientId);

        Assert.Equal(ids.Length, (await applications.GetAllAsync()).Count);
    }

    [StorageFact]
    public async Task Signing_keys_are_kept_whole()
    {
        TableSigningKeyRepository keys = new(CoreDatabaseFixture.Tables($"signing-{Guid.NewGuid():N}"));
        CloudLoginSigningKey key = new() { KeyId = "key-1", ProtectedPrivateKey = new('p', 900), PublicX = "x", PublicY = "y", SigningExpiresOn = DateTimeOffset.UtcNow.AddDays(30), PublishExpiresOn = DateTimeOffset.UtcNow.AddDays(60) };
        await keys.SaveAsync(key);
        await keys.SaveAsync(key);

        CloudLoginSigningKey saved = Assert.Single(await keys.GetAllAsync());
        Assert.Equal((key.KeyId, key.ProtectedPrivateKey, key.PublicX, key.PublicY), (saved.KeyId, saved.ProtectedPrivateKey, saved.PublicX, saved.PublicY));
        Assert.Equal((key.SigningExpiresOn, key.PublishExpiresOn), (saved.SigningExpiresOn, saved.PublishExpiresOn));
    }
}
