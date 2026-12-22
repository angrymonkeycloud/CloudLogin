using System.Text.RegularExpressions;

namespace AngryMonkey.CloudLogin.Interfaces;

public interface ICloudLogin
{
    string LoginUrl { get; }
    string? RedirectUri { get; set; } // Legacy property - will be deprecated
    List<CloudLoginLink>? FooterLinks { get; set; }
    CloudLoginInputFormat GetInputFormat(string input);
    Task<bool> AutomaticLogin();
    Task<List<CloudUser>> GetAllUsers();
    Task<List<CloudUser>> GetTestUsers();
    Task<CloudUser?> GetUserById(Guid userId);
    Task<List<CloudUser>> GetUsersByDisplayName(string displayName);
    Task<CloudUser?> GetUserByDisplayName(string displayName);
    Task<CloudUser?> GetUserByInput(string input);
    Task<CloudUser?> GetUserByEmailAddress(string email);
    Task<CloudUser?> GetUserByPhoneNumber(string number);
    Task<CloudUser?> GetUserByRequestId(Guid requestId);
    Task<Guid> CreateLoginRequest(Guid userId, Guid? requestId = null);
    Task SendWhatsAppCode(string receiver, string code);
    Task SendEmailCode(string receiver, string code);

    /// <summary>
    /// Asks the server to issue a one-time code and deliver it. The code itself never reaches the
    /// caller - only the handle it is redeemed against.
    /// </summary>
    Task<CloudLoginVerificationChallenge> SendVerificationCode(CloudLoginSendCodeRequest request);

    /// <summary>
    /// Redeems a code. The server decides whether it matched; a correct code for a sign-in signs the
    /// caller in before this returns.
    /// </summary>
    Task<CloudLoginVerificationResult> VerifyCode(CloudLoginVerifyCodeRequest request);
    Task UpdateUser(CloudUser user);
    Task CreateUser(CloudUser user);
    Task DeleteUser(Guid userId);
    Task<CloudUser?> CurrentUser();
    Task<bool> IsAuthenticated();
    Task AddUserInput(Guid userId, CloudLoginInput input);
    Task<List<CloudLoginProviderDefinition>> GetProviders();

    /// <summary>
    /// Uploads a custom profile picture for the user to blob storage and updates the user record.
    /// </summary>
    /// <param name="userId">The user to update.</param>
    /// <param name="content">The raw image bytes.</param>
    /// <param name="contentType">The image content type (e.g., "image/png").</param>
    /// <returns>The public URL of the uploaded profile picture.</returns>
    Task<string> UploadProfilePicture(Guid userId, byte[] content, string contentType);

    string GetPhoneNumber(string input);

    // Admin management methods (require caller to be a Global Admin)
    Task SetUserLocked(Guid userId, bool locked);
    Task AdminResetPassword(Guid userId, string newPassword);
    Task SetGlobalAdmin(Guid userId, bool isAdmin);
    Task<int> GetUserCount();

    // Authentication methods using models
    Task<bool> PasswordLogin(CloudLoginPasswordLoginRequest request);
    Task<bool> TestLogin(Guid userId, bool keepMeSignedIn = false);

    /// <summary>Signs the person in with an access code. False for a code that is wrong, used up, expired or revoked, without saying which.</summary>
    Task<bool> AccessCodeLogin(string code, bool keepMeSignedIn = false);
    Task<string> CompleteLoginRedirect(string? referer = null, bool isMobileApp = false);
    Task<CloudUser> PasswordRegistration(CloudLoginPasswordRegistrationRequest request);
    Task<CloudUser> CodeRegistration(CloudLoginCodeRegistrationRequest request);

    bool IsValidPassword(string password);

    // URL Generation methods for login flows
    /// <summary>
    /// Generates a login URL for web applications
    /// </summary>
    /// <param name="referer">The external website URL that referred to CloudLogin</param>
    /// <param name="isMobileApp">Indicates if this is for a mobile application</param>
    /// <returns>The complete login URL</returns>
    string GetLoginUrl(string? referer = null, bool isMobileApp = false);

