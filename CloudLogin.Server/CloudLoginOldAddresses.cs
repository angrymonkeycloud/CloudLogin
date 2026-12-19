using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace AngryMonkey.CloudLogin.Server;

/// <summary>
/// The address that took over from an action's old one, for an action that has none of its own under the current scheme
/// (another action answers there now).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ReplacedByAttribute(string template) : Attribute
{
    public string Template { get; } = template.Trim('/');
}

/// <summary>
/// CloudLogin's addresses are lowercase, with the API under <c>/api/</c> and no version in the path. The older ones keep answering
/// until the next major version. A call to one is answered with a <c>Deprecation</c> header and a <c>Link</c> to the address that
/// replaces it, and is logged at most every ten minutes per address, so the logs show who still calls them.
/// </summary>
public sealed partial class CloudLoginOldAddresses(IActionDescriptorCollectionProvider actions, ILogger logger)
{
    private static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _logged = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<MethodInfo, string> _successors = [];
    private int _version = -1;

    /// <summary>Whether a route template is a current address: lowercase outside its parameters, and not under <c>api/v3</c>.</summary>
    public static bool IsCurrent(string template)
    {
        string literal = Parameter().Replace(template, string.Empty);
        return !literal.StartsWith("api/v3/", StringComparison.OrdinalIgnoreCase) && !literal.Any(char.IsUpper);
    }

    /// <summary>The current address of the action behind an old one, or null when the template is current or has no successor.</summary>
    public string? SuccessorOf(ControllerActionDescriptor action)
    {
        string? template = action.AttributeRouteInfo?.Template;
        if (template is null || IsCurrent(template))
            return null;

        return Successors().GetValueOrDefault(action.MethodInfo);
    }

    /// <summary>Marks the response to a call to an old address and logs it. Call after routing.</summary>
    public void Mark(HttpContext context)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is not { } action || SuccessorOf(action) is not { } successor)
            return;

        Dictionary<string, StringValues> query = new(context.Request.Query, StringComparer.OrdinalIgnoreCase);
        string link = "/" + Fill(successor, context.Request.RouteValues, query);
        context.Response.Headers["Deprecation"] = "true";
        context.Response.Headers.Link = $"<{link}{QueryString.Create(query)}>; rel=\"successor-version\"";

        string old = action.AttributeRouteInfo!.Template!;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_logged.TryGetValue(old, out DateTimeOffset last) && now - last < LogInterval)
            return;

        _logged[old] = now;
        string method = context.Request.Method;
        string? agent = context.Request.Headers.UserAgent.FirstOrDefault();
        string? origin = context.Request.Headers.Origin.FirstOrDefault();

        context.Response.OnCompleted(() =>
        {
            logger.LogWarning("CloudLogin old address called: {Method} /{OldAddress} is replaced by /{NewAddress} and will be removed in the next major version. Caller: {Caller}, origin {Origin}, agent {Agent}.",
                method, old, successor, context.User.Identity?.Name ?? "anonymous", origin ?? "none", agent ?? "none");
            return Task.CompletedTask;
        });
    }

    private Dictionary<MethodInfo, string> Successors()
    {
        ActionDescriptorCollection collection = actions.ActionDescriptors;
        if (collection.Version == _version)
            return _successors;

        Dictionary<MethodInfo, string> successors = [];
        foreach (IGrouping<MethodInfo, ControllerActionDescriptor> method in collection.Items.OfType<ControllerActionDescriptor>().GroupBy(action => action.MethodInfo))
        {
            string? current = method.Select(action => action.AttributeRouteInfo?.Template).FirstOrDefault(template => template is not null && IsCurrent(template))
                ?? method.Key.GetCustomAttribute<ReplacedByAttribute>()?.Template;

            if (current is not null)
                successors[method.Key] = current;
        }

        _successors = successors;
        _version = collection.Version;
        return successors;
    }

    /// <summary>Fills the new address from the old one's route values, or from its query for an id that moved into the path (which then leaves the query).</summary>
    private static string Fill(string template, RouteValueDictionary route, Dictionary<string, StringValues> query) =>
        Parameter().Replace(template, match =>
        {
            string name = match.Groups["name"].Value;
            string? text = route.TryGetValue(name, out object? value) ? value?.ToString() : null;
            if (string.IsNullOrEmpty(text) && query.Remove(name, out StringValues fromQuery))
                text = fromQuery.ToString();

            return string.IsNullOrEmpty(text) ? match.Value : Uri.EscapeDataString(text);
        });

    [GeneratedRegex(@"\{\**(?<name>[^:?=}]+)[^}]*\}")]
    private static partial Regex Parameter();
}
