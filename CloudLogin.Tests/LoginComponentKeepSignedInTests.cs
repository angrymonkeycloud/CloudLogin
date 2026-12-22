#pragma warning disable BL0006

using AngryMonkey.CloudLogin.Interfaces;
using AngryMonkey.CloudLogin.Models;
using AngryMonkey.CloudLogin.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace AngryMonkey.CloudLogin.Tests;

/// <summary>
/// The login page settles on its input step once its providers have loaded, so that is the step that has to offer
/// "Keep me signed in": a person signing in with a provider leaves the page from there.
/// </summary>
public class LoginComponentKeepSignedInTests
{
    private static CloudLoginProviderDefinition External(string code) => new(code)
    {
        HandlesEmailAddress = true,
        HandlesPhoneNumber = false,
        IsCodeVerification = false,
        IsExternal = true,
        InputRequired = false
    };

    private static CloudLoginProviderDefinition Password() => new("password")
    {
        HandlesEmailAddress = true,
        HandlesPhoneNumber = false,
        IsCodeVerification = false,
        IsExternal = false,
        InputRequired = true
    };

    private static CloudLoginProviderDefinition Code() => new("code")
    {
        HandlesEmailAddress = true,
        HandlesPhoneNumber = false,
        IsCodeVerification = true,
        IsExternal = false,
        InputRequired = true
    };

    private static async Task<List<RenderTreeFrame>> RenderSettledPageAsync(params CloudLoginProviderDefinition[] providers)
    {
        ServiceCollection services = new();

        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(StubCloudLogin.Create([.. providers]));
        services.AddSingleton<AuthenticationProcessService>();
        services.AddSingleton<NavigationManager, StubNavigationManager>();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using SettledPageRenderer renderer = new(provider);

        return await renderer.RenderAsync<LoginComponent>();
    }

    private static bool OffersKeepSignedIn(List<RenderTreeFrame> page) =>
        page.Any(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "id" && Equals(frame.AttributeValue, "keepme"));

    private static bool Shows(List<RenderTreeFrame> page, string text) =>
        page.Any(frame => (frame.FrameType == RenderTreeFrameType.Text && frame.TextContent == text)
            || (frame.FrameType == RenderTreeFrameType.Markup && frame.MarkupContent.Contains($">{text}<", StringComparison.Ordinal)));

    [Fact]
    public async Task It_is_offered_when_only_external_providers_are_configured()
    {
        List<RenderTreeFrame> page = await RenderSettledPageAsync(External("Google"), External("Microsoft"));

        Assert.True(OffersKeepSignedIn(page));
        Assert.True(Shows(page, "Google"));
        Assert.True(Shows(page, "Microsoft"));
    }

    [Fact]
    public async Task It_is_offered_alongside_an_address_and_external_providers()
    {
        List<RenderTreeFrame> page = await RenderSettledPageAsync(Password(), External("Google"));

        Assert.True(OffersKeepSignedIn(page));
        Assert.True(Shows(page, "Google"));
    }

    /// <summary>The code step takes Enter and Resend only when nothing is loading, so sending the code has to end the loading it started.</summary>
    [Fact]
    public async Task A_sent_sign_in_code_can_be_entered_and_sent_again()
    {
        ServiceCollection services = new();

        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(StubCloudLogin.Create([Code()]));
        services.AddSingleton<AuthenticationProcessService>();
        services.AddSingleton<NavigationManager, StubNavigationManager>();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using SettledPageRenderer renderer = new(provider);
        await renderer.RenderAsync<LoginComponent>();

        AuthenticationProcessService process = provider.GetRequiredService<AuthenticationProcessService>();
        process.Input = new LoginComponent.SelectedInput("someone@example.com") { IsFound = true, Providers = [Code().ToModel()] };
        List<RenderTreeFrame> providers = await renderer.ChangeAsync(() => process.SwitchStep(ProcessStep.Providers));

        List<RenderTreeFrame> page = await renderer.ClickAsync(providers, "amc-cloudlogin-provider _code");

        Assert.Equal(ProcessStep.CodeVerification, process.CurrentStep);
        Assert.False(process.IsLoading);
        Assert.True(Shows(page, "Resend code"));
        Assert.True(Shows(page, "Sign in"));
    }

