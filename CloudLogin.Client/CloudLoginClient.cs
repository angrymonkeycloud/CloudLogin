using AngryMonkey.Cloud;
using AngryMonkey.CloudLogin.Interfaces;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;


namespace AngryMonkey.CloudLogin;

public class CloudLoginClient : ICloudLogin
{
    public required HttpClient HttpServer { get; init; }
    public string LoginUrl => HttpServer.BaseAddress!.AbsoluteUri;

    private HttpClient? _http;

    /// <summary>The login, reached through <see cref="HttpServer"/>, falling back to its older addresses while it does not have the current ones.</summary>
    private HttpClient Http => _http ??= CloudLoginOlderAddresses.Wrap(HttpServer);

    private CloudLoginAdminClient? _admin;

    /// <summary>The control-plane API. Only meaningful for someone signed in to the authority as an administrator.</summary>
    public CloudLoginAdminClient Admin => _admin ??= new CloudLoginAdminClient(HttpServer);

    private CloudLoginDeviceClient? _devices;

    /// <summary>Approving device sign-ins (a TV, a CLI) as the person signed in to the authority.</summary>
    public CloudLoginDeviceClient Devices => _devices ??= new CloudLoginDeviceClient(HttpServer);

    public string? RedirectUri { get; set; }
    public List<CloudLoginLink>? FooterLinks { get; set; }

    // URL Generation methods for login flows
    /// <summary>
    /// Generates a login URL for web applications
    /// </summary>
    /// <param name="referer">The external website URL that referred to CloudLogin</param>
    /// <param name="isMobileApp">Indicates if this is for a mobile application</param>
    /// <returns>The complete login URL</returns>
    public string GetLoginUrl(string? referer = null, bool isMobileApp = false)
    {
        string baseUrl = LoginUrl.TrimEnd('/');
        referer ??= RedirectUri ?? "/";

        var parameters = new List<string>();

        if (!string.IsNullOrEmpty(referer))
            parameters.Add($"referer={HttpUtility.UrlEncode(referer)}");

        if (isMobileApp)
            parameters.Add("isMobileApp=true");

        string queryString = parameters.Count > 0 ? "?" + string.Join("&", parameters) : "";
        return $"{baseUrl}/{queryString}";
    }

    /// <summary>
    /// Generates a login URL for external provider authentication
    /// </summary>
    /// <param name="providerCode">The provider code (e.g., "google", "microsoft")</param>
    /// <param name="referer">The external website URL that referred to CloudLogin (legacy parameter name)</param>
    /// <param name="isMobileApp">Indicates if this is for a mobile application</param>
    /// <param name="keepMeSignedIn">Whether to maintain persistent session</param>
    /// <param name="finalReferer">The external website URL that referred to CloudLogin</param>
    /// <returns>The complete provider login URL</returns>
    public string GetProviderLoginUrl(string providerCode, string? referer = null, bool isMobileApp = false, bool keepMeSignedIn = false)
    {
        if (string.IsNullOrEmpty(providerCode))
            throw new ArgumentException("Provider code cannot be null or empty", nameof(providerCode));

        string baseUrl = LoginUrl.TrimEnd('/');
        referer ??= RedirectUri ?? "/";

        var parameters = new List<string>();

        if (!string.IsNullOrEmpty(referer))
            parameters.Add($"referer={HttpUtility.UrlEncode(referer)}");

        if (isMobileApp)
            parameters.Add("isMobileApp=true");

        if (keepMeSignedIn)
            parameters.Add("keepMeSignedIn=true");

        string queryString = parameters.Count > 0 ? "?" + string.Join("&", parameters) : "";
        return $"{baseUrl}/cloudlogin/login/{providerCode.ToLowerInvariant()}{queryString}";
    }

    /// <summary>
    /// Generates a custom login URL with additional parameters
    /// </summary>
    /// <param name="referer">The external website URL that referred to CloudLogin (legacy parameter name)</param>
    /// <param name="isMobileApp">Indicates if this is for a mobile application</param>
    /// <param name="keepMeSignedIn">Whether to maintain persistent session</param>
    /// <param name="userHint">Optional user hint (email/phone)</param>
    /// <param name="finalReferer">The external website URL that referred to CloudLogin</param>
    /// <returns>The complete custom login URL</returns>
    public string GetCustomLoginUrl(string? referer = null, bool isMobileApp = false, bool keepMeSignedIn = false, string? userHint = null)
    {
        string baseUrl = LoginUrl.TrimEnd('/');
        referer ??= RedirectUri ?? "/";

        var parameters = new List<string>();

        if (!string.IsNullOrEmpty(referer))
            parameters.Add($"referer={HttpUtility.UrlEncode(referer)}");

        if (isMobileApp)
            parameters.Add("isMobileApp=true");

        if (keepMeSignedIn)
            parameters.Add("keepMeSignedIn=true");

        if (!string.IsNullOrEmpty(userHint))
            parameters.Add($"input={HttpUtility.UrlEncode(userHint)}");

        string queryString = parameters.Count > 0 ? "?" + string.Join("&", parameters) : "";
        return $"{baseUrl}/cloudlogin/login{queryString}";
    }

