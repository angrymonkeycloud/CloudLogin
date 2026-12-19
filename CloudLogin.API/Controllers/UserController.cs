using AngryMonkey.CloudLogin.Interfaces;
using AngryMonkey.CloudLogin.Server;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;

namespace AngryMonkey.CloudLogin.API.Controllers;

[Route("CloudLogin/User")]
[ApiController]
public class UserController(CloudLoginWebConfiguration configuration, ICloudLogin server) : CloudLoginBaseController(configuration, server)
{
    [HttpPost("SendWhatsAppCode")]
    [HttpPost("/api/codes/whatsapp")]
    [EnableRateLimiting(CloudLoginSecurityDefaults.AuthenticationRateLimitPolicy)]
    public async Task<ActionResult> SendWhatsAppCode(string receiver, string code)
    {
        if (!Configuration.Security.EnableLegacyClientVerificationCodes)
            return NotFound();

        try
        {
            await _server.SendWhatsAppCode(receiver, code);

            return Ok();
        }
        catch (Exception e)
        {
            return Problem(e.ToString());
        }
    }

    [HttpPost("SendEmailCode")]
    [HttpPost("/api/codes/email")]
    [EnableRateLimiting(CloudLoginSecurityDefaults.AuthenticationRateLimitPolicy)]
    public async Task<IActionResult> SendEmailCode(string receiver, string code)
    {
        if (!Configuration.Security.EnableLegacyClientVerificationCodes)
            return NotFound();

        try
        {
            await _server.SendEmailCode(receiver, code);

            return Ok();
        }
        catch (Exception e)
        {
            return Problem(e.Message);
        }
    }

    [HttpPost("Update")]
    [HttpPut("/api/users")]
    [Authorize]
    public async Task<ActionResult> Update([FromBody] CloudUser user)
    {
        try
        {
            CloudUser? currentUser = await _server.CurrentUser();
            if (currentUser is null || (currentUser.Id != user.Id && !currentUser.IsGlobalAdmin))
                return Forbid();

            CloudUser? storedUser = await _server.GetUserById(user.Id);
            if (storedUser is null)
                return NotFound();

            // Only profile fields are accepted here. Privileges, providers,
            // identifiers, password hashes, and lock state are server-managed.
            storedUser.FirstName = user.FirstName;
            storedUser.LastName = user.LastName;
            storedUser.Username = user.Username;
            storedUser.DateOfBirth = user.DateOfBirth;
            storedUser.Country = user.Country;
            storedUser.Locale = user.Locale;

            await _server.UpdateUser(storedUser);

            return Ok();
        }
        catch
        {
            return Problem();
        }
    }

    [HttpPost("Create")]
    [HttpPost("/api/users")]
    [Authorize]
    public async Task<ActionResult> Create([FromBody] CloudUser user)
    {
        try
        {
            if (!await IsGlobalAdminAsync())
                return Forbid();

            await _server.CreateUser(user);

            return Ok();
        }
        catch
        {
            return Problem();
        }
    }

    [HttpPost("AddUserInput")]
    [HttpPost("/api/users/{userId:guid}/inputs")]
    [Authorize]
    public async Task<ActionResult> AddInput([FromRouteOrQuery] Guid userId, [FromBody] CloudLoginInput Input)
    {
        try
        {
            if (!Configuration.Security.EnableLegacyClientVerificationCodes)
                return NotFound();

            if (!await CanAccessUserAsync(userId))
                return Forbid();

            await _server.AddUserInput(userId, Input);
            return Ok();
        }
        catch
        {
            return Problem();
        }
    }

    [HttpPost("UploadProfilePicture")]
    [HttpPost("/api/users/{userId:guid}/picture")]
    [Authorize]
    public async Task<ActionResult<string>> UploadProfilePicture([FromRouteOrQuery] Guid userId, [FromQuery] string contentType)
    {
        try
        {
            if (!await CanAccessUserAsync(userId))
                return Forbid();

            int maximumBytes = Configuration.Security.MaximumProfileImageBytes;
            if (Request.ContentLength is > 0 && Request.ContentLength > maximumBytes)
                return StatusCode(StatusCodes.Status413PayloadTooLarge);

            using MemoryStream ms = new(Math.Min(maximumBytes, 64 * 1024));
            byte[] buffer = new byte[64 * 1024];
            int bytesRead;
            while ((bytesRead = await Request.Body.ReadAsync(buffer, HttpContext.RequestAborted)) > 0)
            {
                if (ms.Length + bytesRead > maximumBytes)
                    return StatusCode(StatusCodes.Status413PayloadTooLarge);

                await ms.WriteAsync(buffer.AsMemory(0, bytesRead), HttpContext.RequestAborted);
            }

            byte[] content = ms.ToArray();

            string url = await _server.UploadProfilePicture(userId, content, contentType);
            return Content(url, "text/plain");
        }
        catch (Exception e)
        {
            return Problem(e.Message);
        }
    }

