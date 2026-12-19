# Addresses

CloudLogin's addresses are lowercase. Pages sit at the root (`/account`, `/device`, `/qr/{id}`, `/logout`) and the API sits under `/api/` with no version: `/api/sign-in/...`, `/api/users/...`, `/api/workspaces/...`, `/api/security/...`, `/api/devices`, `/api/device-sign-in/...`, `/api/admin/...` and, for backends with a service key, `/api/service/...`. An id that names one thing is part of the path (`/api/users/{userId}`); a search or an option is in the query (`/api/users/by-email?email=`).

## Older addresses

Every older address still answers, with the same request and the same response, until the next major version removes it. A call to one gets two extra headers:

- `Deprecation: true`
- `Link: </api/...>; rel="successor-version"`, the address to call instead, with the same ids and query.

The login also logs a warning, at most once every 10 minutes for each older address, naming the method, the older and the new address, the signed-in account (if any), and the caller's Origin and User-Agent. The query is never logged. When those warnings stop, nothing calls the older addresses any more and they can go.

The login's own pages call the new addresses. An app can be updated before its login, so what apps use keeps working with a login that does not have the new addresses yet:

- `CloudLoginClient` calls the new address first. A login without it answers an empty 404; the client then calls the older address, and once that works it calls the older ones from then on (`CloudLoginOlderAddresses`).
- Links that send the browser to the login cannot fall back, so they keep the older address until every login has the new ones: the sign-out link apps build (`CloudLoginShared.BuildLogoutUrl`, an app's `/auth/logout`), and the provider sign-in link from `GetProviderLoginUrl`.
- The CLI is installed on people's machines and signs in to any login, so it keeps the older addresses too.

Apps that call the login directly with their own `HttpClient` should move to the addresses below once their login has them.

## What stays

These do not move, because identity providers, apps or other systems have them registered:

- `/CloudLogin/Result`, the redirect address registered with Google and Microsoft.
- `/CloudLogin/Authorize`, `/CloudLogin/Authorize/Begin`, `/CloudLogin/Authorize/Logout` and `/CloudLogin/Token/*`, the sign-in protocol between apps and the login.
- `/.well-known/*`.
- `/Request/{key}` (the older QR link; `/qr/{id}` is the page it now uses) and an app's own `/auth/*`, `/api/users/getUser` and `/api/users/isAuthenticated`.

## Older and new addresses

| Method | Older | New |
| --- | --- | --- |
| `GET` | `/Account/AutomaticLogin` | `/api/session/automatic-sign-in` |
| `GET` | `/Account/CurrentUser` | `/api/users/me` |
| `GET` | `/Account/IsAuthenticated` | `/api/session/signed-in` |
| `ANY` | `/Account/Login` | `/api/sign-in` |
| `ANY` | `/Account/LoginResult` | `/api/sign-in/request-result` |
| `ANY` | `/Account/Logout` | `/api/sign-out` |
| `GET` | `/api/v3/activity/{id:guid}/map` | `/api/activity/{id:guid}/map` |
| `GET` | `/api/v3/admin/administrators` | `/api/admin/administrators` |
| `PUT` | `/api/v3/admin/administrators/{userId:guid}/roles` | `/api/admin/administrators/{userId:guid}/roles` |
| `GET` | `/api/v3/admin/applications` | `/api/admin/applications` |
| `GET` | `/api/v3/admin/applications/{clientId}` | `/api/admin/applications/{clientId}` |
| `DELETE` | `/api/v3/admin/applications/{clientId}` | `/api/admin/applications/{clientId}` |
| `POST` | `/api/v3/admin/applications/{clientId}/block` | `/api/admin/applications/{clientId}/block` |
| `GET` | `/api/v3/admin/applications/{clientId}/sessions` | `/api/admin/applications/{clientId}/sessions` |
| `POST` | `/api/v3/admin/applications/{clientId}/sessions/revoke` | `/api/admin/applications/{clientId}/sessions/revoke` |
| `POST` | `/api/v3/admin/applications/{clientId}/unblock` | `/api/admin/applications/{clientId}/unblock` |
| `GET` | `/api/v3/admin/audit` | `/api/admin/audit` |
| `GET` | `/api/v3/admin/dashboard` | `/api/admin/dashboard` |
| `GET` | `/api/v3/admin/keys` | `/api/admin/keys` |
| `POST` | `/api/v3/admin/keys/rotate` | `/api/admin/keys/rotate` |
| `GET` | `/api/v3/admin/me` | `/api/admin/me` |
| `GET` | `/api/v3/admin/providers` | `/api/admin/providers` |
| `GET` | `/api/v3/admin/providers/{code}/users` | `/api/admin/providers/{code}/users` |
| `GET` | `/api/v3/admin/secret-keys` | `/api/admin/secret-keys` |
| `POST` | `/api/v3/admin/secret-keys` | `/api/admin/secret-keys` |
| `POST` | `/api/v3/admin/secret-keys/{keyId}/revoke` | `/api/admin/secret-keys/{keyId}/revoke` |
| `GET` | `/api/v3/admin/secret-keys/expiring` | `/api/admin/secret-keys/expiring` |
| `GET` | `/api/v3/admin/sessions` | `/api/admin/sessions` |
| `POST` | `/api/v3/admin/sessions/{familyId}/revoke` | `/api/admin/sessions/{familyId}/revoke` |
| `GET` | `/api/v3/admin/users` | `/api/admin/users` |
| `GET` | `/api/v3/admin/users/{userId:guid}` | `/api/admin/users/{userId:guid}` |
| `POST` | `/api/v3/admin/users/{userId:guid}/disabled` | `/api/admin/users/{userId:guid}/disabled` |
| `DELETE` | `/api/v3/admin/users/{userId:guid}/passkeys/{credentialId}` | `/api/admin/users/{userId:guid}/passkeys/{credentialId}` |
| `GET` | `/api/v3/admin/users/{userId:guid}/sessions` | `/api/admin/users/{userId:guid}/sessions` |
| `POST` | `/api/v3/admin/users/{userId:guid}/sessions/revoke` | `/api/admin/users/{userId:guid}/sessions/revoke` |
| `POST` | `/api/v3/admin/users/{userId:guid}/sign-out-everywhere` | `/api/admin/users/{userId:guid}/sign-out-everywhere` |
| `POST` | `/api/v3/device/approve` | `/api/device-sign-in/approve` |
| `POST` | `/api/v3/device/authorize` | `/api/device-sign-in/authorize` |
| `POST` | `/api/v3/device/deny` | `/api/device-sign-in/deny` |
| `GET` | `/api/v3/device/pending` | `/api/device-sign-in/pending` |
| `POST` | `/api/v3/device/token` | `/api/device-sign-in/token` |
| `GET` | `/api/v3/devices` | `/api/devices` |
| `DELETE` | `/api/v3/devices` | `/api/devices` |
| `DELETE` | `/api/v3/devices/{deviceId}` | `/api/devices/{deviceId}` |
| `GET` | `/api/v3/service/users/{userId:guid}` | `/api/service/users/{userId}` |
| `GET` | `/api/v3/signin-profile` | `/api/sign-in-profile` |
| `GET` | `/api/v3/users` | `/api/users` |
| `GET` | `/api/v3/users/{userId:guid}` | `/api/users/{userId}` |
| `GET` | `/api/v3/users/{userId:guid}/summary` | `/api/users/{userId:guid}/summary` |
| `POST` | `/api/v3/users/discovery` | `/api/users/discovery` |
| `GET` | `/api/v3/users/me` | `/api/users/me` |
| `PATCH` | `/api/v3/users/me` | `/api/users/me` |
| `GET` | `/api/v3/workspaces` | `/api/workspaces` |
| `POST` | `/api/v3/workspaces` | `/api/workspaces` |
| `PUT` | `/api/v3/workspaces/{workspaceId:guid}` | `/api/workspaces/{workspaceId}` |
| `DELETE` | `/api/v3/workspaces/{workspaceId:guid}` | `/api/workspaces/{workspaceId}` |
| `POST` | `/api/v3/workspaces/{workspaceId:guid}/invitations` | `/api/workspaces/{workspaceId}/invitations` |
| `POST` | `/api/v3/workspaces/{workspaceId:guid}/invitations/{invitationId}/accept` | `/api/workspaces/{workspaceId:guid}/invitations/{invitationId}/accept` |
| `GET` | `/api/v3/workspaces/{workspaceId:guid}/members` | `/api/workspaces/{workspaceId:guid}/members` |
| `DELETE` | `/api/v3/workspaces/{workspaceId:guid}/members/{memberId:guid}` | `/api/workspaces/{workspaceId}/members/{memberId}` |
| `PUT` | `/api/v3/workspaces/{workspaceId:guid}/members/{memberId:guid}/roles` | `/api/workspaces/{workspaceId:guid}/members/{memberId:guid}/roles` |
| `PUT` | `/api/v3/workspaces/{workspaceId:guid}/members/{memberId:guid}/state` | `/api/workspaces/{workspaceId:guid}/members/{memberId:guid}/state` |
| `GET` | `/CloudLogin/Account/Workspaces` | `/api/workspaces` |
| `POST` | `/CloudLogin/Account/Workspaces` | `/api/workspaces` |
| `PUT` | `/CloudLogin/Account/Workspaces/{workspaceId:guid}` | `/api/workspaces/{workspaceId:guid}` |
| `DELETE` | `/CloudLogin/Account/Workspaces/{workspaceId:guid}` | `/api/workspaces/{workspaceId:guid}` |
| `POST` | `/CloudLogin/Account/Workspaces/{workspaceId:guid}/Archive` | `/api/workspaces/{workspaceId:guid}/archive` |
| `GET` | `/CloudLogin/Account/Workspaces/{workspaceId:guid}/Detail` | `/api/workspaces/{workspaceId:guid}` |
| `POST` | `/CloudLogin/Account/Workspaces/{workspaceId:guid}/Invite` | `/api/workspaces/{workspaceId:guid}/invitations` |
| `POST` | `/CloudLogin/Account/Workspaces/{workspaceId:guid}/Leave` | `/api/workspaces/{workspaceId:guid}/leave` |
| `DELETE` | `/CloudLogin/Account/Workspaces/{workspaceId:guid}/Members/{userId:guid}` | `/api/workspaces/{workspaceId:guid}/members/{userId:guid}` |
| `POST` | `/CloudLogin/Account/Workspaces/{workspaceId:guid}/Owners` | `/api/workspaces/{workspaceId:guid}/owners` |
| `DELETE` | `/CloudLogin/Account/Workspaces/{workspaceId:guid}/Owners/{userId:guid}` | `/api/workspaces/{workspaceId:guid}/owners/{userId:guid}` |
| `POST` | `/CloudLogin/Account/Workspaces/{workspaceId:guid}/Unarchive` | `/api/workspaces/{workspaceId:guid}/unarchive` |
| `GET` | `/CloudLogin/Account/Workspaces/Memberships` | `/api/workspaces/memberships` |
| `GET` | `/CloudLogin/Account/Workspaces/Quota` | `/api/workspaces/quota` |
| `GET` | `/CloudLogin/GetCustomLoginUrl` | `/api/sign-in/custom-url` |
| `GET` | `/CloudLogin/GetLoginUrl` | `/api/sign-in/url` |
| `GET` | `/CloudLogin/GetProviderLoginUrl` | `/api/sign-in/provider-url` |
| `GET` | `/CloudLogin/Login/{identity}` | `/api/sign-in/providers/{identity}` |
| `POST` | `/CloudLogin/Login/Code/Send` | `/api/sign-in/code/send` |
| `POST` | `/CloudLogin/Login/Code/Verify` | `/api/sign-in/code/verify` |
| `POST` | `/CloudLogin/Login/CodeRegistration` | `/api/sign-up/code` |
| `GET` | `/CloudLogin/Login/Complete` | `/api/sign-in/complete` |
| `POST` | `/CloudLogin/Login/PasswordRegistration` | `/api/sign-up/password` |
| `POST` | `/CloudLogin/Login/PasswordSignIn` | `/api/sign-in/password` |
| `POST` | `/CloudLogin/Login/TestSignIn` | `/api/sign-in/test` |
| `GET` | `/CloudLogin/Logout` | `/logout` |
| `POST` | `/CloudLogin/Request/CreateRequest` | `/api/qr-sign-in/{requestId:guid}/approve` |
| `GET` | `/CloudLogin/Request/GetUserByRequestId` | `/api/qr-sign-in/{requestId:guid}` |
| `POST` | `/CloudLogin/Security/Authenticator/Begin` | `/api/security/authenticator/begin` |
| `POST` | `/CloudLogin/Security/Authenticator/Confirm` | `/api/security/authenticator/confirm` |
| `POST` | `/CloudLogin/Security/Authenticator/Disable` | `/api/security/authenticator/disable` |
| `GET` | `/CloudLogin/Security/Devices` | `/api/devices` |
| `DELETE` | `/CloudLogin/Security/Devices` | `/api/devices` |
| `DELETE` | `/CloudLogin/Security/Devices/{deviceId}` | `/api/devices/{deviceId}` |
| `POST` | `/CloudLogin/Security/DisconnectProvider` | `/api/security/providers/disconnect` |
| `GET` | `/CloudLogin/Security/LoginHistory` | `/api/security/history` |
| `GET` | `/CloudLogin/Security/Overview` | `/api/security` |
| `POST` | `/CloudLogin/Security/Passkeys/Begin` | `/api/security/passkeys/begin` |
| `POST` | `/CloudLogin/Security/Passkeys/Complete` | `/api/security/passkeys/complete` |
| `POST` | `/CloudLogin/Security/Passkeys/Remove` | `/api/security/passkeys/remove` |
| `POST` | `/CloudLogin/Security/Passkeys/Rename` | `/api/security/passkeys/rename` |
| `POST` | `/CloudLogin/Security/Password` | `/api/security/password` |
| `GET` | `/CloudLogin/Service/Users` | `/api/service/users` |
| `POST` | `/CloudLogin/Service/Users` | `/api/service/users` |
| `GET` | `/CloudLogin/Service/Users/{userId:guid}` | `/api/service/users/{userId:guid}` |
| `PUT` | `/CloudLogin/Service/Users/{userId:guid}` | `/api/service/users/{userId:guid}` |
| `GET` | `/CloudLogin/Service/Users/ByDisplayName` | `/api/service/users/by-display-name` |
| `GET` | `/CloudLogin/Service/Users/ByEmail` | `/api/service/users/by-email` |
| `GET` | `/CloudLogin/Service/Workspaces` | `/api/service/workspaces` |
| `POST` | `/CloudLogin/Service/Workspaces` | `/api/service/workspaces` |
| `GET` | `/CloudLogin/Service/Workspaces/{workspaceId:guid}` | `/api/service/workspaces/{workspaceId:guid}` |
| `PUT` | `/CloudLogin/Service/Workspaces/{workspaceId:guid}` | `/api/service/workspaces/{workspaceId:guid}` |
| `GET` | `/CloudLogin/Service/Workspaces/{workspaceId:guid}/DeletionReport` | `/api/service/workspaces/{workspaceId:guid}/deletion-report` |
| `GET` | `/CloudLogin/Service/Workspaces/{workspaceId:guid}/Members` | `/api/service/workspaces/{workspaceId:guid}/members` |
| `POST` | `/CloudLogin/Service/Workspaces/{workspaceId:guid}/Owners` | `/api/service/workspaces/{workspaceId:guid}/owners` |
| `DELETE` | `/CloudLogin/Service/Workspaces/{workspaceId:guid}/Owners/{userId:guid}` | `/api/service/workspaces/{workspaceId:guid}/owners/{userId:guid}` |
| `GET` | `/CloudLogin/Update` | `/api/sign-in/update` |
| `POST` | `/CloudLogin/User/AddUserInput` | `/api/users/{userId:guid}/inputs` |
| `DELETE` | `/CloudLogin/User/Admin/DeleteUser` | `/api/admin/users/{userId:guid}` |
| `POST` | `/CloudLogin/User/Admin/ResetPassword` | `/api/admin/users/{userId:guid}/password` |
| `POST` | `/CloudLogin/User/Admin/SetGlobalAdmin` | `/api/admin/users/{userId:guid}/global-admin` |
| `POST` | `/CloudLogin/User/Admin/SetLocked` | `/api/admin/users/{userId:guid}/locked` |
| `GET` | `/CloudLogin/User/All` | `/api/users` |
| `POST` | `/CloudLogin/User/Create` | `/api/users` |
| `GET` | `/CloudLogin/User/CurrentUser` | `/api/users/me` |
| `DELETE` | `/CloudLogin/User/Delete` | `/api/users/{userId:guid}` |
| `GET` | `/CloudLogin/User/GetAllUsers` | `/api/users` |
| `GET` | `/CloudLogin/User/GetTestUsers` | `/api/users/test` |
| `GET` | `/CloudLogin/User/GetUserByDisplayName` | `/api/users/by-display-name` |
| `GET` | `/CloudLogin/User/GetUserByEmailAdress` | `/api/users/by-email` |
| `GET` | `/CloudLogin/User/GetUserById` | `/api/users/{id:guid}` |
| `GET` | `/CloudLogin/User/GetUserByInput` | `/api/users/by-input` |
| `GET` | `/CloudLogin/User/GetUserByPhoneNumber` | `/api/users/by-phone` |
| `GET` | `/CloudLogin/User/GetUserCount` | `/api/users/count` |
| `GET` | `/CloudLogin/User/GetUsersByDisplayName` | `/api/users/search` |
| `GET` | `/CloudLogin/User/IsAuthenticated` | `/api/session/signed-in` |
| `POST` | `/CloudLogin/User/SendEmailCode` | `/api/codes/email` |
| `POST` | `/CloudLogin/User/SendWhatsAppCode` | `/api/codes/whatsapp` |
| `POST` | `/CloudLogin/User/Update` | `/api/users` |
| `POST` | `/CloudLogin/User/UploadProfilePicture` | `/api/users/{userId:guid}/picture` |

The tests in `AddressSchemeTests` keep this true: no two actions answer the same new address, every older address names a new one or is listed above as staying, and each named one exists.
