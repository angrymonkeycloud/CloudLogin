using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngryMonkey.CloudLogin.V3;

namespace AngryMonkey.CloudLogin;

/// <summary>
/// The approving side of device sign-in (<c>api/device-sign-in</c>): a person signed in to the authority looks up the code a device
/// shows, then approves or denies it. It rides the signed-in browser's cookie, so it only works for someone signed in to the authority.
/// </summary>
public sealed class CloudLoginDeviceClient(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string Root = "api/device-sign-in";

    /// <summary>
    /// The sign-in waiting for <paramref name="userCode"/>, or <see langword="null"/> when no device waits with it. Pass
    /// <paramref name="fromLink"/> when the code came in the page's link rather than typed: only a device allowed to sign in from
    /// a link is found then.
    /// </summary>
    public async Task<V3DevicePendingResponse?> GetPendingAsync(string userCode, bool fromLink = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userCode))
            return null;

        string query = $"user_code={Uri.EscapeDataString(userCode.Trim())}{(fromLink ? "&link=true" : "")}";
        using HttpResponseMessage response = await http.GetAsync($"{Root}/pending?{query}", ct);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<V3DevicePendingResponse>(Json, ct);
    }

    /// <summary>
    /// Approves the device, confirming the person saw its description. <see langword="false"/> when the code no longer waits, or the way
    /// the person signed in is not one the device's sign-in profile allows.
    /// </summary>
    public Task<bool> ApproveAsync(string userCode, CancellationToken ct = default) => DecideAsync("approve", userCode, ct);

    /// <summary>Denies the device. <see langword="false"/> when the code no longer waits.</summary>
    public Task<bool> DenyAsync(string userCode, CancellationToken ct = default) => DecideAsync("deny", userCode, ct);

    private async Task<bool> DecideAsync(string decision, string userCode, CancellationToken ct)
    {
        using HttpResponseMessage response = await http.PostAsJsonAsync($"{Root}/{decision}", new V3DeviceDecisionRequest { UserCode = userCode, ConfirmClient = true }, Json, ct);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;

        response.EnsureSuccessStatusCode();
        return true;
    }
}
