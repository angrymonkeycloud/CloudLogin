using System.Globalization;

namespace AngryMonkey.CloudLogin;

/// <summary>
/// Workspaces are archived, not deleted. An archived workspace stays readable, keeps its members,
/// and can be restored at any time; it can be deleted only after it has stayed archived for
/// <see cref="YearsBeforeDeletion"/> years. Every registry and the account UI read the rule here.
/// </summary>
public static class CloudWorkspaceArchivePolicy
{
    /// <summary>How long a workspace must stay archived before it can be deleted.</summary>
    public const int YearsBeforeDeletion = 2;

    /// <summary>The earliest moment a workspace archived at <paramref name="archivedOn"/> can be deleted.</summary>
    public static DateTimeOffset DeletableOn(DateTimeOffset archivedOn) => archivedOn.AddYears(YearsBeforeDeletion);

    /// <summary>Builds the deletion report for a workspace as of <paramref name="now"/>.</summary>
    public static CloudWorkspaceDeletionReport Evaluate(
        Guid workspaceId, DateTimeOffset? archivedOn, int otherMemberCount, DateTimeOffset now, string singularLabel = "workspace")
    {
        string label = singularLabel.ToLowerInvariant();

        if (archivedOn is not DateTimeOffset archived)
            return new CloudWorkspaceDeletionReport
            {
                WorkspaceId = workspaceId,
                Blockers = CloudWorkspaceDeletionBlockers.NotArchived,
                OtherMemberCount = otherMemberCount,
                Reasons = [$"Archive the {label} first. It can be deleted once it has been archived for {YearsBeforeDeletion} years."]
            };

        DateTimeOffset deletableOn = DeletableOn(archived);
        bool tooRecent = now < deletableOn;

        return new CloudWorkspaceDeletionReport
        {
            WorkspaceId = workspaceId,
            Blockers = tooRecent ? CloudWorkspaceDeletionBlockers.ArchivedTooRecently : CloudWorkspaceDeletionBlockers.None,
            OtherMemberCount = otherMemberCount,
            ArchivedOn = archived,
            DeletableOn = deletableOn,
            Reasons = tooRecent
                ? [$"This {label} can be deleted after {deletableOn.UtcDateTime.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)}, {YearsBeforeDeletion} years after it was archived."]
                : []
        };
    }
}
