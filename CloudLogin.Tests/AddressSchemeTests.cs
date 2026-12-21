using System.Reflection;
using System.Text.RegularExpressions;
using AngryMonkey.CloudLogin.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AngryMonkey.CloudLogin.Tests;

/// <summary>
/// CloudLogin's addresses: lowercase, the API under /api/ with no version. Every older address still answers, marked as replaced,
/// until the next major version removes it.
/// </summary>
public partial class AddressSchemeTests
{
    /// <summary>Old addresses that stay as they are: registered with identity providers or other systems, or served inside the apps.</summary>
    private static readonly HashSet<string> Stays = new(StringComparer.OrdinalIgnoreCase)
    {
        "CloudLogin/Result",
        "CloudLogin/Authorize",
        "CloudLogin/Authorize/Begin",
        "CloudLogin/Authorize/Logout",
        "CloudLogin/Token/Session",
        "CloudLogin/Token/Code",
        "CloudLogin/Token/FromRequest",
        "CloudLogin/Token/Refresh",
        "CloudLogin/Token/Exchange",
        "CloudLogin/Token/Revoke",
        "CloudLogin/Token/SessionStatus",
        "Request/{key}",
        "auth/profileCallback",
        "api/users/getUser",
        "api/users/isAuthenticated",
    };

    private static readonly Lazy<CloudLoginActions> Actions = new(CloudLoginActions.Load);

    [Fact]
    public void Every_current_address_is_answered_by_one_action()
    {
        List<string> clashes = [.. Actions.Value.Items
            .Where(action => CloudLoginOldAddresses.IsCurrent(Template(action)))
            .SelectMany(action => Methods(action).Select(method => (method, shape: Shape(Template(action)), action.MethodInfo)))
            .GroupBy(entry => entry.shape, StringComparer.OrdinalIgnoreCase)
            .Where(group =>
            {
                List<(string method, string shape, MethodInfo MethodInfo)> entries = [.. group];
                return entries.Any(first => entries.Any(second => first.MethodInfo != second.MethodInfo && (first.method == second.method || first.method == "*" || second.method == "*")));
            })
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(entry => $"{entry.method} {entry.MethodInfo.DeclaringType!.Name}.{entry.MethodInfo.Name}").Distinct())}")];

