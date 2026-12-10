# CloudLogin workspaces

CloudLogin owns account identity infrastructure: users, authentication, profiles, security, and workspaces (members, owners, roles, permissions, invitations). Nothing commercial lives here.

## Workspace registry

`ICloudLoginWorkspaceRegistry` creates and manages workspaces, memberships, invitations, quotas, and deletion. `CloudWorkspace` carries the workspace profile (name, legal name, website, tax id, billing-contact information) — profile data an application may display or sync, not commercial state.

## Workspace owners

A workspace can have several owners. Ownership is recorded on the membership: `CloudWorkspaceMember.IsOwner` together with the `Owner` role. Because applications read members live from CloudLogin, every application sees the same owners as soon as they change.

Rules, enforced by the registry for every caller (account page, account API, and service channel):

- Any **active** owner can make another member an owner. Only an **active** member can become one; an invited or suspended member cannot.
- An owner can remove their own ownership, remove another owner's, or leave the workspace only while at least one **other active owner** remains. Invited owners don't count. The last active owner can never be removed, demoted, or leave.
- Removing ownership keeps the person as an active member with the `Admin` role.
- Admins and members can't grant or remove ownership. Admins can still remove members who aren't owners; anyone can leave (subject to the last-owner rule).
- A new owner counts against their own ownership allowance (`MaxOwnedPerUser`). `CloudWorkspaceQuota.Owned` counts every workspace the user is an active owner of, not only the ones they created.

Registry methods: `AddOwnerAsync(workspaceId, userId, callerUserId)`, `RemoveOwnerAsync(workspaceId, userId, callerUserId)` and `RemoveMemberAsync(workspaceId, userId, callerUserId)` (leave when `userId == callerUserId`). Refusals throw `UnauthorizedAccessException` (caller not allowed), `CloudWorkspaceOwnershipException` (`LastActiveOwner`, `NotActiveMember`, `NotMember`), or `CloudWorkspaceLimitReachedException`. Changes publish `Workspace.OwnerAdded`, `Workspace.OwnerRemoved`, and `Workspace.MemberRemoved` with `{ WorkspaceId, UserId, ChangedByUserId }`.

The workspace record (`CloudWorkspace`, the Workspaces container) has no owner field. Owners are the rows of the workspace's members (WorkspaceAccess container, one `member|{userId}` row per person) whose `IsOwner` is true: active memberships carrying the `Owner` role. To list a workspace's owners call `GetMembersAsync` (service channel: `GET Service/Workspaces/{id}/Members`) and filter on `isOwner`; for the signed-in user's own memberships across workspaces use `GetMyWorkspaceMemberships()` (`GET Account/Workspaces/Memberships`). Creating a workspace through the service channel still takes `OwnerUserId` in the request body: it names the first owner and becomes that person's membership, not a field on the workspace.

### Endpoints

Signed-in account API (cookie or bearer, the caller is the signed-in user):

| Method | Route | Body | Result |
| --- | --- | --- | --- |
| `POST` | `CloudLogin/Account/Workspaces/{id}/Owners` | `{ "UserId": "…" }` | `200` member, `403`, `404`, `409` with a `detail` the UI can show |
| `DELETE` | `CloudLogin/Account/Workspaces/{id}/Owners/{userId}` | | `200` member (now Admin), `403`, `404`, `409` |
| `DELETE` | `CloudLogin/Account/Workspaces/{id}/Members/{userId}` | | `204`, `403`, `404`, `409` |
| `POST` | `CloudLogin/Account/Workspaces/{id}/Leave` | | `204`, `409` for the last active owner |

`ICloudLogin` exposes the same as `AddWorkspaceOwner`, `RemoveWorkspaceOwner`, `RemoveWorkspaceMember`, and `LeaveWorkspace`; `CloudWorkspaceDetail.CurrentUserId` tells the account UI which row is the signed-in user's.

Service channel (ServiceKey), acting for the backend's own signed-in user, to whom the same rules apply:

| Method | Route | Body / query | Result |
| --- | --- | --- | --- |
| `POST` | `CloudLogin/Service/Workspaces/{id}/Owners` | `{ "UserId": "…", "CallerUserId": "…" }` | `200` member, `400`, `403`, `404`, `409` |
| `DELETE` | `CloudLogin/Service/Workspaces/{id}/Owners/{userId}?callerUserId=…` | | `200` member (now Admin), `400`, `403`, `404`, `409` |
| `GET` | `CloudLogin/Service/Workspaces/{id}/Members` | | members; `IsOwner` is true exactly for active owners |

The account page's members list offers "Make owner" and "Remove as owner" to owners, "Remove" to owners and admins, and "Leave" on the signed-in user's own row, each with a confirmation. An action the last-owner rule would refuse is shown disabled with the reason.

## Commercial boundary

Subscriptions, orders, and payments do not live in CloudLogin:

- Each application/division owns its subscriptions in full (plan, tokens, renewal, status, limits).
- Angry Monkey (the group system) owns centralized orders and payment history across all divisions.
- Angry Monkey Pay handles payment checkout; CloudPayments owns provider communication and transaction execution.

CloudLogin contributes only identity: applications record `CloudUserId`/`CloudWorkspaceId` on their own commercial records and authenticate people through CloudLogin.

## Archiving and deletion

Workspaces are archived, not deleted. Something paid for ahead (a domain renewed for two years, say) can outlive a workspace's day-to-day use, so deletion opens only after a workspace has stayed archived for `CloudWorkspaceArchivePolicy.YearsBeforeDeletion` (2) years.

- `ArchiveAsync(workspaceId, callerUserId)` and `UnarchiveAsync(workspaceId, callerUserId)`: active owners only. They set or clear `CloudWorkspace.ArchivedOn` and `ArchivedByUserId`, and publish `Workspace.Archived` / `Workspace.Unarchived` with `{ WorkspaceId, ArchivedOn, ChangedByUserId }`. Archiving an archived workspace changes nothing; restoring and archiving again restarts the wait.
- An archived workspace stays readable, keeps its members, still appears in every list (the service channel included), and still counts against its owners' allowance. Applications decide how to show it.
- `GetDeletionReportAsync` reports `Blockers` (`NotArchived`, `ArchivedTooRecently`), `Reasons` (for example "Archive the workspace first…" or "This workspace can be deleted after March 1, 2028…"), `ArchivedOn`, and `DeletableOn`.
- `DeleteAsync` (and `DELETE CloudLogin/Account/Workspaces/{id}`, `DELETE api/v3/workspaces/{id}`) throws `CloudWorkspaceDeletionBlockedException` (HTTP 409 with the reason) until the report allows it; then it removes the workspace with its memberships and invitations and publishes `Workspace.Deleted`.

Endpoints:

| Method | Route | Result |
| --- | --- | --- |
| `POST` | `CloudLogin/Account/Workspaces/{id}/Archive` | `200` workspace, `403` unless an active owner |
| `POST` | `CloudLogin/Account/Workspaces/{id}/Unarchive` | `200` workspace, `403` unless an active owner |
| `GET` | `CloudLogin/Service/Workspaces`, `CloudLogin/Service/Workspaces/{id}` | workspaces including `archivedOn` and `archivedByUserId` (null while active) |
| `GET` | `CloudLogin/Service/Workspaces/{id}/DeletionReport` | `blockers`, `reasons`, `archivedOn`, `deletableOn`, `canDelete`, `otherMemberCount` (every member here) |

The account page shows owners **Archive** on an active workspace, and **Restore** plus the date deletion opens on an archived one. **Delete** appears only once the workspace is eligible.
