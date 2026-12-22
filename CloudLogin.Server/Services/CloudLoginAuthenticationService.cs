// CloudLoginServer/Services/CloudLoginAuthenticationService.cs
using AngryMonkey.Cloud;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;

namespace AngryMonkey.CloudLogin.Server;

public class CloudLoginAuthenticationService(IServiceProvider serviceProvider)
{
    private readonly IServiceProvider _serviceProvider = serviceProvider;

    public async Task<ClaimsPrincipal> HandleSignIn(
        ClaimsPrincipal principal,
        HttpContext context,
        string? boundProfile = null,
        string? profileClient = null)
    {
        if (principal.FindFirst(ClaimTypes.Hash)?.Value?.Equals("CloudLogin") ?? false)
            return await AttachBrowserSessionAsync(principal, context);

        ICloudLoginStore? store = context.RequestServices.GetService<ICloudLoginStore>();
        if (store == null)
            return principal;

        DateTimeOffset currentDateTime = DateTimeOffset.UtcNow;
        string authenticationMethod = GetProviderName(principal);
        Core.Application.SignInProfileService? profiles =
            context.RequestServices.GetService<Core.Application.SignInProfileService>();
        if (profiles is not null && boundProfile is not null)
        {
            Core.Application.CloudLoginSignInProfile? profile =
                profiles.Unbind(boundProfile, profileClient);
            if (profile is null ||
                !Core.Application.SignInProfileService.AllowsMethod(profile, authenticationMethod))
                throw new UnauthorizedAccessException("The sign-in profile is invalid or does not allow this method.");
        }
        CloudUser user = await ProcessUserSignIn(principal, store, currentDateTime);
        ClaimsPrincipal localPrincipal = await CloudLoginAuthenticationClaims.CreateAsync(
            user, authenticationMethod, store);
        localPrincipal = await AttachBrowserSessionAsync(localPrincipal, context);
        await RecordLoginHistory(user, authenticationMethod, context, currentDateTime);
        return localPrincipal;
    }

    /// <summary>
    /// Makes the cookie sign-in a session of its own in the <c>Sessions</c> container, so the
    /// browser shows up on the account page as "this device", "sign out other devices" knows
    /// which one to keep, and signing the device out from elsewhere ends this cookie too.
    /// </summary>
    /// <remarks>
    /// This is the one place every cookie ticket passes through, whichever flow issued it: a
    /// provider callback, the password form, a verification code, test mode. A ticket that already
    /// names a session keeps it - a re-issued ticket is the same device, not a new one. Best-effort,
    /// like the login history: a session record must never be what stops a valid sign-in.
    /// </remarks>
    private static async Task<ClaimsPrincipal> AttachBrowserSessionAsync(ClaimsPrincipal principal, HttpContext context)
    {
        if (principal.FindFirst(CloudLoginClaims.SessionId) is not null)
            return principal;

        Core.Application.SessionService? sessions = context.RequestServices.GetService<Core.Application.SessionService>();

        if (sessions is null)
            return principal;

        if (!Guid.TryParse(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value, out Guid userId))
            return principal;

        try
        {
            string? userAgent = context.Request.Headers.UserAgent.ToString();

            Core.Application.SessionIssueResult session = await sessions.IssueFamilyAsync(
                userId,
                audience: Core.Application.SessionService.BrowserAudience,
                createdByIp: context.Connection.RemoteIpAddress?.ToString(),
                userAgent: string.IsNullOrWhiteSpace(userAgent) ? null : userAgent, browserDeviceId: BrowserDeviceIdentity.GetOrCreate(context));

            return CloudLoginAuthenticationClaims.WithSession(principal, session.SessionId, session.FamilyId);
        }
        catch
        {
            return principal;
        }
    }

    /// <summary>
    /// Appends this sign-in to the user's security timeline. Best-effort by design: writing an
    /// audit record must never be able to fail an otherwise successful authentication.
    /// </summary>
    private static async Task RecordLoginHistory(
        CloudUser user,
        string provider,
        HttpContext context,
        DateTimeOffset signedInOn)
    {
        try
        {
            CloudLoginServer? server = context.RequestServices.GetService<CloudLoginServer>();

            if (server is null)
                return;

            string? userAgent = context.Request.Headers.UserAgent.ToString();

            await server.RecordSignInForUser(user.Id, new CloudLoginHistoryEntry
            {
                SignedInOn = signedInOn,
                Provider = provider,
                IpAddress = context.Connection.RemoteIpAddress?.ToString(),
                UserAgent = string.IsNullOrWhiteSpace(userAgent) ? null : userAgent,
                Device = DescribeDevice(userAgent)
            });
        }
        catch
        {
            // Intentionally ignored — see summary.
        }
    }