    public async Task<List<CloudLoginProviderDefinition>> GetProviders()
    {
        HttpResponseMessage response = await Http.GetAsync("api/providers");

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Failed to get providers. Status code: {response.StatusCode}");

        string responseContent = await response.Content.ReadAsStringAsync();

        if (string.IsNullOrEmpty(responseContent))
        {
            // Handle empty response
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<CloudLoginProviderDefinition>>(responseContent, CloudLoginSerialization.Options);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("CloudLogin returned an invalid provider response.", ex);
        }
    }

    public bool UsingDatabase { get; set; } = true;

    private static CloudGeographyClient? _cloudGepgraphy;
    public CloudGeographyClient CloudGeography => _cloudGepgraphy ??= new CloudGeographyClient();

    //Misc
    public CloudLoginInputFormat GetInputFormat(string input)
    {
        if (string.IsNullOrEmpty(input))
            return CloudLoginInputFormat.Other;

        if (IsInputValidEmailAddress(input))
            return CloudLoginInputFormat.EmailAddress;

        if (IsInputValidPhoneNumber(input))
            return CloudLoginInputFormat.PhoneNumber;

        return CloudLoginInputFormat.Other;
    }

    public static bool IsInputValidEmailAddress(string input) => Regex.IsMatch(input, @"\w+([-+.']\w+)*@\w+([-.]\w+)*\.\w+([-.]\w+)*");
    public bool IsInputValidPhoneNumber(string input) => CloudGeography.PhoneNumbers.IsValidPhoneNumber(input);

    //Configuration
    //public static async Task<CloudLoginClient> Build(string loginServerUrl)
    //{
    //    HttpClient httpClient = new() { BaseAddress = new(loginServerUrl) };

    //    return (await httpClient.GetFromJsonAsync<CloudLoginClient>($"CloudLogin/GetClient?serverLoginUrl={HttpUtility.UrlEncode(loginServerUrl)}", CloudLoginSerialization.Options))!;
    //}

    // Was in StandAlone, which is Light Version now.
    public async Task<bool> AutomaticLogin()
    {
        try
        {
            HttpResponseMessage message = await Http.GetAsync("api/session/automatic-sign-in");

            if (message.StatusCode == HttpStatusCode.NoContent)
                return false;

            return await message.Content.ReadFromJsonAsync<bool>(CloudLoginSerialization.Options);
        }
        catch { throw; }
    }

    //Get user(s) information from db
    public async Task<List<CloudUser>?> GetAllUsers()
    {
        try
        {
            HttpResponseMessage message = await Http.GetAsync("api/users");

            if (message.StatusCode == HttpStatusCode.NoContent) return null;

            List<CloudUser>? selectedUser = await message.Content.ReadFromJsonAsync<List<CloudUser>?>(CloudLoginSerialization.Options);

            if (selectedUser == null) return null;

            return selectedUser;
        }
        catch
        {
            throw;
        }

    }

    public async Task<List<CloudUser>> GetTestUsers()
    {
        try
        {
            HttpResponseMessage message = await Http.GetAsync("api/users/test");

            if (message.StatusCode == HttpStatusCode.NoContent) return [];

            List<CloudUser>? users = await message.Content.ReadFromJsonAsync<List<CloudUser>>(CloudLoginSerialization.Options);

            return users ?? [];
        }
        catch
        {
            throw;
        }
    }

