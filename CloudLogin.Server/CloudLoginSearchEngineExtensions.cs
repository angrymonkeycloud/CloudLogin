using Microsoft.AspNetCore.Http;

namespace Microsoft.AspNetCore.Builder;

/// <summary>
/// Keeps a login site out of search engines. A CloudLogin site of its own (<c>CloudLoginWeb.InitApp</c>) does this by default:
/// it is only ever reached on the way to signing in, so it has nothing a search should find.
/// </summary>
/// <remarks>
/// A website that embeds CloudLogin is not touched: it is a public site with its own <c>robots.txt</c>, which disallows the sign-in
/// paths (<c>/login</c>, <c>/account</c>, <c>/CloudLogin/</c>) itself.
/// </remarks>
public static class CloudLoginSearchEngineExtensions
{
    /// <summary>The header value that keeps a response out of search results, and its links unfollowed.</summary>
    public const string RobotsTag = "noindex, nofollow";

    /// <summary>The <c>/robots.txt</c> a login site answers: nothing may be crawled.</summary>
    public const string DisallowAllRobots = "User-agent: *\nDisallow: /\n";

    /// <summary>
    /// Says <c>X-Robots-Tag: noindex, nofollow</c> on every response and answers <c>/robots.txt</c> with a disallow-all. Both,
    /// because a crawler that honours robots.txt never fetches a page to see its header, and one that ignores robots.txt still
    /// reads it. Call early, before anything that could answer <c>/robots.txt</c> itself.
    /// </summary>
    public static IApplicationBuilder UseCloudLoginNoIndex(this IApplicationBuilder app) => app.Use(KeepOutOfSearchEngines);

    /// <summary>The rule <see cref="UseCloudLoginNoIndex"/> applies to each request.</summary>
    public static Task KeepOutOfSearchEngines(HttpContext context, Func<Task> next)
    {
        context.Response.Headers["X-Robots-Tag"] = RobotsTag;

        if (!context.Request.Path.Equals("/robots.txt", StringComparison.OrdinalIgnoreCase)
            || !(HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
            return next();

        context.Response.ContentType = "text/plain; charset=utf-8";
        return HttpMethods.IsHead(context.Request.Method) ? Task.CompletedTask : context.Response.WriteAsync(DisallowAllRobots);
    }
}
