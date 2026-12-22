namespace AngryMonkey.CloudLogin;

/// <summary>An access code as its owner sees it. Never carries the code itself, which is shown once when it is made.</summary>
public sealed record CloudLoginAccessCode
{
    /// <summary>The code's first part, for example <c>K7QM-3XRD</c>. It names the code without revealing it.</summary>
    public string Id { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    /// <summary><c>Active</c>, <c>UsedUp</c>, <c>Expired</c> or <c>Revoked</c>.</summary>
    public string Status { get; init; } = string.Empty;

    public DateTimeOffset CreatedOn { get; init; }
    public bool CreatedByAdministrator { get; init; }

    public DateTimeOffset? ExpiresOn { get; init; }

    /// <summary>How many sign-ins it allows. Null for no limit.</summary>
    public int? MaximumUses { get; init; }
    public int UseCount { get; init; }

    public DateTimeOffset? LastUsedOn { get; init; }
    public DateTimeOffset? RevokedOn { get; init; }

    public bool IsActive => Status == "Active";
}

/// <summary>What a new access code allows. Leave <see cref="ExpiresOn"/> and <see cref="MaximumUses"/> empty for no limit.</summary>
public sealed record CloudLoginAccessCodeRequest
{
    public string? Description { get; init; }
    public DateTimeOffset? ExpiresOn { get; init; }
    public int? MaximumUses { get; init; }
}

/// <summary>A code just made. <see cref="Value"/> is shown this once and cannot be read again.</summary>
public sealed record CloudLoginIssuedAccessCode
{
    public required CloudLoginAccessCode Code { get; init; }
    public required string Value { get; init; }
}