    public async Task<CloudUser?> GetUserById(Guid userId)
    {
        try
        {
            HttpResponseMessage message = await Http.GetAsync($"api/users/{userId}");

            if (message.StatusCode == HttpStatusCode.NoContent) return null;

            CloudUser? selectedUser = await message.Content.ReadFromJsonAsync<CloudUser?>(CloudLoginSerialization.Options);

            if (selectedUser == null) return null;

            return selectedUser;
        }
        catch
        {
            throw;
        }
    }
    public async Task<List<CloudUser>?> GetUsersByDisplayName(string displayName)
    {
        try
        {
            HttpResponseMessage message = await Http.GetAsync($"api/users/search?displayName={HttpUtility.UrlEncode(displayName)}");

            if (message.StatusCode == HttpStatusCode.NoContent) return null;

            List<CloudUser>? selectedUsers = await message.Content.ReadFromJsonAsync<List<CloudUser>?>(CloudLoginSerialization.Options);

            if (selectedUsers == null) return null;

            return selectedUsers;
        }
        catch
        {
            throw;
        }

    }
    public async Task<CloudUser?> GetUserByDisplayName(string displayName)
    {
        if (!UsingDatabase)
            return null;

        HttpResponseMessage message = await Http.GetAsync($"api/users/by-display-name?displayName={HttpUtility.UrlEncode(displayName)}");

        if (message.StatusCode == HttpStatusCode.NoContent) return null;

        CloudUser? selectedUser = await message.Content.ReadFromJsonAsync<CloudUser?>(CloudLoginSerialization.Options);

        if (selectedUser == null) return null;

        return selectedUser;
    }
    public async Task<CloudUser?> GetUserByInput(string input)
    {
        if (!UsingDatabase)
            return null;

        try
        {
            HttpResponseMessage message = await Http.GetAsync($"api/users/by-input?input={HttpUtility.UrlEncode(input)}");

            if (message.StatusCode == HttpStatusCode.NoContent) return null;

            CloudUser? selectedUser = await message.Content.ReadFromJsonAsync<CloudUser?>(CloudLoginSerialization.Options);

            if (selectedUser == null) return null;

            return selectedUser;
        }
        catch
        {
            throw;
        }

    }
    public async Task<CloudUser?> GetUserByEmailAddress(string email)
    {
        if (!UsingDatabase)
            return null;

        try
        {
            HttpResponseMessage message = await Http.GetAsync($"api/users/by-email?email={HttpUtility.UrlEncode(email)}");

            if (message.StatusCode == HttpStatusCode.NoContent || message.StatusCode == HttpStatusCode.NotFound || message.StatusCode == HttpStatusCode.InternalServerError) return null;

            CloudUser? selectedUser = await message.Content.ReadFromJsonAsync<CloudUser?>(CloudLoginSerialization.Options);

            if (selectedUser == null) return null;

            return selectedUser;
        }
        catch
        {
            throw;
        }

    }
    public async Task<CloudUser?> GetUserByPhoneNumber(string number)
    {
        if (!UsingDatabase)
            return null;

        try
        {
            HttpResponseMessage message = await Http.GetAsync($"api/users/by-phone?number={HttpUtility.UrlEncode(number)}");

            if (message.StatusCode == HttpStatusCode.NoContent || message.StatusCode == HttpStatusCode.NotFound || message.StatusCode == HttpStatusCode.InternalServerError) return null;

            CloudUser? selectedUser = await message.Content.ReadFromJsonAsync<CloudUser?>(CloudLoginSerialization.Options);

            if (selectedUser == null) return null;

            return selectedUser;
        }
        catch
        {
            throw;
        }

    }

    //Request based functions
    public async Task<CloudUser?> GetUserByRequestId(Guid requestId)
    {
        if (!UsingDatabase)
            return null;

        try
        {
            HttpResponseMessage message = await Http.GetAsync($"api/qr-sign-in/{requestId}");

            if (message.IsSuccessStatusCode)
                return await message.Content.ReadFromJsonAsync<CloudUser?>(CloudLoginSerialization.Options);

            return null;
        }
        catch
        {
            throw;
        }

    }
    public async Task<Guid> CreateLoginRequest(Guid userId, Guid? requestId = null)
    {
        if (!UsingDatabase)
            throw new Exception("Database is not enabled.");

        HttpResponseMessage message = await Http.PostAsync($"api/qr-sign-in/{requestId}/approve?userId={userId}", null);

        if (message.StatusCode == HttpStatusCode.BadRequest)
            throw new Exception("Request creation failed.");

        message.EnsureSuccessStatusCode();
        return await message.Content.ReadFromJsonAsync<Guid>(CloudLoginSerialization.Options);
    }

    //Code functions
    public async Task SendWhatsAppCode(string receiver, string code)
    {
        await Http.PostAsync($"api/codes/whatsapp?receiver={HttpUtility.UrlEncode(receiver)}&code={HttpUtility.UrlEncode(code)}", null);
    }
    public async Task<CloudLoginVerificationChallenge> SendVerificationCode(CloudLoginSendCodeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        MultipartFormDataContent form = new()
        {
            { new StringContent(request.Address), "address" },
            { new StringContent(request.Purpose.ToString()), "purpose" }
        };

        HttpResponseMessage message = await Http.PostAsync("api/sign-in/code/send", form);

        if (!message.IsSuccessStatusCode)
        {
            string reason = (await message.Content.ReadAsStringAsync()).Trim();

            throw new Exception(reason.Length > 0
                ? $"Could not send the verification code ({(int)message.StatusCode}): {reason}"
                : $"Could not send the verification code ({(int)message.StatusCode} {message.ReasonPhrase}).");
        }

        return (await message.Content.ReadFromJsonAsync<CloudLoginVerificationChallenge>(CloudLoginSerialization.Options))!;
    }

    public async Task<CloudLoginVerificationResult> VerifyCode(CloudLoginVerifyCodeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        MultipartFormDataContent form = new()
        {
            { new StringContent(request.ChallengeId), "challengeId" },
            { new StringContent(request.Code), "code" },
            { new StringContent(request.KeepMeSignedIn.ToString()), "keepMeSignedIn" }
        };

        HttpResponseMessage message = await Http.PostAsync("api/sign-in/code/verify", form);

        // A rejected code is an answer, not a transport failure - but a rate limit or an outage has
        // no body to read, and reporting those as "wrong code" would send someone back to their inbox
        // for a code that was never going to be accepted.
        if (!message.IsSuccessStatusCode)
        {
            return message.StatusCode == System.Net.HttpStatusCode.TooManyRequests
                ? CloudLoginVerificationResult.Create(CloudLoginVerificationStatuses.TooManyAttempts)
                : throw new Exception($"Could not verify the code ({(int)message.StatusCode} {message.ReasonPhrase}).");
        }

        return (await message.Content.ReadFromJsonAsync<CloudLoginVerificationResult>(CloudLoginSerialization.Options))!;
    }

