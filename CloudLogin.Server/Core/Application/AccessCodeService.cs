using System.Security.Cryptography;
using System.Text;
using AngryMonkey.CloudLogin.Server.Core.Abstractions;
using AngryMonkey.CloudLogin.Server.Core.Domain;
using AngryMonkey.CloudLogin.Server.Tokens;

namespace AngryMonkey.CloudLogin.Server.Core.Application;

public enum AccessCodeStatuses
{
    Active,
    UsedUp,
    Expired,
    Revoked
}

public sealed record AccessCodeView(AccessCodeDocument Document, AccessCodeStatuses Status)
{
    /// <summary>The code's first part, which names it without revealing it.</summary>
    public string Reference => AccessCodeService.Format(Document.Id);
}

public sealed record IssuedAccessCode(AccessCodeView Code, string Value);

public enum AccessCodeRedemptionFailures
{
    Malformed,
    Unknown,
    Revoked,
    Expired,
    UsedUp,
    AccountRefused
}

public sealed record AccessCodeRedemption(AccessCodeDocument? Code, AccessCodeRedemptionFailures? Failure)
{
    public bool Succeeded => Code is not null;
}

public sealed record AccessCodeRequest(string? Description, DateTimeOffset? ExpiresOn, int? MaximumUses);

/// <summary>
/// Codes that sign one person in without their password. An administrator makes them for any account, a person for their own. A code
/// is shown once and only its hash is kept; it can expire, allow a set number of sign-ins, or both, and stops working when revoked.
/// </summary>
public sealed class AccessCodeService(IAccessCodeRepository codes, IAuditLogger audit, TimeProvider? clock = null)
{
    public const int DescriptionMaximumLength = 80;
    public const int MaximumUsesLimit = 1000;
    public const int MaximumActivePerUser = 25;

    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int IdLength = 8;
    private const int SecretLength = 16;
    private const int GroupLength = 4;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<IReadOnlyList<AccessCodeView>> ListForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        List<AccessCodeDocument> stored = await codes.GetForUserAsync(userId, cancellationToken);

