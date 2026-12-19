using AngryMonkey.CloudLogin.Interfaces;
using AngryMonkey.CloudLogin.Server;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AngryMonkey.CloudLogin.API.Controllers;

[Route("CloudLogin/Account")]
[ApiController]
public class AccountController(CloudLoginWebConfiguration configuration, ICloudLogin server) : CloudLoginBaseController(configuration, server)
{
    [HttpGet("Workspaces")]
    [HttpGet("/api/workspaces")]
    [Authorize]
    public async Task<ActionResult<List<CloudWorkspace>>> Workspaces()
    {
        if (Configuration.Workspace is null)
            return NotFound();

        try
        {
            return Ok(await _server.GetMyWorkspaces());
        }
        catch
        {
            return Problem();
        }
    }

    [HttpGet("Workspaces/Quota")]
    [HttpGet("/api/workspaces/quota")]
    [Authorize]
    public async Task<ActionResult<CloudWorkspaceQuota>> CloudWorkspaceQuota()
    {
        if (Configuration.Workspace is null)
            return NotFound();

        try
        {
            return Ok(await _server.GetMyWorkspaceQuota());
        }
        catch
        {
            return Problem();
        }
    }

    [HttpGet("Workspaces/Memberships")]
    [HttpGet("/api/workspaces/memberships")]
    [Authorize]
    public async Task<ActionResult<List<CloudWorkspaceMember>>> CloudWorkspaceMemberships()
    {
        if (Configuration.Workspace is null)
            return NotFound();

        try
        {
            return Ok(await _server.GetMyWorkspaceMemberships());
        }
        catch
        {
            return Problem();
        }
    }

    [HttpGet("Workspaces/{workspaceId:guid}/Detail")]
    [HttpGet("/api/workspaces/{workspaceId:guid}")]
    [Authorize]
    public async Task<ActionResult<CloudWorkspaceDetail>> CloudWorkspaceDetail(Guid workspaceId)
    {
        if (Configuration.Workspace is null)
            return NotFound();

        try
        {
            CloudWorkspaceDetail? workspace = await _server.GetWorkspaceDetail(workspaceId);

            // A non-member gets the same answer as a missing workspace: an identifier alone
            // must not reveal that someone else's workspace exists.
            if (workspace is null)
                return NotFound();

            return Ok(workspace);
        }
        catch
        {
            return Problem();
        }
    }

