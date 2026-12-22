using AngryMonkey.Cloud;
using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Application;
using AngryMonkey.CloudLogin.Server.Core.Azure;
using Azure.Data.Tables;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using AngryMonkey.CloudLogin.Interfaces;

namespace AngryMonkey.CloudLogin.Server.Core;

public static class CoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers the storage core: the repositories of the configured database, the Table Storage
    /// identity index and the application services used by the CloudLogin authority.
    /// </summary>
    public static IServiceCollection AddCloudLoginCore(this IServiceCollection services, CloudLoginWebConfiguration configuration)
    {
        // A host with no database of CloudLogin's runs on its own ICloudLoginStore (the demos, tests, an in-memory harness)
        // and keeps the store it registered.
        if (!configuration.HasCoreDatabase)
            return services;

        CloudLoginCoreConfiguration core = configuration.Core;
        services.TryAddSingleton(core);
        services.TryAddSingleton(configuration.SignInProfiles);

        // ── Database ─────────────────────────────────────────────────────────
        switch (core.Database)
        {
            case CloudLoginDatabases.TableStorage:
                services.AddTableStorageDatabase();
                break;

            default:
                services.AddCosmosDatabase(configuration);
                break;
        }

        // ── Identity index ───────────────────────────────────────────────────
        if (configuration.AzureStorage is { } storage && storage.IsValid())
        {
            // The identity index is keyed, so the key has to exist before anything can resolve a
            // sign-in. Built eagerly rather than lazily: a missing, malformed or weak secret must
            // stop the application starting, not surface as a failed sign-in later. Built only
            // when there is Azure storage to key, so a host with no identity table never needs it.
            services.TryAddSingleton(Domain.IdentityKeyHasher.FromConfiguredSecrets(
                configuration.IdentityHmacSecret,
                configuration.IdentityHmacFallbackSecrets));

            services.TryAddSingleton<TableServiceClient>(_ => storage.CreateTableServiceClient());
            services.TryAddSingleton<IIdentityKeyStore, TableIdentityKeyStore>();
            services.TryAddSingleton<IUserWorkspaceIndexStore, TableUserWorkspaceIndexStore>();

            // A valid secret is not necessarily the right one, and the wrong one is invisible: every
            // lookup becomes a legitimate miss and sign-in silently registers a second account for
            // someone who already has one.
            services.TryAddSingleton<IdentityKeyVerification>();
            services.AddHostedService<CloudLoginIdentityKeyGuard>();
        }

        // ── Control plane (the admin portal's services) ──────────────────────
        services.TryAddSingleton(configuration);
        services.TryAddSingleton<IAdminAuthorizer, AdminAuthorizer>();
        services.TryAddSingleton<AdministratorService>();
        services.TryAddSingleton<ApplicationService>();
        services.TryAddSingleton<SecretKeyService>();
        services.TryAddSingleton<AccessCodeService>();
        services.TryAddSingleton<AdminSessionService>();
        services.TryAddSingleton<AdminUserService>();
        services.TryAddSingleton<AdminDashboardService>();
        services.TryAddSingleton<AuthorizationTransactionService>();
        services.AddCloudLoginBackChannelLogout();
        services.TryAddSingleton<SigningKeyAdminService>();
        services.TryAddSingleton<ProviderAdminService>();

        // ── Application services ─────────────────────────────────────────────
        services.TryAddSingleton<IAuditLogger>(provider => new AuditLogger(
            provider.GetRequiredService<IAuditEventRepository>(), core,
            provider.GetService<ILogger<AuditLogger>>()));

        // Scoped where CloudGeographyClient may itself be scoped in the host.
        services.TryAddScoped<IdentityNormalization>();
        services.TryAddSingleton<IdentityLinkingService>();
        services.TryAddScoped<CoreUserService>();
        services.TryAddScoped<ICloudLoginSecurityStore, CoreSecurityStore>();
        services.TryAddSingleton<SessionService>();
        services.TryAddSingleton<DeviceAuthorizationService>();
        services.TryAddSingleton<SignInProfileService>();

        services.TryAddSingleton<WorkspaceAccessService>(provider => new WorkspaceAccessService(
            provider.GetRequiredService<IWorkspaceRepository>(),
            provider.GetRequiredService<IWorkspaceAccessRepository>(),
            provider.GetService<IUserWorkspaceIndexStore>(),
            core,
            provider.GetRequiredService<IAuditLogger>(),
            provider.GetRequiredService<IUserRepository>(),
            provider.GetService<TimeProvider>()));

        // ── Authority contract adapters over the split storage core ──────────
        services.RemoveAll<ICloudLoginStore>();
        services.TryAddScoped<CoreCloudLoginStoreAdapter>();
        services.AddScoped<ICloudLoginStore>(provider => provider.GetRequiredService<CoreCloudLoginStoreAdapter>());

        services.RemoveAll<ICloudLoginWorkspaceRegistry>();
        services.AddScoped<ICloudLoginWorkspaceRegistry, CoreWorkspaceRegistryAdapter>();

        // Registered before the token issuer's TryAdd, so refresh tokens and signing keys live in
        // the core model too — no expiring security state remains outside it.
        services.RemoveAll<Tokens.ICloudLoginTokenStore>();
        services.AddSingleton<Tokens.ICloudLoginTokenStore, CoreTokenStoreAdapter>();

        // Verification codes join the other short-lived, single-winner requests in the core model,
        // ahead of the in-process fallback AddCloudLoginWeb registers for hosts without a database.
        services.RemoveAll<Verification.ICloudLoginVerificationStore>();
        services.AddSingleton<Verification.ICloudLoginVerificationStore, CoreVerificationStore>();

        return services;
    }

    // A new database is a value in CloudLoginDatabases, a method like these two, and its own implementations of the same contracts.

    private static void AddCosmosDatabase(this IServiceCollection services, CloudLoginWebConfiguration configuration)
    {
        services.TryAddSingleton<CosmosCoreDatabase>(provider => new(provider.GetService<CosmosClient>() ?? configuration.Cosmos.CreateClient(), configuration.Core));
        services.TryAddSingleton<ICoreDatabase>(provider => provider.GetRequiredService<CosmosCoreDatabase>());

        services.TryAddSingleton<IUserRepository, CosmosUserRepository>();
        services.TryAddSingleton<ICredentialRepository, CosmosCredentialRepository>();
        services.TryAddSingleton<IWorkspaceRepository, CosmosWorkspaceRepository>();
        services.TryAddSingleton<IWorkspaceAccessRepository, CosmosWorkspaceAccessRepository>();
        services.TryAddSingleton<ISessionRepository, CosmosSessionRepository>();
        services.TryAddSingleton<ILoginRequestRepository, CosmosLoginRequestRepository>();
        services.TryAddSingleton<IAuditEventRepository, CosmosAuditEventRepository>();
        services.TryAddSingleton<IApplicationRepository, CosmosApplicationRepository>();
        services.TryAddSingleton<ISecretKeyRepository, CosmosSecretKeyRepository>();
        services.TryAddSingleton<IAccessCodeRepository, CosmosAccessCodeRepository>();
        services.TryAddSingleton<ISigningKeyRepository, CosmosSigningKeyRepository>();
    }

    private static void AddTableStorageDatabase(this IServiceCollection services)
    {
        services.TryAddSingleton<TableCoreDatabase>();
        services.TryAddSingleton<ICoreDatabase>(provider => provider.GetRequiredService<TableCoreDatabase>());
        services.AddHostedService<TableExpiredRowCleaner>();

        services.TryAddSingleton<IUserRepository, TableUserRepository>();
        services.TryAddSingleton<ICredentialRepository, TableCredentialRepository>();
        services.TryAddSingleton<IWorkspaceRepository, TableWorkspaceRepository>();
        services.TryAddSingleton<IWorkspaceAccessRepository, TableWorkspaceAccessRepository>();
        services.TryAddSingleton<ISessionRepository, TableSessionRepository>();
        services.TryAddSingleton<ILoginRequestRepository, TableLoginRequestRepository>();
        services.TryAddSingleton<IAuditEventRepository, TableAuditEventRepository>();
        services.TryAddSingleton<IApplicationRepository, TableApplicationRepository>();
        services.TryAddSingleton<ISecretKeyRepository, TableSecretKeyRepository>();
        services.TryAddSingleton<IAccessCodeRepository, TableAccessCodeRepository>();
        services.TryAddSingleton<ISigningKeyRepository, TableSigningKeyRepository>();
    }
}