    /// <summary>
    /// Generates a login URL for external provider authentication
    /// </summary>
    /// <param name="providerCode">The provider code (e.g., "google", "microsoft")</param>
    /// <param name="referer">The external website URL that referred to CloudLogin (legacy parameter name)</param>
    /// <param name="isMobileApp">Indicates if this is for a mobile application</param>
    /// <param name="keepMeSignedIn">Whether to maintain persistent session</param>
    /// <param name="finalReferer">The external website URL that referred to CloudLogin</param>
    /// <returns>The complete provider login URL</returns>
    string GetProviderLoginUrl(string providerCode, string? referer = null, bool isMobileApp = false, bool keepMeSignedIn = false);

    /// <summary>
    /// Generates a custom login URL with additional parameters
    /// </summary>
    /// <param name="referer">The external website URL that referred to CloudLogin (legacy parameter name)</param>
    /// <param name="isMobileApp">Indicates if this is for a mobile application</param>
    /// <param name="keepMeSignedIn">Whether to maintain persistent session</param>
    /// <param name="userHint">Optional user hint (email/phone)</param>
    /// <param name="finalReferer">The external website URL that referred to CloudLogin</param>
    /// <returns>The complete custom login URL</returns>
    string GetCustomLoginUrl(string? referer = null, bool isMobileApp = false, bool keepMeSignedIn = false, string? userHint = null);
    // Account-registry surface for the signed-in user: workspaces only. Commercial records
    // (subscriptions, orders, payments) live in the owning applications, never here.
    // Returns empty results when the account registry isn't configured on the host.
    Task<List<CloudWorkspace>> GetMyWorkspaces();

    /// <summary>How many workspaces the signed-in user owns and belongs to, against the host's configured caps.</summary>
    Task<CloudWorkspaceQuota> GetMyWorkspaceQuota();

    /// <summary>The signed-in user's own membership row in each workspace they belong to (roles, IsOwner, state).</summary>
    Task<List<CloudWorkspaceMember>> GetMyWorkspaceMemberships();

    /// <summary>Creates a new workspace owned by the signed-in user. Throws <see cref="CloudWorkspaceLimitReachedException"/> once the user's allowance is used up.</summary>
    Task<CloudWorkspace> CreateWorkspace(string name);

    /// <summary>Invites a recipient (email or phone) to a workspace the signed-in user owns/administers.</summary>
    Task<CloudWorkspaceInvitation> InviteToWorkspace(Guid workspaceId, string recipient, IReadOnlyList<string>? roles = null);

    /// <summary>Updates a workspace's profile and billing-contact information. Caller must be the owner/admin.</summary>
    Task<CloudWorkspace> UpdateWorkspace(CloudWorkspace workspace);

    /// <summary>
    /// The signed-in user's view of one workspace — profile, members, and the caller's standing —
    /// in a single call. Null when the user isn't a member of it.
    /// </summary>
    Task<CloudWorkspaceDetail?> GetWorkspaceDetail(Guid workspaceId);

    /// <summary>
    /// Deletes a workspace the signed-in user owns, along with its memberships and invitations. Refused with
    /// <see cref="CloudWorkspaceDeletionBlockedException"/> unless it has stayed archived for
    /// <see cref="CloudWorkspaceArchivePolicy.YearsBeforeDeletion"/> years; archive it instead.
    /// </summary>
    Task DeleteWorkspace(Guid workspaceId);

    /// <summary>Archives a workspace the signed-in user owns. It stays readable, keeps its members, and can be restored.</summary>
    Task<CloudWorkspace> ArchiveWorkspace(Guid workspaceId);

    /// <summary>Restores an archived workspace the signed-in user owns.</summary>
    Task<CloudWorkspace> UnarchiveWorkspace(Guid workspaceId);

    /// <summary>
    /// Makes an active member of the workspace an owner. The signed-in user must be an active owner; the new
    /// owner's ownership allowance applies. A workspace can have several owners.
    /// </summary>
    Task<CloudWorkspaceMember> AddWorkspaceOwner(Guid workspaceId, Guid userId);

    /// <summary>
    /// Takes ownership away from an owner (possibly the signed-in user), who stays a member with the Admin role.
    /// Refused while it would leave no other active owner.
    /// </summary>
    Task<CloudWorkspaceMember> RemoveWorkspaceOwner(Guid workspaceId, Guid userId);

