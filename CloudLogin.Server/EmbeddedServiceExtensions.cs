using AngryMonkey.CloudLogin;
using AngryMonkey.CloudLogin.Server;
using AngryMonkey.CloudLogin.Server.Core;
using AngryMonkey.CloudLogin.Server.Storage;
using AngryMonkey.CloudBlazor.Web;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.RateLimiting;
using System.Reflection;
using System.Threading.RateLimiting;

namespace Microsoft.Extensions.DependencyInjection;

public static partial class MvcServiceCollectionExtensions
{
    public static IServiceCollection AddCloudLoginEmbedded(this IServiceCollection services, CloudLoginWebConfiguration loginConfig, IConfiguration builderConfiguration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(loginConfig);

        bool isDevelopment = string.Equals(
            builderConfiguration["ASPNETCORE_ENVIRONMENT"],
            "Development",
            StringComparison.OrdinalIgnoreCase);
        CloudLoginConfigurationValidator.Validate(loginConfig, isDevelopment);

        services.AddRazorComponents()
            .AddInteractiveWebAssemblyComponents();

        //CloudWebConfig? webConfig = builderConfiguration.Get<CloudWebConfig>();

        //services.AddAuthentication(options =>
        //{
        //    options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        //    options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        //});

        services.AddOptions();
        services.AddAuthenticationCore();
        services.AddScoped<CustomAuthenticationStateProvider>();
        services.AddScoped<ProviderConfigurationService>();
        services.AddDataProtection();
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // The website's own error pages would replace the answer, and the sign-in could not say that it was too many attempts.
            options.OnRejected = (rejected, _) =>
            {
                if (CloudLoginApplicationExtensions.IsCloudLoginAction(rejected.HttpContext)
                    && rejected.HttpContext.Features.Get<IStatusCodePagesFeature>() is { } errorPages)
                    errorPages.Enabled = false;

                return ValueTask.CompletedTask;
            };
            options.AddPolicy(CloudLoginSecurityDefaults.AuthenticationRateLimitPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = loginConfig.Security.AuthenticationPermitLimit,
                        Window = loginConfig.Security.AuthenticationWindow,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
        });

        ConfigureCloudWeb(services, loginConfig);
        ConfigureAuthentication(services, loginConfig);

        services.AddCloudLoginWeb(loginConfig);

        // CloudLogin's single storage core, mirroring the standalone host.
        services.AddCloudLoginCore(loginConfig);

        // CloudLogin creates its own database and containers here too: an embedded host gets the
        // same schema ownership as the standalone site, with or without an AppHost.
        services.AddCloudLoginStorageProvisioning();

        // An embedded host is an authority like the standalone site: other applications sign in
        // against it with the tokens it issues, once an AppHost or appsettings names it the issuer.
        IConfigurationSection tokenConfiguration = builderConfiguration.GetSection("CloudLoginTokens");

        if (!string.IsNullOrWhiteSpace(tokenConfiguration["Issuer"]))
            services.AddCloudLoginTokenIssuer(tokenConfiguration);

        // Other applications send people to an authority's root to sign in. A host whose own home page is there gets them on its
        // sign-in page instead.
        if (loginConfig.LoginPath.Trim('/').Length > 0)
            services.AddTransient<IStartupFilter>(_ => new EmbeddedLoginPathStartupFilter(loginConfig.LoginPath));

        return services;
    }

    private sealed class EmbeddedLoginPathStartupFilter(string loginPath) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/" && context.Request.Query.ContainsKey("referer"))
                {
                    context.Response.Redirect($"/{loginPath.Trim('/')}{context.Request.QueryString}");
                    return;
                }

                await nextMiddleware();
            });

            next(app);
        };
    }

    private static void ConfigureCloudWeb(IServiceCollection services, CloudLoginWebConfiguration loginConfig)
    {
        services.AddCloudWeb(config =>
        {
            //config.PageDefaults.AppendBundle("css/site.css");
            //config.PageDefaults.AppendBundle("css/preloaded.css");
            //config.PageDefaults.AppendBundle("js/site.js");

            loginConfig.WebConfig(config);

            if (string.IsNullOrEmpty(config.PageDefaults.Title))
                config.PageDefaults.SetTitle("Login");

            // The host's own scoped-style bundle, which imports those of every component library it references - CloudLogin's
            // and CloudComponents' among them. A component library has no bundle of its own at the root.
            if (Assembly.GetEntryAssembly()?.GetName().Name is { } host)
                config.PageDefaults.AppendBundle(new CloudBundle()
                {
                    Source = $"{host}.styles.css",
                    MinOnRelease = false
                });

            // Bridges navigator.credentials to the passkey endpoints on the account page's
            // Security tab. Not pre-minified, so release builds must not look for a .min.js
            // that doesn't exist.
            config.PageDefaults.AppendBundle(new CloudBundle()
            {
                Source = "_content/AngryMonkey.CloudLogin.Components/cloudlogin-webauthn.js",
                MinOnRelease = false
            });
        });

        services.AddSingleton(loginConfig);
}

    private static void ConfigureAuthentication(IServiceCollection services, CloudLoginWebConfiguration loginConfig)
    {
        AuthenticationBuilder auth = services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                            .AddCookie(options => ConfigureCookieAuth(options, loginConfig))
                            .AddScheme<AuthenticationSchemeOptions, ServiceKeyAuthenticationHandler>(
                                ServiceKeyAuthenticationDefaults.AuthenticationScheme, null);

        new ProviderConfigurationService(loginConfig).ConfigureProviders(auth);
    }

    private static void ConfigureCookieAuth(CookieAuthenticationOptions options, CloudLoginWebConfiguration loginConfig)
    {
        options.Cookie.Name = loginConfig.CookieName;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = loginConfig.Security.RequireHttps
            ? CookieSecurePolicy.Always
            : CookieSecurePolicy.SameAsRequest;
        options.Cookie.HttpOnly = true;
        options.Cookie.Path = "/";
        options.Cookie.IsEssential = true;
        options.ExpireTimeSpan = loginConfig.Security.SessionIdleTimeout;
        options.SlidingExpiration = true;

        if (!string.IsNullOrWhiteSpace(loginConfig.CookieDomain))
            options.Cookie.Domain = loginConfig.CookieDomain;

        options.Events = new CookieAuthenticationEvents
        {
            OnSigningIn = async context =>
            {
                CloudLoginAuthenticationService authService = context.HttpContext.RequestServices.GetRequiredService<CloudLoginAuthenticationService>();
                context.Properties.Items.TryGetValue("cloudlogin:profile", out string? boundProfile);
                context.Properties.Items.TryGetValue("cloudlogin:profile_client", out string? profileClient);
                context.Principal = await authService.HandleSignIn(
                    context.Principal!, context.HttpContext, boundProfile, profileClient);
            }
        };
    }
}
