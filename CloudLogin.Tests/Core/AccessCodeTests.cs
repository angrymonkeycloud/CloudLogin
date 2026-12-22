using AngryMonkey.CloudLogin.Server.Core.Application;
using AngryMonkey.CloudLogin.Server.Core.Domain;

namespace AngryMonkey.CloudLogin.Tests.Core;

/// <summary>Access codes: shown once, kept as a hash, limited by expiry and sign-ins, revocable, and refused for an account that may not sign in.</summary>
public class AccessCodeTests
{
    private readonly ControlPlaneFixture _plane = new();
    private readonly Guid _person = Guid.NewGuid();

    private static Task<bool> Allowed(Guid userId, CancellationToken cancellationToken) => Task.FromResult(true);

    private Task<IssuedAccessCode> CreateAsync(DateTimeOffset? expiresOn = null, int? maximumUses = null, string description = "Store review") =>
        _plane.AccessCodes.CreateAsync(_person, _plane.Admin, true, new AccessCodeRequest(description, expiresOn, maximumUses));

    [Fact]
    public async Task ACode_IsShownOnce_AndOnlyItsHashIsStored()
    {
        IssuedAccessCode issued = await CreateAsync();

        Assert.Matches("^[0-9A-Z]{4}(-[0-9A-Z]{4}){5}$", issued.Value);

        AccessCodeDocument stored = _plane.AccessCodeStore.Documents[issued.Code.Document.Id];
        string serialized = System.Text.Json.JsonSerializer.Serialize(stored);

        Assert.DoesNotContain(AccessCodeService.Normalize(issued.Value), serialized);
        Assert.DoesNotContain(AccessCodeService.Normalize(issued.Value)[8..], serialized);
        Assert.StartsWith(issued.Code.Reference, issued.Value);
        Assert.Equal(_person.ToString(), stored.UserId);
    }

    [Fact]
    public async Task ACode_SignsInItsAccount_AndCountsEachUse()
    {
        IssuedAccessCode issued = await CreateAsync();

        AccessCodeRedemption first = await _plane.AccessCodes.RedeemAsync(issued.Value, "203.0.113.7", Allowed);
        AccessCodeRedemption second = await _plane.AccessCodes.RedeemAsync(issued.Value, "203.0.113.8", Allowed);

        Assert.True(first.Succeeded);
        Assert.True(second.Succeeded);
        Assert.Equal(_person.ToString(), second.Code!.UserId);

        AccessCodeDocument stored = _plane.AccessCodeStore.Documents[issued.Code.Document.Id];
        Assert.Equal(2, stored.UseCount);
        Assert.Equal("203.0.113.8", stored.LastUsedFrom);
        Assert.Equal(2, _plane.Events(AuditEventTypes.AccessCodeUsed).Count());
    }

    [Theory]
    [InlineData(" k7qm 3xrd ")]
    [InlineData("lowercase-and-spaces")]
    public async Task TypingIsForgiving_ButAWrongCodeNeverWorks(string noise)
    {
        IssuedAccessCode issued = await CreateAsync();
        string relaxed = $"  {issued.Value.ToLowerInvariant().Replace('-', ' ').Replace('0', 'o').Replace('1', 'l')}  ";

        Assert.True((await _plane.AccessCodes.RedeemAsync(relaxed, null, Allowed)).Succeeded);

        string normalized = AccessCodeService.Normalize(issued.Value);
        char last = normalized[^1] == 'A' ? 'B' : 'A';
        string wrong = normalized[..^1] + last;

        Assert.Equal(AccessCodeRedemptionFailures.Unknown, (await _plane.AccessCodes.RedeemAsync(wrong, null, Allowed)).Failure);
        Assert.Equal(AccessCodeRedemptionFailures.Malformed, (await _plane.AccessCodes.RedeemAsync(noise, null, Allowed)).Failure);
        Assert.Equal(AccessCodeRedemptionFailures.Malformed, (await _plane.AccessCodes.RedeemAsync(null, null, Allowed)).Failure);
    }

    [Fact]
    public async Task ACodeLimitedToSignIns_StopsAfterTheLast()
    {
        IssuedAccessCode issued = await CreateAsync(maximumUses: 2);

        Assert.True((await _plane.AccessCodes.RedeemAsync(issued.Value, null, Allowed)).Succeeded);
        Assert.True((await _plane.AccessCodes.RedeemAsync(issued.Value, null, Allowed)).Succeeded);
        Assert.Equal(AccessCodeRedemptionFailures.UsedUp, (await _plane.AccessCodes.RedeemAsync(issued.Value, null, Allowed)).Failure);

        AccessCodeView view = Assert.Single(await _plane.AccessCodes.ListForUserAsync(_person));
        Assert.Equal(AccessCodeStatuses.UsedUp, view.Status);
    }