    public async Task SendEmailCode(string receiver, string code)
    {
        await Http.PostAsync($"api/codes/email?receiver={HttpUtility.UrlEncode(receiver)}&code={HttpUtility.UrlEncode(code)}", null);
    }

    //User configuration
    public async Task UpdateUser(CloudUser user)
    {
        if (!UsingDatabase)
            return;

        HttpContent content = JsonContent.Create(user);

        await Http.PutAsync("api/users", content);
    }
    public async Task CreateUser(CloudUser user)
    {
        if (!UsingDatabase)
            return;

        HttpContent content = JsonContent.Create(user);

        await Http.PostAsync("api/users", content);
    }
    public async Task<string> UploadProfilePicture(Guid userId, byte[] content, string contentType)
    {
        ByteArrayContent body = new(content);
        body.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);

        HttpResponseMessage message = await Http.PostAsync(
            $"api/users/{userId}/picture?contentType={HttpUtility.UrlEncode(contentType)}", body);

        message.EnsureSuccessStatusCode();

        return await message.Content.ReadAsStringAsync();
    }
    public async Task DeleteUser(Guid userId)
    {
        if (!UsingDatabase)
            return;

        await Http.DeleteAsync($"api/users/{userId}");
    }
    public async Task<CloudUser?> CurrentUser()
    {
        try
        {
            HttpResponseMessage message = await Http.GetAsync("api/users/me");

            // Anything but a user is no user: a 401 (no valid cookie) or a 404 (a cookie that no
            // longer resolves, after a security change elsewhere) answers with a problem document,
            // and deserializing that as a CloudUser produced a "signed-in" account with every field
            // blank - the empty account page people saw after enabling an authenticator.
            if (!message.IsSuccessStatusCode || message.StatusCode == HttpStatusCode.NoContent)
                return null;

            return await message.Content.ReadFromJsonAsync<CloudUser>(CloudLoginSerialization.Options);
        }
        catch
        {
            return null;
        }
    }
    public async Task<bool> IsAuthenticated()
    {
        try
        {
            HttpResponseMessage message = await Http.GetAsync("api/session/signed-in");

            if (message.StatusCode == HttpStatusCode.NoContent)
                return false;

            return await message.Content.ReadFromJsonAsync<bool>(CloudLoginSerialization.Options);
        }
        catch { return false; }
    }
    public async Task AddUserInput(Guid userId, CloudLoginInput Input)
    {
        if (!UsingDatabase)
            return;

        try
        {
            HttpContent content = JsonContent.Create(Input);

            HttpResponseMessage message = await Http.PostAsync($"api/users/{userId}/inputs", content);

            return;
        }
        catch
        {
            throw;
        }
    }

    public string GetPhoneNumber(string input) => CloudGeography.PhoneNumbers.Get(input).Number;

    public bool IsValidPassword(string password)
    {
        // Regular expression to check for at least one letter, one capital letter, and minimum length of 6
        string pattern = @"^(?=.*[a-z])(?=.*[A-Z]).{6,}$";
        return Regex.IsMatch(password, pattern);
    }

    // Model-based methods
    public async Task<bool> PasswordLogin(CloudLoginPasswordLoginRequest request)
    {
        MultipartFormDataContent form = new()
        {
            { new StringContent(request.Email), "email" },
            { new StringContent(request.Password), "password" },
            { new StringContent(request.KeepMeSignedIn.ToString()), "keepMeSignedIn" }
        };

        HttpResponseMessage message = await Http.PostAsync("api/sign-in/password", form);

        if (!message.IsSuccessStatusCode)
        {
            CloudUser? currentUser = await CurrentUser();

            if (currentUser != null && currentUser.Id != Guid.Empty)
                return true;

            return false;
        }

        return true;
    }

    public async Task<bool> AccessCodeLogin(string code, bool keepMeSignedIn = false)
    {
        if (string.IsNullOrWhiteSpace(code))
            return false;

        MultipartFormDataContent form = new()
        {
            { new StringContent(code.Trim()), "code" },
            { new StringContent(keepMeSignedIn.ToString()), "keepMeSignedIn" }
        };

        HttpResponseMessage message = await Http.PostAsync("api/sign-in/access-code", form);
        return message.IsSuccessStatusCode;
    }

    public async Task<bool> TestLogin(Guid userId, bool keepMeSignedIn = false)
    {
        if (userId == Guid.Empty)
            return false;

        MultipartFormDataContent form = new()
        {
            { new StringContent(userId.ToString()), "userId" },
            { new StringContent(keepMeSignedIn.ToString()), "keepMeSignedIn" }
        };

        HttpResponseMessage message = await Http.PostAsync("api/sign-in/test", form);
        return message.IsSuccessStatusCode;
    }

    public async Task<string> CompleteLoginRedirect(string? referer = null, bool isMobileApp = false)
    {
        List<string> parameters = [$"isMobileApp={isMobileApp.ToString().ToLowerInvariant()}"];
        if (!string.IsNullOrWhiteSpace(referer))
            parameters.Add($"referer={HttpUtility.UrlEncode(referer)}");

        HttpResponseMessage message = await Http.GetAsync($"api/sign-in/complete?{string.Join("&", parameters)}");
        message.EnsureSuccessStatusCode();

        string target = (await message.Content.ReadAsStringAsync()).Trim();

        if (string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException("CloudLogin returned an empty redirect target.");

        return target;
    }

    public async Task<CloudUser> PasswordRegistration(CloudLoginPasswordRegistrationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        MultipartFormDataContent form = new()
        {
            { new StringContent(request.Input), "input" },
            { new StringContent(request.InputFormat.ToString()), "inputFormat" },
            { new StringContent(request.Password ?? string.Empty), "password" },
            { new StringContent(request.FirstName), "firstName" },
            { new StringContent(request.LastName), "lastName" }
        };

        HttpResponseMessage message = await Http.PostAsync("api/sign-up/password", form);

        if (!message.IsSuccessStatusCode)
        {
            // The status code is carried too: a rejected registration answers with a reason in the
            // body, but a rate-limited one (429) answers with nothing at all, and a bare "failed"
            // leaves no way to tell the two apart.
            string reason = (await message.Content.ReadAsStringAsync()).Trim();

            // A refusal of what was typed is written for the person, so it is passed on as it is.
            if (message.StatusCode == System.Net.HttpStatusCode.BadRequest && reason.Length > 0)
                throw new ArgumentException(reason.Trim('"'));

            throw new Exception(reason.Length > 0
                ? $"Password registration failed ({(int)message.StatusCode}): {reason}"
                : $"Password registration failed ({(int)message.StatusCode} {message.ReasonPhrase}).");
        }

        return (await message.Content.ReadFromJsonAsync<CloudUser>(CloudLoginSerialization.Options))!;
    }

    public async Task<CloudUser> CodeRegistration(CloudLoginCodeRegistrationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        MultipartFormDataContent form = new()
        {
            { new StringContent(request.Input), "input" },
            { new StringContent(request.InputFormat.ToString()), "inputFormat" },
            { new StringContent(request.FirstName), "firstName" },
            { new StringContent(request.LastName), "lastName" },
            { new StringContent(request.VerificationToken ?? string.Empty), "verificationToken" },
            { new StringContent(request.KeepMeSignedIn.ToString()), "keepMeSignedIn" }
        };

        HttpResponseMessage message = await Http.PostAsync("api/sign-up/code", form);

        if (message.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new Exception("The verification code for this address has expired. Please request a new one.");

        if (!message.IsSuccessStatusCode) throw new Exception("Code registration failed");
        return (await message.Content.ReadFromJsonAsync<CloudUser>(CloudLoginSerialization.Options))!;
    }

    // ── Admin methods ──────────────────────────────────────────────────

    public async Task<int> GetUserCount()
    {
        HttpResponseMessage message = await Http.GetAsync("api/users/count");

        if (!message.IsSuccessStatusCode)
            return 0;

        return await message.Content.ReadFromJsonAsync<int>(CloudLoginSerialization.Options);
    }

    public async Task SetUserLocked(Guid userId, bool locked)
    {
        HttpResponseMessage message = await Http.PostAsync(
            $"api/admin/users/{userId}/locked?locked={locked}", null);

        if (!message.IsSuccessStatusCode)
            throw new Exception($"SetUserLocked failed: {message.StatusCode}");
    }

    public async Task AdminResetPassword(Guid userId, string newPassword)
    {
        HttpContent content = JsonContent.Create(newPassword);
        HttpResponseMessage message = await Http.PostAsync($"api/admin/users/{userId}/password", content);

        if (!message.IsSuccessStatusCode)
            throw new Exception($"AdminResetPassword failed: {await message.Content.ReadAsStringAsync()}");
    }

    public async Task SetGlobalAdmin(Guid userId, bool isAdmin)
    {
        HttpResponseMessage message = await Http.PostAsync($"api/admin/users/{userId}/global-admin?isAdmin={isAdmin}", null);

        if (!message.IsSuccessStatusCode)
            throw new Exception($"SetGlobalAdmin failed: {message.StatusCode}");
    }

    // ── Account registry (workspaces only — commercial records live in the applications) ──────────

    public async Task<List<CloudWorkspace>> GetMyWorkspaces()
    {
        HttpResponseMessage message = await Http.GetAsync("api/workspaces");

        if (!message.IsSuccessStatusCode)
            return [];

        List<CloudWorkspace>? workspaces = await message.Content.ReadFromJsonAsync<List<CloudWorkspace>>(CloudLoginSerialization.Options);

        return workspaces ?? [];
    }

    public async Task<CloudWorkspaceQuota> GetMyWorkspaceQuota()
    {
        HttpResponseMessage message = await Http.GetAsync("api/workspaces/quota");

        // Without a reachable quota the UI shouldn't invent an allowance: report none left rather
        // than offering a create button the server would refuse.
        if (!message.IsSuccessStatusCode)
            return new CloudWorkspaceQuota { Owned = 0, MaxOwned = 0, Total = 0, MaxTotal = 0 };

        return await message.Content.ReadFromJsonAsync<CloudWorkspaceQuota>(CloudLoginSerialization.Options)
            ?? new CloudWorkspaceQuota { Owned = 0, MaxOwned = 0, Total = 0, MaxTotal = 0 };
    }

    public async Task<List<CloudWorkspaceMember>> GetMyWorkspaceMemberships()
    {
        HttpResponseMessage message = await Http.GetAsync("api/workspaces/memberships");

        if (!message.IsSuccessStatusCode)
            return [];

        return await message.Content.ReadFromJsonAsync<List<CloudWorkspaceMember>>(CloudLoginSerialization.Options) ?? [];
    }

    public async Task<CloudWorkspaceDetail?> GetWorkspaceDetail(Guid workspaceId)
    {
        HttpResponseMessage message = await Http.GetAsync($"api/workspaces/{workspaceId}");

        if (!message.IsSuccessStatusCode)
            return null;

        return await message.Content.ReadFromJsonAsync<CloudWorkspaceDetail>(CloudLoginSerialization.Options);
    }

    public async Task<CloudWorkspace> CreateWorkspace(string name)
    {
        HttpContent content = JsonContent.Create(new CloudLoginCreateWorkspaceRequest(name), options: CloudLoginSerialization.Options);
        HttpResponseMessage message = await Http.PostAsync("api/workspaces", content);

        if (!message.IsSuccessStatusCode)
            throw await AccountFailure(message, "We couldn't create that workspace.");

        return (await message.Content.ReadFromJsonAsync<CloudWorkspace>(CloudLoginSerialization.Options))!;
    }

    public async Task<CloudWorkspaceInvitation> InviteToWorkspace(Guid workspaceId, string recipient, IReadOnlyList<string>? roles = null)
    {
        HttpContent content = JsonContent.Create(new CloudLoginInviteToWorkspaceRequest(recipient, roles), options: CloudLoginSerialization.Options);
        HttpResponseMessage message = await Http.PostAsync($"api/workspaces/{workspaceId}/invitations", content);

        if (!message.IsSuccessStatusCode)
            throw await AccountFailure(message, "We couldn't send that invitation.");

        return (await message.Content.ReadFromJsonAsync<CloudWorkspaceInvitation>(CloudLoginSerialization.Options))!;
    }

    public async Task<CloudWorkspace> UpdateWorkspace(CloudWorkspace workspace)
    {
        HttpContent content = JsonContent.Create(workspace, options: CloudLoginSerialization.Options);
        HttpResponseMessage message = await Http.PutAsync($"api/workspaces/{workspace.Id}", content);

        if (!message.IsSuccessStatusCode)
            throw await AccountFailure(message, "We couldn't save those changes.");

        return (await message.Content.ReadFromJsonAsync<CloudWorkspace>(CloudLoginSerialization.Options))!;
    }

    public async Task DeleteWorkspace(Guid workspaceId)
    {
        HttpResponseMessage message = await Http.DeleteAsync($"api/workspaces/{workspaceId}");

        if (!message.IsSuccessStatusCode)
            throw await AccountFailure(message, "We couldn't delete that workspace.");
    }

    public Task<CloudWorkspace> ArchiveWorkspace(Guid workspaceId) => SetArchived(workspaceId, "archive", "We couldn't archive that workspace.");

    public Task<CloudWorkspace> UnarchiveWorkspace(Guid workspaceId) => SetArchived(workspaceId, "unarchive", "We couldn't restore that workspace.");

    private async Task<CloudWorkspace> SetArchived(Guid workspaceId, string action, string fallback)
    {
        HttpResponseMessage message = await Http.PostAsync($"api/workspaces/{workspaceId}/{action}", content: null);

        if (!message.IsSuccessStatusCode)
            throw await AccountFailure(message, fallback);

        return (await message.Content.ReadFromJsonAsync<CloudWorkspace>(CloudLoginSerialization.Options))!;
    }

    public async Task<CloudWorkspaceMember> AddWorkspaceOwner(Guid workspaceId, Guid userId)
    {
        HttpContent content = JsonContent.Create(new CloudLoginWorkspaceOwnerRequest(userId), options: CloudLoginSerialization.Options);
        HttpResponseMessage message = await Http.PostAsync($"api/workspaces/{workspaceId}/owners", content);

        if (!message.IsSuccessStatusCode)
            throw await AccountFailure(message, "We couldn't make that member an owner.");

        return (await message.Content.ReadFromJsonAsync<CloudWorkspaceMember>(CloudLoginSerialization.Options))!;
    }

    public async Task<CloudWorkspaceMember> RemoveWorkspaceOwner(Guid workspaceId, Guid userId)
    {
        HttpResponseMessage message = await Http.DeleteAsync($"api/workspaces/{workspaceId}/owners/{userId}");

        if (!message.IsSuccessStatusCode)
            throw await AccountFailure(message, "We couldn't remove that owner.");

        return (await message.Content.ReadFromJsonAsync<CloudWorkspaceMember>(CloudLoginSerialization.Options))!;
    }

    public async Task RemoveWorkspaceMember(Guid workspaceId, Guid userId)
    {
        HttpResponseMessage message = await Http.DeleteAsync($"api/workspaces/{workspaceId}/members/{userId}");

        if (!message.IsSuccessStatusCode)
            throw await AccountFailure(message, "We couldn't remove that member.");
    }

    public async Task LeaveWorkspace(Guid workspaceId)
    {
        HttpResponseMessage message = await Http.PostAsync($"api/workspaces/{workspaceId}/leave", content: null);

        if (!message.IsSuccessStatusCode)
            throw await AccountFailure(message, "We couldn't take you out of that workspace.");
    }

    /// <summary>
    /// Turns a failed account call into an exception the account UI can show as-is. The account
    /// endpoints answer refusals the user can act on — a reached limit, a subscription that still
    /// blocks deletion — with a ProblemDetails <c>detail</c>, so that sentence is preferred over a
    /// status code. Anything else falls back to <paramref name="fallback"/> and never leaks a
    /// server-side message of unknown shape into the page.
    /// </summary>
    private static async Task<Exception> AccountFailure(HttpResponseMessage message, string fallback)
    {
        try
        {
            if (message.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                using JsonDocument document = JsonDocument.Parse(await message.Content.ReadAsStringAsync());

                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("detail", out JsonElement detail)
                    && detail.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(detail.GetString()))
                    return new InvalidOperationException(detail.GetString());
            }
        }
        catch (JsonException) { }

        return message.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new UnauthorizedAccessException("Sign in again to continue."),
            HttpStatusCode.Forbidden => new UnauthorizedAccessException("You don't have permission to do this."),
            HttpStatusCode.NotFound => new KeyNotFoundException(fallback),
            HttpStatusCode.NotImplemented => new NotSupportedException("This host doesn't support that yet."),
            _ => new InvalidOperationException(fallback)
        };
    }

    public async Task<CloudWorkspace?> GetWorkspaceById(Guid workspaceId)
    {
        // Service-to-service lookup, gated by the ServiceKey scheme — not reachable from the browser client.
        HttpResponseMessage message = await Http.GetAsync($"api/service/workspaces/{workspaceId}");

        if (!message.IsSuccessStatusCode)
            return null;

        return await message.Content.ReadFromJsonAsync<CloudWorkspace?>(CloudLoginSerialization.Options);
    }

    public async Task<List<CloudWorkspace>> GetAllWorkspaces()
    {
        // Service-to-service lookup, gated by the ServiceKey scheme — not reachable from the browser client.
        HttpResponseMessage message = await Http.GetAsync("api/service/workspaces");

        if (!message.IsSuccessStatusCode)
            return [];

        return await message.Content.ReadFromJsonAsync<List<CloudWorkspace>>(CloudLoginSerialization.Options) ?? [];
    }

    public async Task<List<CloudWorkspaceMember>> GetWorkspaceMembers(Guid workspaceId)
    {
        HttpResponseMessage message = await Http.GetAsync($"api/service/workspaces/{workspaceId}/members");

        if (!message.IsSuccessStatusCode)
            return [];

        return await message.Content.ReadFromJsonAsync<List<CloudWorkspaceMember>>(CloudLoginSerialization.Options) ?? [];
    }


    // ── Security ─────────────────────────────────────────────────────────────
    // The server derives the acting user from the session cookie, so none of these
    // calls carries a user id.

    public async Task<CloudLoginSecurityOverview> GetSecurityOverview()
    {
        HttpResponseMessage message = await Http.GetAsync("api/security");

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);

        return await message.Content.ReadFromJsonAsync<CloudLoginSecurityOverview>(CloudLoginSerialization.Options) ?? new CloudLoginSecurityOverview();
    }

    public async Task<List<CloudLoginHistoryEntry>> GetMyLoginHistory()
    {
        HttpResponseMessage message = await Http.GetAsync("api/security/history");

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);

        return await message.Content.ReadFromJsonAsync<List<CloudLoginHistoryEntry>>(CloudLoginSerialization.Options) ?? [];
    }

    public async Task<List<CloudLoginSignedInDevice>> GetMyDevices()
    {
        HttpResponseMessage message = await Http.GetAsync("api/devices");

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);

        return await message.Content.ReadFromJsonAsync<List<CloudLoginSignedInDevice>>(CloudLoginSerialization.Options) ?? [];
    }

    public async Task<bool> SignOutMyDevice(string deviceId)
    {
        HttpResponseMessage message = await Http.DeleteAsync(
            $"api/devices/{Uri.EscapeDataString(deviceId)}");

        return message.IsSuccessStatusCode;
    }

    public async Task<int> SignOutMyOtherDevices()
    {
        HttpResponseMessage message = await Http.DeleteAsync("api/devices");

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);

        return await message.Content.ReadFromJsonAsync<int>(CloudLoginSerialization.Options);
    }

    public async Task<List<CloudLoginAccessCode>> GetMyAccessCodes()
    {
        HttpResponseMessage message = await Http.GetAsync("api/access-codes");

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);

        return await message.Content.ReadFromJsonAsync<List<CloudLoginAccessCode>>(CloudLoginSerialization.Options) ?? [];
    }

    public async Task<CloudLoginIssuedAccessCode> CreateMyAccessCode(CloudLoginAccessCodeRequest request)
    {
        HttpContent content = JsonContent.Create(request, options: CloudLoginSerialization.Options);
        HttpResponseMessage message = await Http.PostAsync("api/access-codes", content);

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);

        return await message.Content.ReadFromJsonAsync<CloudLoginIssuedAccessCode>(CloudLoginSerialization.Options)
            ?? throw new InvalidOperationException("The access code was not returned.");
    }

    public async Task<bool> RevokeMyAccessCode(string codeId)
    {
        HttpResponseMessage message = await Http.DeleteAsync($"api/access-codes/{Uri.EscapeDataString(codeId)}");

        if (message.StatusCode == System.Net.HttpStatusCode.NotFound)
            return false;

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);

        return true;
    }

    public async Task ChangeMyPassword(CloudLoginChangePasswordRequest request)
    {
        HttpContent content = JsonContent.Create(request, options: CloudLoginSerialization.Options);
        HttpResponseMessage message = await Http.PostAsync("api/security/password", content);

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);
    }

    public async Task DisconnectProvider(string providerCode, string input)
    {
        HttpContent content = JsonContent.Create(new { providerCode, input }, options: CloudLoginSerialization.Options);
        HttpResponseMessage message = await Http.PostAsync("api/security/providers/disconnect", content);

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);
    }

    public async Task<CloudLoginAuthenticatorEnrollment> BeginAuthenticatorEnrollment()
    {
        HttpResponseMessage message = await Http.PostAsync("api/security/authenticator/begin", null);

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);

        return (await message.Content.ReadFromJsonAsync<CloudLoginAuthenticatorEnrollment>(CloudLoginSerialization.Options))!;
    }

    public async Task<bool> ConfirmAuthenticatorEnrollment(string code)
    {
        HttpContent content = JsonContent.Create(new { code }, options: CloudLoginSerialization.Options);
        HttpResponseMessage message = await Http.PostAsync("api/security/authenticator/confirm", content);

        // A wrong code answers 200 with false. A failure is something else - a dead session, a
        // rate limit - and must not be reported as "that code isn't right".
        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);

        return await message.Content.ReadFromJsonAsync<bool>(CloudLoginSerialization.Options);
    }

    public async Task DisableAuthenticator()
    {
        HttpResponseMessage message = await Http.PostAsync("api/security/authenticator/disable", null);

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);
    }

    public async Task<string> BeginPasskeyRegistration()
    {
        HttpResponseMessage message = await Http.PostAsync("api/security/passkeys/begin", null);

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);

        return await message.Content.ReadAsStringAsync();
    }

    public async Task<CloudLoginPasskeySummary> CompletePasskeyRegistration(string optionsJson, string attestationJson, string? name)
    {
        HttpContent content = JsonContent.Create(new { optionsJson, attestationJson, name }, options: CloudLoginSerialization.Options);
        HttpResponseMessage message = await Http.PostAsync("api/security/passkeys/complete", content);

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);

        return (await message.Content.ReadFromJsonAsync<CloudLoginPasskeySummary>(CloudLoginSerialization.Options))!;
    }

    public async Task RemovePasskey(string credentialId)
    {
        HttpContent content = JsonContent.Create(new { credentialId }, options: CloudLoginSerialization.Options);
        HttpResponseMessage message = await Http.PostAsync("api/security/passkeys/remove", content);

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);
    }

    public async Task RenamePasskey(string credentialId, string name)
    {
        HttpContent content = JsonContent.Create(new { credentialId, name }, options: CloudLoginSerialization.Options);
        HttpResponseMessage message = await Http.PostAsync("api/security/passkeys/rename", content);

        if (!message.IsSuccessStatusCode)
            throw await ReadFailure(message);
    }

    /// <summary>
    /// Surfaces the server's reason for rejecting a security change, so the account page can
    /// show "Your current password is incorrect" rather than a bare status code.
    /// </summary>
    private static async Task<string> ReadProblem(HttpResponseMessage message)
    {
        string body = await message.Content.ReadAsStringAsync();

        return string.IsNullOrWhiteSpace(body) ? message.ReasonPhrase ?? "Request failed." : body;
    }

    /// <summary>
    /// A failed security call is never "nothing to show". A 401 means the session behind the page
    /// is gone - expired, or signed out from another device - and the account page must send the
    /// person back to sign in; anything else carries a reason worth showing. Answering with an
    /// empty default here is what once let the page keep rendering, blank, over a dead session.
    /// </summary>
    private static async Task<Exception> ReadFailure(HttpResponseMessage message) =>
        message.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? new UnauthorizedAccessException("Your session has ended. Sign in again to continue.")
            : new Exception(await ReadProblem(message));
}
