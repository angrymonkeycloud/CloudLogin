using AngryMonkey.CloudLogin.Connectors;
using Xunit;
using ConnectorConnection = AngryMonkey.CloudLogin.Connectors.ConnectionInfo;
using static CloudLogin.Tests.Connectors.ConnectorTestKit;

namespace CloudLogin.Tests.Connectors;

/// <summary>
/// Every rule of a person's connections, whichever way they are kept: who registers, what a person can be asked and answer,
/// when a code or a token is good, how long each lasts, and that ending a connection ends it - also when something else
/// happens to it at the same moment.
/// </summary>
public sealed class ConnectionStoreTests
{
    private readonly ManualClock _clock = new();
    private readonly RacingRows _rows = new();
    private readonly ConnectionStore _store;
    private readonly Guid _person = Guid.NewGuid();

    public ConnectionStoreTests() => _store = new ConnectionStore(_rows, Tokens(), _clock);

    private ConnectionStore StoreAllowing(int connections) => new(_rows, Tokens(connections), _clock);

    // ---------------------------------------------------------------- apps registering

    [Fact]
    public async Task An_app_registers_with_its_own_id_a_clean_name_and_its_addresses_once_each()
    {
        ConnectionClient client = await _store.RegisterAsync("  Claude\n Desktop ", [Callback, $" {Callback} ", "", "http://localhost:4000/cb"]);

        Assert.Matches("^exa_[0-9a-f]{24}$", client.ClientId);
        Assert.Equal("Claude Desktop", client.Name);
        Assert.Equal([Callback, "http://localhost:4000/cb"], client.RedirectUris);
        Assert.Equal(_clock.GetUtcNow(), client.CreatedOn);

        ConnectionClient found = (await _store.FindClientAsync(client.ClientId))!;
        Assert.Equal((client.ClientId, client.Name, client.CreatedOn), (found.ClientId, found.Name, found.CreatedOn));
        Assert.Equal(client.RedirectUris, found.RedirectUris);
    }

    [Fact]
    public async Task Two_apps_registering_are_two_different_apps()
    {
        ConnectionClient first = await _store.RegisterAsync("Claude", [Callback]);
        ConnectionClient second = await _store.RegisterAsync("Claude", [Callback]);

        Assert.NotEqual(first.ClientId, second.ClientId);
    }

    public static TheoryData<string[]> AddressesRefused => new()
    {
        Array.Empty<string>(),
        new[] { "", "  " },
        new[] { "javascript:alert(1)" },
        new[] { Callback, "http://example.com/cb" },
        Enumerable.Range(0, 11).Select(index => $"https://app.test/cb{index}").ToArray()
    };

