using System.Net;
using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using Azure;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AngryMonkey.CloudLogin.Server.Storage;

/// <summary>
/// Creates CloudLogin's own database - Cosmos containers or tables - at startup.
/// <para>
/// CloudLogin owns its schema, so a deployment needs no separate provisioning step: this runs
/// identically whether the app is composed by an Aspire/CoconutSharp AppHost, started by
/// <c>dotnet run</c> against a connection string, or published to App Service. An AppHost that
/// also declares the same resources is harmless - every call here is create-if-not-exists.
/// </para>
/// Runs before the first request is served so a cold start never races container creation.
/// </summary>
public sealed class CloudLoginStorageProvisioner(
    CloudLoginWebConfiguration configuration,
    IServiceProvider services,
    ILogger<CloudLoginStorageProvisioner>? logger = null) : IHostedService
{
    private readonly CloudLoginWebConfiguration _configuration = configuration;
    private readonly IServiceProvider _services = services;
    private readonly ILogger<CloudLoginStorageProvisioner>? _logger = logger;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_configuration.HasCoreDatabase)
            return;

        try
        {
            await ProvisionCoreAsync(cancellationToken);
        }
        catch (Exception exception) when (IsRefused(exception))
        {
            // Creating databases and containers is a Cosmos control-plane operation, which the
            // data-plane RBAC role a managed identity usually holds does not grant. That is a
            // supported deployment shape - the AppHost's own deployment credentials provision the
            // resources instead - so this is not a startup failure. If the containers genuinely
            // are missing, the first data call says so plainly.
            _logger?.LogInformation(
                exception,
                "CloudLogin could not create its storage: the running identity may not create containers or tables. " +
                "Continuing: they are expected to be provisioned already.");
        }
        catch (Exception exception)
        {
            // Never block startup on provisioning: the repositories create what they need lazily
            // on first use, so a transient failure here must not take the authority down.
            _logger?.LogWarning(
                exception,
                "CloudLogin storage provisioning did not complete; it will be retried on first use.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static bool IsRefused(Exception exception) =>
        exception is CosmosException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } or RequestFailedException { Status: 401 or 403 };

    private async Task ProvisionCoreAsync(CancellationToken cancellationToken)
    {
        ICoreDatabase database = _services.GetRequiredService<ICoreDatabase>();
        await database.ProvisionAllAsync(cancellationToken);

        _logger?.LogInformation("CloudLogin storage ready: {Database}.", database.Description);
    }
}

public static class CloudLoginStorageProvisioningExtensions
{
    /// <summary>
    /// Registers the startup provisioner that creates CloudLogin's database and containers.
    /// Idempotent across both hosts - the standalone site and an embedded host both call it.
    /// </summary>
    public static IServiceCollection AddCloudLoginStorageProvisioning(this IServiceCollection services)
    {
        if (services.Any(descriptor => descriptor.ImplementationType == typeof(CloudLoginStorageProvisioner)))
            return services;

        services.AddHostedService<CloudLoginStorageProvisioner>();
        return services;
    }
}