    /// <summary>Waiting for an emailed code, people are told where else it may be; a code sent to a phone has no junk folder.</summary>
    [Theory]
    [InlineData(ProcessStep.CodeVerification, "someone@example.com", true)]
    [InlineData(ProcessStep.CodeEmailVerification, "someone@example.com", true)]
    [InlineData(ProcessStep.RegistrationCodeVerification, "someone@example.com", true)]
    [InlineData(ProcessStep.RegistrationPasswordVerification, "someone@example.com", true)]
    [InlineData(ProcessStep.CodeVerification, "+96181000000", false)]
    [InlineData(ProcessStep.InputValue, "someone@example.com", false)]
    public async Task Waiting_for_an_emailed_code_points_to_the_junk_folder(ProcessStep step, string input, bool isShown)
    {
        ServiceCollection services = new();

        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(StubCloudLogin.Create([Code()]));
        services.AddSingleton<AuthenticationProcessService>();
        services.AddSingleton<NavigationManager, StubNavigationManager>();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using SettledPageRenderer renderer = new(provider);
        await renderer.RenderAsync<LoginComponent>();

        AuthenticationProcessService process = provider.GetRequiredService<AuthenticationProcessService>();
        List<RenderTreeFrame> page = await renderer.ChangeAsync(() =>
        {
            renderer.Page<LoginComponent>().InputValue = input;
            return process.SwitchStep(step);
        });

        Assert.Equal(isShown, page.Any(frame => frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == typeof(JunkMailHint)));
    }

    /// <summary>The address fields hand their keys to the page; each Enter answers the step it was pressed in and no further one.</summary>
    [Theory]
    [InlineData(ProcessStep.InputValue)]
    [InlineData(ProcessStep.RegistrationInput)]
    public async Task Enter_in_the_address_field_goes_to_the_next_step(ProcessStep step)
    {
        ServiceCollection services = new();

        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(StubCloudLogin.Create([Code()]));
        services.AddSingleton<AuthenticationProcessService>();
        services.AddSingleton<NavigationManager, StubNavigationManager>();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using SettledPageRenderer renderer = new(provider);
        await renderer.RenderAsync<LoginComponent>();

        AuthenticationProcessService process = provider.GetRequiredService<AuthenticationProcessService>();
        LoginComponent login = renderer.Page<LoginComponent>();
        List<RenderTreeFrame> page = await renderer.ChangeAsync(() =>
        {
            (login.InputValue, login.FirstName, login.LastName) = ("someone@example.com", "Sara", "Khoury");
            return process.SwitchStep(step);
        });
        EventCallback<KeyboardEventArgs> keyDown = page.Where(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "OnKeyDown")
            .Select(frame => frame.AttributeValue).OfType<EventCallback<KeyboardEventArgs>>().Single();

        await renderer.ChangeAsync(() => keyDown.InvokeAsync(new KeyboardEventArgs { Key = "Enter" }));

        Assert.Equal(ProcessStep.RegistrationDetails, process.CurrentStep);
    }

    [Theory]
    [InlineData("User", "", true)]
    [InlineData(null, null, true)]
    [InlineData("Sara", "Khoury", false)]
    public async Task Someone_signed_in_without_a_name_is_asked_for_it(string? first, string? last, bool isAsked)
    {
        ServiceCollection services = new();

        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(StubCloudLogin.Create([Code()], new CloudUser { Id = Guid.NewGuid(), FirstName = first, LastName = last }));
        services.AddSingleton<AuthenticationProcessService>();
        services.AddSingleton<NavigationManager, StubNavigationManager>();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using SettledPageRenderer renderer = new(provider);

        List<RenderTreeFrame> page = await renderer.RenderAsync<LoginComponent>();

        Assert.Equal(isAsked, provider.GetRequiredService<AuthenticationProcessService>().CurrentStep == ProcessStep.Name);
        Assert.Equal(isAsked, Shows(page, "Continue"));
    }

