using System.Net;
using System.Text.RegularExpressions;

namespace AngryMonkey.CloudLogin;

/// <summary>
/// Lets <see cref="CloudLoginClient"/> work with a login that does not have the current addresses yet. Such a login answers a
/// current address with an empty 404; the call is then sent to the older address, and once that works every later call goes
/// there directly.
/// </summary>
public sealed class CloudLoginOlderAddresses(HttpClient login) : HttpMessageHandler
{
    private const string Id = "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}";

    private static readonly Rule[] Rules =
    [
        new("GET", "users", "CloudLogin/User/GetAllUsers"),
        new("PUT", "users", "CloudLogin/User/Update", "POST"),
        new("POST", "users", "CloudLogin/User/Create"),
        new("GET", "users/test", "CloudLogin/User/GetTestUsers"),
        new("GET", "users/search", "CloudLogin/User/GetUsersByDisplayName"),
        new("GET", "users/by-display-name", "CloudLogin/User/GetUserByDisplayName"),
        new("GET", "users/by-input", "CloudLogin/User/GetUserByInput"),
        new("GET", "users/by-email", "CloudLogin/User/GetUserByEmailAdress"),
        new("GET", "users/by-phone", "CloudLogin/User/GetUserByPhoneNumber"),
        new("GET", "users/count", "CloudLogin/User/GetUserCount"),
        new("GET", "users/me", "CloudLogin/User/CurrentUser"),
        new("GET", "users/{id}", "CloudLogin/User/GetUserById?id={id}"),
        new("DELETE", "users/{id}", "CloudLogin/User/Delete?userId={id}"),
        new("POST", "users/{id}/picture", "CloudLogin/User/UploadProfilePicture?userId={id}"),
        new("POST", "users/{id}/inputs", "CloudLogin/User/AddUserInput?userId={id}"),
        new("GET", "session/signed-in", "CloudLogin/User/IsAuthenticated"),
        new("GET", "session/automatic-sign-in", "Account/AutomaticLogin"),
        new("GET", "qr-sign-in/{id}", "CloudLogin/Request/GetUserByRequestId?requestId={id}"),
        new("POST", "qr-sign-in/{id}/approve", "CloudLogin/Request/CreateRequest?requestId={id}"),
        new("POST", "codes/whatsapp", "CloudLogin/User/SendWhatsAppCode"),
        new("POST", "codes/email", "CloudLogin/User/SendEmailCode"),
        new("POST", "sign-in/code/send", "CloudLogin/Login/Code/Send"),
        new("POST", "sign-in/code/verify", "CloudLogin/Login/Code/Verify"),
        new("POST", "sign-in/password", "CloudLogin/Login/PasswordSignIn"),
        new("POST", "sign-in/test", "CloudLogin/Login/TestSignIn"),
        new("GET", "sign-in/complete", "CloudLogin/Login/Complete"),
        new("POST", "sign-up/password", "CloudLogin/Login/PasswordRegistration"),
        new("POST", "sign-up/code", "CloudLogin/Login/CodeRegistration"),
        new("POST", "admin/users/{id}/locked", "CloudLogin/User/Admin/SetLocked?userId={id}"),
        new("POST", "admin/users/{id}/password", "CloudLogin/User/Admin/ResetPassword?userId={id}"),
        new("POST", "admin/users/{id}/global-admin", "CloudLogin/User/Admin/SetGlobalAdmin?userId={id}"),
        new("DELETE", "admin/users/{id}", "CloudLogin/User/Admin/DeleteUser?userId={id}"),
        new("GET", "workspaces/{id}", "CloudLogin/Account/Workspaces/{id}/Detail"),
        new("POST", "workspaces/{id}/invitations", "CloudLogin/Account/Workspaces/{id}/Invite"),
        new(null, "workspaces", "CloudLogin/Account/Workspaces"),
        new(null, "workspaces/{*rest}", "CloudLogin/Account/Workspaces/{rest}"),
        new("GET", "service/workspaces/{id}/deletion-report", "CloudLogin/Service/Workspaces/{id}/DeletionReport"),
        new("GET", "service/users/by-display-name", "CloudLogin/Service/Users/ByDisplayName"),
        new("GET", "service/users/by-email", "CloudLogin/Service/Users/ByEmail"),
        new(null, "service/{*rest}", "CloudLogin/Service/{rest}"),
        new("GET", "security", "CloudLogin/Security/Overview"),
        new("GET", "security/history", "CloudLogin/Security/LoginHistory"),
        new("POST", "security/providers/disconnect", "CloudLogin/Security/DisconnectProvider"),
        new(null, "security/{*rest}", "CloudLogin/Security/{rest}"),
        new(null, "devices", "CloudLogin/Security/Devices"),
        new(null, "devices/{*rest}", "CloudLogin/Security/Devices/{rest}"),
    ];

