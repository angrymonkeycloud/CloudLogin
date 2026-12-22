# Access codes

An access code signs one person in to one account without that account's password or provider. Use it to give an app-store
reviewer a working account, to let a team hand out sign-ins without sharing credentials, or to let someone sign in on your behalf
for a while.

## Turning it on

Access codes are off until the host adds them:

```csharp
builder.AddCloudLoginProject("login", configuration =>
{
    configuration.Providers = [ /* Google, Microsoft, ... */ ];
    configuration.AddAccessCodes();
});
```

`AddAccessCodes(label, allowSelfService, allowAdministrators)`:

| Option | Default | Meaning |
|---|---|---|
| `label` | `Access code` | The button on the sign-in page. |
| `allowSelfService` | `true` | People can make codes for their own account from the account page. Administrators always can, from the admin console. |
| `allowAdministrators` | `false` | Whether a code may sign in to an account that administers CloudLogin. Off, so a shared code never hands out the admin console. |

A host configured from settings uses the `CloudLogin:AccessCode` section with the same names (`Label`, `AllowSelfService`,
`AllowAdministrators`).

## What a code is

- 24 characters in six groups, for example `K7QM-3XRD-…`, from an alphabet without the easily confused letters. Typing is forgiving:
  case, spaces and dashes do not matter, and `O`, `I` and `L` are read as `0`, `1` and `1`.
- Shown **once**, when it is made. Only a SHA-256 hash is stored; the first eight characters name the code in lists and audit
  entries without revealing it.
- Tied to **one account**, with a description, an optional expiry and an optional number of sign-ins (1 to 1000).
- An account can hold at most 25 active codes.
- It stops working when it expires, is used up or is revoked. Revoking is immediate.

## Who makes them

| Where | Who | For which account |
|---|---|---|
| Admin console, Users, an account, *Access codes* | Holders of `accesscodes.manage` (Full and User administrators) | Any account that does not administer CloudLogin |
| Account page, Security, *Access codes* | The person signed in | Their own |

Lists are visible with `users.read` in the admin console, and to the owner on their account page.

## Accounts for reviewers and testers

An app-store reviewer or a tester should not need an email account. In the admin console, *Users*, *Create account* makes an account
with a first name and an optional last name, and nothing else: no address, no password and no provider. It signs in only with the
access codes an administrator gives it, so the console opens it with the *Create an access code* form ready.

- Needs `accesscodes.manage`, and access codes turned on for the deployment.
- The account is never an administrator and never a Test Mode account.
- Applications see it like any other account: it has a name, no email claim, and is found by name in user pickers, so an application
  can give it a role.
- To remove one, disable it, or revoke its codes.

## Signing in

The sign-in page shows an *Access code* button. The code works wherever the page does, including the sign-in screen a mobile app
opens. Each sign-in goes through the same checks as any other: a locked, disabled or deleted account is refused, the sign-in profile
applies, and the session is recorded like any other with the method `AccessCode`.

A use is counted before the session starts, with an optimistic concurrency check, so a single-use code used twice at the same moment
signs in only once. A wrong, expired, used-up or revoked code gets the same answer, and the endpoint shares the sign-in rate limit.

## Audit

| Event | When |
|---|---|
| `AccessCode.Created` | A code is made, with who made it, the expiry and the limit |
| `AccessCode.Used` | A code signs someone in |
| `AccessCode.Revoked` | A code is revoked |
| `User.CreatedByAdministrator` | An administrator creates an account for reviewers or testers |
| `Login.Failed` with `Method: AccessCode` | A code was refused, with the reason (`Unknown`, `Expired`, `UsedUp`, `Revoked`, `AccountRefused`, `Malformed`) |

## Addresses

| Method | Address | Purpose |
|---|---|---|
| `POST` | `/api/sign-in/access-code` | Sign in (form fields `code`, `keepMeSignedIn`) |
| `GET` | `/api/access-codes` | The signed-in person's codes |
| `POST` | `/api/access-codes` | Make a code for the signed-in person |
| `DELETE` | `/api/access-codes/{codeId}` | Revoke one of the signed-in person's codes |
| `POST` | `/api/admin/users` | Create an account for a reviewer or tester (`firstName`, `lastName`) |
| `GET` | `/api/admin/users/{userId}/access-codes` | An account's codes |
| `POST` | `/api/admin/users/{userId}/access-codes` | Make a code for an account |
| `POST` | `/api/admin/users/{userId}/access-codes/{codeId}/revoke` | Revoke an account's code |

## Storage

One container, `AccessCodes` (partition `/id`), or the `LoginAccessCodes` table. No time-to-live: a code stays listed after it stops
working, so the account and its administrators can see when and why. An AppHost that references CloudLogin declares the container.
