namespace AngryMonkey.CloudLogin;

/// <summary>Body of <c>POST CloudLogin/Account/Workspaces/{id}/Owners</c>: the member to make an owner.</summary>
public sealed record CloudLoginWorkspaceOwnerRequest(Guid UserId);

/// <summary>
/// Body of <c>POST CloudLogin/Service/Workspaces/{id}/Owners</c>. A trusted backend acts on behalf
/// of a signed-in user of its own, named by <see cref="CallerUserId"/>; the ownership rules are
/// applied to that user exactly as they are on the account page.
/// </summary>
public sealed record CloudLoginServiceWorkspaceOwnerRequest(Guid UserId, Guid CallerUserId);
