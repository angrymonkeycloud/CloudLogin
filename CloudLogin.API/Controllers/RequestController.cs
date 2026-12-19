using AngryMonkey.CloudLogin.Interfaces;
using AngryMonkey.CloudLogin.Server;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;

namespace AngryMonkey.CloudLogin.API.Controllers;

[Route("CloudLogin/Request")]
[ApiController]
public class RequestController(CloudLoginWebConfiguration configuration, ICloudLogin server) : CloudLoginBaseController(configuration, server)
{
    [HttpPost("CreateRequest")]
    [HttpPost("/api/qr-sign-in/{requestId:guid}/approve")]
    [Authorize]
    public async Task<IActionResult> CreateRequest(Guid userId, [FromRouteOrQuery] Guid? requestId = null)
    {
        try
        {
            if (User.Identity?.IsAuthenticated != true)
                return Unauthorized();

            CloudUser? currentUser = await _server.CurrentUser();
            if (currentUser is null || currentUser.Id == Guid.Empty || currentUser.Id != userId)
                return Forbid();

            Guid request = await _server.CreateLoginRequest(userId, requestId);

            return Ok(request);
        }
        catch
        {
            return Problem();
        }
    }

    [HttpGet("GetUserByRequestId")]
    [HttpGet("/api/qr-sign-in/{requestId:guid}")]
    [Authorize(AuthenticationSchemes = ServiceKeyAuthenticationDefaults.AuthenticationScheme)]
    public async Task<IActionResult> GetUserByRequestId([FromRouteOrQuery] Guid requestId)
    {
        try
        {
            CloudUser? user = await _server.GetUserByRequestId(requestId);
            user = CloudLoginTransportSecurity.ForTransport(user);

            if (user != null && !string.IsNullOrWhiteSpace(user.ProfilePicture))
                user.ProfilePicture = MakeAbsolute(user.ProfilePicture);

            return Ok(user);
        }
        catch
        {
            return Problem();
        }
    }

    private string MakeAbsolute(string value)
    {
        // Already absolute
        if (Uri.TryCreate(value, UriKind.Absolute, out _))
            return value;

        // Prefer Azure Storage public base URL from configuration; fallback to current request base
        string baseUrl = Configuration.AzureStorage?.PublicBaseUrl?.TrimEnd('/')!;

        string path = value.TrimStart('/');
        return new Uri(new Uri(baseUrl + "/"), path).ToString();
    }
}
