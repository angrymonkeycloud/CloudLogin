using AngryMonkey.CloudLogin.Server;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace AngryMonkey.CloudLogin.API;

[Route("Account")]
[ApiController]
public class CloudLoginController(CloudLoginServer cloudLoginServer) : Controller
{
    private readonly CloudLoginServer _cloudLoginServer = cloudLoginServer;

    [Route("Login")]
    [Route("/api/sign-in")]
    public IActionResult Login(string? ReturnUrl)
    {
        return _cloudLoginServer.Login(Request, ReturnUrl);
    }

    [Route("LoginResult")]
    [Route("/api/sign-in/request-result")]
    public async Task<IActionResult> LoginResult(Guid requestId, string? ReturnUrl, bool KeepMeSignedIn)
    {
        return await _cloudLoginServer.LoginResult(Request, Response, requestId, ReturnUrl, KeepMeSignedIn);
    }

    [Route("Logout")]
    [Route("/api/sign-out")]
    public async Task<IActionResult> Logout()
    {
        return new RedirectResult(await _cloudLoginServer.Logout(Request, Response));
    }

    [HttpGet("CurrentUser")]
    [ReplacedBy("api/users/me")]
    public async Task<ActionResult<CloudUser?>> CurrentUser()
    {
        CloudUser? user = await _cloudLoginServer.CurrentUser();

        if (user == null)
            return new NotFoundResult();

        return new OkObjectResult(CloudLoginTransportSecurity.ForTransport(user));
    }

    [HttpGet("IsAuthenticated")]
    [ReplacedBy("api/session/signed-in")]
    public async Task<ActionResult<bool>> IsAuthenticated()
    {
        return new OkObjectResult(await _cloudLoginServer.IsAuthenticated());
    }

    [HttpGet("AutomaticLogin")]
    [HttpGet("/api/session/automatic-sign-in")]
    public ActionResult<bool> AutomaticLogin()
    {
        return _cloudLoginServer.AutomaticLogin(Request);
    }
}
