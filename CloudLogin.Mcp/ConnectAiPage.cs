using System.Net;
using AngryMonkey.CloudLogin.Connectors;
using AngryMonkey.CloudLogin.Interfaces;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AngryMonkey.CloudLogin.Mcp;

/// <summary>
/// The page where a person answers an AI app that asked to connect: signed in to the site with their own cookie (sent to sign in
/// first when they are not), they see which app asks, where it will send them back, and allow it to read, to read and change,
/// or refuse. Never answered for a request carrying an app's token - only for the person, in their browser, with the form's
/// antiforgery token - so no app can approve itself.
/// </summary>
internal static class ConnectAiPage
{
    public static void MapConnectAiPage(this IEndpointRouteBuilder routes, CloudLoginMcpOptions options)
    {
        routes.MapGet(options.ConsentPath, async (HttpContext context, ICloudLogin cloudLogin, IConnectionStore connections, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            NoStore(context);
            string requestId = context.Request.Query["request"].ToString();

            if (await cloudLogin.CurrentUser() is not { } user)
                return Results.Redirect($"/?referer={Uri.EscapeDataString($"{options.ConsentPath}?request={Uri.EscapeDataString(requestId)}")}");

            if (await connections.FindRequestAsync(requestId, cancellationToken) is not { } request)
                return Gone(options);

            AntiforgeryTokenSet tokens = antiforgery.GetAndStoreTokens(context);
            return Ask(options, request, user, tokens);
        }).ExcludeFromDescription();

        routes.MapPost(options.ConsentPath, async (HttpContext context, ICloudLogin cloudLogin, IConnectionStore connections, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            NoStore(context);

            if (!context.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(context))
                return Page(options, "This answer could not be accepted", "The page was open too long or was not sent from this site. Start connecting again in the AI app.", StatusCodes.Status400BadRequest);

            if (await cloudLogin.CurrentUser() is not { } user)
                return Page(options, "You are signed out", $"Sign in to {options.ServiceName} and start connecting again in the AI app.", StatusCodes.Status401Unauthorized);

            IFormCollection form = await context.Request.ReadFormAsync(cancellationToken);
            string requestId = form["request"].ToString();
            string choice = form["choice"].ToString();

            if (await connections.FindRequestAsync(requestId, cancellationToken) is not { } request)
                return Gone(options);

            ConnectionAnswer? answer = choice switch
            {
                "deny" => await connections.DenyAsync(requestId, cancellationToken),

                // Never more than the app asked for.
                "write" when request.Access == ConnectionAccess.Write => await connections.ApproveAsync(requestId, user.Id, ConnectionAccess.Write, cancellationToken),
                "read" or "write" => await connections.ApproveAsync(requestId, user.Id, ConnectionAccess.Read, cancellationToken),
                _ => null
            };

            return answer is null ? Gone(options) : Results.Redirect(answer.RedirectUrl);
        }).ExcludeFromDescription().DisableAntiforgery();
    }

    private static IResult Ask(CloudLoginMcpOptions options, ConnectionRequest request, CloudUser user, AntiforgeryTokenSet tokens)
    {
        string app = WebUtility.HtmlEncode(request.ClientName);
        string service = WebUtility.HtmlEncode(options.ServiceName);
        string who = WebUtility.HtmlEncode(user.PrimaryEmailAddress?.Input ?? user.DisplayName ?? user.Id.ToString());
        string returnsTo = WebUtility.HtmlEncode(Uri.TryCreate(request.RedirectUri, UriKind.Absolute, out Uri? uri)
            ? uri.Scheme is "http" or "https" ? uri.Host : $"{uri.Scheme}://"
            : request.RedirectUri);
        bool asksToWrite = request.Access == ConnectionAccess.Write;

        string buttons = asksToWrite
            ? """
              <button name="choice" value="write" class="primary">Allow reading and changes</button>
              <button name="choice" value="read">Allow reading only</button>
              """
            : """<button name="choice" value="read" class="primary">Allow reading</button>""";

        string body = $"""
            <h1>{app} wants to connect to your {service} account</h1>
            <p>You are signed in as <strong>{who}</strong>.</p>
            <ul>
                <li><strong>Reading</strong> lets it see your profile, your workspaces and their members, your devices and sign-in history.</li>
                <li><strong>Changes</strong> also let it edit your profile and, as your role in each workspace allows, invite and remove members, manage owners, archive, restore and delete workspaces, and sign devices out.</li>
                <li>It can never change your password, passkeys, authenticator app or sign-in providers.</li>
            </ul>
            <p class="note">After you answer you go back to <strong>{returnsTo}</strong>. You can disconnect the app at any time.</p>
            <form method="post">
                <input type="hidden" name="{WebUtility.HtmlEncode(tokens.FormFieldName)}" value="{WebUtility.HtmlEncode(tokens.RequestToken)}">
                <input type="hidden" name="request" value="{WebUtility.HtmlEncode(request.Id)}">
                {buttons}
                <button name="choice" value="deny" class="quiet">Don't allow</button>
            </form>
            """;

        return Html(options, $"Connect {request.ClientName}", body, StatusCodes.Status200OK);
    }

    private static IResult Gone(CloudLoginMcpOptions options) =>
        Page(options, "This request has expired", "It was already answered, or it waited too long. Start connecting again in the AI app.", StatusCodes.Status410Gone);

    private static IResult Page(CloudLoginMcpOptions options, string title, string message, int status) =>
        Html(options, title, $"<h1>{WebUtility.HtmlEncode(title)}</h1><p>{WebUtility.HtmlEncode(message)}</p>", status);

    private static IResult Html(CloudLoginMcpOptions options, string title, string body, int status) => Results.Content($$"""
        <!doctype html>
        <html lang="en">
        <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex">
            <title>{{WebUtility.HtmlEncode(title)}} - {{WebUtility.HtmlEncode(options.ServiceName)}}</title>
            <style>
                body { margin: 0; min-height: 100vh; display: grid; place-items: center; background: #f4f6f8; color: #22303a; font: 16px/1.5 "Segoe UI", system-ui, sans-serif; }
                main { max-width: 480px; margin: 24px; padding: 32px; border-radius: 16px; background: #fff; box-shadow: 0 8px 24px rgba(15, 35, 46, .08); }
                h1 { margin: 0 0 12px; font-size: 1.3rem; }
                p, li { color: #5c6b76; }
                ul { padding-inline-start: 20px; }
                .note { font-size: .9rem; }
                form { display: grid; gap: 8px; margin-top: 20px; }
                button { padding: 10px 16px; border-radius: 10px; border: 1px solid #c9d3da; background: #fff; color: #22303a; font: inherit; cursor: pointer; }
                button.primary { background: #22303a; border-color: #22303a; color: #fff; }
                button.quiet { border-color: transparent; color: #5c6b76; }
            </style>
        </head>
        <body><main>{{body}}</main></body>
        </html>
        """, "text/html", statusCode: status);

    private static void NoStore(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
    }
}
