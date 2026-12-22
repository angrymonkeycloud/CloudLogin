using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Application;
using AngryMonkey.CloudLogin.Server.Core.Domain;
using AngryMonkey.CloudLogin.Sever.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace AngryMonkey.CloudLogin.Server;

public partial class CloudLoginServer
{
    private const string AccessCodeMethod = "AccessCode";

    private LoginProviders.AccessCodeProviderConfiguration? AccessCodeProvider =>
        _configuration.Providers?.OfType<LoginProviders.AccessCodeProviderConfiguration>().FirstOrDefault();

    private T? RequestService<T>() where T : class => _accessor.HttpContext?.RequestServices.GetService<T>();

    private AccessCodeService? AccessCodes => AccessCodeProvider is null ? null : RequestService<AccessCodeService>();

    public async Task<bool> AccessCodeLogin(string code, bool keepMeSignedIn = false)
    {
        AccessCodeService? service = AccessCodes;

        if (service is null || string.IsNullOrWhiteSpace(code))
            return false;

        string? from = _accessor.HttpContext?.Connection.RemoteIpAddress?.ToString();
        AccessCodeRedemption redemption = await service.RedeemAsync(code, from, CanSignInWithAccessCodeAsync);

        if (!redemption.Succeeded || await GetUserById(Guid.Parse(redemption.Code!.UserId)) is not { IsLocked: false } user)
        {
            IAuditLogger? audit = RequestService<IAuditLogger>();

            if (audit is not null)
                await audit.LogAsync(new AuditEntry
                {
                    EventType = AuditEventTypes.LoginFailed,
                    Result = AuditResults.Failure,
                    IpAddress = from,
                    Data = new Dictionary<string, string> { ["Method"] = AccessCodeMethod, ["Reason"] = redemption.Failure?.ToString() ?? "AccountRefused" }
                });

            return false;
        }

        user.LastSignedIn = DateTimeOffset.UtcNow;
        await UpdateUser(user);
        await SignInUserAsync(user, keepMeSignedIn, AccessCodeMethod);

        return true;
    }

    public async Task<List<CloudLoginAccessCode>> GetMyAccessCodes()
    {
        CloudUser user = await RequireCurrentUser();
        AccessCodeService? service = AccessCodes;

        if (service is null)
            return [];

        return [.. (await service.ListForUserAsync(user.Id)).Select(view => view.ToContract())];
    }

    public async Task<CloudLoginIssuedAccessCode> CreateMyAccessCode(CloudLoginAccessCodeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        CloudUser user = await RequireCurrentUser();

        if (AccessCodeProvider is not { AllowSelfService: true } || AccessCodes is not { } service)
            throw new InvalidOperationException("Access codes are not available here.");

        await EnsureAccessCodesAllowedForAsync(user.Id);

        IssuedAccessCode issued = await service.CreateAsync(user.Id, user.Id, false, new AccessCodeRequest(request.Description, request.ExpiresOn, request.MaximumUses));

        return new CloudLoginIssuedAccessCode { Code = issued.Code.ToContract(), Value = issued.Value };
    }

    public async Task<bool> RevokeMyAccessCode(string codeId)
    {
        CloudUser user = await RequireCurrentUser();

        if (AccessCodes is not { } service)
            return false;

        try
        {
            await service.RevokeAsync(user.Id, codeId, user.Id, "Revoked by its owner");
            return true;
        }
        catch (AdminException exception) when (exception.Kind is AdminErrorKinds.NotFound or AdminErrorKinds.Conflict)
        {
            return false;
        }
    }

    /// <summary>Whether people can sign in with access codes on this deployment.</summary>
    public bool AccessCodesEnabled => AccessCodes is not null;

    /// <summary>Whether this person may make codes for their own account: the deployment allows it and the account may hold codes.</summary>
    private async Task<bool> AccessCodeSelfServiceAvailableForAsync(Guid userId) =>
        AccessCodeProvider is { AllowSelfService: true } && AccessCodes is not null && await AccessCodesAllowedForAsync(userId);

    /// <summary>Refuses a code for an account that administers CloudLogin, unless the deployment allows it.</summary>
    public async Task EnsureAccessCodesAllowedForAsync(Guid userId)
    {
        if (!await AccessCodesAllowedForAsync(userId))
            throw AdminException.Invalid("Access codes cannot be made for an account that administers CloudLogin.");
    }

    private async Task<bool> AccessCodesAllowedForAsync(Guid userId) =>
        AccessCodeProvider is { AllowAdministrators: true }
        || RequestService<IAdminAuthorizer>() is not { } authorizer
        || !(await authorizer.GetAccessAsync(userId)).IsAdministrator;

    private async Task<bool> CanSignInWithAccessCodeAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (RequestService<IUserRepository>() is { } users)
        {
            UserDocument? stored = await users.GetAsync(userId, cancellationToken);

            if (stored is null || stored.IsLocked || stored.State != UserStates.Active)
                return false;
        }

        if (AccessCodeProvider is { AllowAdministrators: true })
            return true;

        return RequestService<IAdminAuthorizer>() is not { } authorizer || !(await authorizer.GetAccessAsync(userId, cancellationToken)).IsAdministrator;
    }
}
