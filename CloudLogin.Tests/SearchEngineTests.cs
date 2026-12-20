using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AngryMonkey.CloudLogin.Tests;

/// <summary>A login site is only reached on the way to signing in, so search engines are kept out of all of it.</summary>
public class SearchEngineTests
{
    private static async Task<(DefaultHttpContext Context, bool CalledNext, string Body)> SendAsync(string path, string method = "GET")
    {
        DefaultHttpContext context = new();
        context.Request.Path = path;
        context.Request.Method = method;
        context.Response.Body = new MemoryStream();

        bool calledNext = false;

        await CloudLoginSearchEngineExtensions.KeepOutOfSearchEngines(context, () =>
        {
            calledNext = true;
            return Task.CompletedTask;
        });

        context.Response.Body.Position = 0;
        string body = await new StreamReader(context.Response.Body).ReadToEndAsync();

        return (context, calledNext, body);
    }

    [Theory]
    [InlineData("/login")]
    [InlineData("/account")]
    public async Task Every_page_says_noindex(string path)
    {
        (DefaultHttpContext context, bool calledNext, _) = await SendAsync(path);

        Assert.True(calledNext);
        Assert.Equal("noindex, nofollow", context.Response.Headers["X-Robots-Tag"].ToString());
    }

    [Fact]
    public async Task Robots_txt_disallows_everything()
    {
        (DefaultHttpContext context, bool calledNext, string body) = await SendAsync("/robots.txt");

        Assert.False(calledNext);
        Assert.Equal("User-agent: *\nDisallow: /\n", body);
        Assert.StartsWith("text/plain", context.Response.ContentType);
    }

    [Fact]
    public async Task A_head_request_for_robots_txt_has_no_body()
    {
        (_, bool calledNext, string body) = await SendAsync("/robots.txt", "HEAD");

        Assert.False(calledNext);
        Assert.Empty(body);
    }
}