    [Theory]
    [MemberData(nameof(AddressesRefused))]
    public async Task An_app_registers_one_to_ten_safe_addresses_or_not_at_all(string[] addresses)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.RegisterAsync("App", addresses));
        Assert.Empty(await _rows.ListAsync("client", default));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("exa_")]
    [InlineData("exa_0123456789abcdef01234567")]
    [InlineData("xxa_0123456789abcdef01234567")]
    [InlineData("exa_not-hex/../x")]
    [InlineData("exa_0123456789abcdef01234567890123456789012345678901234567890123456789")]
    public async Task An_id_that_is_not_one_given_out_finds_no_app(string? clientId) => Assert.Null(await _store.FindClientAsync(clientId));

    // ---------------------------------------------------------------- the person is asked

    private Task<ConnectionRequest> AskAsync(string access = ConnectionAccess.Write, string? state = "s1") => _store.BeginAsync(new ConnectionRequest
    {
        ClientId = "exa_0123456789abcdef01234567",
        ClientName = "Claude",
        RedirectUri = Callback,
        State = state,
        CodeChallenge = Pkce().Challenge,
        Access = access
    });

    [Fact]
    public async Task A_request_is_kept_until_it_expires_and_then_let_go()
    {
        ConnectionRequest asked = await AskAsync(ConnectionAccess.Read);

        Assert.Matches("^[0-9a-f]{32}$", asked.Id);
        Assert.Equal(_clock.GetUtcNow() + Tokens().RequestLifetime, asked.ExpiresOn);

        ConnectionRequest found = (await _store.FindRequestAsync(asked.Id))!;
        Assert.Equal(("Claude", Callback, "s1", ConnectionAccess.Read), (found.ClientName, found.RedirectUri, found.State, found.Access));

        _clock.Advance(Tokens().RequestLifetime);

        Assert.Null(await _store.FindRequestAsync(asked.Id));
        Assert.Null(await _rows.GetAsync("request", asked.Id, default));
    }

    [Fact]
    public async Task A_request_for_an_access_that_does_not_exist_is_taken_as_asking_for_the_most()
    {
        ConnectionRequest asked = await AskAsync("admin");

        Assert.Equal(ConnectionAccess.Write, (await _store.FindRequestAsync(asked.Id))!.Access);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-hex")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0")]
    public async Task An_id_that_is_not_a_requests_finds_nothing(string? id) => Assert.Null(await _store.FindRequestAsync(id));

    [Theory]
    [InlineData(ConnectionAccess.Read, ConnectionAccess.Read, ConnectionAccess.Read)]
    [InlineData(ConnectionAccess.Read, ConnectionAccess.Write, ConnectionAccess.Read)]
    [InlineData(ConnectionAccess.Write, ConnectionAccess.Read, ConnectionAccess.Read)]
    [InlineData(ConnectionAccess.Write, ConnectionAccess.Write, ConnectionAccess.Write)]
    [InlineData(ConnectionAccess.Write, "admin", ConnectionAccess.Read)]
    public async Task The_person_grants_at_most_what_the_app_asked_for(string asked, string chosen, string granted)
    {
        (string clientId, string code, string verifier, _) = await ApprovedAsync(_store, _person, asked, chosen);

        ConnectionTokens tokens = (await _store.RedeemAsync(code, clientId, Callback, verifier))!;

        Assert.Equal(granted, tokens.Connection.Access);
    }

    [Fact]
    public async Task Allowing_sends_the_person_back_with_a_code_and_the_apps_state()
    {
        ConnectionRequest asked = await AskAsync(state: "xyz 1");

        ConnectionAnswer answer = (await _store.ApproveAsync(asked.Id, _person, ConnectionAccess.Write))!;

        Assert.StartsWith($"{Callback}?code=exc_{asked.Id}_", answer.RedirectUrl);
        Assert.Equal("xyz 1", QueryValue(answer.RedirectUrl, "state"));
        Assert.Null(await _store.FindRequestAsync(asked.Id));
    }

    [Fact]
    public async Task A_request_is_answered_once()
    {
        ConnectionRequest asked = await AskAsync();

        Assert.NotNull(await _store.ApproveAsync(asked.Id, _person, ConnectionAccess.Write));
        Assert.Null(await _store.ApproveAsync(asked.Id, _person, ConnectionAccess.Write));
        Assert.Null(await _store.DenyAsync(asked.Id));
    }

    [Fact]
    public async Task Nobody_allows_for_no_one_and_nobody_answers_a_request_left_too_long()
    {
        ConnectionRequest asked = await AskAsync();
        Assert.Null(await _store.ApproveAsync(asked.Id, Guid.Empty, ConnectionAccess.Write));

        _clock.Advance(Tokens().RequestLifetime + TimeSpan.FromSeconds(1));
        Assert.Null(await _store.ApproveAsync(asked.Id, _person, ConnectionAccess.Write));
    }

    [Fact]
    public async Task Refusing_sends_the_person_back_saying_so_and_the_request_is_gone()
    {
        ConnectionRequest asked = await AskAsync(state: "s9");

        ConnectionAnswer answer = (await _store.DenyAsync(asked.Id))!;

        Assert.Equal("access_denied", QueryValue(answer.RedirectUrl, "error"));
        Assert.Equal("s9", QueryValue(answer.RedirectUrl, "state"));
        Assert.Null(QueryValue(answer.RedirectUrl, "code"));
        Assert.Null(await _store.ApproveAsync(asked.Id, _person, ConnectionAccess.Write));
        Assert.Null(await _store.DenyAsync(asked.Id));
    }

    // ---------------------------------------------------------------- the code

    [Fact]
    public async Task A_code_becomes_a_connection_for_the_person_with_tokens_of_the_services_kind()
    {
        (string clientId, string code, string verifier, _) = await ApprovedAsync(_store, _person);

        ConnectionTokens tokens = (await _store.RedeemAsync(code, clientId, Callback, verifier))!;

        Assert.StartsWith($"ext_{tokens.Connection.Id}_", tokens.AccessToken);
        Assert.StartsWith($"exr_{tokens.Connection.Id}_", tokens.RefreshToken);
        Assert.Equal((int)Tokens().AccessLifetime.TotalSeconds, tokens.ExpiresInSeconds);
        Assert.Equal((_person, clientId, "Claude", ConnectionAccess.Write), (tokens.Connection.OwnerId, tokens.Connection.ClientId, tokens.Connection.ClientName, tokens.Connection.Access));
        Assert.Equal(tokens.Connection.Id, (await _store.ResolveAsync(tokens.AccessToken))!.Id);
    }

    [Fact]
    public async Task Tokens_are_kept_only_as_hashes()
    {
        ConnectionTokens tokens = await ConnectedAsync(_store, _person);

        ConnectionRow row = (await _rows.GetAsync(_person.ToString("N"), tokens.Connection.Id, default))!;

        Assert.DoesNotContain(row.Values.Values, value => value.Contains(tokens.AccessToken, StringComparison.Ordinal) || value.Contains(tokens.RefreshToken, StringComparison.Ordinal));
        Assert.Equal(ConnectionFormat.Hash(tokens.AccessToken), row.Text("AccessHash"));
    }

    [Fact]
    public async Task A_code_is_good_once()
    {
        (string clientId, string code, string verifier, _) = await ApprovedAsync(_store, _person);

        Assert.NotNull(await _store.RedeemAsync(code, clientId, Callback, verifier));
        Assert.Null(await _store.RedeemAsync(code, clientId, Callback, verifier));
        Assert.Single(await _store.ListAsync(_person));
    }

    [Fact]
    public async Task A_code_is_good_only_for_its_app_its_address_and_the_verifier_that_asked_and_a_wrong_try_spends_it()
    {
        foreach (Func<(string ClientId, string Code, string Verifier), Task<ConnectionTokens?>> wrongTry in new Func<(string ClientId, string Code, string Verifier), Task<ConnectionTokens?>>[]
        {
            given => _store.RedeemAsync(given.Code, "exa_0123456789abcdef01234567", Callback, given.Verifier),
            given => _store.RedeemAsync(given.Code, given.ClientId, "https://evil.example/cb", given.Verifier),
            given => _store.RedeemAsync(given.Code, given.ClientId, Callback, Pkce().Verifier),
            given => _store.RedeemAsync(given.Code, given.ClientId, Callback, null)
        })
        {
            (string clientId, string code, string verifier, _) = await ApprovedAsync(_store, _person);

            Assert.Null(await wrongTry((clientId, code, verifier)));

            // A code presented wrongly could have been stolen: it is spent, and the right try after it fails too.
            Assert.Null(await _store.RedeemAsync(code, clientId, Callback, verifier));
        }

        Assert.Empty(await _store.ListAsync(_person));
    }

    [Fact]
    public async Task A_code_runs_out()
    {
        (string clientId, string code, string verifier, _) = await ApprovedAsync(_store, _person);

        _clock.Advance(Tokens().CodeLifetime);

        Assert.Null(await _store.RedeemAsync(code, clientId, Callback, verifier));
    }

    [Fact]
    public async Task A_guess_at_a_code_never_spends_a_request_still_waiting_or_a_real_code()
    {
        ConnectionRequest waiting = await AskAsync();
        string guess = $"exc_{waiting.Id}_{ConnectionFormat.NewSecret()}";

        Assert.Null(await _store.RedeemAsync(guess, waiting.ClientId, Callback, Pkce().Verifier));
        Assert.NotNull(await _store.FindRequestAsync(waiting.Id));

        (string clientId, string code, string verifier, string requestId) = await ApprovedAsync(_store, _person);
        Assert.Null(await _store.RedeemAsync($"exc_{requestId}_{ConnectionFormat.NewSecret()}", clientId, Callback, verifier));

        Assert.NotNull(await _store.RedeemAsync(code, clientId, Callback, verifier));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("exc_")]
    [InlineData("ext_0123456789abcdef0123456789abcdef_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("exc_0123456789abcdef0123456789abcdef_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task Something_that_is_not_a_code_given_out_is_no_code(string? code) =>
        Assert.Null(await _store.RedeemAsync(code, "exa_0123456789abcdef01234567", Callback, Pkce().Verifier));

    [Fact]
    public async Task A_person_keeps_no_more_connections_than_allowed_and_ended_ones_do_not_count()
    {
        ConnectionStore store = StoreAllowing(1);

        ConnectionTokens first = await ConnectedAsync(store, _person);
        Assert.Null(await ConnectedAsync(store, _person));

        Assert.True(await store.RevokeAsync(_person, first.Connection.Id));
        Assert.NotNull(await ConnectedAsync(store, _person));
    }

    // ---------------------------------------------------------------- using and renewing tokens

    [Fact]
    public async Task Renewing_replaces_both_tokens_and_the_old_ones_stop_working()
    {
        ConnectionTokens first = await ConnectedAsync(_store, _person);

        ConnectionTokens renewed = (await _store.RefreshAsync(first.RefreshToken, first.Connection.ClientId))!;

        Assert.Equal(first.Connection.Id, renewed.Connection.Id);
        Assert.NotEqual(first.AccessToken, renewed.AccessToken);
        Assert.NotEqual(first.RefreshToken, renewed.RefreshToken);
        Assert.Null(await _store.ResolveAsync(first.AccessToken));
        Assert.Null(await _store.RefreshAsync(first.RefreshToken, first.Connection.ClientId));
        Assert.NotNull(await _store.ResolveAsync(renewed.AccessToken));
        Assert.NotNull(await _store.RefreshAsync(renewed.RefreshToken, null));
    }

    [Fact]
    public async Task Only_its_own_app_renews_a_connection()
    {
        ConnectionTokens first = await ConnectedAsync(_store, _person);

        Assert.Null(await _store.RefreshAsync(first.RefreshToken, "exa_ffffffffffffffffffffffff"));
        Assert.NotNull(await _store.RefreshAsync(first.RefreshToken, first.Connection.ClientId));
    }

    [Fact]
    public async Task An_access_token_runs_out_and_the_refresh_token_later_runs_out_too()
    {
        ConnectionTokens first = await ConnectedAsync(_store, _person);

        _clock.Advance(Tokens().AccessLifetime);
        Assert.Null(await _store.ResolveAsync(first.AccessToken));

        ConnectionTokens renewed = (await _store.RefreshAsync(first.RefreshToken, null))!;
        Assert.NotNull(await _store.ResolveAsync(renewed.AccessToken));

        _clock.Advance(Tokens().RefreshLifetime);
        Assert.Null(await _store.RefreshAsync(renewed.RefreshToken, null));
    }

    [Fact]
    public async Task A_token_is_not_taken_for_another_kind_or_with_a_changed_secret()
    {
        ConnectionTokens tokens = await ConnectedAsync(_store, _person);

        Assert.Null(await _store.RefreshAsync(tokens.AccessToken, null));
        Assert.Null(await _store.ResolveAsync(tokens.RefreshToken));
        Assert.Null(await _store.ResolveAsync(tokens.AccessToken[..^1] + (tokens.AccessToken[^1] == 'A' ? 'B' : 'A')));
        Assert.Null(await _store.ResolveAsync($"ext_{tokens.Connection.Id}_{ConnectionFormat.NewSecret()}"));
    }

    [Fact]
    public async Task Use_is_recorded_now_and_then_not_on_every_call()
    {
        ConnectionTokens tokens = await ConnectedAsync(_store, _person);

        Assert.Null((await _store.ListAsync(_person))[0].LastUsedOn);

        Assert.NotNull(await _store.ResolveAsync(tokens.AccessToken));
        DateTimeOffset first = _clock.GetUtcNow();
        Assert.Equal(first, (await _store.ListAsync(_person))[0].LastUsedOn);

        int writes = _rows.Puts;
        _clock.Advance(TimeSpan.FromMinutes(4));
        Assert.NotNull(await _store.ResolveAsync(tokens.AccessToken));
        Assert.Equal(writes, _rows.Puts);
        Assert.Equal(first, (await _store.ListAsync(_person))[0].LastUsedOn);

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.NotNull(await _store.ResolveAsync(tokens.AccessToken));
        Assert.Equal(_clock.GetUtcNow(), (await _store.ListAsync(_person))[0].LastUsedOn);
    }

    // ---------------------------------------------------------------- the person's list, and ending connections

    [Fact]
    public async Task A_person_sees_their_own_connections_newest_first_and_never_anyone_elses()
    {
        ConnectionTokens older = await ConnectedAsync(_store, _person);
        _clock.Advance(TimeSpan.FromMinutes(1));
        ConnectionTokens newer = await ConnectedAsync(_store, _person);
        await ConnectedAsync(_store, Guid.NewGuid());

        IReadOnlyList<ConnectorConnection> listed = await _store.ListAsync(_person);

        Assert.Equal([newer.Connection.Id, older.Connection.Id], listed.Select(connection => connection.Id));
        Assert.All(listed, connection => Assert.Equal(_person, connection.OwnerId));
    }

    [Fact]
    public async Task Ending_a_connection_stops_both_its_tokens_and_it_stays_listed_as_ended()
    {
        ConnectionTokens tokens = await ConnectedAsync(_store, _person);

        Assert.True(await _store.RevokeAsync(_person, tokens.Connection.Id.ToUpperInvariant()));

        Assert.Null(await _store.ResolveAsync(tokens.AccessToken));
        Assert.Null(await _store.RefreshAsync(tokens.RefreshToken, null));

        ConnectorConnection ended = Assert.Single(await _store.ListAsync(_person));
        Assert.True(ended.IsRevoked);
        Assert.Equal(_clock.GetUtcNow(), ended.RevokedOn);

        ConnectionRow row = (await _rows.GetAsync(_person.ToString("N"), tokens.Connection.Id, default))!;
        Assert.Null(row.Text("AccessHash"));
        Assert.Null(row.Text("RefreshHash"));
    }

    [Fact]
    public async Task Ending_twice_keeps_when_it_first_ended()
    {
        ConnectionTokens tokens = await ConnectedAsync(_store, _person);
        Assert.True(await _store.RevokeAsync(_person, tokens.Connection.Id));
        DateTimeOffset ended = _clock.GetUtcNow();

        _clock.Advance(TimeSpan.FromHours(1));

        Assert.True(await _store.RevokeAsync(_person, tokens.Connection.Id));
        Assert.Equal(ended, (await _store.ListAsync(_person))[0].RevokedOn);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-hex")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789")]
    public async Task Nobody_ends_a_connection_that_is_not_theirs_or_by_an_id_that_could_not_be_one(string id)
    {
        ConnectionTokens tokens = await ConnectedAsync(_store, _person);

        Assert.False(await _store.RevokeAsync(Guid.NewGuid(), tokens.Connection.Id));
        Assert.False(await _store.RevokeAsync(_person, id));
        Assert.NotNull(await _store.ResolveAsync(tokens.AccessToken));
    }

    [Fact]
    public async Task An_app_lets_go_of_its_connection_with_either_token()
    {
        ConnectionTokens byAccess = await ConnectedAsync(_store, _person);
        ConnectionTokens byRefresh = await ConnectedAsync(_store, _person);

        Assert.True(await _store.RevokeTokenAsync(byAccess.AccessToken));
        Assert.True(await _store.RevokeTokenAsync(byRefresh.RefreshToken));

        Assert.All(await _store.ListAsync(_person), connection => Assert.True(connection.IsRevoked));
        Assert.Null(await _store.RefreshAsync(byAccess.RefreshToken, null));
        Assert.Null(await _store.ResolveAsync(byRefresh.AccessToken));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("whatever")]
    [InlineData("ext_0123456789abcdef_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task Letting_go_of_something_that_is_not_a_token_ends_nothing(string? token)
    {
        ConnectionTokens tokens = await ConnectedAsync(_store, _person);

        Assert.False(await _store.RevokeTokenAsync(token));
        Assert.NotNull(await _store.ResolveAsync(tokens.AccessToken));
    }

    // ---------------------------------------------------------------- Angry Monkey's own apps

    [Fact]
    public async Task An_angry_monkey_app_keeps_one_connection_for_each_person_however_often_it_connects()
    {
        ConnectionTokens first = (await _store.ConnectSignedInAsync(_person, "ExampleStudio", "Example Studio", ConnectionAccess.Write))!;
        ConnectionTokens again = (await _store.ConnectSignedInAsync(_person, "ExampleStudio", "Example Studio 2", ConnectionAccess.Read))!;

        Assert.Equal(first.Connection.Id, again.Connection.Id);
        Assert.Equal(("Example Studio 2", ConnectionAccess.Read), (again.Connection.ClientName, again.Connection.Access));
        Assert.Null(await _store.ResolveAsync(first.AccessToken));
        Assert.Single(await _store.ListAsync(_person));
    }

    [Fact]
    public async Task An_angry_monkey_app_connects_anew_after_its_connection_was_ended()
    {
        ConnectionTokens first = (await _store.ConnectSignedInAsync(_person, "ExampleStudio", "Example Studio", ConnectionAccess.Write))!;
        Assert.True(await _store.RevokeAsync(_person, first.Connection.Id));

        ConnectionTokens second = (await _store.ConnectSignedInAsync(_person, "ExampleStudio", "Example Studio", ConnectionAccess.Write))!;

        Assert.NotEqual(first.Connection.Id, second.Connection.Id);
        Assert.Equal(2, (await _store.ListAsync(_person)).Count);
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000", "ExampleStudio")]
    [InlineData("8d1b5f0e-7c1f-4d47-9f53-0a6a11b1c2d3", "")]
    [InlineData("8d1b5f0e-7c1f-4d47-9f53-0a6a11b1c2d3", "  ")]
    public async Task An_angry_monkey_app_connects_only_someone_as_something(string owner, string appId) =>
        Assert.Null(await _store.ConnectSignedInAsync(Guid.Parse(owner), appId, "App", ConnectionAccess.Write));

    [Fact]
    public async Task An_angry_monkey_app_counts_towards_the_most_a_person_keeps()
    {
        ConnectionStore store = StoreAllowing(1);
        await ConnectedAsync(store, _person);

        Assert.Null(await store.ConnectSignedInAsync(_person, "ExampleStudio", "Example Studio", ConnectionAccess.Write));
        Assert.Null(await store.ConnectSignedInAsync(_person, new string('a', 81), "App", ConnectionAccess.Write));
    }

    // ---------------------------------------------------------------- two things at once

    [Fact]
    public async Task Ending_a_connection_while_its_app_renews_it_is_never_undone()
    {
        ConnectionTokens tokens = await ConnectedAsync(_store, _person);

        // The renewal has read the connection; just before it writes its new tokens, the person ends it.
        _rows.When = row => row.Key == tokens.Connection.Id;
        _rows.BeforeNextPut = _ => _store.RevokeAsync(_person, tokens.Connection.Id);

        Assert.Null(await _store.RefreshAsync(tokens.RefreshToken, null));

        Assert.True(Assert.Single(await _store.ListAsync(_person)).IsRevoked);
        Assert.Null(await _store.ResolveAsync(tokens.AccessToken));
    }

    [Fact]
    public async Task Recording_use_never_puts_back_a_connection_ended_meanwhile()
    {
        ConnectionTokens tokens = await ConnectedAsync(_store, _person);

        _rows.When = row => row.Key == tokens.Connection.Id;
        _rows.BeforeNextPut = _ => _store.RevokeAsync(_person, tokens.Connection.Id);

        // The call was already under way and is answered; the connection stays ended for every call after it.
        await _store.ResolveAsync(tokens.AccessToken);

        Assert.True(Assert.Single(await _store.ListAsync(_person)).IsRevoked);
        Assert.Null(await _store.ResolveAsync(tokens.AccessToken));
        Assert.Null(await _store.RefreshAsync(tokens.RefreshToken, null));
    }

    [Fact]
    public async Task Recording_use_never_puts_back_tokens_replaced_meanwhile()
    {
        ConnectionTokens tokens = await ConnectedAsync(_store, _person);
        ConnectionTokens? renewed = null;

        _rows.When = row => row.Key == tokens.Connection.Id;
        _rows.BeforeNextPut = async _ => renewed = await _store.RefreshAsync(tokens.RefreshToken, null);

        await _store.ResolveAsync(tokens.AccessToken);

        Assert.NotNull(renewed);
        Assert.NotNull(await _store.ResolveAsync(renewed.AccessToken));
        Assert.NotNull(await _store.RefreshAsync(renewed.RefreshToken, null));
    }

    [Fact]
    public async Task A_refresh_token_used_twice_at_the_same_moment_renews_only_once()
    {
        ConnectionTokens tokens = await ConnectedAsync(_store, _person);
        ConnectionTokens? other = null;

        _rows.When = row => row.Key == tokens.Connection.Id;
        _rows.BeforeNextPut = async _ => other = await _store.RefreshAsync(tokens.RefreshToken, null);

        ConnectionTokens? first = await _store.RefreshAsync(tokens.RefreshToken, null);

        Assert.NotNull(other);
        Assert.Null(first);
        Assert.NotNull(await _store.ResolveAsync(other.AccessToken));
    }

    [Fact]
    public async Task Ending_a_connection_wins_even_when_it_is_renewed_while_being_ended()
    {
        ConnectionTokens tokens = await ConnectedAsync(_store, _person);
        ConnectionTokens? renewed = null;

        _rows.When = row => row.Key == tokens.Connection.Id && row.Values.ContainsKey("RevokedOn");
        _rows.BeforeNextPut = async _ => renewed = await _store.RefreshAsync(tokens.RefreshToken, null);

        Assert.True(await _store.RevokeAsync(_person, tokens.Connection.Id));

        Assert.NotNull(renewed);
        Assert.True(Assert.Single(await _store.ListAsync(_person)).IsRevoked);
        Assert.Null(await _store.ResolveAsync(renewed.AccessToken));
        Assert.Null(await _store.RefreshAsync(renewed.RefreshToken, null));
    }

    [Fact]
    public async Task Allowing_after_the_person_refused_in_another_tab_does_not_bring_the_request_back()
    {
        ConnectionRequest asked = await AskAsync();

        _rows.When = row => row.Key == asked.Id;
        _rows.BeforeNextPut = _ => _store.DenyAsync(asked.Id);

        Assert.Null(await _store.ApproveAsync(asked.Id, _person, ConnectionAccess.Write));
        Assert.Null(await _rows.GetAsync("request", asked.Id, default));
    }

    [Fact]
    public async Task Two_answers_at_the_same_moment_give_out_one_code()
    {
        ConnectionRequest asked = await AskAsync();
        ConnectionAnswer? other = null;

        _rows.When = row => row.Key == asked.Id;
        _rows.BeforeNextPut = async _ => other = await _store.ApproveAsync(asked.Id, Guid.NewGuid(), ConnectionAccess.Write);

        ConnectionAnswer? first = await _store.ApproveAsync(asked.Id, _person, ConnectionAccess.Write);

        Assert.NotNull(other);
        Assert.Null(first);
    }

    [Fact]
    public async Task An_angry_monkey_app_connecting_while_its_connection_is_ended_gets_a_new_one_not_the_ended_one()
    {
        ConnectionTokens first = (await _store.ConnectSignedInAsync(_person, "ExampleStudio", "Example Studio", ConnectionAccess.Write))!;

        _rows.When = row => row.Key == first.Connection.Id && !row.Values.ContainsKey("RevokedOn");
        _rows.BeforeNextPut = _ => _store.RevokeAsync(_person, first.Connection.Id);

        ConnectionTokens second = (await _store.ConnectSignedInAsync(_person, "ExampleStudio", "Example Studio", ConnectionAccess.Write))!;

        Assert.NotEqual(first.Connection.Id, second.Connection.Id);
        Assert.NotNull(await _store.ResolveAsync(second.AccessToken));
        Assert.True((await _store.ListAsync(_person)).Single(connection => connection.Id == first.Connection.Id).IsRevoked);
    }

    [Fact]
    public async Task Many_renewals_and_an_ending_at_once_leave_the_connection_ended()
    {
        ConnectionStore store = new(new InMemoryConnectionRows(), Tokens(), _clock);
        ConnectionTokens tokens = await ConnectedAsync(store, _person);

        Task<ConnectionTokens?>[] renewals = [.. Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.RefreshAsync(tokens.RefreshToken, null)))];
        Task<bool> ending = Task.Run(() => store.RevokeAsync(_person, tokens.Connection.Id));

        ConnectionTokens?[] renewed = await Task.WhenAll(renewals);
        Assert.True(await ending);

        Assert.True(renewed.Count(result => result is not null) <= 1);
        Assert.True(Assert.Single(await store.ListAsync(_person)).IsRevoked);

        foreach (ConnectionTokens result in renewed.OfType<ConnectionTokens>())
            Assert.Null(await store.ResolveAsync(result.AccessToken));
    }

    // ---------------------------------------------------------------- the in-memory rows

    [Fact]
    public async Task A_row_is_written_back_only_as_it_was_read()
    {
        InMemoryConnectionRows rows = new();
        Assert.True(await rows.PutAsync(new ConnectionRow("p", "k", new() { ["A"] = "1" }), default));

        ConnectionRow first = (await rows.GetAsync("p", "k", default))!;
        ConnectionRow second = (await rows.GetAsync("p", "k", default))!;

        first.Values["A"] = "2";
        Assert.True(await rows.PutAsync(first, default));

        second.Values["A"] = "3";
        Assert.False(await rows.PutAsync(second, default));
        Assert.Equal("2", (await rows.GetAsync("p", "k", default))!.Text("A"));

        Assert.True(await rows.RemoveAsync("p", "k", default));
        Assert.False(await rows.PutAsync(first with { Values = new() { ["A"] = "4" } }, default));
        Assert.Null(await rows.GetAsync("p", "k", default));
        Assert.False(await rows.RemoveAsync("p", "k", default));
    }

    [Fact]
    public async Task What_is_read_is_a_copy_changing_it_changes_nothing_kept()
    {
        InMemoryConnectionRows rows = new();
        await rows.PutAsync(new ConnectionRow("p", "k", new() { ["A"] = "1" }), default);

        (await rows.GetAsync("p", "k", default))!.Values["A"] = "changed";
        (await rows.ListAsync("p", default))[0].Values["A"] = "changed";

        Assert.Equal("1", (await rows.GetAsync("p", "k", default))!.Text("A"));
        Assert.Empty(await rows.ListAsync("other", default));
    }
}
