namespace AngryMonkey.CloudLogin.Server.Core.Domain;

/// <summary>
/// A code that signs one person in without their password: handed to an app store reviewer, to someone an administrator does not want to
/// give a password, or by a person to someone they trust with their account. The id is the code's first part and is not secret; only the
/// hash of the whole code is stored.
/// </summary>
public sealed class AccessCodeDocument : CloudLoginCoreDocument
{
    public string UserId { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string SecretHash { get; set; } = string.Empty;

    public DateTimeOffset CreatedOn { get; set; }
    public string? CreatedByUserId { get; set; }

    /// <summary>Whether an administrator made it for the account, rather than the person for themselves.</summary>
    public bool CreatedByAdministrator { get; set; }

    public DateTimeOffset? ExpiresOn { get; set; }

    /// <summary>How many sign-ins it allows. Null for no limit.</summary>
    public int? MaximumUses { get; set; }

    public int UseCount { get; set; }

    public DateTimeOffset? LastUsedOn { get; set; }
    public string? LastUsedFrom { get; set; }

    public DateTimeOffset? RevokedOn { get; set; }
    public string? RevokedByUserId { get; set; }
    public string? RevocationReason { get; set; }

    public bool IsUsedUp => MaximumUses is { } maximum && UseCount >= maximum;

    public bool IsUsableAt(DateTimeOffset now) => RevokedOn is null && !IsUsedUp && (ExpiresOn is not { } expires || expires > now);
}
