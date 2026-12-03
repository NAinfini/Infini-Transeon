using System.Diagnostics;
using InfiniTranseon.App.Bridge;
using InfiniTranseon.App.Presentation;
using InfiniTranseon.App.Presentation.Services;
using InfiniTranseon.App.Tray;
using InfiniTranseon.Core.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;

namespace InfiniTranseon.App.Shell;

/// <summary>
/// The only window: a WebView2 that shows the web UI from the app's own folder, plus the tray and
/// the close-to-tray behaviour. All UI lives in the page; this class only hosts and guards it.
/// </summary>
public sealed class MainWindow : Window, IAppHost
{
    /// <summary>Private host name the web UI is served from; it never resolves on the network.</summary>
    public const string VirtualHost = "app.infinitranseon.example";
    public static readonly Uri Origin = new($"https://{VirtualHost}");

    /// <summary>Set to 1 to enable DevTools, the context menu and remote debugging in Release builds.</summary>
    private const string DebugVariable = "INFINITRANSEON_WEBUI_DEBUG";

    private readonly WebView2 _webView = new();
    private readonly AppStatusLog _statusLog;
    private readonly ISettingsService _settings;
    private readonly IRuntimeControlService _runtime;
    private readonly AppDataOptions _options;
    private readonly BridgeDispatcher _dispatcher;
    private readonly AppBridge _bridge;
    private readonly TrayHost _tray;
    private bool _allowExit;
    private bool _pageReady;
    private readonly List<string> _pendingEvents = [];

    public MainWindow(IServiceProvider services, AppBridgeServices bridgeServices, string appVersion)
    {
        _statusLog = (AppStatusLog)services.GetService(typeof(AppStatusLog))!;
        _settings = bridgeServices.Settings;
        _runtime = bridgeServices.Runtime;
        _options = (AppDataOptions)services.GetService(typeof(AppDataOptions))!;
        Title = "Infini-Transeon";
        Content = _webView;
        _dispatcher = new BridgeDispatcher(Origin, (code, origin) => Record(code, StatusEventSeverity.Warning, origin));
        _bridge = new AppBridge(bridgeServices, this, appVersion);
        _bridge.Register(_dispatcher);
        _dispatcher.EnsureComplete();
        _tray = new TrayHost(_runtime, _statusLog, DispatcherQueue);
        _tray.OpenRequested += (_, _) => ShowAndActivate();
        _tray.ExitRequested += (_, _) => Exit();
        AppWindow.SetIcon(Microsoft.UI.Win32Interop.GetIconIdFromIcon(TrayHost.LoadApplicationIcon()));
        AppWindow.Resize(Scale(new SizeInt32(1200, 800)));
        AppWindow.Closing += OnClosing;
        Closed += (_, _) => _tray.Dispose();
        _ = InitializeWebViewAsync();
    }

    public AppBridge Bridge => _bridge;

    private static bool DebugEnabled =>
#if DEBUG
        true;
#else
        Environment.GetEnvironmentVariable(DebugVariable) == "1";
#endif