    /// <summary>
    /// Removes a member from the workspace. Owners may remove anyone; admins may remove members who aren't
    /// owners. An active owner can only be removed while another active owner remains.
    /// </summary>
    Task RemoveWorkspaceMember(Guid workspaceId, Guid userId);

    /// <summary>The signed-in user leaves the workspace. Refused for the last active owner.</summary>
    Task LeaveWorkspace(Guid workspaceId);

    /// <summary>Looks up a workspace by id, regardless of caller membership. Used by the service-to-service lookup endpoint.</summary>
    Task<CloudWorkspace?> GetWorkspaceById(Guid workspaceId);

    /// <summary>Returns every workspace in the registry, regardless of caller membership. Used by the service-to-service lookup endpoint.</summary>
    Task<List<CloudWorkspace>> GetAllWorkspaces();

    /// <summary>Returns workspace membership and string permissions for trusted service integrations.</summary>
    Task<List<CloudWorkspaceMember>> GetWorkspaceMembers(Guid workspaceId);

    // ── Security (self-service, always scoped to the signed-in user) ──────────
    // No method here takes a user id: the server resolves the acting user from the
    // authenticated session, so this surface can't be used to reach another account.

    /// <summary>Display-safe summary of the signed-in user's security state. Contains no secrets.</summary>
    Task<CloudLoginSecurityOverview> GetSecurityOverview();

    /// <summary>The signed-in user's sign-in history, newest first.</summary>
    Task<List<CloudLoginHistoryEntry>> GetMyLoginHistory();

    /// <summary>
    /// The devices the signed-in user's account is signed in on, active ones first. Empty on a
    /// deployment with no session store to read.
    /// </summary>
    Task<List<CloudLoginSignedInDevice>> GetMyDevices();

    /// <summary>
    /// Signs one of the signed-in user's own devices out. Returns false when the id is not
    /// theirs — the same answer as an id that never existed.
    /// </summary>
    Task<bool> SignOutMyDevice(string deviceId);

    /// <summary>
    /// Signs every device except the current one out, and answers how many were signed out.
    /// The device to keep is decided from the caller's own session, never from a parameter.
    /// </summary>
    Task<int> SignOutMyOtherDevices();

    /// <summary>The signed-in user's own access codes, active ones first.</summary>
    Task<List<CloudLoginAccessCode>> GetMyAccessCodes();

    /// <summary>Makes an access code for the signed-in user's own account. The code is in the answer and is never shown again.</summary>
    Task<CloudLoginIssuedAccessCode> CreateMyAccessCode(CloudLoginAccessCodeRequest request);

    /// <summary>Stops one of the signed-in user's own access codes working. False when it is not theirs.</summary>
    Task<bool> RevokeMyAccessCode(string codeId);

    /// <summary>Sets or changes the signed-in user's password.</summary>
    Task ChangeMyPassword(CloudLoginChangePasswordRequest request);

    /// <summary>Unlinks a provider from the signed-in user's account.</summary>
    Task DisconnectProvider(string providerCode, string input);

    /// <summary>Begins authenticator-app enrollment, returning the secret and its otpauth URI.</summary>
    Task<CloudLoginAuthenticatorEnrollment> BeginAuthenticatorEnrollment();

    /// <summary>Confirms enrollment with a code produced by the authenticator app.</summary>
    Task<bool> ConfirmAuthenticatorEnrollment(string code);

    /// <summary>Removes the authenticator-app enrollment.</summary>
    Task DisableAuthenticator();

    /// <summary>WebAuthn creation options, as JSON for <c>navigator.credentials.create()</c>.</summary>
    Task<string> BeginPasskeyRegistration();

    /// <summary>Verifies an attestation response and stores the resulting passkey.</summary>
    Task<CloudLoginPasskeySummary> CompletePasskeyRegistration(string optionsJson, string attestationJson, string? name);

    /// <summary>Removes a registered passkey.</summary>
    Task RemovePasskey(string credentialId);

    /// <summary>Renames a registered passkey.</summary>
    Task RenamePasskey(string credentialId, string name);
}