    /// <summary>
    /// Coarse, dependency-free device description from a user agent string. Deliberately
    /// approximate: it exists to help someone recognise their own session in the timeline,
    /// not to fingerprint the client.
    /// </summary>
    /// <summary>
    /// One parser for the whole product: the sign-in history and the signed-in device list must
    /// describe the same device the same way. See
    /// <see cref="Core.Application.DeviceDescription"/>.
    /// </summary>
    private static string? DescribeDevice(string? userAgent) =>
        string.IsNullOrWhiteSpace(userAgent) ? null : Core.Application.DeviceDescription.Parse(userAgent).Name;

    private async Task<CloudUser> ProcessUserSignIn(ClaimsPrincipal principal, ICloudLoginStore store, DateTimeOffset currentDateTime)
    {
        CloudLoginInputFormat formatValue = principal.HasClaim(claim => claim.Type == ClaimTypes.Email)
        ? CloudLoginInputFormat.EmailAddress
        : CloudLoginInputFormat.PhoneNumber;

        string input = GetUserInput(principal, formatValue);
        string providerName = GetProviderName(principal);
        string? providerIdentifier = GetProviderIdentifier(principal);

        CloudUser? user = await ResolveExternalUser(principal, providerName, providerIdentifier, input, formatValue, store);

        if (user != null)
        {
            return await UpdateExistingUser(user, principal, providerName, providerIdentifier, input, formatValue, currentDateTime, store);
        }
        else
        {
            return await CreateNewUser(principal, providerName, providerIdentifier, input, formatValue, currentDateTime, store);
        }
    }

    private static string GetUserInput(ClaimsPrincipal principal, CloudLoginInputFormat format)
    {
        string input = format == CloudLoginInputFormat.EmailAddress
        ? principal.FindFirst(ClaimTypes.Email)?.Value ?? string.Empty
        : principal.FindFirst(ClaimTypes.MobilePhone)?.Value ?? string.Empty;

        // Normalize email addresses
        if (format == CloudLoginInputFormat.EmailAddress)
        {
            input = input.Trim().ToLowerInvariant();
        }

        return input;
    }

    private static string GetProviderName(ClaimsPrincipal principal)
    {
        ClaimsIdentity? identity = principal.Identity as ClaimsIdentity;
        return identity?.AuthenticationType ?? "External";
    }

    private static string? GetProviderIdentifier(ClaimsPrincipal principal)
    {
        // Try to get the provider-specific user identifier
        // Different providers use different claim types for user identifiers
        string? nameIdentifier = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrEmpty(nameIdentifier))
            return nameIdentifier;

        // Fallback to other common identifier claims
        string? subject = principal.FindFirst("sub")?.Value;
        if (!string.IsNullOrEmpty(subject))
            return subject;

        string? oid = principal.FindFirst("oid")?.Value;
        if (!string.IsNullOrEmpty(oid))
            return oid;

        string? id = principal.FindFirst("id")?.Value;
        if (!string.IsNullOrEmpty(id))
            return id;

