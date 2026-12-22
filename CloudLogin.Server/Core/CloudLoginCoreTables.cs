namespace AngryMonkey.CloudLogin.Server.Core;

/// <summary>
/// The tables holding CloudLogin's records when <see cref="CloudLoginCoreConfiguration.Database"/> is
/// <see cref="CloudLoginDatabases.TableStorage"/>, beside the two identity tables every deployment has.
/// </summary>
/// <remarks>Named and realm-suffixed by the same rules as <see cref="CloudLoginCoreContainers.IdentityKeysTable"/>.</remarks>
public static class CloudLoginCoreTables
{
    public const string Users = "LoginUsers";
    public const string Credentials = "LoginCredentials";
    public const string Workspaces = "LoginWorkspaces";
    public const string WorkspaceAccess = "LoginWorkspaceAccess";
    public const string Sessions = "LoginSessions";
    public const string Requests = "LoginRequests";
    public const string AuditEvents = "LoginAuditEvents";
    public const string Applications = "LoginApplications";
    public const string SecretKeys = "LoginSecretKeys";
    public const string AccessCodes = "LoginAccessCodes";
    public const string SigningKeys = "LoginSigningKeys";

    /// <summary>Finds a record by a value other than its key: a session by its token, a membership by its user.</summary>
    public const string Lookups = "LoginLookups";

    public static IReadOnlyList<string> All { get; } =
        [Users, Credentials, Workspaces, WorkspaceAccess, Sessions, Requests, AuditEvents, Applications, SecretKeys, AccessCodes, SigningKeys, Lookups];

    /// <summary>The tables whose rows can expire. Table Storage deletes nothing by itself, so these are cleaned in the background.</summary>
    public static IReadOnlyList<string> Expiring { get; } =
        [Credentials, WorkspaceAccess, Sessions, Requests, AuditEvents, SigningKeys, Lookups];

    /// <summary>The table's name for one realm: unsuffixed for the default realm, as the identity table is.</summary>
    public static string NameFor(string table, string realm) =>
        CloudLoginCoreContainers.IsDefaultRealm(realm) ? table : table + CloudLoginCoreContainers.RealmSuffix(realm);
}
