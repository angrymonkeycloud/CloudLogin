# MCP server: connecting AI apps to a CloudLogin account

`AngryMonkey.CloudLogin.Mcp` lets an AI app connect to a person's CloudLogin account: Claude, ChatGPT, Cursor, VS Code, or any MCP client that signs in with OAuth. The person allows the app on the site's own page. From then on the app acts **as that person**, with exactly their permissions.

Each tool calls the same `ICloudLogin` method the account page calls, with the same signed-in user. The MCP server has no permission rules of its own, so it can never allow more than the account page does.

## Switching it on

On a CloudLogin site (one that calls `CloudLoginWeb.InitApp`), add one line before `InitApp`:

```csharp
builder.AddCloudLoginWeb(configuration);
builder.AddCloudLoginMcp(options => options.ServiceName = "Coconut Sharp Login");
await CloudLoginWeb.InitApp(builder);
```

`InitApp` maps everything once authentication is in place. The site then answers on its own address:

| Path | What it is |
| --- | --- |
| `/mcp` | The MCP endpoint (Streamable HTTP, stateless). Called with the app's access token. |
| `/.well-known/oauth-protected-resource`, `/.well-known/oauth-authorization-server` | How an app learns to sign the person in (RFC 9728, RFC 8414). |
| `/oauth/register`, `/oauth/authorize`, `/oauth/token`, `/oauth/revoke` | OAuth 2.1 with PKCE and self-registering apps, from `AngryMonkey.CloudLogin.Connectors`. |
| `/connect-ai` | The consent page. The person, signed in to the site, allows the app to read, or to read and change, or refuses. |

The site's own `/.well-known/openid-configuration` is left alone. Apps find the connector sign-in at `/.well-known/oauth-authorization-server`, which is where they look first.

### Options

The options can be set in code or in the `CloudLoginMcp` configuration section.

| Option | Default | Meaning |
| --- | --- | --- |
| `ServiceName` | `CloudLogin` | The name the person sees on the consent page and in their app. |
| `Path` | `/mcp` | Where the tools are served. |
| `ConsentPath` | `/connect-ai` | The consent page. |
| `PublicUrl` | the request's address | The site's public origin, used in what it tells apps. Set it when the site runs behind a proxy. |
| `DocumentationUrl` | none | A page about connecting, shown to apps. |
| `TableName` | `LoginAiConnections` | The Azure table holding connections, in the site's CloudLogin storage account. A named realm gets its own table, suffixed like `LoginIdentityKeys`. |
| `Tokens` | prefix `cl`, scopes `cloudlogin:read` / `cloudlogin:write` | How tokens are written. Never change this once a site has connections. |
| `Rows` | table storage | Overrides where connections are kept. A site with no Azure storage keeps them in memory until it restarts. |

Only hashes of tokens are stored, never the tokens themselves.

## Connecting an app

Give the app the site's MCP address, for example `https://login.example.com/mcp`. In Claude, that is **Settings → Connectors → Add custom connector**.

1. The app's first call is refused with `401`, and the `WWW-Authenticate` header says where to learn how to sign in.
2. The app registers itself and sends the person to `/oauth/authorize`. That page hands them to `/connect-ai`.
3. If the person isn't signed in to the site, they sign in first and come back to the same request.
4. The page names the app, the account and where the person will be sent back. They choose **Allow reading and changes**, **Allow reading only** or **Don't allow**. They are never offered more than the app asked for.
5. The app trades the code for tokens and calls `/mcp`.

Security rules:
- The form is protected by an antiforgery token.
- The site's cross-site check still applies to `/connect-ai`.
- A request to `/mcp` is decided by its bearer token alone; the browser's sign-in cookie on that request is ignored.
- A locked or deleted account stops its apps at once.
- A connection is ended when the person disconnects the app, or when the app revokes its token.

## Tools

Read tools work on any connection. Change tools need a connection allowed to read and change; otherwise they are refused with `read_only`.

| Tool | Reads or changes | Who may use it |
| --- | --- | --- |
| `get_account` | reads | the person: profile, emails, phones, and this connection's access |
| `update_profile` | changes | the person: first and last name, username, date of birth, country, locale |
| `list_connected_apps`, `disconnect_app` | reads / changes | the person's own AI app connections |
| `list_workspaces` | reads | the workspaces they belong to, their roles in each, and their quota |
| `get_workspace` | reads | any member: details, their own standing, members with roles and owners, and the deletion report for owners |
| `create_workspace` | changes | anyone within their ownership allowance; they become the owner |
| `update_workspace` | changes | owners and admins: name and billing details |
| `invite_to_workspace` | changes | owners and admins. Ownership is never granted by invitation. |
| `add_workspace_owner`, `remove_workspace_owner` | changes | owners only. The last active owner is kept. |
| `remove_workspace_member` | changes | owners and admins. Only owners can remove an owner. |
| `leave_workspace` | changes | any member, except the last active owner |
| `archive_workspace`, `restore_workspace` | changes | owners only |
| `delete_workspace` | changes | owners only, after the workspace has been archived for two years |
| `get_security_overview`, `list_devices`, `get_sign_in_history` | reads | the person |
| `sign_out_device` | changes | the person's own devices |

Refusals come back as tool errors whose text starts with a code:

| Code | Meaning |
| --- | --- |
| `forbidden` | Their role doesn't allow it. |
| `not_found` | No such item, or not one of theirs. |
| `conflict` | The last-owner rule. |
| `limit_reached` | Over their workspace allowance. |
| `not_yet` | Deletion is still blocked. |
| `read_only` | The connection may only read. |
| `invalid` | An argument is malformed. |
| `unavailable` | The feature isn't configured on the site. |

### Deliberately not offered

These stay with the person, in their browser, on the account page:
- password, passkeys and authenticator app
- connected sign-in providers
- profile picture
- deleting the account
- signing out all other devices
- every global-admin function

## Storage

Connections live in one more Azure table, `LoginAiConnections`, next to `LoginIdentityKeys` and `LoginUserWorkspaceIndex` in the site's storage account. It holds:
- the registered apps
- pending requests, which expire after 15 minutes
- codes, which expire after 2 minutes
- connections, which keep only hashes of their access tokens (1 hour) and refresh tokens (180 days)

No Cosmos DB container is added.
