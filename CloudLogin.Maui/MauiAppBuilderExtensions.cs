using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Hosting;
using Microsoft.Maui.LifecycleEvents;
using System.Web;
#if WINDOWS
using Microsoft.Windows.AppLifecycle;
#endif

namespace AngryMonkey.CloudLogin;

public static class MauiAppBuilderExtensions
{
    private static MauiCloudLoginOptions? _configuredOptions;

    /// <summary>
    /// Registers CloudLogin sign-in for a native app and wires platform auth-callback interception for Android, iOS, Mac and Windows. No
    /// platform code is needed in the host app, except on Windows, where its own Main calls <see cref="RedirectToRunningInstance"/> so the
    /// browser coming back from signing in reaches the app that is already running.
    /// </summary>
    /// <param name="applicationUrl">
    /// The app's own backend. It is the CloudLogin client: the system browser signs in through it and it hands the session back to this app,
    /// so the app needs no credential and the authority needs no registration of the app. The backend lists the app's scheme in
    /// <c>CloudLoginServerConfiguration.NativeCallbackSchemes</c>.
    /// </param>
    /// <param name="callbackScheme">The custom URL scheme this app registers on the device, for example <c>blusky</c>.</param>
    /// <remarks>
    /// The app must also register an <see cref="IMauiCloudLoginNativeExchange"/>, which keeps the session cookie the exchange returns.
    /// </remarks>
    public static MauiAppBuilder AddMauiCloudLogin(this MauiAppBuilder builder, string applicationUrl, string callbackScheme)
        => builder.AddMauiCloudLogin(new MauiCloudLoginOptions
        {
            ApplicationUrl = applicationUrl,
            CallbackScheme = callbackScheme
        });

    public static MauiAppBuilder AddMauiCloudLogin(this MauiAppBuilder builder, MauiCloudLoginOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _configuredOptions = options;

        if (options.LoginUrl is not null)
            CloudLoginBaseService.LoginBaseUrl = options.LoginUrl;

        builder.Services.AddSingleton(options);
        builder.Services.AddScoped<ICloudLoginService, MauiCloudLoginService>();

        builder.ConfigureLifecycleEvents(events =>
        {
#if ANDROID
            events.AddAndroid(android =>
            {
                android.OnCreate((activity, _) => HandleAndroidIntent(activity.Intent, options));
                android.OnNewIntent((_, intent) => HandleAndroidIntent(intent, options));
            });
#endif
#if IOS || MACCATALYST
            events.AddiOS(ios =>
            {
                ios.OpenUrl((_, url, _2) =>
                    Uri.TryCreate(url?.AbsoluteString, UriKind.Absolute, out var uri) && HandleCallbackUri(uri, options));

                ios.ContinueUserActivity((_, activity, _2) =>
                    activity?.WebPageUrl != null &&
                    Uri.TryCreate(activity.WebPageUrl.AbsoluteString, UriKind.Absolute, out var uri2) &&
                    HandleCallbackUri(uri2, options));
            });
#endif
#if WINDOWS
            events.AddWindows(windows => windows.OnLaunched((_, _) => WatchWindowsActivations(options)));
#endif
        });

        return builder;
    }

#if ANDROID
    private static void HandleAndroidIntent(Android.Content.Intent? intent, MauiCloudLoginOptions options)
    {
        try
        {
            if (intent?.Data == null) return;
            if (Uri.TryCreate(intent.Data.ToString(), UriKind.Absolute, out var uri))
                HandleCallbackUri(uri, options);
        }
        catch { }
    }
#endif

#if WINDOWS
    private static int _watchingActivations;

    /// <summary>
    /// For a Windows app's own Main, before the app starts. When the app is already running, hands this launch to it - such as the browser
    /// coming back from signing in, as the app's callback address - and returns true: this process then ends. Otherwise registers this one as
    /// the running app and returns false.
    /// </summary>
    public static bool RedirectToRunningInstance(string key = "main")
    {
        AppInstance running = AppInstance.FindOrRegisterForKey(key);

        if (running.IsCurrent)
            return false;

        AppActivationArguments activation = AppInstance.GetCurrent().GetActivatedEventArgs();

        // Not awaited on this thread, which has no message loop yet: the Windows App SDK's own sample waits on another one.
        Task.Run(() => running.RedirectActivationToAsync(activation).AsTask()).Wait();
        return true;
    }

    /// <summary>
    /// Windows starts the app with the callback address (a protocol activation) when it was not running, or hands the address to the running
    /// one (<see cref="RedirectToRunningInstance"/>).
    /// </summary>
    private static void WatchWindowsActivations(MauiCloudLoginOptions options)
    {
        if (Interlocked.Exchange(ref _watchingActivations, 1) == 1)
            return;

        AppInstance current = AppInstance.GetCurrent();
        HandleWindowsActivation(current.GetActivatedEventArgs(), options);
        current.Activated += (_, activation) => HandleWindowsActivation(activation, options);
    }

    private static void HandleWindowsActivation(AppActivationArguments? activation, MauiCloudLoginOptions options)
    {
        if (activation?.Kind != ExtendedActivationKind.Protocol
            || activation.Data is not global::Windows.ApplicationModel.Activation.IProtocolActivatedEventArgs { Uri: { } uri })
            return;

        // A redirected activation arrives on a thread of its own; completing the sign-in navigates the app.
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (HandleCallbackUri(uri, options))
                BringToFront();
        });
    }

    /// <summary>The person signed in in the browser: the app comes back in front of it.</summary>
    private static void BringToFront()
    {
        try
        {
            if (Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Handler?.PlatformView is Microsoft.UI.Xaml.Window window)
                window.Activate();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MauiCloudLogin] The app could not come to the front: {ex.Message}");
        }
    }
#endif

    /// <summary>
    /// Checks whether the URI is a CloudLogin auth callback and, if so, raises
    /// MobileAuthCallback and returns true - callers should stop further processing.
    /// </summary>
    public static bool HandleCallbackUri(Uri uri)
        => _configuredOptions is not null && HandleCallbackUri(uri, _configuredOptions);

    public static bool HandleCallbackUri(Uri uri, MauiCloudLoginOptions options)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(options);

        if (!string.Equals(uri.Scheme, options.CallbackScheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, options.CallbackHost, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.AbsolutePath, options.CallbackPath, StringComparison.OrdinalIgnoreCase))
            return false;

        var query = HttpUtility.ParseQueryString(uri.Query);

        if (!string.IsNullOrWhiteSpace(query.Get("handoff")) || !string.IsNullOrWhiteSpace(query.Get("error")))
            MobileAuthCallback.Raise(new MauiAuthCallback(query.Get("handoff"), query.Get("state"), query.Get("operation"), query.Get("error")));

        return true;
    }
}
