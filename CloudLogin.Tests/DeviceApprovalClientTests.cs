using System.Net;
using System.Text;
using System.Text.Json;
using AngryMonkey.CloudLogin.V3;

namespace AngryMonkey.CloudLogin.Tests;

/// <summary>The approving side of device sign-in, as the <c>/device</c> page calls it.</summary>
public class DeviceApprovalClientTests
{
    [Fact]
    public async Task Looking_up_a_code_asks_for_it_as_typed_and_reads_what_the_device_is()
    {
        RecordingHandler handler = new(_ => Json(HttpStatusCode.OK, """{"userCode":"BCDF-GHJK","clientDescription":"Living room TV","expiresOn":"2030-01-01T00:00:00Z"}"""));

        V3DevicePendingResponse? pending = await Client(handler).GetPendingAsync(" bcdfghjk ");

        Assert.Equal("Living room TV", pending?.ClientDescription);
        Assert.Equal("BCDF-GHJK", pending?.UserCode);
        Assert.Equal(HttpMethod.Get, handler.Requests.Single().Method);
        Assert.Equal("/api/device-sign-in/pending?user_code=bcdfghjk", handler.Requests.Single().Uri.PathAndQuery);
    }

    [Fact]
    public async Task A_code_from_the_link_says_so_so_only_a_link_device_is_found()
    {
        RecordingHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Null(await Client(handler).GetPendingAsync("BCDF-GHJK", fromLink: true));
        Assert.Equal("/api/device-sign-in/pending?user_code=BCDF-GHJK&link=true", handler.Requests.Single().Uri.PathAndQuery);
    }

    [Fact]
    public async Task An_unknown_code_is_no_device_and_a_blank_one_is_not_sent()
    {
        RecordingHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        CloudLoginDeviceClient client = Client(handler);

        Assert.Null(await client.GetPendingAsync("BCDF-GHJK"));
        Assert.Null(await client.GetPendingAsync("   "));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("deny")]
    public async Task A_decision_confirms_the_device_and_reports_a_code_that_no_longer_waits(string decision)
    {
        RecordingHandler handler = new(request => new HttpResponseMessage(request.RequestUri!.AbsolutePath.EndsWith(decision) ? HttpStatusCode.NoContent : HttpStatusCode.BadRequest));
        CloudLoginDeviceClient client = Client(handler);

        Assert.True(await Decide(client, decision, "BCDF-GHJK"));

        (HttpMethod method, Uri uri, string? body) = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, method);
        Assert.Equal($"/api/device-sign-in/{decision}", uri.AbsolutePath);
        using JsonDocument sent = JsonDocument.Parse(body!);
        Assert.Equal("BCDF-GHJK", sent.RootElement.GetProperty("user_code").GetString());
        Assert.True(sent.RootElement.GetProperty("confirmClient").GetBoolean());

        RecordingHandler gone = new(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.False(await Decide(Client(gone), decision, "BCDF-GHJK"));
    }

    [Fact]
    public async Task A_refused_call_is_an_error_not_a_quiet_no()
    {
        RecordingHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        await Assert.ThrowsAsync<HttpRequestException>(() => Client(handler).ApproveAsync("BCDF-GHJK"));
    }

    private static Task<bool> Decide(CloudLoginDeviceClient client, string decision, string code) =>
        decision == "approve" ? client.ApproveAsync(code) : client.DenyAsync(code);

    private static CloudLoginDeviceClient Client(HttpMessageHandler handler) =>
        new CloudLoginClient { HttpServer = new HttpClient(handler) { BaseAddress = new Uri("https://login.example/") } }.Devices;

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!, request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            return respond(request);
        }
    }
}
