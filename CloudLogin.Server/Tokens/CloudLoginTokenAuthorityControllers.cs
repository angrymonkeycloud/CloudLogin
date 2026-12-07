using AngryMonkey.CloudLogin.Server.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace AngryMonkey.CloudLogin.Server.Tokens;

/// <summary>
/// The controllers only a token authority answers with - OpenID discovery and its keys, <c>/CloudLogin/Token</c> and
/// <c>/CloudLogin/Authorize</c> - kept on a host that called <c>AddCloudLoginTokenIssuer</c> and left out everywhere else.
/// <para>
/// <c>AddCloudLoginServer</c> publishes every controller of this assembly, and a relying party (a portal that only signs
/// people in) has none of the signing keys these need: routed there, each answered 500, and
/// <c>/.well-known/openid-configuration</c> claimed an address the host may want for something of its own. Without them,
/// those addresses are simply not there (404).
/// </para>
/// </summary>
internal sealed class CloudLoginTokenAuthorityControllers(bool isAuthority) : IApplicationModelConvention
{
    internal static readonly Type[] Controllers = [typeof(TokenController), typeof(AuthorizeController), typeof(CloudLoginDiscoveryController)];

    public void Apply(ApplicationModel application)
    {
        if (isAuthority)
            return;

        foreach (ControllerModel controller in application.Controllers.Where(controller => Controllers.Contains(controller.ControllerType.AsType())).ToList())
            application.Controllers.Remove(controller);
    }

    /// <summary>
    /// Decides once the services are built, so it holds whichever way round the host called <c>AddCloudLoginServer</c> and
    /// <c>AddCloudLoginTokenIssuer</c>.
    /// </summary>
    internal static void Register(IServiceCollection services) =>
        services.AddOptions<MvcOptions>().Configure<IServiceProviderIsService>((mvc, registered) =>
            mvc.Conventions.Add(new CloudLoginTokenAuthorityControllers(IsAuthority(registered))));

    internal static bool IsAuthority(IServiceProviderIsService registered) => registered.IsService(typeof(CloudLoginSigningKeyManager));
}

/// <summary>
/// The same rule where <see cref="CloudLoginTokenAuthorityControllers"/> is not registered: a host can carry this assembly's
/// controllers without calling <c>AddCloudLoginServer</c> - MVC finds the controllers of every referenced assembly - and there
/// a token authority's controller answers 404 rather than fail to start for want of the signing keys it was never given.
/// Runs before the controller is made.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class TokenAuthorityOnlyAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        if (context.HttpContext.RequestServices.GetService<IServiceProviderIsService>() is not { } registered
            || !CloudLoginTokenAuthorityControllers.IsAuthority(registered))
            context.Result = new NotFoundResult();
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