    [HttpPost("Workspaces")]
    [HttpPost("/api/workspaces")]
    [Authorize]
    public async Task<ActionResult<CloudWorkspace>> CreateWorkspace([FromBody] CloudLoginCreateWorkspaceRequest request)
    {
        if (Configuration.Workspace is null)
            return NotFound();

        if (string.IsNullOrWhiteSpace(request.Name))
            return BadRequest("Name is required.");

        try
        {
            return Ok(await _server.CreateWorkspace(request.Name));
        }
        catch (CloudWorkspaceLimitReachedException exception)
        {
            return Problem(detail: exception.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (UnauthorizedAccessException)
        {
            return Unauthorized();
        }
        catch
        {
            return Problem();
        }
    }

    [HttpPost("Workspaces/{workspaceId:guid}/Invite")]
    [HttpPost("/api/workspaces/{workspaceId:guid}/invitations")]
    [Authorize]
    public async Task<ActionResult<CloudWorkspaceInvitation>> InviteToWorkspace(Guid workspaceId, [FromBody] CloudLoginInviteToWorkspaceRequest request)
    {
        if (Configuration.Workspace is null)
            return NotFound();

        if (string.IsNullOrWhiteSpace(request.Recipient))
            return BadRequest("Recipient is required.");

        try
        {
            return Ok(await _server.InviteToWorkspace(workspaceId, request.Recipient, request.Roles));
        }
        catch (CloudWorkspaceLimitReachedException exception)
        {
            return Problem(detail: exception.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (UnauthorizedAccessException)
        {
            return Unauthorized();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch
        {
            return Problem();
        }
    }

    [HttpPut("Workspaces/{workspaceId:guid}")]
    [HttpPut("/api/workspaces/{workspaceId:guid}")]
    [Authorize]
    public async Task<ActionResult<CloudWorkspace>> UpdateWorkspace(Guid workspaceId, [FromBody] CloudWorkspace workspace)
    {
        if (Configuration.Workspace is null)
            return NotFound();

        if (workspaceId != workspace.Id)
            return BadRequest("Route id and body id must match.");

        try
        {
            return Ok(await _server.UpdateWorkspace(workspace));
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch
        {
            return Problem();
        }
    }

    [HttpDelete("Workspaces/{workspaceId:guid}")]
    [HttpDelete("/api/workspaces/{workspaceId:guid}")]
    [Authorize]
    public async Task<IActionResult> DeleteWorkspace(Guid workspaceId)
    {
        if (Configuration.Workspace is null)
            return NotFound();

        try
        {
            await _server.DeleteWorkspace(workspaceId);
            return NoContent();
        }
        catch (CloudWorkspaceDeletionBlockedException exception)
        {
            return Problem(detail: exception.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (NotSupportedException)
        {
            // The host's account store predates deletion support.
            return StatusCode(StatusCodes.Status501NotImplemented);
        }
        catch
        {
            return Problem();
        }
    }

    /// <summary>Archives a workspace the signed-in user owns. Workspaces are archived rather than deleted.</summary>
    [HttpPost("Workspaces/{workspaceId:guid}/Archive")]
    [HttpPost("/api/workspaces/{workspaceId:guid}/archive")]
    [Authorize]
    public async Task<ActionResult<CloudWorkspace>> ArchiveWorkspace(Guid workspaceId)
    {
        if (Configuration.Workspace is null)
            return NotFound();

        return await WorkspaceMembershipChange(async () => Ok(await _server.ArchiveWorkspace(workspaceId)));
    }

    /// <summary>Restores an archived workspace the signed-in user owns.</summary>
    [HttpPost("Workspaces/{workspaceId:guid}/Unarchive")]
    [HttpPost("/api/workspaces/{workspaceId:guid}/unarchive")]
    [Authorize]
    public async Task<ActionResult<CloudWorkspace>> UnarchiveWorkspace(Guid workspaceId)
    {
        if (Configuration.Workspace is null)
            return NotFound();

        return await WorkspaceMembershipChange(async () => Ok(await _server.UnarchiveWorkspace(workspaceId)));
    }

    /// <summary>Makes an active member an owner. The signed-in user must be an active owner.</summary>
    [HttpPost("Workspaces/{workspaceId:guid}/Owners")]
    [HttpPost("/api/workspaces/{workspaceId:guid}/owners")]
    [Authorize]
    public async Task<ActionResult<CloudWorkspaceMember>> AddWorkspaceOwner(Guid workspaceId, [FromBody] CloudLoginWorkspaceOwnerRequest request)
    {
        if (Configuration.Workspace is null)
            return NotFound();

        return await WorkspaceMembershipChange(async () => Ok(await _server.AddWorkspaceOwner(workspaceId, request.UserId)));
    }

    /// <summary>Takes ownership away from an owner, who stays a member with the Admin role.</summary>
    [HttpDelete("Workspaces/{workspaceId:guid}/Owners/{userId:guid}")]
    [HttpDelete("/api/workspaces/{workspaceId:guid}/owners/{userId:guid}")]
    [Authorize]
    public async Task<ActionResult<CloudWorkspaceMember>> RemoveWorkspaceOwner(Guid workspaceId, Guid userId)
    {
        if (Configuration.Workspace is null)
            return NotFound();

        return await WorkspaceMembershipChange(async () => Ok(await _server.RemoveWorkspaceOwner(workspaceId, userId)));
    }

    [HttpDelete("Workspaces/{workspaceId:guid}/Members/{userId:guid}")]
    [HttpDelete("/api/workspaces/{workspaceId:guid}/members/{userId:guid}")]
    [Authorize]
    public async Task<ActionResult> RemoveWorkspaceMember(Guid workspaceId, Guid userId)
    {
        if (Configuration.Workspace is null)
            return NotFound();

        return await WorkspaceMembershipChange(async () =>
        {
            await _server.RemoveWorkspaceMember(workspaceId, userId);
            return NoContent();
        });
    }

    [HttpPost("Workspaces/{workspaceId:guid}/Leave")]
    [HttpPost("/api/workspaces/{workspaceId:guid}/leave")]
    [Authorize]
    public async Task<ActionResult> LeaveWorkspace(Guid workspaceId)
    {
        if (Configuration.Workspace is null)
            return NotFound();

        return await WorkspaceMembershipChange(async () =>
        {
            await _server.LeaveWorkspace(workspaceId);
            return NoContent();
        });
    }

    /// <summary>
    /// Runs one membership or ownership change and answers a refusal the user can act on (the last
    /// active owner, an invited member, a reached ownership limit) as a 409 whose detail the account
    /// UI shows as-is.
    /// </summary>
    private async Task<ActionResult> WorkspaceMembershipChange(Func<Task<ActionResult>> change)
    {
        try
        {
            return await change();
        }
        catch (CloudWorkspaceOwnershipException exception)
        {
            return Problem(detail: exception.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (CloudWorkspaceLimitReachedException exception)
        {
            return Problem(detail: exception.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch
        {
            return Problem();
        }
    }
}