    [Fact]
    public async Task The_name_given_is_saved_and_the_sign_in_goes_on()
    {
        CloudUser user = new() { Id = Guid.NewGuid(), FirstName = "User" };
        StubNavigationManager navigation = new();
        ServiceCollection services = new();

        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(StubCloudLogin.Create([Code()], user));
        services.AddSingleton<AuthenticationProcessService>();
        services.AddSingleton<NavigationManager>(navigation);

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using SettledPageRenderer renderer = new(provider);

        List<RenderTreeFrame> page = await renderer.RenderAsync<LoginComponent>();
        page = await renderer.TypeAsync(page, "firstName", " Sara ");
        page = await renderer.TypeAsync(page, "lastName", "Khoury");
        await renderer.ClickAsync(page, "amc-cloudlogin-button _solid");

        Assert.Equal("Sara Khoury", user.DisplayName);
        Assert.EndsWith("/next", navigation.WentTo);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_last_step_of_registering_asks_for_a_code_only_when_one_is_sent(bool registersWithoutCode)
    {
        AuthenticationProcessService process = new(StubCloudLogin.Create([])) { RegistersWithoutCode = registersWithoutCode };

        await process.SwitchStep(ProcessStep.RegistrationPasswordVerification);

        Assert.Equal(!registersWithoutCode, process.Subtitle.Contains("verification code"));
    }

    /// <summary>The component fixes its own render mode, which <c>HtmlRenderer</c> refuses, so this runs it in place and reads back what it settled on.</summary>
    private sealed class SettledPageRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        protected override RendererInfo RendererInfo { get; } = new("Test", true);

        protected override void HandleException(Exception exception) => ExceptionDispatchInfo.Capture(exception).Throw();

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;

        protected override IComponent ResolveComponentForRenderMode(Type componentType, int? parentComponentId, IComponentActivator componentActivator, IComponentRenderMode renderMode) =>
            componentActivator.CreateInstance(componentType);

        private int _componentId;
        private IComponent? _page;

        public TComponent Page<TComponent>() where TComponent : IComponent => (TComponent)_page!;

        public Task<List<RenderTreeFrame>> RenderAsync<TComponent>() where TComponent : IComponent => Dispatcher.InvokeAsync(async () =>
        {
            _page = InstantiateComponent(typeof(TComponent));
            _componentId = AssignRootComponentId(_page);
            await RenderRootComponentAsync(_componentId);

            return Frames();
        });

        /// <summary>Runs <paramref name="change"/> as the page would, and reads back what it shows then.</summary>
        public Task<List<RenderTreeFrame>> ChangeAsync(Func<Task> change) => Dispatcher.InvokeAsync(async () =>
        {
            await change();
            return Frames();
        });

        /// <summary>Clicks the button of <paramref name="page"/> whose class starts with <paramref name="cssClass"/>.</summary>
        public Task<List<RenderTreeFrame>> ClickAsync(List<RenderTreeFrame> page, string cssClass)
        {
            int button = page.FindIndex(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "class"
                && frame.AttributeValue is string value && value.StartsWith(cssClass, StringComparison.Ordinal));
            ulong click = page.Skip(button).First(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "onclick").AttributeEventHandlerId;

            return ChangeAsync(() => DispatchEventAsync(click, null, new MouseEventArgs()));
        }

        /// <summary>Types <paramref name="text"/> into the input of <paramref name="page"/> with this id.</summary>
        public Task<List<RenderTreeFrame>> TypeAsync(List<RenderTreeFrame> page, string id, string text)
        {
            int input = page.FindIndex(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "id" && Equals(frame.AttributeValue, id));
            ulong typed = page.Skip(input).First(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "oninput").AttributeEventHandlerId;

            return ChangeAsync(() => DispatchEventAsync(typed, null, new ChangeEventArgs { Value = text }));
        }

        private List<RenderTreeFrame> Frames()
        {
            ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(_componentId);
            return [.. frames.Array.Take(frames.Count)];
        }
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("https://authority.test/", "https://authority.test/");

        public string? WentTo { get; private set; }

        protected override void NavigateToCore(string uri, NavigationOptions options) => WentTo = uri;
    }

    private class StubCloudLogin : DispatchProxy
    {
        private List<CloudLoginProviderDefinition> _providers = [];
        private CloudUser? _signedIn;

        public static ICloudLogin Create(List<CloudLoginProviderDefinition> providers, CloudUser? signedIn = null)
        {
            ICloudLogin proxy = Create<ICloudLogin, StubCloudLogin>();
            ((StubCloudLogin)(object)proxy)._providers = providers;
            ((StubCloudLogin)(object)proxy)._signedIn = signedIn;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(ICloudLogin.GetProviders) => Task.FromResult(_providers),
            nameof(ICloudLogin.IsAuthenticated) => Task.FromResult(_signedIn is not null),
            nameof(ICloudLogin.CurrentUser) => Task.FromResult(_signedIn),
            nameof(ICloudLogin.GetInputFormat) => args?[0] is string input && input.StartsWith('+') ? CloudLoginInputFormat.PhoneNumber : CloudLoginInputFormat.EmailAddress,
            nameof(ICloudLogin.GetUserByInput) => Task.FromResult<CloudUser?>(null),
            nameof(ICloudLogin.UpdateUser) => Task.CompletedTask,
            nameof(ICloudLogin.CompleteLoginRedirect) => Task.FromResult("/next"),
            nameof(ICloudLogin.SendVerificationCode) => Task.FromResult(new CloudLoginVerificationChallenge { ChallengeId = "challenge", ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(5) }),
            _ => targetMethod?.ReturnType is { IsValueType: true } valueType ? Activator.CreateInstance(valueType) : null
        };
    }
}