        return [.. stored
            .Select(code => new AccessCodeView(code, StatusOf(code, now)))
            .OrderBy(view => view.Status)
            .ThenByDescending(view => view.Document.CreatedOn)];
    }

    public async Task<IssuedAccessCode> CreateAsync(Guid userId, Guid actorUserId, bool byAdministrator, AccessCodeRequest request, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        string description = string.IsNullOrWhiteSpace(request.Description) ? "Access code" : request.Description.Trim();

        if (description.Length > DescriptionMaximumLength)
            throw AdminException.Invalid($"A description can be at most {DescriptionMaximumLength} characters.");

        if (request.ExpiresOn is { } expires && expires <= now)
            throw AdminException.Invalid("The expiry must be in the future, or left empty for a code that does not expire.");

        if (request.MaximumUses is { } uses && (uses < 1 || uses > MaximumUsesLimit))
            throw AdminException.Invalid($"The number of sign-ins must be between 1 and {MaximumUsesLimit}, or left empty for no limit.");

        IReadOnlyList<AccessCodeView> existing = await ListForUserAsync(userId, cancellationToken);

        if (existing.Count(view => view.Status == AccessCodeStatuses.Active) >= MaximumActivePerUser)
            throw AdminException.Conflict($"An account can have at most {MaximumActivePerUser} active access codes. Revoke one first.");

        for (int attempt = 0; attempt < 3; attempt++)
        {
            string id = Random(IdLength);
            string value = id + Random(SecretLength);

            AccessCodeDocument code = new()
            {
                Id = id,
                UserId = userId.ToString(),
                Description = description,
                SecretHash = CloudLoginTokenOptions.HashSecret(value),
                CreatedOn = now,
                CreatedByUserId = actorUserId.ToString(),
                CreatedByAdministrator = byAdministrator,
                ExpiresOn = request.ExpiresOn,
                MaximumUses = request.MaximumUses
            };

            try
            {
                await codes.CreateAsync(code, cancellationToken);
            }
            catch (CoreConflictException)
            {
                continue;
            }

            await audit.LogAsync(new AuditEntry
            {
                EventType = AuditEventTypes.AccessCodeCreated,
                UserId = userId,
                ActorUserId = actorUserId,
                Data = new Dictionary<string, string>
                {
                    ["CodeId"] = id,
                    ["Description"] = description,
                    ["ExpiresOn"] = request.ExpiresOn?.ToString("o") ?? "never",
                    ["MaximumUses"] = request.MaximumUses?.ToString() ?? "unlimited",
                    ["ByAdministrator"] = byAdministrator.ToString()
                }
            }, cancellationToken);

            return new IssuedAccessCode(new AccessCodeView(code, AccessCodeStatuses.Active), Format(value));
        }

        throw AdminException.Conflict("The access code could not be created. Try again.");
    }

    /// <summary>Stops a code working at once. <paramref name="ownerUserId"/> limits it to that account's codes.</summary>
    public async Task RevokeAsync(Guid actorUserId, string codeId, Guid? ownerUserId, string? reason, CancellationToken cancellationToken = default)
    {
        string id = Normalize(codeId);
        string? why = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()[..Math.Min(reason.Trim().Length, 200)];

        for (int attempt = 0; attempt < 3; attempt++)
        {
            AccessCodeDocument? code = id.Length == IdLength ? await codes.GetAsync(id, cancellationToken) : null;

            if (code is null || (ownerUserId is { } owner && code.UserId != owner.ToString()))
                throw AdminException.NotFound("That access code does not exist.");

            if (code.RevokedOn is not null)
                throw AdminException.Conflict("That access code is already revoked.");

            code.RevokedOn = _clock.GetUtcNow();
            code.RevokedByUserId = actorUserId.ToString();
            code.RevocationReason = why;

            if (!await codes.TryReplaceAsync(code, cancellationToken))
                continue;

            await audit.LogAsync(new AuditEntry
            {
                EventType = AuditEventTypes.AccessCodeRevoked,
                UserId = Guid.TryParse(code.UserId, out Guid userId) ? userId : null,
                ActorUserId = actorUserId,
                Data = new Dictionary<string, string> { ["CodeId"] = id, ["Reason"] = why ?? string.Empty }
            }, cancellationToken);

            return;
        }

        throw AdminException.Conflict("The access code changed while it was being revoked. Try again.");
    }

    /// <summary>
    /// Checks a typed code and, when it is good and <paramref name="canSignIn"/> accepts its account, counts the sign-in. The use is
    /// counted before the caller signs the person in, so a code limited to one sign-in can never be used twice at the same moment.
    /// </summary>
    public async Task<AccessCodeRedemption> RedeemAsync(string? typed, string? from, Func<Guid, CancellationToken, Task<bool>> canSignIn, CancellationToken cancellationToken = default)
    {
        string value = Normalize(typed);

        if (value.Length != IdLength + SecretLength)
            return new(null, AccessCodeRedemptionFailures.Malformed);

        byte[] hash = Encoding.UTF8.GetBytes(CloudLoginTokenOptions.HashSecret(value));

        for (int attempt = 0; attempt < 3; attempt++)
        {
            AccessCodeDocument? code = await codes.GetAsync(value[..IdLength], cancellationToken);

            if (code is null || !CryptographicOperations.FixedTimeEquals(hash, Encoding.UTF8.GetBytes(code.SecretHash)) || !Guid.TryParse(code.UserId, out Guid userId))
                return new(null, AccessCodeRedemptionFailures.Unknown);

            DateTimeOffset now = _clock.GetUtcNow();

            switch (StatusOf(code, now))
            {
                case AccessCodeStatuses.Revoked:
                    return new(null, AccessCodeRedemptionFailures.Revoked);
                case AccessCodeStatuses.Expired:
                    return new(null, AccessCodeRedemptionFailures.Expired);
                case AccessCodeStatuses.UsedUp:
                    return new(null, AccessCodeRedemptionFailures.UsedUp);
            }

            if (!await canSignIn(userId, cancellationToken))
                return new(null, AccessCodeRedemptionFailures.AccountRefused);

            code.UseCount++;
            code.LastUsedOn = now;
            code.LastUsedFrom = from;

            if (!await codes.TryReplaceAsync(code, cancellationToken))
                continue;

            await audit.LogAsync(new AuditEntry
            {
                EventType = AuditEventTypes.AccessCodeUsed,
                UserId = userId,
                IpAddress = from,
                Data = new Dictionary<string, string> { ["CodeId"] = code.Id, ["UseCount"] = code.UseCount.ToString() }
            }, cancellationToken);

            return new(code, null);
        }

        return new(null, AccessCodeRedemptionFailures.UsedUp);
    }

    public static AccessCodeStatuses StatusOf(AccessCodeDocument code, DateTimeOffset now) =>
        code.RevokedOn is not null ? AccessCodeStatuses.Revoked
        : code.IsUsedUp ? AccessCodeStatuses.UsedUp
        : code.ExpiresOn is { } expires && expires <= now ? AccessCodeStatuses.Expired
        : AccessCodeStatuses.Active;

    /// <summary>Groups a code in fours with hyphens, as people read and type it.</summary>
    public static string Format(string value) => string.Join('-', value.Chunk(GroupLength).Select(group => new string(group)));

    /// <summary>Upper case, separators dropped, and the letters people confuse with digits read as those digits.</summary>
    public static string Normalize(string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed))
            return string.Empty;

        StringBuilder value = new(typed.Length);

        foreach (char character in typed.ToUpperInvariant())
        {
            char mapped = character switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                _ => character
            };

            if (Alphabet.Contains(mapped))
                value.Append(mapped);
            else if (char.IsLetterOrDigit(mapped))
                return string.Empty;
        }

        return value.ToString();
    }

    private static string Random(int length)
    {
        Span<char> value = stackalloc char[length];

        for (int index = 0; index < length; index++)
            value[index] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];

        return new string(value);
    }
}

public static class AccessCodeContracts
{
    public static CloudLoginAccessCode ToContract(this AccessCodeView view) => new()
    {
        Id = view.Reference,
        Description = view.Document.Description,
        Status = view.Status.ToString(),
        CreatedOn = view.Document.CreatedOn,
        CreatedByAdministrator = view.Document.CreatedByAdministrator,
        ExpiresOn = view.Document.ExpiresOn,
        MaximumUses = view.Document.MaximumUses,
        UseCount = view.Document.UseCount,
        LastUsedOn = view.Document.LastUsedOn,
        RevokedOn = view.Document.RevokedOn
    };
}
