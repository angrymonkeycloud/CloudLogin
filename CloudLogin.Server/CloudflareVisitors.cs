using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;

namespace AngryMonkey.CloudLogin.Server;

/// <summary>
/// Gives requests that come through Cloudflare's proxy their visitor's address, so that limits and the activity record are
/// about the visitor and not about the Cloudflare server they came through.
/// </summary>
/// <remarks>
/// Cloudflare names the visitor in <c>CF-Connecting-IP</c>. The header counts only on a connection from one of Cloudflare's own
/// addresses: anyone else could write whatever they like in it. An address Cloudflare adds later is not known here, and its
/// requests keep the address they came from.
/// </remarks>
internal static class CloudflareVisitors
{
    private const string VisitorHeader = "CF-Connecting-IP";

    /// <summary>From https://www.cloudflare.com/ips-v4 and https://www.cloudflare.com/ips-v6, which rarely change.</summary>
    private static readonly string[] Networks =
    [
        "173.245.48.0/20", "103.21.244.0/22", "103.22.200.0/22", "103.31.4.0/22", "141.101.64.0/18", "108.162.192.0/18",
        "190.93.240.0/20", "188.114.96.0/20", "197.234.240.0/22", "198.41.128.0/17", "162.158.0.0/15", "104.16.0.0/13",
        "104.24.0.0/14", "172.64.0.0/13", "131.0.72.0/22",
        "2400:cb00::/32", "2606:4700::/32", "2803:f800::/32", "2405:b500::/32", "2405:8100::/32", "2a06:98c0::/29", "2c0f:f248::/32"
    ];

    public static ForwardedHeadersOptions Options()
    {
        ForwardedHeadersOptions options = new() { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardedForHeaderName = VisitorHeader };

        // This computer is trusted unless said otherwise; only Cloudflare is meant here.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();

        foreach (string network in Networks)
            options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));

        return options;
    }
}
