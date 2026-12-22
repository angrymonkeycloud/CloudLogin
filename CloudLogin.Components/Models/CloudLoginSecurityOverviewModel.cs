namespace AngryMonkey.CloudLogin.Models;

public class CloudLoginSecurityOverviewModel
{
    public bool HasPassword { get; set; }
    public bool PasswordProviderConfigured { get; set; }
    public bool CodeProviderConfigured { get; set; }

    /// <summary>See <see cref="CloudLoginSecurityOverview.LocalSignInConfigured"/>.</summary>
    public bool LocalSignInConfigured => PasswordProviderConfigured || CodeProviderConfigured;

    public bool HasAuthenticatorApp { get; set; }
    public DateTimeOffset? AuthenticatorEnrolledOn { get; set; }
    public List<CloudLoginPasskeySummaryModel> Passkeys { get; set; } = [];
    public List<CloudLoginConnectedProviderModel> ConnectedProviders { get; set; } = [];
    public bool AccessCodesAvailable { get; set; }
    public List<CloudLoginProviderDefinitionModel> AvailableProviders { get; set; } = [];
}

public static class CloudLoginSecurityOverviewModelExtensions
{
    public static CloudLoginSecurityOverviewModel ToModel(this CloudLoginSecurityOverview source) => new()
    {
        HasPassword = source.HasPassword,
        PasswordProviderConfigured = source.PasswordProviderConfigured,
        CodeProviderConfigured = source.CodeProviderConfigured,
        HasAuthenticatorApp = source.HasAuthenticatorApp,
        AuthenticatorEnrolledOn = source.AuthenticatorEnrolledOn,
        Passkeys = [.. source.Passkeys.Select(passkey => passkey.ToModel())],
        ConnectedProviders = [.. source.ConnectedProviders.Select(provider => provider.ToModel())],
        AccessCodesAvailable = source.AccessCodesAvailable,
        AvailableProviders = [.. source.AvailableProviders.Select(provider => provider.ToModel())]
    };
}