        Assert.Empty(clashes);
    }

    [Fact]
    public void Every_old_address_names_the_one_that_replaces_it()
    {
        List<string> forgotten = [.. Actions.Value.Items
            .Where(action => !CloudLoginOldAddresses.IsCurrent(Template(action)) && !Stays.Contains(Template(action)) && Actions.Value.Addresses.SuccessorOf(action) is null)
            .Select(action => $"{Template(action)} ({action.ControllerName}.{action.ActionName})")
            .Distinct()];

        Assert.Empty(forgotten);
    }

    [Fact]
    public void Every_named_replacement_is_a_current_address()
    {
        HashSet<string> current = new(Actions.Value.Items.Select(Template).Where(CloudLoginOldAddresses.IsCurrent).Select(Shape), StringComparer.OrdinalIgnoreCase);

        List<string> missing = [.. Actions.Value.Items
            .Select(action => action.MethodInfo.GetCustomAttribute<ReplacedByAttribute>()?.Template)
            .OfType<string>()
            .Distinct()
            .Where(template => !current.Contains(Shape(template)))];

        Assert.Empty(missing);
    }

    [Theory]
    [InlineData("CloudLogin/User/CurrentUser", "api/users/me")]
    [InlineData("Account/CurrentUser", "api/users/me")]
    [InlineData("CloudLogin/User/GetUserByEmailAdress", "api/users/by-email")]
    [InlineData("CloudLogin/Logout", "logout")]
    [InlineData("CloudLogin/Login/PasswordSignIn", "api/sign-in/password")]
    [InlineData("CloudLogin/Request/CreateRequest", "api/qr-sign-in/{requestId:guid}/approve")]
    [InlineData("CloudLogin/Account/Workspaces/{workspaceId:guid}/Detail", "api/workspaces/{workspaceId:guid}")]
    [InlineData("CloudLogin/Security/Devices", "api/devices")]
    [InlineData("CloudLogin/Service/Workspaces/{workspaceId:guid}/Members", "api/service/workspaces/{workspaceId:guid}/members")]
    [InlineData("api/v3/device/approve", "api/device-sign-in/approve")]
    [InlineData("api/v3/admin/users/{userId:guid}", "api/admin/users/{userId:guid}")]
    [InlineData("api/v3/users/me", "api/users/me")]
    [InlineData("api/v3/devices", "api/devices")]
    public void An_old_address_points_to_its_replacement(string old, string expected)
    {
        ControllerActionDescriptor action = Actions.Value.Items.First(action => string.Equals(Template(action), old, StringComparison.Ordinal));

        Assert.Equal(expected, Actions.Value.Addresses.SuccessorOf(action));
    }

    [Fact]
    public void An_id_that_moved_from_the_query_to_the_path_is_read_from_either()
    {
        List<string> pathOnly = [.. Actions.Value.Items
            .GroupBy(action => action.MethodInfo)
            .Where(method => method.Select(Template).Distinct().Count() > 1)
            .SelectMany(method => method.SelectMany(action => action.Parameters.OfType<ControllerParameterDescriptor>()
                .Where(parameter => parameter.BindingInfo?.BindingSource == BindingSource.Path && !InTemplate(Template(action), parameter.Name))
                .Select(parameter => $"{method.Key.DeclaringType!.Name}.{method.Key.Name}({parameter.Name}) on {Template(action)}")))
            .Distinct()];

        Assert.Empty(pathOnly);
    }

    [Fact]
    public async Task A_call_to_an_old_address_is_answered_with_its_replacement()
    {
        await using WebApplication app = await Probe();
        HttpClient client = app.GetTestClient();

        HttpResponseMessage old = await client.GetAsync("/Probe/Old/7?keep=1");
        HttpResponseMessage current = await client.GetAsync("/api/probe/7");
        HttpResponseMessage retired = await client.GetAsync("/Probe/Retired");
        HttpResponseMessage fromQuery = await client.GetAsync("/Probe/ById?id=7&keep=1");

        Assert.Equal("7", await old.Content.ReadAsStringAsync());
        Assert.Equal("true", old.Headers.GetValues("Deprecation").Single());
        Assert.Equal("</api/probe/7?keep=1>; rel=\"successor-version\"", old.Headers.GetValues("Link").Single());

        Assert.Equal("7", await current.Content.ReadAsStringAsync());
        Assert.False(current.Headers.Contains("Deprecation"));

        Assert.Equal("</api/probe/{id}>; rel=\"successor-version\"", retired.Headers.GetValues("Link").Single());

        Assert.Equal("7", await fromQuery.Content.ReadAsStringAsync());
        Assert.Equal("</api/probe/by-id/7?keep=1>; rel=\"successor-version\"", fromQuery.Headers.GetValues("Link").Single());
    }

    /// <summary>The client's fallback for a login without the current addresses: each older form is answered there by the same action.</summary>
    [Theory]
    [InlineData("GET", "api/users")]
    [InlineData("PUT", "api/users")]
    [InlineData("POST", "api/users")]
    [InlineData("GET", "api/users/test")]
    [InlineData("GET", "api/users/search?displayName=a")]
    [InlineData("GET", "api/users/by-display-name?displayName=a")]
    [InlineData("GET", "api/users/by-input?input=a")]
    [InlineData("GET", "api/users/by-email?email=a")]
    [InlineData("GET", "api/users/by-phone?number=1")]
    [InlineData("GET", "api/users/count")]
    [InlineData("GET", "api/users/me")]
    [InlineData("GET", "api/users/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("DELETE", "api/users/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("POST", "api/users/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/picture?contentType=image/png")]
    [InlineData("POST", "api/users/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/inputs")]
    [InlineData("GET", "api/session/signed-in")]
    [InlineData("GET", "api/session/automatic-sign-in")]
    [InlineData("GET", "api/qr-sign-in/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("POST", "api/qr-sign-in/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/approve?userId=6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("POST", "api/codes/whatsapp?receiver=1")]
    [InlineData("POST", "api/codes/email?receiver=a")]
    [InlineData("POST", "api/sign-in/code/send")]
    [InlineData("POST", "api/sign-in/code/verify")]
    [InlineData("POST", "api/sign-in/password")]
    [InlineData("POST", "api/sign-in/test")]
    [InlineData("GET", "api/sign-in/complete?referer=x")]
    [InlineData("POST", "api/sign-up/password")]
    [InlineData("POST", "api/sign-up/code")]
    [InlineData("POST", "api/admin/users/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/locked?locked=true")]
    [InlineData("POST", "api/admin/users/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/password")]
    [InlineData("POST", "api/admin/users/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/global-admin?isAdmin=true")]
    [InlineData("DELETE", "api/admin/users/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("GET", "api/workspaces")]
    [InlineData("POST", "api/workspaces")]
    [InlineData("GET", "api/workspaces/quota")]
    [InlineData("GET", "api/workspaces/memberships")]
    [InlineData("GET", "api/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("PUT", "api/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("DELETE", "api/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("POST", "api/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/invitations")]
    [InlineData("POST", "api/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/archive")]
    [InlineData("POST", "api/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/unarchive")]
    [InlineData("POST", "api/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/owners")]
    [InlineData("DELETE", "api/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/owners/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("DELETE", "api/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/members/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("POST", "api/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/leave")]
    [InlineData("GET", "api/service/workspaces")]
    [InlineData("POST", "api/service/workspaces")]
    [InlineData("GET", "api/service/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("PUT", "api/service/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("GET", "api/service/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/members")]
    [InlineData("GET", "api/service/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/deletion-report")]
    [InlineData("POST", "api/service/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/owners")]
    [InlineData("DELETE", "api/service/workspaces/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b/owners/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("GET", "api/service/users")]
    [InlineData("GET", "api/service/users/6f1c2a3b-4d5e-4f60-8a7b-9c0d1e2f3a4b")]
    [InlineData("GET", "api/service/users/by-email?email=a")]
    [InlineData("GET", "api/service/users/by-display-name?displayName=a")]
    [InlineData("GET", "api/security")]
    [InlineData("GET", "api/security/history")]
    [InlineData("GET", "api/devices")]
    [InlineData("DELETE", "api/devices")]
    [InlineData("DELETE", "api/devices/abc")]
    [InlineData("POST", "api/security/password")]
    [InlineData("POST", "api/security/providers/disconnect")]
    [InlineData("POST", "api/security/authenticator/begin")]
    [InlineData("POST", "api/security/authenticator/confirm")]
    [InlineData("POST", "api/security/authenticator/disable")]
    [InlineData("POST", "api/security/passkeys/begin")]
    [InlineData("POST", "api/security/passkeys/complete")]
    [InlineData("POST", "api/security/passkeys/remove")]
    [InlineData("POST", "api/security/passkeys/rename")]
    public void The_older_form_of_an_address_reaches_the_same_action(string method, string address)
    {
        (HttpMethod Method, string Address) older = CloudLoginOlderAddresses.Older(new HttpMethod(method), address)!.Value;

        ControllerActionDescriptor current = Resolve(method, address);
        ControllerActionDescriptor previous = Resolve(older.Method.Method, older.Address);

        Assert.False(CloudLoginOldAddresses.IsCurrent(Template(previous)), $"{older.Address} is not an older address");
        Assert.Equal(current.MethodInfo, previous.MethodInfo);
    }

    private static ControllerActionDescriptor Resolve(string method, string address)
    {
        string[] path = address.Split('?')[0].Trim('/').Split('/');

        return Actions.Value.Items
            .Where(action => Methods(action).Any(allowed => allowed == "*" || string.Equals(allowed, method, StringComparison.OrdinalIgnoreCase)))
            .Select(action => (action, literals: Literals(Template(action), path)))
            .Where(candidate => candidate.literals >= 0)
            .OrderByDescending(candidate => candidate.literals)
            .Select(candidate => candidate.action)
            .FirstOrDefault() ?? throw new Xunit.Sdk.XunitException($"No action answers {method} {address}");
    }

    /// <summary>How many literal segments of the template match the path, or -1 when it does not match.</summary>
    private static int Literals(string template, string[] path)
    {
        string[] segments = template.Split('/');
        if (segments.Length != path.Length)
            return -1;

        int literals = 0;
        for (int index = 0; index < segments.Length; index++)
        {
            Match parameter = Parameter().Match(segments[index]);
            if (!parameter.Success)
            {
                if (!string.Equals(segments[index], path[index], StringComparison.OrdinalIgnoreCase))
                    return -1;
                literals++;
            }
            else if (segments[index].Contains(":guid", StringComparison.OrdinalIgnoreCase) && !Guid.TryParse(path[index], out _))
                return -1;
        }

        return literals;
    }

    private static async Task<WebApplication> Probe()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRateLimiter();
        builder.Services.AddControllers().ConfigureApplicationPartManager(parts =>
        {
            parts.ApplicationParts.Clear();
            parts.ApplicationParts.Add(new SingleControllerPart(typeof(OldAddressProbeController)));
        });

        WebApplication app = builder.Build();
        app.UseRouting();
        app.UseCloudLoginSecurity();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private static string Template(ControllerActionDescriptor action) => action.AttributeRouteInfo?.Template?.Trim('/') ?? string.Empty;

    private static IEnumerable<string> Methods(ControllerActionDescriptor action) =>
        action.ActionConstraints?.OfType<HttpMethodActionConstraint>().SelectMany(constraint => constraint.HttpMethods).DefaultIfEmpty("*") ?? ["*"];

    private static string Shape(string template) => Parameter().Replace(template.Trim('/'), "{}");

    private static bool InTemplate(string template, string name) => Parameter().Matches(template).Any(match => string.Equals(match.Groups["name"].Value, name, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"\{\**(?<name>[^:?=}]+)[^}]*\}")]
    private static partial Regex Parameter();

    private sealed record CloudLoginActions(IReadOnlyList<ControllerActionDescriptor> Items, CloudLoginOldAddresses Addresses)
    {
        public static CloudLoginActions Load()
        {
            ServiceCollection services = new();
            services.AddLogging();
            services.AddControllers()
                .AddApplicationPart(typeof(API.V3.V3UsersController).Assembly)
                .AddApplicationPart(typeof(Server.Controllers.AuthController).Assembly);

            IActionDescriptorCollectionProvider provider = services.BuildServiceProvider().GetRequiredService<IActionDescriptorCollectionProvider>();
            List<ControllerActionDescriptor> actions = [.. provider.ActionDescriptors.Items.OfType<ControllerActionDescriptor>().Where(action => action.AttributeRouteInfo?.Template is not null)];

            return new(actions, new CloudLoginOldAddresses(provider, NullLogger.Instance));
        }
    }

    private sealed class SingleControllerPart(Type controller) : ApplicationPart, IApplicationPartTypeProvider
    {
        public override string Name => controller.Name;
        public IEnumerable<TypeInfo> Types => [controller.GetTypeInfo()];
    }
}

/// <summary>Actions with an old and a new address (one whose id moved from the query to the path), and one whose address went to another action.</summary>
public sealed class OldAddressProbeController : ControllerBase
{
    [HttpGet("Probe/Old/{id}")]
    [HttpGet("/api/probe/{id}")]
    public string Moved(string id) => id;

    [HttpGet("Probe/ById")]
    [HttpGet("/api/probe/by-id/{id}")]
    public string ById(string id) => id;

    [HttpGet("Probe/Retired")]
    [ReplacedBy("api/probe/{id}")]
    public string Retired() => "retired";
}