    private volatile bool _older;

    /// <summary>A client for the login behind <paramref name="login"/> that falls back to its older addresses.</summary>
    public static HttpClient Wrap(HttpClient login) => new(new CloudLoginOlderAddresses(login), disposeHandler: true)
    {
        BaseAddress = login.BaseAddress,
        Timeout = Timeout.InfiniteTimeSpan
    };

    /// <summary>The older method and address of a current one, relative to the login's root, or null when it has none.</summary>
    public static (HttpMethod Method, string Address)? Older(HttpMethod method, string address)
    {
        string trimmed = address.TrimStart('/');
        if (!trimmed.StartsWith("api/", StringComparison.OrdinalIgnoreCase))
            return null;

        int queryStart = trimmed.IndexOf('?');
        string path = (queryStart < 0 ? trimmed : trimmed[..queryStart])["api/".Length..].TrimEnd('/');
        string query = queryStart < 0 ? string.Empty : trimmed[(queryStart + 1)..];

        foreach (Rule rule in Rules)
        {
            if (rule.Method is not null && !string.Equals(rule.Method, method.Method, StringComparison.OrdinalIgnoreCase))
                continue;

            Match match = rule.Pattern.Match(path);
            if (!match.Success)
                continue;

            string older = rule.Older.Replace("{id}", match.Groups["id"].Value).Replace("{rest}", match.Groups["rest"].Value);
            if (query.Length > 0)
                older += (older.Contains('?') ? "&" : "?") + query;

            return (rule.OlderMethod is null ? method : new HttpMethod(rule.OlderMethod), older);
        }

        return null;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpRequestMessage? older = OlderRequest(request);
        if (_older && older is not null)
            return await login.SendAsync(older, cancellationToken);

        if (older is not null && request.Content is not null)
            await request.Content.LoadIntoBufferAsync(cancellationToken);

        HttpResponseMessage response = await login.SendAsync(Copy(request, request.Method, request.RequestUri!), cancellationToken);
        if (older is null || response.StatusCode != HttpStatusCode.NotFound || (await response.Content.ReadAsStringAsync(cancellationToken)).Length > 0)
            return response;

        HttpResponseMessage olderResponse = await login.SendAsync(older, cancellationToken);
        if (olderResponse.StatusCode == HttpStatusCode.NotFound)
        {
            olderResponse.Dispose();
            return response;
        }

        _older = true;
        response.Dispose();
        return olderResponse;
    }

    private HttpRequestMessage? OlderRequest(HttpRequestMessage request)
    {
        Uri root = login.BaseAddress ?? new Uri(request.RequestUri!.GetLeftPart(UriPartial.Authority) + "/");
        string rootPath = root.AbsolutePath.EndsWith('/') ? root.AbsolutePath : root.AbsolutePath + "/";
        string path = request.RequestUri!.PathAndQuery;
        if (!path.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase))
            return null;

        return Older(request.Method, path[rootPath.Length..]) is { } older
            ? Copy(request, older.Method, new Uri(root, older.Address))
            : null;
    }

    private static HttpRequestMessage Copy(HttpRequestMessage request, HttpMethod method, Uri address)
    {
        HttpRequestMessage copy = new(method, address) { Content = request.Content, Version = request.Version, VersionPolicy = request.VersionPolicy };

        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);

        foreach (KeyValuePair<string, object?> option in request.Options)
            ((IDictionary<string, object?>)copy.Options)[option.Key] = option.Value;

        return copy;
    }

    private sealed class Rule(string? method, string current, string older, string? olderMethod = null)
    {
        public string? Method { get; } = method;
        public Regex Pattern { get; } = new("^" + Regex.Escape(current).Replace(@"\{id}", $"(?<id>{Id})").Replace(@"\{\*rest}", "(?<rest>.+)") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        public string Older { get; } = older;
        public string? OlderMethod { get; } = olderMethod;
    }
}
