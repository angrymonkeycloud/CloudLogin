# CloudLogin device authorization (QR and TV sign-in)

CloudLogin implements QR sign-in with OAuth 2.0 Device Authorization Grant semantics (RFC 8628). A device with constrained input — a TV, a kiosk — asks the authority for a device authorization; the person approves it on their own phone, already signed in or signing in there with the profile's configured methods. QR is a transport mechanism, not an identity provider: nothing about scanning a code authenticates anyone.

## Flow

```
TV                                  Authority                          Phone
POST /api/device-sign-in/authorize  ──►  creates request (hashes only)
◄── device_code, user_code,
    verification_uri,
    (verification_uri_complete),
    expires_in, interval

shows QR of verification_uri        person scans, opens /device,       GET /api/device-sign-in/pending?user_code=...
and displays the user code          signs in, types the user code      ◄── client description + code
                                                                       person compares codes, confirms
POST /api/device-sign-in/token      ──►  pending / slow_down                POST /api/device-sign-in/approve
      (repeat at interval)                                                  { user_code, confirmClient: true }
POST /api/device-sign-in/token      ──►  approved: consumed atomically
◄── { request_id }                       (exactly one winning poll)

completes sign-in with the single-use request id through the standard handoff
```

## Security properties

- **High-entropy codes, hashes at rest.** The `device_code` is 32 random bytes; only SHA-256 hashes of both codes are persisted, and the document id is the device-code hash so polling is a point read.
- **Two ways to sign in a device.** By default the QR encodes only the verification URL, and the person types the short user code the device shows; the approval page then shows the code again beside the device's description. That is the safer way: a person cannot type a code from a device that is not in front of them. A client listed in `LinkClients` also gets `verification_uri_complete`, a link (or QR) with the code in it, for consumer devices such as a TV: opening it skips typing, and the person approves after checking the page shows the same code as the device. Anybody can start a sign-in and send such a link, so the check is the person's own eyes; keep clients that deploy, pay or administer out of `LinkClients`. `/device` uses a code from its link only for a `LinkClients` client (`pending?link=true` finds nothing else). Either way the approval requires an authenticated user, an Approve press and an explicit `confirmClient` acknowledgment of the requesting device's description.
- **States** — `Pending`, `Approved`, `Denied`, `Consumed`, `Expired` — with every transition an ETag-conditional replace: approval and consumption each happen exactly once no matter how many callers race.
- **Polling discipline.** Responses are `no-store` and rate limited. Polls arriving faster than `interval` get `slow_down`; persistent violations (`MaxPollViolations`) deny the request outright.
- **Native expiry.** Requests live in the `LoginRequests` container with a positive `ttl` recomputed from `ExpiresOn` on every write; expired requests answer `expired_token` even before Cosmos removes them.
- **Sign-in profile binding.** The profile resolved when the flow started (for example `tv`) is stored on the request; URL tampering later cannot change it. Approval is then checked against it: the method the approving person signed in with on their phone must be one the profile allows, so a profile that requires a passkey cannot be satisfied by approving from a session that was itself started with a password. The method is read from the approver's own ticket, never from the request.
- The approved poll returns a **single-use login request id** consumed through the same atomic handoff every other sign-in uses.

## Verification page

CloudLogin serves the verification page at `/device`. A person who is not signed in signs in first and comes back to it. They type the code (case and separators do not matter), or arrive from a `LinkClients` device's link with it filled in, check the device's description and the code, and approve or deny. The page calls the endpoints below with the person's own sign-in through `CloudLoginClient.Devices` (`CloudLoginDeviceClient`), which an application hosting its own approval page can use too. `VerificationPath` names where the page is; keep it `/device` unless the host serves its own page at another path.

## Endpoints

| Endpoint | Auth | Purpose |
| --- | --- | --- |
| `POST /api/device-sign-in/authorize?profile=tv&client=...` | anonymous, rate limited | Start; returns RFC 8628 fields |
| `POST /api/device-sign-in/token` | anonymous, rate limited | Poll with `device_code`; RFC errors `authorization_pending`, `slow_down`, `access_denied`, `expired_token` |
| `GET /api/device-sign-in/pending?user_code=...[&link=true]` | authenticated | What the person is about to approve; with `link=true` (a code from the page's link) only a `LinkClients` device is found |
| `POST /api/device-sign-in/approve` | authenticated | Approve; requires `confirmClient` |
| `POST /api/device-sign-in/deny` | authenticated | Deny |

## The older QR sign-in (`/qr/{id}`)

The sign-in page's **QR code** option shows a QR to `/qr/{id}` and, beside it, a code worked out from the request id (`LoginRequestCodes.For`). The phone that opens the link signs in, shows the same code and asks to approve or deny; opening the link never signs the other screen in by itself. The code is a check for the person's eyes, not a secret.

## Configuration

```csharp
options.Core = new CloudLoginCoreConfiguration
{
    DeviceAuthorization = new DeviceAuthorizationConfiguration
    {
        CodeLifetime = TimeSpan.FromMinutes(10),
        PollIntervalSeconds = 5,
        MaxPollViolations = 30,
        UserCodeLength = 8,
        VerificationPath = "/device",
        Clients = { ["tv-app"] = "Living room TV", ["cli"] = "Command line" },
        LinkClients = { "tv-app" } // consumer TV: a link or QR with the code, compared on both screens
    }
};
```

User codes use an unambiguous alphabet (no vowels, no `0/O/1/I`) and display as `XXXX-XXXX`; entry is case- and separator-insensitive.

## Related pages

- [docs/signin-profiles.md](signin-profiles.md)
- [docs/architecture-core.md](architecture-core.md)