    [Fact]
    public async Task ASingleUseCode_UsedTwiceAtOnce_SignsInOnlyOnce()
    {
        IssuedAccessCode issued = await CreateAsync(maximumUses: 1);

        AccessCodeRedemption[] results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => _plane.AccessCodes.RedeemAsync(issued.Value, null, Allowed))));

        Assert.Single(results, result => result.Succeeded);
        Assert.Equal(1, _plane.AccessCodeStore.Documents[issued.Code.Document.Id].UseCount);
    }

    [Fact]
    public async Task ACodeWithAnExpiry_WorksUntilThen_AndOneWithoutKeepsWorking()
    {
        IssuedAccessCode expiring = await CreateAsync(_plane.Clock.GetUtcNow().AddDays(1), description: "Short lived");
        IssuedAccessCode forever = await CreateAsync(description: "Every release");

        Assert.True((await _plane.AccessCodes.RedeemAsync(expiring.Value, null, Allowed)).Succeeded);

        _plane.Clock.Advance(TimeSpan.FromDays(400));

        Assert.Equal(AccessCodeRedemptionFailures.Expired, (await _plane.AccessCodes.RedeemAsync(expiring.Value, null, Allowed)).Failure);
        Assert.True((await _plane.AccessCodes.RedeemAsync(forever.Value, null, Allowed)).Succeeded);
    }

    [Fact]
    public async Task ARevokedCode_StopsAtOnce()
    {
        IssuedAccessCode issued = await CreateAsync();

        await _plane.AccessCodes.RevokeAsync(_plane.Admin, issued.Code.Reference, null, "Review finished");

        Assert.Equal(AccessCodeRedemptionFailures.Revoked, (await _plane.AccessCodes.RedeemAsync(issued.Value, null, Allowed)).Failure);
        await Assert.ThrowsAsync<AdminException>(() => _plane.AccessCodes.RevokeAsync(_plane.Admin, issued.Code.Reference, null, null));
        Assert.Single(_plane.Events(AuditEventTypes.AccessCodeRevoked));
    }

    [Fact]
    public async Task APerson_CanRevokeOnlyTheirOwnCodes()
    {
        IssuedAccessCode issued = await CreateAsync();
        Guid stranger = Guid.NewGuid();

        AdminException refused = await Assert.ThrowsAsync<AdminException>(() => _plane.AccessCodes.RevokeAsync(stranger, issued.Code.Reference, stranger, null));

        Assert.Equal(AdminErrorKinds.NotFound, refused.Kind);
        Assert.True((await _plane.AccessCodes.RedeemAsync(issued.Value, null, Allowed)).Succeeded);

        await _plane.AccessCodes.RevokeAsync(_person, issued.Code.Reference, _person, null);
        Assert.False((await _plane.AccessCodes.RedeemAsync(issued.Value, null, Allowed)).Succeeded);
    }

    [Fact]
    public async Task AnAccountThatMayNotSignIn_IsRefused_AndTheUseIsNotCounted()
    {
        IssuedAccessCode issued = await CreateAsync(maximumUses: 1);

        AccessCodeRedemption refused = await _plane.AccessCodes.RedeemAsync(issued.Value, null, (_, _) => Task.FromResult(false));

        Assert.Equal(AccessCodeRedemptionFailures.AccountRefused, refused.Failure);
        Assert.Equal(0, _plane.AccessCodeStore.Documents[issued.Code.Document.Id].UseCount);
        Assert.True((await _plane.AccessCodes.RedeemAsync(issued.Value, null, Allowed)).Succeeded);
    }

    [Fact]
    public async Task InvalidRequests_AreRefused()
    {
        await Assert.ThrowsAsync<AdminException>(() => CreateAsync(_plane.Clock.GetUtcNow().AddMinutes(-1)));
        await Assert.ThrowsAsync<AdminException>(() => CreateAsync(maximumUses: 0));
        await Assert.ThrowsAsync<AdminException>(() => CreateAsync(maximumUses: AccessCodeService.MaximumUsesLimit + 1));
        await Assert.ThrowsAsync<AdminException>(() => CreateAsync(description: new string('x', AccessCodeService.DescriptionMaximumLength + 1)));

        Assert.Empty(_plane.AccessCodeStore.Documents);
    }

    [Fact]
    public async Task AnAccount_HasALimitOnActiveCodes_AndRevokingFreesASlot()
    {
        List<IssuedAccessCode> issued = [];

        for (int index = 0; index < AccessCodeService.MaximumActivePerUser; index++)
            issued.Add(await CreateAsync(description: $"Code {index}"));

        AdminException full = await Assert.ThrowsAsync<AdminException>(() => CreateAsync());
        Assert.Equal(AdminErrorKinds.Conflict, full.Kind);

        await _plane.AccessCodes.RevokeAsync(_plane.Admin, issued[0].Code.Reference, null, null);
        Assert.NotNull(await CreateAsync());
    }

    [Fact]
    public async Task TheList_PutsActiveCodesFirst_AndShowsEachStatus()
    {
        IssuedAccessCode revoked = await CreateAsync(description: "Old");
        await _plane.AccessCodes.RevokeAsync(_plane.Admin, revoked.Code.Reference, null, null);
        await CreateAsync(description: "Current");

        IReadOnlyList<AccessCodeView> codes = await _plane.AccessCodes.ListForUserAsync(_person);

        Assert.Equal(["Current", "Old"], codes.Select(view => view.Document.Description));
        Assert.Equal([AccessCodeStatuses.Active, AccessCodeStatuses.Revoked], codes.Select(view => view.Status));
        Assert.Empty(await _plane.AccessCodes.ListForUserAsync(Guid.NewGuid()));
    }
}
