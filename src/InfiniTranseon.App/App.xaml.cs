using System;
using InfiniTranseon.App.Composition;
using InfiniTranseon.App.Deployment;
using InfiniTranseon.App.Hotkeys;
using InfiniTranseon.App.Presentation;
using InfiniTranseon.App.Presentation.Services;
using InfiniTranseon.Core.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace InfiniTranseon.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
    }

    /// <summary>Resolved service provider. Null only if composition failed at startup.</summary>
    public static IServiceProvider Services { get; private set; } = default!;

    internal static Window? MainWindow { get; private set; }

    internal static GlobalHotkeyService? GlobalHotkeys { get; private set; }

    internal static string? HotkeyInitializationError { get; private set; }

    public static T GetService<T>() where T : notnull
        => Services.GetRequiredService<T>();

    /// <summary>
    /// Points MRT's resolution at the stored UI language. Uses the Windows App SDK override rather
    /// than <c>Windows.Globalization</c>, which needs package identity this app does not have at
    /// process start.
    ///
    /// The override only governs resource contexts created after it changes, so the cached loader is
    /// discarded here as well. The web UI localizes itself; this keeps service-produced text (provider
    /// states, activity messages, the tray menu) in the same language.
    /// </summary>
    internal static void ApplyUiLanguage(string language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = language;
        Localization.AppStrings.Reload();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        ApplicationSettings settings;
        try
        {
            if (Program.LaunchPrerequisiteFailure is Exception prerequisiteFailure)
            {
                throw prerequisiteFailure;
            }
            // Resolved per lookup, not captured: AppStrings.Loader is replaced when the UI language
            // changes, and a captured loader would keep answering in the launch language.
            Services = PresentationComposition.BuildReal(
                AppDataOptions.Default,
                key => Localization.AppStrings.Loader.GetString(key));
            var crashReporter = Services.GetRequiredService<AppCrashReporter>();
            crashReporter.Install();
            // Install() only covers AppDomain and TaskScheduler. UI-thread failures — every throwing
            // async void event handler — arrive here instead, and WinUI fails the process fast right
            // afterwards, so without this hook those crashes leave no report at all. The exception is
            // deliberately left unhandled: recording it must not turn a crash into a silent one.
            UnhandledException += (_, unhandled) =>
                crashReporter.ReportFatal(unhandled.Exception, "crash.ui.unhandled");
            var statusLog = Services.GetRequiredService<AppStatusLog>();
            BorderlessCaptureAuthorizationStatus authorization =
                Program.BorderlessCaptureAuthorization
                ?? throw new InvalidOperationException("launch.capture.authorizationMissing");
            statusLog.Record(new StatusEvent(
                DateTimeOffset.UtcNow,
                "app.startup",
                authorization == BorderlessCaptureAuthorizationStatus.Allowed
                    ? "capture.borderless.allowed"
                    : authorization == BorderlessCaptureAuthorizationStatus.DeniedByUser
                        ? "capture.borderless.deniedByUser"
                        : authorization == BorderlessCaptureAuthorizationStatus.DeniedBySystem
                            ? "capture.borderless.deniedBySystem"
                            : "capture.borderless.unavailableWithoutPackageIdentity",
                "status.capture.borderless.authorization",
                authorization == BorderlessCaptureAuthorizationStatus.Allowed
                    ? StatusEventSeverity.Information
                    : StatusEventSeverity.Warning,
                new Dictionary<string, StatusArgument>
                {
                    ["accessState"] = authorization,
                }));

            if (Program.SingleInstanceRedirectTimedOut)
            {
                statusLog.Record(new StatusEvent(
                    DateTimeOffset.UtcNow,
                    "app.startup",
                    "app.singleInstance.redirectTimedOut",
                    "status.app.singleInstance.redirectTimedOut",
                    StatusEventSeverity.Warning,
                    new Dictionary<string, StatusArgument>()));
            }

            if (LegacyUiPreferencesMigration.RunAsync(
                    Services.GetRequiredService<AppDataOptions>().RootDirectory,
                    Services.GetRequiredService<Core.Settings.ApplicationSettingsRepository>())
                .GetAwaiter()
                .GetResult() is string migrationFailure)
            {
                statusLog.Record(new StatusEvent(
                    DateTimeOffset.UtcNow,
                    "app.startup",
                    "webui.preferences.unreadable",
                    "status.app.webui",
                    StatusEventSeverity.Warning,
                    new Dictionary<string, StatusArgument>
                    {
                        ["failureType"] = StatusArgument.Id(migrationFailure),
                    }));
            }

            // Read the persisted settings up front so the launch reflects the stored theme. The awaits
            // inside the repository use ConfigureAwait(false), so this one-time startup block cannot
            // deadlock the dispatcher. A failure here is a real settings/database fault and is routed to
            // the recovery window rather than silently degraded.
            settings = Services
                .GetRequiredService<ISettingsService>()
                .GetSettingsAsync()
                .GetAwaiter()
                .GetResult();
            // Applied before the window exists so service text and the tray menu resolve in the
            // stored language from the first frame.
            ApplyUiLanguage(settings.UiLanguage);
        }
        catch (Exception exception)
        {
            // Debug-first: surface the real failure in a recovery window; never a fake success path.
            ShowCompositionError(exception);
            return;
        }

        Shell.MainWindow window;
        try
        {
            window = new Shell.MainWindow(
                Services,
                Services.GetRequiredService<Bridge.AppBridgeServices>(),
                DisplayVersion(ReleaseUpdateComposition.CurrentApplicationVersion()));
            AttachWindow(window, settings);
            window.Activate();
            ApplyActivationRoute(window, Program.LaunchActivation);
        }
        catch (Exception exception)
        {
            ShowCompositionError(exception);
        }
    }

    private static string DisplayVersion(Version version) =>
        version.Build >= 0 ? $"{version.Major}.{version.Minor}.{version.Build}" : $"{version.Major}.{version.Minor}";

    /// <summary>Makes <paramref name="window"/> the live main window: hotkeys and the single graceful shutdown path.</summary>
    private void AttachWindow(Shell.MainWindow window, ApplicationSettings settings)
    {
        _window = window;
        MainWindow = window;

        try
        {
            GlobalHotkeys = new GlobalHotkeyService(
                Services.GetRequiredService<IRuntimeControlService>(),
                Services.GetRequiredService<AppStatusLog>());
            GlobalHotkeys.Initialize(window.DispatcherQueue);
            GlobalHotkeys.Apply(settings.EffectiveHotkeys);
        }
        catch (Exception exception)
        {
            HotkeyInitializationError = exception.Message;
            Services.GetRequiredService<AppStatusLog>().Record(new StatusEvent(
                DateTimeOffset.UtcNow,
                "hotkey",
                "hotkey.initialization.failed",
                "status.hotkey.initialization.failed",
                StatusEventSeverity.Error,
                new Dictionary<string, StatusArgument>
                {
                    ["failureType"] = StatusArgument.Id(exception.GetType().Name),
                }));
            GlobalHotkeys?.Dispose();
            GlobalHotkeys = null;
        }

        // The window hides to the notification area on an ordinary close, so this runs only for an
        // explicit exit and is the single graceful shutdown path for the runtime and service provider.
        window.Closed += async (_, _) =>
        {
            GlobalHotkeys?.Dispose();
            GlobalHotkeys = null;
            var runtime = Services.GetRequiredService<IRuntimeControlService>();
            Services.GetRequiredService<AppStatusLog>().Record(new StatusEvent(
                DateTimeOffset.UtcNow,
                "app.lifecycle",
                "app.shutdown.requested",
                "status.app.shutdown.requested",
                StatusEventSeverity.Information,
                new Dictionary<string, StatusArgument>()));
            try
            {
                await runtime.StopAsync();
            }
            finally
            {
                // The provider owns all singleton lifetimes, including the runtime and status log.
                // Disposing it once avoids double-disposing the runtime semaphore and guarantees
                // that the bounded status channel is drained before process exit.
                if (Services is IAsyncDisposable asyncServices)
                {
                    await asyncServices.DisposeAsync();
                }
                else if (Services is IDisposable disposableServices)
                {
                    disposableServices.Dispose();
                }
                Exit();
            }
        };
    }

    /// <summary>
    /// Applies a deep link (protocol or command line): raise the window and open the requested
    /// profile in the page, starting it when the link asked for that. A malformed link is reported
    /// as an error event rather than being treated as a plain launch.
    /// </summary>
    private static void ApplyActivationRoute(Shell.MainWindow window, AppActivationParseResult activation)
    {
        if (activation.Status == AppActivationParseStatus.None)
        {
            return;
        }

        window.ShowAndActivate();
        if (activation.Status == AppActivationParseStatus.Invalid ||
            activation.Route is not AppActivationRoute route)
        {
            RecordActivationEvent(
                "app.activation.rejected",
                StatusEventSeverity.Error,
                activation.ErrorCode ?? "activation.unknown");
            return;
        }

        window.OpenProfile(route.ProfileId, route.StartRequested);
    }

    /// <summary>
    /// Routes an activation that arrived while this instance was already running (a redirected deep
    /// link or shortcut). Runs on the activation callback thread, so the work is marshalled onto the
    /// shell dispatcher.
    /// </summary>
    internal static void HandleActivation(AppActivationParseResult activation)
    {
        if (MainWindow is not Shell.MainWindow window)
        {
            // The recovery window is showing: there is no shell to route into. Recorded rather than
            // dropped so the lost deep link is visible in the activity feed.
            RecordActivationEvent(
                "app.activation.unroutable",
                StatusEventSeverity.Warning,
                activation.ErrorCode ?? activation.Status.ToString());
            return;
        }

        window.DispatcherQueue.TryEnqueue(() => ApplyActivationRoute(window, activation));
    }

    /// <summary>
    /// Records why an activation could not be routed. The parse result's error detail is deliberately
    /// not taken: it is prose built from the activation URI, which is exactly the free-form text the
    /// status log refuses to hold. The error code names the cause, and a caller that failed on an
    /// exception adds its type so the family of causes behind one code stays distinguishable.
    /// </summary>
    internal static void RecordActivationEvent(
        string code,
        StatusEventSeverity severity,
        string errorCode,
        string? failureType = null)
    {
        if (Services is null)
        {
            return;
        }

        Services.GetService<AppStatusLog>()?.Record(new StatusEvent(
            DateTimeOffset.UtcNow,
            "app.activation",
            code,
            "status." + code,
            severity,
            new Dictionary<string, StatusArgument>
            {
                ["errorCode"] = StatusArgument.Id(errorCode),
                ["failureType"] = StatusArgument.Id(failureType),
            }));
    }

    private void ShowCompositionError(Exception exception)
    {
        WriteStartupFailure(exception);
        _window = new Shell.CompositionErrorWindow(exception);
        MainWindow = _window;
        _window.Activate();
    }

    private static void WriteStartupFailure(Exception exception)
    {
        try
        {
            AppDataOptions options = AppDataOptions.Default;
            Directory.CreateDirectory(options.CrashReportDirectory);
            string path = Path.Combine(options.CrashReportDirectory, "startup-failure.log");
            File.WriteAllText(
                path,
                $"{DateTimeOffset.UtcNow:O}{Environment.NewLine}{exception}",
                System.Text.Encoding.UTF8);
        }
        catch
        {
            // Preserve the original startup exception. Recovery-window construction remains the
            // last reporting path when the local data directory itself is unavailable.
        }
    }
}