        return null;
    }

    private async Task<CloudUser?> ResolveExternalUser(
        ClaimsPrincipal principal,
        string providerName,
        string? providerIdentifier,
        string input,
        CloudLoginInputFormat format,
        ICloudLoginStore store)
    {
        Core.Application.IdentityLinkingService? linking =
            _serviceProvider.GetService<Core.Application.IdentityLinkingService>();

        if (linking is not null)
        {
            if (string.IsNullOrWhiteSpace(providerIdentifier))
                throw new UnauthorizedAccessException("The external provider did not return a stable subject identifier.");

            string issuer = Core.Application.KnownProviderIssuers.GetOrFallback(providerName);
            bool isEmail = format == CloudLoginInputFormat.EmailAddress;
            string? providerEmail = isEmail ? input : null;
            bool providerEmailIsVerified = isEmail && IsEmailVerified(principal);

            Core.Application.ExternalSignInEvaluation evaluation =
                await linking.EvaluateExternalSignInAsync(issuer, providerIdentifier, providerEmail, providerEmailIsVerified);

            if (evaluation.Decision == Core.Application.ExternalSignInDecisions.RequireLinkingCeremony)
                throw new UnauthorizedAccessException(
                    "An account already uses this email. Sign in to that account first, then connect this provider.");

            if (evaluation.UserId is Guid userId)
            {
                if (evaluation.Decision == Core.Application.ExternalSignInDecisions.AutoLink)
                {
                    // Which contact the provider's email corresponds to on the account being
                    // linked, so the credential records the contact rather than the address.
                    Core.Domain.IdentityKey? emailIdentity = providerEmail is null
                        ? null
                        : await linking.ResolveAsync(Core.Domain.IdentityKey.CanonicalEmail(
                            Core.Application.IdentityNormalization.NormalizeEmail(providerEmail)));

                    await linking.LinkExternalIdentityAsync(
                        userId, issuer, providerIdentifier, providerName,
                        providerEmail, providerEmailIsVerified, emailIdentity?.ContactId,
                        new Core.Application.LinkingProof
                        {
                            RecentAuthentication = true,
                            ProviderProofPresented = true
                        });
                }

                return await store.GetUserById(userId);
            }
        }

        return format == CloudLoginInputFormat.EmailAddress
            ? await store.GetUserByEmailAddress(input)
            : await store.GetUserByPhoneNumber(input);
    }

    private static bool IsEmailVerified(ClaimsPrincipal principal)
    {
        string? value = principal.FindFirst("email_verified")?.Value
            ?? principal.FindFirst("verified_email")?.Value
            ?? principal.FindFirst("urn:google:email_verified")?.Value;

        return bool.TryParse(value, out bool verified) && verified;
    }

    private async Task<CloudUser> UpdateExistingUser(CloudUser user, ClaimsPrincipal principal, string providerName, string? providerIdentifier, string input, CloudLoginInputFormat formatValue, DateTimeOffset currentDateTime, ICloudLoginStore store)
    {
        // Update user information with latest from provider, but never override a name the person has.
        // The placeholder a nameless sign-in left behind is not one: the first provider that knows the name replaces it.
        (string? providerFirstName, string? providerLastName) = ProviderNames(principal);

        if (HasNoName(user) && providerFirstName is not null)
        {
            user.FirstName = providerFirstName;
            user.LastName = providerLastName ?? user.LastName;
        }
        else if (string.IsNullOrWhiteSpace(user.LastName))
            user.LastName = providerLastName ?? user.LastName;

        // Profile picture: only set when missing and not a user-uploaded custom picture
        if (string.IsNullOrWhiteSpace(user.ProfilePicture) && !user.IsCustomProfilePicture)
        {
            string? providerPictureUrl = GetProfilePictureUrl(principal);
            if (!string.IsNullOrWhiteSpace(providerPictureUrl))
            {
                string? stored = await IngestProfilePicture(providerPictureUrl);
                user.ProfilePicture = stored;
                user.ProviderProfilePicture = stored;
            }
        }
        else if (!user.IsCustomProfilePicture)
        {
            // Keep the preserved provider picture in sync with the current live picture.
            user.ProviderProfilePicture = user.ProfilePicture;
        }

        string? country = NormalizeCountry(GetCountry(principal));

        if (string.IsNullOrWhiteSpace(user.Country) && !string.IsNullOrWhiteSpace(country))
            user.Country = country;

        string? locale = NormalizeLocale(GetLocale(principal));

        if (string.IsNullOrWhiteSpace(user.Locale) && !string.IsNullOrWhiteSpace(locale))
            user.Locale = locale;

        // Date of birth (only if not already set)
        if (user.DateOfBirth is null)
        {
            DateOnly? dob = GetDateOfBirth(principal);

            if (dob is not null)
                user.DateOfBirth = dob;
        }

        // Normalize input for comparison
        string normalizedInput = formatValue == CloudLoginInputFormat.EmailAddress
        ? input.Trim().ToLowerInvariant()
        : input;

        // Find the existing input that matches
        CloudLoginInput? existingInput = user.Inputs.FirstOrDefault(i =>
        string.Equals(i.Input, normalizedInput, StringComparison.OrdinalIgnoreCase));

        if (existingInput != null)
        {
            // Find existing provider or add new one
            CloudLoginProvider? existingProvider = existingInput.Providers.FirstOrDefault(p =>
            string.Equals(p.Code, providerName, StringComparison.OrdinalIgnoreCase));

            if (existingProvider != null)
            {
                // Update provider identifier if it's missing
                if (string.IsNullOrEmpty(existingProvider.Identifier) && !string.IsNullOrEmpty(providerIdentifier))
                {
                    existingProvider.Identifier = providerIdentifier;
                }
            }
            else
            {
                // Add new provider with identifier
                existingInput.Providers.Add(new CloudLoginProvider
                {
                    Code = providerName,
                    Identifier = providerIdentifier
                });
            }
        }
        else
        {
            // This shouldn't happen if the user was found by this input, but add it as fallback
            user.Inputs.Add(new CloudLoginInput
            {
                Input = normalizedInput,
                Format = formatValue,
                IsPrimary = user.Inputs.Count == 0,
                Providers = [new CloudLoginProvider
 {
 Code = providerName,
 Identifier = providerIdentifier
 }]
            });
        }

        user.LastSignedIn = currentDateTime;
        await store.Update(user);
        await PublishUserEvent("User.Updated", "Updated", user.Id);
        return user;
    }

    private async Task<CloudUser> CreateNewUser(ClaimsPrincipal principal, string providerName, string? providerIdentifier, string input, CloudLoginInputFormat formatValue, DateTimeOffset currentDateTime, ICloudLoginStore store)
    {
        (string? countryCode, string? callingCode, string formattedInput) = await ProcessPhoneNumber(formatValue, input);

        // Ensure email is normalized
        if (formatValue == CloudLoginInputFormat.EmailAddress)
        {
            formattedInput = formattedInput.Trim().ToLowerInvariant();
        }

        (string? providerFirstName, string? providerLastName) = ProviderNames(principal);
        string firstName = providerFirstName ?? NamelessFirstName;
        string lastName = providerLastName ?? "";

        string? providerPictureUrl = GetProfilePictureUrl(principal);
        string? storedPicture = null;

        if (!string.IsNullOrWhiteSpace(providerPictureUrl))
            storedPicture = await IngestProfilePicture(providerPictureUrl);

        // Optional profile info
        string? country = NormalizeCountry(GetCountry(principal));
        string? locale = NormalizeLocale(GetLocale(principal));
        DateOnly? dob = GetDateOfBirth(principal);

        CloudUser user = new()
        {
            Id = Guid.NewGuid(),
            FirstName = firstName,
            LastName = lastName,
            CreatedOn = currentDateTime,
            LastSignedIn = currentDateTime,
            ProfilePicture = storedPicture,
            ProviderProfilePicture = storedPicture,
            Country = country,
            Locale = locale,
            DateOfBirth = dob,
            Inputs =
        [
        new CloudLoginInput()
 {
 Input = formattedInput,
 Format = formatValue,
 IsPrimary = true,
 PhoneNumberCountryCode = countryCode,
 PhoneNumberCallingCode = callingCode,
 Providers = [new CloudLoginProvider
 {
 Code = providerName,
 Identifier = providerIdentifier
 }]
 }
        ]
        };

        await store.Create(user);
        await PublishUserEvent("User.Created", "Created", user.Id);
        return user;
    }

    private async Task PublishUserEvent(
        string eventType,
        string operation,
        Guid userId)
    {
        ICloudLoginEventPublisher? publisher =
            _serviceProvider.GetService<ICloudLoginEventPublisher>();
        if (publisher != null)
            await publisher.PublishAsync(CloudLoginEvent.Create(
                eventType,
                "User",
                userId,
                operation,
                new { Id = userId }));
    }
    private async Task<(string? countryCode, string? callingCode, string input)> ProcessPhoneNumber(CloudLoginInputFormat formatValue, string input)
    {
        if (formatValue != CloudLoginInputFormat.PhoneNumber)
            return (null, null, input);

        CloudGeographyClient? cloudGeography = _serviceProvider.GetService<CloudGeographyClient>();

        if (cloudGeography == null || string.IsNullOrEmpty(input))
            return (null, null, input);

        Cloud.Geography.PhoneNumber phoneNumber = cloudGeography.PhoneNumbers.Get(input);

        return (phoneNumber.CountryCode, phoneNumber.CountryCallingCode, phoneNumber.Number);
    }

    /// <summary>What a sign-in that brings no name is called, until one that does comes along.</summary>
    private const string NamelessFirstName = "User";

    private static bool HasNoName(CloudUser user) =>
        string.IsNullOrWhiteSpace(user.FirstName) || (user.FirstName == NamelessFirstName && string.IsNullOrWhiteSpace(user.LastName));

    /// <summary>
    /// The name a provider gives, from its given and family names, or else from the full name it
    /// shows: some providers and accounts send only that.
    /// </summary>
    public static (string? FirstName, string? LastName) ProviderNames(ClaimsPrincipal principal)
    {
        string? first = ClaimValue(principal, ClaimTypes.GivenName, "given_name");
        string? last = ClaimValue(principal, ClaimTypes.Surname, "family_name");

        if (first is not null)
            return (first, last);

        string? full = ClaimValue(principal, ClaimTypes.Name, "name");

        // An address is not a name: some providers put the email where the name goes.
        if (full is null || full.Contains('@'))
            return (null, last);

        string[] parts = full.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return parts is [string only] ? (only, last) : (parts[0], last ?? parts[1]);
    }

    private static string? ClaimValue(ClaimsPrincipal principal, params string[] types) =>
        types.Select(type => principal.FindFirst(type)?.Value?.Trim()).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static string? GetProfilePictureUrl(ClaimsPrincipal principal)
    {
        // Common claim names across providers
        string? picture = principal.FindFirst("picture")?.Value
        ?? principal.FindFirst("urn:google:picture")?.Value
        ?? principal.FindFirst("avatar_url")?.Value
        ?? principal.FindFirst("picture_url")?.Value
        ?? principal.FindFirst("profile")?.Value
        ?? principal.FindFirst(ClaimTypes.Uri)?.Value;

        // Basic sanity check
        if (!string.IsNullOrWhiteSpace(picture) && Uri.IsWellFormedUriString(picture, UriKind.Absolute))
            return picture;

        return null;
    }

    private static string? GetCountry(ClaimsPrincipal principal)
    {
        string? country = principal.FindFirst(ClaimTypes.Country)?.Value
        ?? principal.FindFirst("country")?.Value
        ?? TryGetCountryFromAddress(principal);

        return country;
    }

    private static string? TryGetCountryFromAddress(ClaimsPrincipal principal)
    {
        string? addressJson = principal.FindFirst("address")?.Value;
        if (string.IsNullOrWhiteSpace(addressJson))
            return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(addressJson);
            if (doc.RootElement.TryGetProperty("country", out JsonElement countryEl))
                return countryEl.GetString();
        }
        catch { }
        return null;
    }

    private static string? GetLocale(ClaimsPrincipal principal)
    {
        return principal.FindFirst("locale")?.Value
        ?? principal.FindFirst("urn:google:locale")?.Value
        ?? principal.FindFirst("ui_locale")?.Value // Facebook
        ?? principal.FindFirst("lang")?.Value
        ?? principal.FindFirst("language")?.Value;
    }

    private static string? NormalizeCountry(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        value = value.Trim();

        // If already a2-letter code, force uppercase
        if (value.Length == 2) return value.ToUpperInvariant();

        // Otherwise, try to map via RegionInfo if possible
        try
        {
            RegionInfo region = new(value);
            return region.TwoLetterISORegionName.ToUpperInvariant();
        }
        catch { return value.ToUpperInvariant(); }
    }

    private static string? NormalizeLocale(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        value = value.Trim().Replace('_', '-');

        try
        {
            CultureInfo culture = CultureInfo.GetCultureInfo(value);
            return culture.Name; // e.g., en-US
        }
        catch { return value; }
    }

    private static DateOnly? GetDateOfBirth(ClaimsPrincipal principal)
    {
        string? dobStr = principal.FindFirst(ClaimTypes.DateOfBirth)?.Value
        ?? principal.FindFirst("birthdate")?.Value
        ?? principal.FindFirst("birthday")?.Value
        ?? principal.FindFirst("bdate")?.Value;

        if (string.IsNullOrWhiteSpace(dobStr))
            return null;

        // Try multiple formats
        string[] formats =
        [
        "yyyy-MM-dd",
 "MM/dd/yyyy",
 "dd/MM/yyyy",
 "M/d/yyyy",
 "d/M/yyyy",
 "yyyyMMdd",
 "dd-MM-yyyy",
 "d-M-yyyy",
 "M-d-yyyy",
 "yyyy/MM/dd"
        ];

        foreach (string f in formats)
            if (DateTime.TryParseExact(dobStr, f, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTime dt))
                return DateOnly.FromDateTime(dt);

        // Fallback to flexible parse
        if (DateTime.TryParse(dobStr, out DateTime any))
            return DateOnly.FromDateTime(any);

        return null;
    }

    private async Task<string?> IngestProfilePicture(string providerPictureUrl)
    {
        CloudLoginWebConfiguration? config = _serviceProvider.GetService<CloudLoginWebConfiguration>();
        if (!Uri.TryCreate(providerPictureUrl, UriKind.Absolute, out Uri? pictureUri) ||
            pictureUri.Scheme != Uri.UriSchemeHttps)
            return null;

        if (config?.AzureStorage is null || config.Security.AllowedProfileImageHosts.Count == 0)
            return providerPictureUrl;

        if (!config.Security.AllowedProfileImageHosts.Contains(pictureUri.Host))
            return providerPictureUrl;

        try
        {
            IHttpClientFactory? clientFactory = _serviceProvider.GetService<IHttpClientFactory>();
            using HttpClient? ownedClient = clientFactory is null ? new HttpClient() : null;
            HttpClient httpClient = clientFactory?.CreateClient() ?? ownedClient!;
            using HttpResponseMessage resp = await httpClient.GetAsync(providerPictureUrl, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();

            Uri? finalUri = resp.RequestMessage?.RequestUri;
            if (finalUri?.Scheme != Uri.UriSchemeHttps ||
                !config.Security.AllowedProfileImageHosts.Contains(finalUri.Host))
                return providerPictureUrl;

            int maximumBytes = config.Security.MaximumProfileImageBytes;
            if (resp.Content.Headers.ContentLength is > 0 && resp.Content.Headers.ContentLength > maximumBytes)
                return providerPictureUrl;

            await using Stream responseStream = await resp.Content.ReadAsStreamAsync();
            using MemoryStream contentStream = new(Math.Min(maximumBytes, 64 * 1024));
            byte[] buffer = new byte[64 * 1024];
            int bytesRead;
            while ((bytesRead = await responseStream.ReadAsync(buffer)) > 0)
            {
                if (contentStream.Length + bytesRead > maximumBytes)
                    return providerPictureUrl;

                await contentStream.WriteAsync(buffer.AsMemory(0, bytesRead));
            }

            byte[] content = contentStream.ToArray();
            string? contentType = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            if (contentType is null || !CloudLoginServer.HasValidImageSignature(content, contentType))
                return providerPictureUrl;

            string ext = GuessExtension(providerPictureUrl, contentType);
            string fileName = $"{Guid.NewGuid():N}{ext}";

            // Upload to blob storage
            BlobContainerClient container = config.AzureStorage.CreateContainerClient();
            await container.CreateIfNotExistsAsync();
            BlobClient blob = container.GetBlobClient(fileName);
            BlobHttpHeaders headers = new() { ContentType = contentType ?? "image/jpeg" };
            await using MemoryStream uploadStream = new(content);
            await blob.UploadAsync(uploadStream, headers);

            // Persist only the file name
            return fileName;
        }
        catch
        {
            // On any failure, fall back to original URL to avoid blocking sign-in
            return providerPictureUrl;
        }
    }

    private static string GuessExtension(string url, string? contentType)
    {
        // Prefer content-type
        return contentType switch
        {
            "image/png" => ".png",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/jpg" or "image/jpeg" => ".jpg",
            _ =>
 Path.GetExtension(new Uri(url).LocalPath) switch
 {
     ".png" or ".gif" or ".webp" or ".jpg" or ".jpeg" => Path.GetExtension(new Uri(url).LocalPath).ToLowerInvariant(),
     _ => ".jpg"
 }
        };
    }
}
