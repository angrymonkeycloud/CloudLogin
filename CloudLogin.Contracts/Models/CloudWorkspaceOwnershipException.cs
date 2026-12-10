namespace AngryMonkey.CloudLogin;

/// <summary>Why a workspace ownership change was refused.</summary>
public enum CloudWorkspaceOwnershipFailures
{
    /// <summary>The change would leave the workspace without another active owner.</summary>
    LastActiveOwner,

    /// <summary>Only an active member can become an owner; invited or suspended members cannot.</summary>
    NotActiveMember,

    /// <summary>The user is not a member of the workspace.</summary>
    NotMember
}

/// <summary>
/// Thrown when a workspace ownership change, member removal, or leave would break the ownership
/// rules: a workspace always keeps at least one active owner, and only active members can be made
/// owners. The message is safe to show to the user.
/// </summary>
public class CloudWorkspaceOwnershipException(CloudWorkspaceOwnershipFailures failure, string? message = null)
    : InvalidOperationException(message ?? DefaultMessage(failure))
{
    public CloudWorkspaceOwnershipFailures Failure { get; } = failure;

    private static string DefaultMessage(CloudWorkspaceOwnershipFailures failure) => failure switch
    {
        CloudWorkspaceOwnershipFailures.LastActiveOwner => "A workspace must keep at least one other active owner.",
        CloudWorkspaceOwnershipFailures.NotActiveMember => "Only an active member can become an owner.",
        _ => "That user is not a member of this workspace."
    };
}