    private async Task InitializeWebViewAsync()
    {
        try
        {
            // Remote debugging is a back door into the page; Release builds ignore the WebView2
            // variable unless debugging was asked for explicitly.
            if (!DebugEnabled)
                Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", null);
            // The install folder is read-only for a per-machine install, so the browser profile
            // lives with the rest of the user data.
            CoreWebView2Environment environment = await CoreWebView2Environment.CreateWithOptionsAsync(
                browserExecutableFolder: string.Empty,
                userDataFolder: Path.Combine(_options.RootDirectory, "WebView2"),
                options: new CoreWebView2EnvironmentOptions());
            await _webView.EnsureCoreWebView2Async(environment);
            CoreWebView2 core = _webView.CoreWebView2;
            CoreWebView2Settings settings = core.Settings;
            settings.AreDevToolsEnabled = DebugEnabled;
            settings.AreDefaultContextMenusEnabled = DebugEnabled;
            settings.AreBrowserAcceleratorKeysEnabled = DebugEnabled;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.AreHostObjectsAllowed = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsWebMessageEnabled = true;

            string webRoot = Path.Combine(AppContext.BaseDirectory, "web");
            if (!File.Exists(Path.Combine(webRoot, "index.html")))
                throw new FileNotFoundException("The web UI is missing from the application folder.", webRoot);
            core.SetVirtualHostNameToFolderMapping(VirtualHost, webRoot, CoreWebView2HostResourceAccessKind.DenyCors);
            core.NavigationStarting += OnNavigationStarting;
            core.FrameNavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                Record("bridge.newWindow.blocked", StatusEventSeverity.Warning, args.Uri);
            };
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationCompleted += (_, args) =>
            {
                if (!args.IsSuccess)
                    Record("webui.navigation.failed", StatusEventSeverity.Error, args.WebErrorStatus.ToString());
            };
            core.Navigate(new Uri(Origin, "index.html").AbsoluteUri);
        }
        catch (Exception exception)
        {
            // Without WebView2 there is no UI at all: record it and show the recovery window.
            Record("webui.initialization.failed", StatusEventSeverity.Error, exception.GetType().Name);
            var recovery = new CompositionErrorWindow(exception);
            recovery.Activate();
        }
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (_dispatcher.IsAllowedSource(args.Uri))
            return;
        args.Cancel = true;
        Record("bridge.navigation.blocked", StatusEventSeverity.Warning, args.Uri);
    }

    private async void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        string message;
        try
        {
            message = args.TryGetWebMessageAsString();
        }
        catch (ArgumentException)
        {
            message = args.WebMessageAsJson;
        }
        string? response = await _dispatcher.HandleAsync(args.Source, message, CancellationToken.None);
        if (response is null)
            return;
        if (!_pageReady)
        {
            _pageReady = true;
            foreach (string pending in _pendingEvents)
                sender.PostWebMessageAsJson(pending);
            _pendingEvents.Clear();
        }
        sender.PostWebMessageAsJson(response);
    }

    // -- IAppHost -------------------------------------------------------------------------------

    public void Post(string eventJson)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            PostOnUiThread(eventJson);
            return;
        }
        DispatcherQueue.TryEnqueue(() => PostOnUiThread(eventJson));
    }

    private void PostOnUiThread(string eventJson)
    {
        // Events raised before the page has spoken (startup status changes) wait for it.
        if (!_pageReady || _webView.CoreWebView2 is null)
            _pendingEvents.Add(eventJson);
        else
            _webView.CoreWebView2.PostWebMessageAsJson(eventJson);
    }

    public void ApplyUiLanguage(string language) => App.ApplyUiLanguage(language);

    public void ApplyHotkeys(IReadOnlyList<AppHotkeyBinding> bindings) => App.GlobalHotkeys?.Apply(bindings);

    public void HideToTray() => AppWindow.Hide();

    public void Exit()
    {
        _allowExit = true;
        Close();
    }

    public bool LaunchInstaller(string installerPath)
    {
        try
        {
            // Started directly (not through the shell) so msiexec inherits the handle that keeps the
            // verified installer from being changed until it has finished with it.
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
            {
                UseShellExecute = false,
                ArgumentList = { "/i", installerPath },
            };
            Process.Start(start)?.Dispose();
            Record("update.installer.launched", StatusEventSeverity.Information, Path.GetFileName(installerPath));
            return true;
        }
        catch (Exception exception)
        {
            Record("update.installer.launchFailed", StatusEventSeverity.Error, exception.GetType().Name);
            return false;
        }
    }

    public async Task<string?> PickOpenFileAsync(IReadOnlyList<string> extensions)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        foreach (string extension in extensions)
            picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        return (await picker.PickSingleFileAsync())?.Path;
    }

    public async Task<string?> PickSaveFileAsync(string suggestedName, string extension, string typeLabel)
    {
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = suggestedName };
        picker.FileTypeChoices.Add(typeLabel, [extension]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        return (await picker.PickSaveFileAsync())?.Path;
    }

    // -- window ---------------------------------------------------------------------------------

    internal void ShowAndActivate()
    {
        AppWindow.Show();
        Activate();
    }

    internal void OpenProfile(Guid profileId, bool start)
    {
        ShowAndActivate();
        _bridge.OpenProfile(profileId, start);
    }

    private async void OnClosing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_allowExit)
            return;
        args.Cancel = true;
        try
        {
            ApplicationSettings settings = await _settings.GetSettingsAsync();
            if (!settings.CloseToTray)
                Exit();
            else if (!settings.CloseToTrayConfirmed)
                _bridge.RequestCloseChoice();
            else
                HideToTray();
        }
        catch (Exception exception)
        {
            Record("app.closeToTray.failed", StatusEventSeverity.Error, exception.GetType().Name);
        }
    }

    private SizeInt32 Scale(SizeInt32 size)
    {
        double scale = (Content?.XamlRoot?.RasterizationScale) ?? DpiScale();
        return new SizeInt32((int)(size.Width * scale), (int)(size.Height * scale));
    }

    private double DpiScale()
    {
        uint dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        return dpi == 0 ? 1 : dpi / 96d;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint windowHandle);

    // The status log holds identifiers only, never prose or full URLs (a URL can carry user data):
    // a URL is reduced to its scheme and host, anything else that is not a plain token is dropped.
    private void Record(string code, StatusEventSeverity severity, string? detail)
    {
        string? token = Uri.TryCreate(detail, UriKind.Absolute, out Uri? uri) ? $"{uri.Scheme}:{uri.Host}" : detail;
        bool stable = token is { Length: > 0 and <= 128 } &&
            token.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or ':' or '/');
        _statusLog.Record(new StatusEvent(
            DateTimeOffset.UtcNow,
            "app.webui",
            code,
            "status.app.webui",
            severity,
            new Dictionary<string, StatusArgument> { ["detail"] = StatusArgument.Id(stable ? token : null) }));
    }
}
