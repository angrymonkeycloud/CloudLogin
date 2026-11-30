using AngryMonkey.CloudLogin.Connectors;
using Xunit;

namespace CloudLogin.Tests.Connectors;

/// <summary>
/// How tokens, codes and addresses are written and read back. Every check a token passes before it is looked up lives here,
/// so a mistake in one would let a malformed or hostile value through to storage, or send a person somewhere unsafe.
/// </summary>
public sealed class ConnectionFormatTests
{
    // ---------------------------------------------------------------- PKCE (RFC 7636)

    [Fact]
    public void The_rfc_7636_example_verifier_answers_its_challenge()
    {
        // RFC 7636, appendix B.
        Assert.True(ConnectionFormat.AnswersChallenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk", "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXK")]
    [InlineData("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM")]
    public void Anything_but_the_verifier_does_not_answer(string? verifier) =>
        Assert.False(ConnectionFormat.AnswersChallenge(verifier, "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"));

    [Theory]
    [InlineData(42, false)]
    [InlineData(43, true)]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public void A_verifier_is_43_to_128_characters(int length, bool taken)
    {
        string verifier = new('a', length);
        string challenge = ConnectionFormat.Base64Url(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));

        Assert.Equal(taken, ConnectionFormat.AnswersChallenge(verifier, challenge));
    }

    // ---------------------------------------------------------------- hashes

    [Fact]
    public void A_secret_is_kept_as_a_hash_that_matches_only_itself()
    {
        string secret = ConnectionFormat.NewSecret();
        string hash = ConnectionFormat.Hash(secret);

        Assert.NotEqual(secret, hash);
        Assert.True(ConnectionFormat.Matches(secret, hash));
        Assert.False(ConnectionFormat.Matches(secret + "x", hash));
        Assert.False(ConnectionFormat.Matches(ConnectionFormat.NewSecret(), hash));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64 !")]
    [InlineData("AAAA")]
    public void Nothing_matches_a_missing_or_broken_hash(string? hash) => Assert.False(ConnectionFormat.Matches("secret", hash));

    [Fact]
    public void Ids_are_lower_case_hex_and_secrets_are_43_base64url_characters_never_repeated()
    {
        HashSet<string> secrets = [.. Enumerable.Range(0, 200).Select(_ => ConnectionFormat.NewSecret())];

        Assert.Equal(200, secrets.Count);
        Assert.All(secrets, secret => Assert.Matches("^[A-Za-z0-9_-]{43}$", secret));
        Assert.Matches("^[0-9a-f]{16}$", ConnectionFormat.NewId());
        Assert.Matches("^[0-9a-f]{32}$", ConnectionFormat.NewId(16));
    }

    [Fact]
    public void Base64url_has_no_padding_and_no_characters_a_url_would_change()
    {
        string written = ConnectionFormat.Base64Url([0xfb, 0xff, 0xfe, 0x00]);

        Assert.DoesNotContain('=', written);
        Assert.DoesNotContain('+', written);
        Assert.DoesNotContain('/', written);
        Assert.Equal("-__-AA", written);
    }

    // ---------------------------------------------------------------- reading a token's id

    [Fact]
    public void The_id_is_read_from_a_token_of_the_right_kind()
    {
        string token = $"ext_0123456789abcdef_{ConnectionFormat.NewSecret()}";

        Assert.Equal("0123456789abcdef", ConnectionFormat.IdOf(token, "ext_"));
        Assert.Null(ConnectionFormat.IdOf(token, "exr_"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ext_")]
    [InlineData("ext_0123456789abcdef")]
    [InlineData("ext_0123456789abcdef_short")]
    [InlineData("ext_0123456_aaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("ext_0123456789abcdeg_aaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("ext_../../etc/passwd_aaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("EXT_0123456789abcdef_aaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("Bearer ext_0123456789abcdef_aaaaaaaaaaaaaaaaaaaaaa")]
    public void Anything_without_the_shape_of_a_token_has_no_id(string? presented) => Assert.Null(ConnectionFormat.IdOf(presented, "ext_"));

    [Fact]
    public void A_token_longer_than_any_this_service_writes_has_no_id() =>
        Assert.Null(ConnectionFormat.IdOf($"ext_0123456789abcdef_{new string('a', 200)}", "ext_"));

    // ---------------------------------------------------------------- where a person may be sent back to

    [Theory]
    [InlineData("https://claude.ai/api/mcp/auth_callback", true)]
    [InlineData("https://chatgpt.com/connector_platform_oauth_redirect?x=1", true)]
    [InlineData("http://localhost:33418/callback", true)]
    [InlineData("http://127.0.0.1/callback", true)]
    [InlineData("http://[::1]:8080/callback", true)]
    [InlineData("cursor://anysphere.cursor-retrieval/oauth/callback", true)]
    [InlineData("vscode://vscode.github-authentication/did-authenticate", true)]
    [InlineData("com.example.app:/oauth2redirect", true)]
    [InlineData("http://example.com/callback", false)]
    [InlineData("http://192.168.1.10/callback", false)]
    [InlineData("https://claude.ai/callback#fragment", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("JavaScript:alert(1)", false)]
    [InlineData("data:text/html,<script>alert(1)</script>", false)]
    [InlineData("vbscript:msgbox", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("blob:https://example.com/id", false)]
    [InlineData("about:blank", false)]
    [InlineData("ftp://example.com/x", false)]
    [InlineData("ws://localhost/x", false)]
    [InlineData("wss://example.com/x", false)]
    [InlineData("ab://short-scheme", false)]
    [InlineData("/relative/callback", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void An_app_is_sent_back_only_to_an_address_that_cannot_run_in_the_browser(string? address, bool allowed) =>
        Assert.Equal(allowed, ConnectionFormat.IsRedirect(address));

    [Fact]
    public void An_address_longer_than_400_characters_is_not_taken() =>
        Assert.False(ConnectionFormat.IsRedirect($"https://example.com/{new string('a', 400)}"));

    private static ConnectionClient App(params string[] addresses) => new() { ClientId = "exa_1", Name = "App", RedirectUris = [.. addresses] };

    [Theory]
    [InlineData("https://claude.ai/api/mcp/auth_callback", true)]
    [InlineData("https://claude.ai/api/mcp/auth_callback/", false)]
    [InlineData("https://claude.ai/api/mcp/AUTH_CALLBACK", false)]
    [InlineData("https://claude.ai:8443/api/mcp/auth_callback", false)]
    [InlineData("https://claude.ai/api/mcp/auth_callback?extra=1", false)]
    [InlineData("https://evil.example/api/mcp/auth_callback", false)]
    public void A_web_address_must_be_exactly_the_one_registered(string asked, bool registered) =>
        Assert.Equal(registered, ConnectionFormat.IsRegistered(App("https://claude.ai/api/mcp/auth_callback"), asked));

    [Theory]
    [InlineData("http://127.0.0.1:61234/callback", true)]
    [InlineData("http://127.0.0.1/callback", true)]
    [InlineData("http://localhost:5000/callback", true)]
    [InlineData("http://127.0.0.1:61234/other", false)]
    [InlineData("https://127.0.0.1:61234/callback", false)]
    public void An_app_on_this_machine_may_pick_its_port_each_time(string asked, bool registered) =>
        Assert.Equal(registered, ConnectionFormat.IsRegistered(App("http://127.0.0.1:3000/callback"), asked));

    [Fact]
    public void An_address_that_is_not_allowed_is_never_registered_even_when_listed() =>
        Assert.False(ConnectionFormat.IsRegistered(App("javascript:alert(1)"), "javascript:alert(1)"));

    // ---------------------------------------------------------------- the address sent back to

    [Fact]
    public void Values_are_added_to_the_query_escaped_and_missing_ones_left_out()
    {
        Assert.Equal("https://a.test/cb?code=x%2By&state=a%20b", ConnectionFormat.WithQuery("https://a.test/cb", ("code", "x+y"), ("none", null), ("state", "a b")));
        Assert.Equal("https://a.test/cb?app=1&code=c", ConnectionFormat.WithQuery("https://a.test/cb?app=1", ("code", "c")));
        Assert.Equal("https://a.test/cb", ConnectionFormat.WithQuery("https://a.test/cb", ("state", null)));
    }

    // ---------------------------------------------------------------- an app's name

    [Theory]
    [InlineData(null, "An app")]
    [InlineData("", "An app")]
    [InlineData("   \t ", "An app")]
    [InlineData("Claude", "Claude")]
    [InlineData("  Claude\r\n  Desktop  ", "Claude Desktop")]
    [InlineData("Claude\u0000Code", "Claude Code")]
    [InlineData("Cla‮ude", "Cla ude")]
    [InlineData("Cl​au‍de", "Cl au de")]
    [InlineData("⁦Claude⁩", "Claude")]
    public void A_name_is_cleaned_to_one_readable_line(string? given, string shown) => Assert.Equal(shown, ConnectionFormat.CleanName(given));

    [Fact]
    public void A_long_name_is_cut_to_80_characters_never_inside_a_character()
    {
        Assert.Equal(80, ConnectionFormat.CleanName(new string('a', 200)).Length);

        string withEmojiAtTheCut = ConnectionFormat.CleanName(new string('a', 79) + "\U0001F600" + "tail");
        Assert.Equal(new string('a', 79), withEmojiAtTheCut);
        Assert.False(char.IsHighSurrogate(withEmojiAtTheCut[^1]));
    }

    // ---------------------------------------------------------------- scopes

    [Theory]
    [InlineData(null, ConnectionAccess.Write)]
    [InlineData("", ConnectionAccess.Write)]
    [InlineData("things:write", ConnectionAccess.Write)]
    [InlineData("things:read things:write", ConnectionAccess.Write)]
    [InlineData("things:write things:read", ConnectionAccess.Write)]
    [InlineData("things:read", ConnectionAccess.Read)]
    [InlineData("  things:read  ", ConnectionAccess.Read)]
    [InlineData("things:read openid", ConnectionAccess.Read)]
    [InlineData("openid profile", ConnectionAccess.Write)]
    [InlineData("THINGS:READ", ConnectionAccess.Write)]
    public void A_scope_is_read_as_the_most_it_asks_for(string? scope, string access) => Assert.Equal(access, ConnectorTestKit.Tokens().AccessOf(scope));

    [Fact]
    public void An_access_is_granted_as_its_scopes_and_tokens_carry_the_services_prefix()
    {
        ConnectorTokens tokens = ConnectorTestKit.Tokens();

        Assert.Equal("things:read", tokens.ScopeOf(ConnectionAccess.Read));
        Assert.Equal("things:read things:write", tokens.ScopeOf(ConnectionAccess.Write));
        Assert.Equal(["things:read", "things:write"], tokens.Scopes);
        Assert.Equal(("ext_", "exr_", "exc_", "exa_"), (tokens.AccessPrefix, tokens.RefreshPrefix, tokens.CodePrefix, tokens.ClientPrefix));
        Assert.True(ConnectionAccess.IsOne(ConnectionAccess.Read) && ConnectionAccess.IsOne(ConnectionAccess.Write) && !ConnectionAccess.IsOne("admin"));
    }

    // ---------------------------------------------------------------- settings a store refuses

    public static TheoryData<ConnectorTokens> Refused => new()
    {
        new ConnectorTokens("e", "a:read", "a:write"),
        new ConnectorTokens("exam", "a:read", "a:write"),
        new ConnectorTokens("Ex", "a:read", "a:write"),
        new ConnectorTokens("e1", "a:read", "a:write"),
        new ConnectorTokens("ex", "a:read", "a:read"),
        new ConnectorTokens("ex", "", "a:write"),
        new ConnectorTokens("ex", "a read", "a:write"),
        new ConnectorTokens("ex", "a:read", "a:write") { AccessLifetime = TimeSpan.Zero },
        new ConnectorTokens("ex", "a:read", "a:write") { CodeLifetime = TimeSpan.FromSeconds(-1) },
        new ConnectorTokens("ex", "a:read", "a:write") { RequestLifetime = TimeSpan.Zero },
        new ConnectorTokens("ex", "a:read", "a:write") { RefreshLifetime = TimeSpan.FromMinutes(1) },
        new ConnectorTokens("ex", "a:read", "a:write") { MaximumPerOwner = 0 }
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_store_refuses_settings_its_tokens_could_not_be_read_back_with(ConnectorTokens tokens) =>
        Assert.Throws<ArgumentException>(() => new ConnectionStore(new InMemoryConnectionRows(), tokens));
}
