namespace AngryMonkey.CloudLogin;

/// <summary>
/// Reasons a workspace can't be deleted yet. Workspaces are archived rather than deleted: deletion
/// opens only once a workspace has stayed archived for <see cref="CloudWorkspaceArchivePolicy.YearsBeforeDeletion"/>
/// years, since something paid for ahead (a domain renewed for two years, say) can outlive day-to-day use.
/// </summary>
[Flags]
public enum CloudWorkspaceDeletionBlockers
{
    None = 0,

    /// <summary>The workspace is active. Archive it first.</summary>
    NotArchived = 1,

    /// <summary>The workspace was archived too recently; see <see cref="CloudWorkspaceDeletionReport.DeletableOn"/>.</summary>
    ArchivedTooRecently = 2
}
