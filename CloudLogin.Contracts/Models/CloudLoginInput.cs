namespace AngryMonkey.CloudLogin;

public record CloudLoginInput
{
    public CloudLoginInputFormat Format { get; set; } = CloudLoginInputFormat.Other;
    public string Input { get; set; } = string.Empty;
    public bool IsPrimary { get; set; } = false;

    /// <summary>
    /// Whether its owner proved they hold it. False only for an account registered with a password where the deployment accepts
    /// addresses it cannot confirm: never treat such an address as proof of who somebody is.
    /// </summary>
    public bool IsVerified { get; set; } = true;
    public string? PhoneNumberCountryCode { get; set; }
    public string? PhoneNumberCallingCode { get; set; }
    public List<CloudLoginProvider> Providers { get; set; } = [];
}
