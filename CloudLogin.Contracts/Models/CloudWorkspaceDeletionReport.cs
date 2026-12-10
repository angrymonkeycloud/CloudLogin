namespace AngryMonkey.CloudLogin;

/// <summary>
/// Whether a workspace can be deleted now, and what the owner should know before confirming.
/// A workspace must be archived first and stay archived for
/// <see cref="CloudWorkspaceArchivePolicy.YearsBeforeDeletion"/> years; <see cref="Reasons"/> says
/// which step is missing and <see cref="DeletableOn"/> when deletion opens.
/// </summary>
public sealed record CloudWorkspaceDeletionReport
{
    public required Guid WorkspaceId { get; init; }
    public CloudWorkspaceDeletionBlockers Blockers { get; init; }
    public int OtherMemberCount { get; init; }

    /// <summary>When the workspace was archived; null while it is active.</summary>
    public DateTimeOffset? ArchivedOn { get; init; }

    /// <summary>The earliest moment deletion is allowed; null while the workspace is active.</summary>
    public DateTimeOffset? DeletableOn { get; init; }

    public bool CanDelete => Blockers == CloudWorkspaceDeletionBlockers.None;

    /// <summary>Human-readable blockers, ready to render in a confirmation dialog.</summary>
    public IReadOnlyList<string> Reasons { get; init; } = [];
}