    [HttpDelete("Delete")]
    [HttpDelete("/api/users/{userId:guid}")]
    [Authorize]
    public async Task<ActionResult> Delete([FromRouteOrQuery] Guid userId)
    {
        try
        {
            if (!await CanAccessUserAsync(userId))
                return Forbid();

            await _server.DeleteUser(userId);
            return Ok();
        }
        catch
        {
            return Problem();
        }
    }

    [HttpGet("All")]
    [ReplacedBy("api/users")]
    [Authorize]
    public async Task<ActionResult<List<CloudUser>>> All()
    {
        try
        {
            if (!await IsGlobalAdminAsync())
                return Forbid();

            List<CloudUser> users = await _server.GetAllUsers();
            users = [.. users.Select(NormalizeUser)];
            return Ok(users);
        }
        catch
        {
            return Problem();
        }
    }

    [HttpGet("GetAllUsers")]
    [HttpGet("/api/users")]
    [Authorize]
    public async Task<ActionResult<List<CloudUser>>> GetAllUsers()
    {
        try
        {
            // Deliberate tightening: this listing was reachable anonymously. Unauthenticated
            // data exposure is not preserved for compatibility; the admin UI that calls it
            // always runs with an authenticated global-admin session.
            if (!await IsGlobalAdminAsync())
                return Forbid();

            List<CloudUser> user = [.. (await _server.GetAllUsers()).Select(NormalizeUser)];

            return Ok(user);
        }
        catch
        {
            return Problem();
        }
    }

    [HttpGet("GetTestUsers")]
    [HttpGet("/api/users/test")]
    [EnableRateLimiting(CloudLoginSecurityDefaults.AuthenticationRateLimitPolicy)]
    public async Task<ActionResult<List<CloudUser>>> GetTestUsers()
    {
        try
        {
            List<CloudUser> users = await _server.GetTestUsers();
            users = [.. users.Select(NormalizeUser)];

            return Ok(users);
        }
        catch
        {
            return Problem();
        }
    }

    [HttpGet("GetUserById")]
    [HttpGet("/api/users/{id:guid}")]
    [Authorize]
    public async Task<ActionResult<CloudUser?>> GetUserById([FromRouteOrQuery] Guid id)
    {
        try
        {
            // Deliberate tightening: a bare id no longer resolves another person's profile.
            // Callers see their own record; global admins see any.
            if (!await CanAccessUserAsync(id))
                return Forbid();

            CloudUser? user = await _server.GetUserById(id);
            if (user is null)
                return NotFound();

            user = NormalizeUser(user);

            return Ok(user);
        }
        catch
        {
            return Problem();
        }
    }
    [HttpGet("GetUsersByDisplayName")]
    [HttpGet("/api/users/search")]
    [Authorize]
    public async Task<ActionResult<List<CloudUser>>> GetUsersByDisplayName(string displayname)
    {
        try
        {
            if (!await IsGlobalAdminAsync())
                return Forbid();

            List<CloudUser> user = [.. (await _server.GetUsersByDisplayName(displayname)).Select(NormalizeUser)];
            return Ok(user);
        }
        catch
        {
            return Problem();
        }
    }
    [HttpGet("GetUserByDisplayName")]
    [HttpGet("/api/users/by-display-name")]
    [Authorize]
    public async Task<ActionResult<CloudUser?>> GetUserByDisplayName(string displayname)
    {
        try
        {
            if (!await IsGlobalAdminAsync())
                return Forbid();

            CloudUser? user = await _server.GetUserByDisplayName(displayname);
            if (user is null)
                return NotFound();

            user = NormalizeUser(user);
            return Ok(user);
        }
        catch
        {
            return Problem();
        }
    }
    [HttpGet("GetUserByInput")]
    [HttpGet("/api/users/by-input")]
    [EnableRateLimiting(CloudLoginSecurityDefaults.AuthenticationRateLimitPolicy)]
    public async Task<ActionResult<CloudUser>> GetUserByInput(string input)
    {
        try
        {
            CloudUser? user = CloudLoginTransportSecurity.ForAnonymousDiscovery(
                await _server.GetUserByInput(input));

            return Ok(user);
        }
        catch
        {
            return Problem();
        }
    }
    [HttpGet("GetUserByEmailAdress")]
    [HttpGet("/api/users/by-email")]
    [EnableRateLimiting(CloudLoginSecurityDefaults.AuthenticationRateLimitPolicy)]
    public async Task<ActionResult<CloudUser>> GetUserByEmailAdress(string email)
    {
        try
        {
            CloudUser? user = await _server.GetUserByEmailAddress(email);

            if (user == null)
                return NotFound();

            user = CloudLoginTransportSecurity.ForAnonymousDiscovery(user);
            return Ok(user);
        }
        catch
        {
            return Problem();
        }
    }
    [HttpGet("GetUserByPhoneNumber")]
    [HttpGet("/api/users/by-phone")]
    [EnableRateLimiting(CloudLoginSecurityDefaults.AuthenticationRateLimitPolicy)]
    public async Task<ActionResult<CloudUser>> GetUsersByPhoneNumber(string number)
    {
        try
        {
            CloudUser? user = await _server.GetUserByPhoneNumber(number);

            if (user == null)
                return NotFound();

            user = CloudLoginTransportSecurity.ForAnonymousDiscovery(user);
            return Ok(user);
        }
        catch
        {
            return Problem();
        }
    }
    [HttpGet("CurrentUser")]
    [HttpGet("/api/users/me")]
    [Authorize]
    public async Task<ActionResult<CloudUser?>> CurrentUser()
    {
        try
        {
            CloudUser? user = await _server.CurrentUser();

            if (user == null)
                return NotFound();

            user = NormalizeUser(user);
            return Ok(user);
        }
        catch
        {
            return Problem();
        }
    }

    [HttpGet("IsAuthenticated")]
    [HttpGet("/api/session/signed-in")]
    public async Task<ActionResult<bool>> IsAuthenticated()
    {
        try
        {
            bool isAuthenticated = await _server.IsAuthenticated();

            return Ok(isAuthenticated);
        }
        catch
        {
            return Problem();
        }
    }

    [HttpGet("GetUserCount")]
    [HttpGet("/api/users/count")]
    [Authorize]
    public async Task<ActionResult<int>> GetUserCount()
    {
        try
        {
            if (!await IsGlobalAdminAsync())
                return Forbid();

            return Ok(await _server.GetUserCount());
        }
        catch
        {
            return Problem();
        }
    }

    // ── Admin endpoints ───────────────────────────────────────────────

    [HttpPost("Admin/SetLocked")]
    [HttpPost("/api/admin/users/{userId:guid}/locked")]
    [Authorize]
    public async Task<ActionResult> AdminSetLocked([FromRouteOrQuery] Guid userId, bool locked)
    {
        try
        {
            if (!await IsGlobalAdminAsync())
                return Forbid();

            await _server.SetUserLocked(userId, locked);

            return Ok();
        }
        catch (Exception e)
        {
            return Problem(e.Message);
        }
    }

    [HttpPost("Admin/ResetPassword")]
    [HttpPost("/api/admin/users/{userId:guid}/password")]
    [Authorize]
    public async Task<ActionResult> AdminResetPassword([FromRouteOrQuery] Guid userId, [FromBody] string newPassword)
    {
        try
        {
            if (!await IsGlobalAdminAsync())
                return Forbid();

            await _server.AdminResetPassword(userId, newPassword);

            return Ok();
        }
        catch (ArgumentException e)
        {
            return BadRequest(e.Message);
        }
        catch (Exception e)
        {
            return Problem(e.Message);
        }
    }

    [HttpPost("Admin/SetGlobalAdmin")]
    [HttpPost("/api/admin/users/{userId:guid}/global-admin")]
    [Authorize]
    public async Task<ActionResult> AdminSetGlobalAdmin([FromRouteOrQuery] Guid userId, bool isAdmin)
    {
        try
        {
            if (!await IsGlobalAdminAsync())
                return Forbid();

            await _server.SetGlobalAdmin(userId, isAdmin);

            return Ok();
        }
        catch (Exception e)
        {
            return Problem(e.Message);
        }
    }

    [HttpDelete("Admin/DeleteUser")]
    [HttpDelete("/api/admin/users/{userId:guid}")]
    [Authorize]
    public async Task<ActionResult> AdminDeleteUser([FromRouteOrQuery] Guid userId)
    {
        try
        {
            if (!await IsGlobalAdminAsync())
                return Forbid();

            await _server.DeleteUser(userId);

            return Ok();
        }
        catch (Exception e)
        {
            return Problem(e.Message);
        }
    }

    private async Task<bool> IsGlobalAdminAsync()
    {
        CloudUser? currentUser = await _server.CurrentUser();

        return currentUser?.IsGlobalAdmin == true;
    }

    private async Task<bool> CanAccessUserAsync(Guid userId)
    {
        CloudUser? currentUser = await _server.CurrentUser();
        return currentUser is not null && (currentUser.Id == userId || currentUser.IsGlobalAdmin);
    }

    private CloudUser NormalizeUser(CloudUser user)
    {
        user = CloudLoginTransportSecurity.ForTransport(user)!;
        if (!string.IsNullOrWhiteSpace(user.ProfilePicture))
            user.ProfilePicture = MakeAbsolute(user.ProfilePicture);
        if (!string.IsNullOrWhiteSpace(user.ProviderProfilePicture))
            user.ProviderProfilePicture = MakeAbsolute(user.ProviderProfilePicture);
        return user;
    }

    private string MakeAbsolute(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out _))
            return value;

        string baseUrl = Configuration.AzureStorage?.PublicBaseUrl?.TrimEnd('/')!;

        string path = value.TrimStart('/');
        return new Uri(new Uri(baseUrl + "/"), path).ToString();
    }
}
