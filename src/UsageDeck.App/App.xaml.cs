using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.AppLifecycle;
using UsageDeck.Core.Notifications;
using UsageDeck.Core.Providers;
using UsageDeck.Infrastructure.Compatibility;
using UsageDeck.Infrastructure.Processes;
using UsageDeck.Infrastructure.Providers;
using UsageDeck.Infrastructure.Providers.Amp;
using UsageDeck.Infrastructure.Providers.Antigravity;
using UsageDeck.Infrastructure.Providers.Claude;
using UsageDeck.Infrastructure.Providers.Codex;
using UsageDeck.Infrastructure.Providers.Copilot;
using UsageDeck.Infrastructure.Providers.KimiCode;
using UsageDeck.Infrastructure.Providers.Kiro;
using UsageDeck.Infrastructure.Providers.OpenCodeGo;
using UsageDeck.Infrastructure.Providers.Status;
using UsageDeck.Infrastructure.Providers.TheClawBay;
using UsageDeck.Infrastructure.Providers.Zai;
using UsageDeck.Infrastructure.Security;
using UsageDeck.Infrastructure.Settings;
using Windows.UI.ViewManagement;

namespace UsageDeck.App;

public partial class App : Application, IDisposable
{
    internal static readonly TimeSpan AutomaticUpdateCheckInterval = TimeSpan.FromHours(6);

    private readonly CancellationTokenSource _shutdown = new();
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly HttpClient _httpClient;
    private readonly OpenCodeGoApiKeyResolver _openCodeGoApiKeys;
    private readonly ProviderDiscoveryService _providerDiscovery;
    private readonly NotificationEvaluator _notificationEvaluator = new();
    private readonly WindowsNotificationService _notificationService;
    private readonly SemaphoreSlim _providerStatusRefreshLock = new(1, 1);
    private readonly DispatcherTimer _providerStatusTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private readonly UsageRefreshScheduler _usageRefreshScheduler;
    private readonly UsageFailureConfirmation _usageFailureConfirmation = new();
    private readonly UsageResetRefresh _usageResetRefresh = new();
    private readonly DispatcherTimer _usageConfirmationTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _usageRefreshTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private readonly DispatcherTimer _updateCheckTimer = new() { Interval = AutomaticUpdateCheckInterval };
    private readonly TheClawBayApiKeyResolver _theClawBayApiKeys;
    private readonly ZaiApiKeyResolver _zaiApiKeys;
    private bool _automaticUpdateChecksEnabled;
    private bool _isDisposed;
    private bool _isHighContrastEnabled;
    private bool _isShuttingDown;
    private bool _normalSessionStarted;
    private bool _requiresFirstRun;
    private AppInstance? _mainInstance;
    private ProviderId[] _monitoredStatusProviders = [];
    private AppSettings _usageRefreshSettings;
    private SettingsWindow? _settingsWindow;
    private MainWindow? _window;

    public App()
    {
        this.UnhandledException += this.App_UnhandledException;
        this.InitializeComponent();
        this._dispatcherQueue = DispatcherQueue.GetForCurrentThread();

        ExecutableLocator executableLocator = new();
        AppUpdateChannel defaultUpdateChannel = BuildInformation.IsPrereleaseBuild
            ? AppUpdateChannel.Beta
            : AppUpdateChannel.Stable;
        AppSettingsStore settingsStore = new(defaultUpdateChannel: defaultUpdateChannel);
        AppSettingsLoadResult settings = settingsStore.Load();
        this.InitialSettingsWarning = settings.SafeWarning is null
            ? null
            : settings.RecoveryPath is null
                ? settings.SafeWarning
                : $"{settings.SafeWarning} A recovery copy is available at {settings.RecoveryPath}.";
        this._requiresFirstRun = settings.IsFirstRun;
        this._settingsManager = new AppSettingsManager(settingsStore, settings.Settings);
        this._settingsManager.Changed += this.SettingsManager_Changed;
        this._automaticUpdateChecksEnabled = settings.Settings.CheckForUpdatesAutomatically;
        this._httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        this._zaiApiKeys = new ZaiApiKeyResolver(
            new WindowsCredentialManagerSecretStore(ApplicationIdentity.CredentialTargetPrefix),
            () => this.CurrentSettings.ZaiApiKeyStorage);
        this._openCodeGoApiKeys = new OpenCodeGoApiKeyResolver(
            new WindowsCredentialManagerSecretStore(ApplicationIdentity.CredentialTargetPrefix),
            () => this.CurrentSettings.OpenCodeGoApiKeyStorage);
        this._theClawBayApiKeys = new TheClawBayApiKeyResolver(
            new WindowsCredentialManagerSecretStore(ApplicationIdentity.CredentialTargetPrefix),
            () => this.CurrentSettings.TheClawBayApiKeyStorage);
        this.UpdateService = new AppUpdateService(
            BuildInformation.UpdateRepository,
            settings.Settings.UpdateChannel);
        this.ReleaseNotes = ReleaseNotesReader.Load(
            AppContext.BaseDirectory,
            VersionNumber);
        ProcessSessionFactory processSessionFactory = new();
        PtySessionFactory ptySessionFactory = new();
        CliVersionReader cliVersionReader = new(processSessionFactory);
        TheClawBayCliCommandResolver theClawBayCliCommandResolver = new(executableLocator);
        this._providerDiscovery = new ProviderDiscoveryService(
            executableLocator,
            theClawBayEnvironmentReader: () =>
                Environment.GetEnvironmentVariable(TheClawBayApiKeyResolver.EnvironmentVariableName),
            theClawBayWindowsCredentialPresence: this._theClawBayApiKeys.HasWindowsCredential,
            theClawBayCliCommandResolver: theClawBayCliCommandResolver);
        IUsageProvider[] providers =
        [
            new CodexUsageProvider(
                processSessionFactory,
                new CodexProcessSpecFactory(executableLocator),
                cliVersionReader: cliVersionReader),
            new ClaudeUsageProvider(
                ptySessionFactory,
                executableLocator,
                cliVersionReader: cliVersionReader,
                httpClient: this._httpClient,
                useUsageApi: () => this.CurrentSettings.UseClaudeUsageApi,
                processRunner: processSessionFactory),
            new AntigravityUsageProvider(processSessionFactory, executableLocator, cliVersionReader: cliVersionReader),
            new CopilotUsageProvider(processSessionFactory, executableLocator, cliVersionReader: cliVersionReader),
            new KiroUsageProvider(
                processSessionFactory,
                ptySessionFactory,
                executableLocator,
                cliVersionReader: cliVersionReader),
            new AmpUsageProvider(processSessionFactory, executableLocator, cliVersionReader: cliVersionReader),
            new KimiCodeUsageProvider(this._httpClient, executableLocator, cliVersionReader: cliVersionReader),
            new OpenCodeGoUsageProvider(
                new OpenCodeGoDataLocator(),
                new OpenCodeGoUsageReader(),
                executableLocator,
                cliVersionReader,
                httpClient: this._httpClient,
                apiKeySource: this._openCodeGoApiKeys,
                usageRange: () => this.CurrentSettings.OpenCodeGoUsageRange),
            new ZaiUsageProvider(
                this._httpClient,
                this._zaiApiKeys,
                () => this.CurrentSettings.ZaiRegion),
            new TheClawBayUsageProvider(
                processSessionFactory,
                theClawBayCliCommandResolver,
                this._httpClient,
                this._theClawBayApiKeys,
                () => this.CurrentSettings.TheClawBayUsageSource,
                cliVersionReader),
        ];

        this.RefreshCoordinator = new ProviderRefreshCoordinator(providers, this._shutdown.Token);
        this._usageRefreshScheduler = new UsageRefreshScheduler(
            async (providerId, cancellationToken) =>
            {
                if (!this.CurrentSettings.EnabledProviders.Contains(providerId)
                    || !this._usageFailureConfirmation.CanRefresh(providerId, DateTimeOffset.UtcNow))
                {
                    return;
                }

                ProviderSnapshot snapshot = await this.RefreshCoordinator.RefreshAsync(providerId, cancellationToken);
                this._usageFailureConfirmation.Record(snapshot, DateTimeOffset.UtcNow);
                this._usageResetRefresh.Record(snapshot, DateTimeOffset.UtcNow);
            },
            this._shutdown.Token);
        this._usageRefreshSettings = settings.Settings;
        this.StatusCoordinator = new ProviderStatusCoordinator(
            ProviderStatusSources.Create(this._httpClient),
            this._shutdown.Token);
        this.RefreshCoordinator.SnapshotChanged += this.RefreshCoordinator_SnapshotChanged;
        this.StatusCoordinator.SnapshotChanged += this.StatusCoordinator_SnapshotChanged;
        this._notificationEvaluator.RetainProviders(settings.Settings.EnabledProviders);
        this._notificationService = new WindowsNotificationService();
        this._notificationService.Activated += this.NotificationService_Activated;
        this._notificationService.Initialise();
        this._providerStatusTimer.Tick += this.ProviderStatusTimer_Tick;
        this._usageRefreshTimer.Tick += this.UsageRefreshTimer_Tick;
        this._usageConfirmationTimer.Tick += this.UsageConfirmationTimer_Tick;
        this._updateCheckTimer.Tick += this.UpdateCheckTimer_Tick;
    }

    public ProviderRefreshCoordinator RefreshCoordinator { get; }

    public ProviderStatusCoordinator StatusCoordinator { get; }

    internal AppUpdateService UpdateService { get; private set; }

    internal ReleaseNotesLoadResult ReleaseNotes { get; }

    internal string? InitialSettingsWarning { get; }

    public static string VersionNumber { get; } = BuildInformation.Version;

    private readonly AppSettingsManager _settingsManager;

    public AppSettings CurrentSettings => this._settingsManager.Current;

    internal ProviderDiscoveryService ProviderDiscovery => this._providerDiscovery;

    public event Action<AppSettings>? SettingsChanged;

    public event Action? AccessibilityChanged;

    internal event Action? UpdateStateChanged;

    internal event Action? ProviderStatusStateChanged;

    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args)
    {
        args.Handled = true;
        StartupFailureReporter.ReportAndExit("Opening the Windows interface", args.Exception);
    }

    internal bool IsProviderStatusRefreshInProgress { get; private set; }

#if DEBUG
    internal NotificationDeliveryResult TryShowDebugNotification(DebugNotificationScenario scenario)
    {
        UsageNotificationEvent notification = DebugNotificationSamples.Create(scenario);
        NotificationMessage message = NotificationMessageFormatter.Format(
            notification,
            this.CurrentSettings.UsageValueDisplay);
        return this._notificationService.Show(message);
    }
#endif

    internal NotificationDeliveryStatus GetNotificationDeliveryStatus() =>
        this._notificationService.GetStatus();

    internal NotificationDeliveryResult TryShowTestNotification() =>
        this._notificationService.Show(new NotificationMessage(
            "UsageDeck notifications are ready",
            "Windows can show important usage and provider changes.",
            this.CurrentSettings.DefaultProvider));

    internal static bool IsHighContrastEnabled =>
        Current is App app && app._isHighContrastEnabled;

    public Task UpdateSettingsAsync(
        Func<AppSettings, AppSettings> update,
        CancellationToken cancellationToken = default) =>
        this._settingsManager.UpdateAsync(update, cancellationToken);

    internal Task RefreshUsageProvidersAsync(
        IEnumerable<ProviderId> providerIds,
        CancellationToken cancellationToken = default) =>
        this._usageRefreshScheduler.RefreshNowAsync(providerIds, cancellationToken);

    internal Task PauseNotificationsUntilAsync(
        DateTimeOffset pausedUntilUtc,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset deadlineUtc = pausedUntilUtc.ToUniversalTime();
        if (deadlineUtc <= DateTimeOffset.UtcNow)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pausedUntilUtc),
                "The notification pause deadline must be in the future.");
        }

        return this.UpdateSettingsAsync(
            settings => settings with { NotificationsPausedUntilUtc = deadlineUtc },
            cancellationToken);
    }

    internal Task ResumeNotificationsAsync(CancellationToken cancellationToken = default) =>
        this.UpdateSettingsAsync(
            settings => settings with { NotificationsPausedUntilUtc = null },
            cancellationToken);

    internal void ReportTrayActionFailure(string title, string message) =>
        _ = this._notificationService.Show(new NotificationMessage(
            title,
            message,
            this.CurrentSettings.DefaultProvider));

    internal async Task SetStartAtSignInAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        bool previouslyEnabled = this.CurrentSettings.StartAtSignIn;
        if (enabled == previouslyEnabled)
        {
            return;
        }

        WindowsStartupRegistration.SetEnabled(enabled);
        try
        {
            await this.UpdateSettingsAsync(
                settings => settings with { StartAtSignIn = enabled },
                cancellationToken);
        }
        catch (Exception saveException)
        {
            try
            {
                WindowsStartupRegistration.SetEnabled(previouslyEnabled);
            }
            catch (InvalidOperationException rollbackException)
            {
                throw new InvalidOperationException(
                    "Windows changed the start-up registration, but UsageDeck could not save the matching setting.",
                    new AggregateException(saveException, rollbackException));
            }

            throw;
        }
    }

    internal async Task CompleteFirstRunAsync(
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await this._settingsManager.UpdateAsync(_ => settings, cancellationToken);

        this._requiresFirstRun = false;
        this.StartNormalSession();
    }

    internal void PreviewFirstRunTheme(AppThemePreference theme) =>
        this._window?.PreviewFirstRunTheme(theme);

    internal ZaiCredentialStatus GetZaiCredentialStatus() => this._zaiApiKeys.GetStatus();

    internal void SaveZaiApiKey(string apiKey)
    {
        this._zaiApiKeys.Save(apiKey);
        this.RequestUsageProviderRefresh(ProviderId.Zai);
    }

    internal void DeleteZaiApiKey()
    {
        this._zaiApiKeys.Delete();
        this.RequestUsageProviderRefresh(ProviderId.Zai);
    }

    internal OpenCodeGoCredentialStatus GetOpenCodeGoCredentialStatus() => this._openCodeGoApiKeys.GetStatus();

    internal void SaveOpenCodeGoApiKey(string apiKey)
    {
        this._openCodeGoApiKeys.Save(apiKey);
        this.RequestUsageProviderRefresh(ProviderId.OpenCodeGo);
    }

    internal void DeleteOpenCodeGoApiKey()
    {
        this._openCodeGoApiKeys.Delete();
        this.RequestUsageProviderRefresh(ProviderId.OpenCodeGo);
    }

    internal TheClawBayCredentialStatus GetTheClawBayCredentialStatus() =>
        this._theClawBayApiKeys.GetStatus();

    internal void SaveTheClawBayApiKey(string apiKey)
    {
        this._theClawBayApiKeys.Save(apiKey);
        this.RequestUsageProviderRefresh(ProviderId.TheClawBay);
    }

    internal void DeleteTheClawBayApiKey()
    {
        this._theClawBayApiKeys.Delete();
        this.RequestUsageProviderRefresh(ProviderId.TheClawBay);
    }

    public void ShowSettingsWindow(string? pageTag = null)
    {
        this._settingsWindow ??= new SettingsWindow();
        if (pageTag is not null)
        {
            this._settingsWindow.SelectPage(pageTag);
        }

        this._settingsWindow.RefreshProviderVersions();
        this._settingsWindow.AppWindow.Show();
        this._settingsWindow.Activate();
    }

    public static ElementTheme ToElementTheme(AppThemePreference preference) => preference switch
    {
        AppThemePreference.Light => ElementTheme.Light,
        AppThemePreference.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    public static void ApplyWindowAppearance(
        Window window,
        FrameworkElement themedRoot,
        UIElement solidBackground,
        AppSettings settings)
    {
        themedRoot.RequestedTheme = ToElementTheme(settings.Theme);
        if (settings.UseTranslucentBackground && !IsHighContrastEnabled)
        {
            window.SystemBackdrop ??= new MicaBackdrop();
            solidBackground.Visibility = Visibility.Collapsed;
            return;
        }

        window.SystemBackdrop = null;
        solidBackground.Visibility = Visibility.Visible;
    }

    public static void ApplyCaptionButtonColours(Window window, FrameworkElement themedRoot)
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        Windows.UI.Color foreground = IsHighContrastEnabled
            ? new UISettings().GetColorValue(UIColorType.Foreground)
            : themedRoot.ActualTheme == ElementTheme.Dark
                ? Windows.UI.Color.FromArgb(255, 255, 255, 255)
                : Windows.UI.Color.FromArgb(255, 0, 0, 0);

        window.AppWindow.TitleBar.ButtonForegroundColor = foreground;
        window.AppWindow.TitleBar.ButtonInactiveForegroundColor =
            Windows.UI.Color.FromArgb(153, foreground.R, foreground.G, foreground.B);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        AppActivationArguments activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        AppInstance mainInstance = AppInstance.FindOrRegisterForKey(ApplicationIdentity.MainInstanceKey);
        if (!mainInstance.IsCurrent)
        {
            try
            {
                await mainInstance.RedirectActivationToAsync(activation);
            }
            finally
            {
                Environment.Exit(0);
            }

            return;
        }

        this._mainInstance = mainInstance;
        this._mainInstance.Activated += this.MainInstance_Activated;
        if (activation.Kind == ExtendedActivationKind.StartupTask && !this._requiresFirstRun)
        {
            this.StartNormalSession(showWindow: false);
        }
        else
        {
            this.ShowPrimaryWindow();
        }
    }

    internal async Task RefreshProviderStatusesAsync(CancellationToken cancellationToken = default)
    {
        if (!this.CurrentSettings.IsStatusMonitoringEnabled)
        {
            return;
        }

        await this._providerStatusRefreshLock.WaitAsync(cancellationToken);
        try
        {
            if (!this.CurrentSettings.IsStatusMonitoringEnabled)
            {
                return;
            }

            this.IsProviderStatusRefreshInProgress = true;
            this.NotifyProviderStatusStateChanged();
            await this.StatusCoordinator.RefreshAsync(
                this.CurrentSettings.EnabledProviders,
                cancellationToken);
        }
        finally
        {
            this.IsProviderStatusRefreshInProgress = false;
            this.NotifyProviderStatusStateChanged();
            this._providerStatusRefreshLock.Release();
        }
    }

    private async Task CheckForAppUpdateInBackgroundAsync()
    {
        AppUpdateService updateService = this.UpdateService;
        if (!updateService.CanCheckForUpdates)
        {
            return;
        }

        try
        {
            await updateService.CheckForUpdatesAsync(this._shutdown.Token);
            if (ReferenceEquals(updateService, this.UpdateService))
            {
                this.NotifyUpdateStateChanged();
            }
        }
        catch (OperationCanceledException) when (this._shutdown.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (AppUpdateService.IsExpectedFailure(exception))
        {
            // Update availability must never prevent the usage monitor from starting.
        }
    }

    private void MainInstance_Activated(object? sender, AppActivationArguments args) =>
        _ = this._dispatcherQueue.TryEnqueue(() =>
        {
            if (args.Kind == ExtendedActivationKind.StartupTask)
            {
                if (!this._normalSessionStarted && !this._requiresFirstRun)
                {
                    this.StartNormalSession(showWindow: false);
                }

                return;
            }

            this.ShowPrimaryWindow();
        });

    private void NotificationService_Activated(ProviderId? providerId) =>
        _ = this._dispatcherQueue.TryEnqueue(() => this.ShowPrimaryWindow(providerId));

    private void RefreshCoordinator_SnapshotChanged(object? sender, ProviderSnapshot snapshot)
    {
        // Evaluate and deliver together on the UI thread so queued results use the latest settings.
        _ = this._dispatcherQueue.TryEnqueue(() =>
        {
            AppSettings settings = this.CurrentSettings;
            IReadOnlyList<UsageNotificationEvent> notifications = EvaluateUsageNotifications(
                this._notificationEvaluator, snapshot, settings, DateTimeOffset.UtcNow);
            this.ShowNotifications(notifications, settings.UsageValueDisplay);
        });
    }

    private void StatusCoordinator_SnapshotChanged(
        object? sender,
        ProviderServiceStatusSnapshot snapshot)
    {
        _ = this._dispatcherQueue.TryEnqueue(() =>
        {
            AppSettings settings = this.CurrentSettings;
            IReadOnlyList<UsageNotificationEvent> notifications = EvaluateStatusNotifications(
                this._notificationEvaluator, snapshot, settings, DateTimeOffset.UtcNow);
            this.ShowNotifications(notifications, settings.UsageValueDisplay);
        });
    }

    internal static IReadOnlyList<UsageNotificationEvent> EvaluateUsageNotifications(
        NotificationEvaluator evaluator,
        ProviderSnapshot snapshot,
        AppSettings settings,
        DateTimeOffset now) =>
        settings.EnabledProviders.Contains(snapshot.ProviderId)
            ? evaluator.EvaluateUsage(
                snapshot,
                CreateNotificationOptions(settings, snapshot.ProviderId, now))
            : [];

    internal static IReadOnlyList<UsageNotificationEvent> EvaluateStatusNotifications(
        NotificationEvaluator evaluator,
        ProviderServiceStatusSnapshot snapshot,
        AppSettings settings,
        DateTimeOffset now) =>
        settings.IsStatusMonitoringEnabled && settings.EnabledProviders.Contains(snapshot.ProviderId)
            ? evaluator.EvaluateStatus(
                snapshot,
                CreateNotificationOptions(settings, snapshot.ProviderId, now))
            : [];

    private void ShowNotifications(
        IReadOnlyList<UsageNotificationEvent> notifications,
        UsageValueDisplayMode displayMode) =>
        DeliverNotifications(this._notificationEvaluator, notifications, displayMode, this._notificationService.Show);

    internal static void DeliverNotifications(
        NotificationEvaluator evaluator,
        IReadOnlyList<UsageNotificationEvent> notifications,
        UsageValueDisplayMode displayMode,
        Func<NotificationMessage, NotificationDeliveryResult> show)
    {
        foreach (UsageNotificationEvent notification in notifications)
        {
            NotificationDeliveryResult result = show(NotificationMessageFormatter.Format(notification, displayMode));
            if (!result.WasDelivered)
            {
                evaluator.ReportDeliveryFailure(notification);
            }
        }
    }

    private static NotificationEvaluationOptions CreateNotificationOptions(
        AppSettings settings,
        ProviderId providerId,
        DateTimeOffset now)
    {
        if (!NotificationPause.AllowsDelivery(settings, now))
        {
            return new NotificationEvaluationOptions(
                [],
                notifyLimitResets: false,
                notifyResetCredits: false,
                notifyProviderStatusChanges: false,
                notifyProviderConnectionChanges: false);
        }

        ProviderNotificationSettings providerNotifications = settings.GetProviderNotifications(providerId);
        List<int> thresholds = [];
        if (providerNotifications.LimitThresholds.HasFlag(LimitNotificationThresholds.Remaining20))
        {
            thresholds.Add(20);
        }

        if (providerNotifications.LimitThresholds.HasFlag(LimitNotificationThresholds.Remaining10))
        {
            thresholds.Add(10);
        }

        if (providerNotifications.LimitThresholds.HasFlag(LimitNotificationThresholds.Remaining5))
        {
            thresholds.Add(5);
        }

        if (providerNotifications.LimitThresholds.HasFlag(LimitNotificationThresholds.Exhausted))
        {
            thresholds.Add(0);
        }

        return new NotificationEvaluationOptions(
            thresholds,
            providerNotifications.NotifyLimitResets,
            providerNotifications.NotifyResetCredits,
            providerNotifications.NotifyStatusChanges,
            providerNotifications.NotifyConnectionChanges);
    }

    private void SettingsManager_Changed(AppSettings settings)
    {
        bool automaticUpdateChecksWereEnabled = this._automaticUpdateChecksEnabled;
        this._automaticUpdateChecksEnabled = settings.CheckForUpdatesAutomatically;
        bool updateChannelChanged = this.UpdateService.Channel != settings.UpdateChannel;
        if (updateChannelChanged)
        {
            this.UpdateService = new AppUpdateService(
                BuildInformation.UpdateRepository,
                settings.UpdateChannel);
            this.NotifyUpdateStateChanged();
        }

        if (this._normalSessionStarted)
        {
            this.ConfigureProviderStatusMonitoring(settings);
            this.ConfigureUsageRefreshing(settings);
        }

        this._notificationEvaluator.RetainProviders(settings.EnabledProviders);
        foreach (ProviderId providerId in settings.EnabledProviders)
        {
            this._notificationEvaluator.UpdateRecoveryOptions(providerId,
                CreateNotificationOptions(settings, providerId, DateTimeOffset.UtcNow));
        }
        this.SettingsChanged?.Invoke(settings);
        if (this._normalSessionStarted)
        {
            bool checkImmediately = settings.CheckForUpdatesAutomatically
                && (!automaticUpdateChecksWereEnabled || updateChannelChanged);
            this.ConfigureAutomaticUpdateChecks(settings, checkImmediately);
        }
    }

    private void ConfigureAutomaticUpdateChecks(AppSettings settings, bool checkImmediately = false)
    {
        if (!settings.CheckForUpdatesAutomatically || !this.UpdateService.CanCheckForUpdates)
        {
            this._updateCheckTimer.Stop();
            return;
        }

        if (!this._updateCheckTimer.IsEnabled)
        {
            this._updateCheckTimer.Start();
        }

        if (checkImmediately)
        {
            _ = this.CheckForAppUpdateInBackgroundAsync();
        }
    }

    private void ConfigureProviderStatusMonitoring(AppSettings settings, bool forceRefresh = false)
    {
        ProviderId[] enabledProviders = settings.EnabledProviders.ToArray();
        bool providersChanged = !this._monitoredStatusProviders.SequenceEqual(enabledProviders);
        this._monitoredStatusProviders = enabledProviders;

        if (!settings.IsStatusMonitoringEnabled)
        {
            this._providerStatusTimer.Stop();
            this._notificationEvaluator.ResetStatus();
            this.NotifyProviderStatusStateChanged();
            return;
        }

        if (!this._providerStatusTimer.IsEnabled)
        {
            this._providerStatusTimer.Start();
            forceRefresh = true;
        }

        if (forceRefresh || providersChanged)
        {
            _ = this.RefreshProviderStatusesInBackgroundAsync();
        }
    }

    private async void ProviderStatusTimer_Tick(object? sender, object e) =>
        await this.RefreshProviderStatusesInBackgroundAsync();

    private async void UsageRefreshTimer_Tick(object? sender, object e) =>
        await this.RefreshUsageAutomaticallyInBackgroundAsync();

    private async void UsageConfirmationTimer_Tick(object? sender, object e)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        IReadOnlyList<ProviderId> enabledProviders = this.CurrentSettings.EnabledProviders;
        ProviderId[] providers =
        [
            .. this._usageFailureConfirmation.TakeDueProviders(enabledProviders, now),
            .. this._usageResetRefresh.TakeDueProviders(enabledProviders, now),
        ];
        try
        {
            await this._usageRefreshScheduler.RefreshAutomaticallyAsync(providers, this._shutdown.Token);
        }
        catch (OperationCanceledException) when (this._shutdown.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Usage confirmation stopped unexpectedly: {exception.GetType().Name}.");
        }
    }

    private async void UpdateCheckTimer_Tick(object? sender, object e) =>
        await this.CheckForAppUpdateInBackgroundAsync();

    private async Task RefreshProviderStatusesInBackgroundAsync()
    {
        try
        {
            await this.RefreshProviderStatusesAsync(this._shutdown.Token);
        }
        catch (OperationCanceledException) when (this._shutdown.IsCancellationRequested)
        {
        }
    }

    private async Task RefreshUsageAutomaticallyInBackgroundAsync()
    {
        try
        {
            await this._usageRefreshScheduler.RefreshAutomaticallyAsync(
                UsageRefreshScope.AutomaticProviders(this.CurrentSettings),
                this._shutdown.Token);
        }
        catch (OperationCanceledException) when (this._shutdown.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Automatic provider refresh stopped unexpectedly: {exception.GetType().Name}.");
        }
    }

    private async Task RefreshUsageNowInBackgroundAsync(IEnumerable<ProviderId> providerIds)
    {
        try
        {
            await this._usageRefreshScheduler.RefreshNowAsync(providerIds, this._shutdown.Token);
        }
        catch (OperationCanceledException) when (this._shutdown.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Requested provider refresh stopped unexpectedly: {exception.GetType().Name}.");
        }
    }

    private void ConfigureUsageRefreshing(AppSettings settings, bool forceRefresh = false)
    {
        IReadOnlyCollection<ProviderId> affectedProviders = forceRefresh
            ? UsageRefreshScope.AutomaticProviders(settings)
            : UsageRefreshChangeDetector.AffectedProviders(
                this._usageRefreshSettings,
                settings);
        this._usageRefreshSettings = settings;
        this._usageRefreshTimer.Interval = TimeSpan.FromMinutes(settings.RefreshIntervalMinutes);

        if (!this._usageRefreshTimer.IsEnabled)
        {
            this._usageRefreshTimer.Start();
            this._usageConfirmationTimer.Start();
            affectedProviders = UsageRefreshScope.AutomaticProviders(settings);
        }

        _ = this.RefreshUsageNowInBackgroundAsync(affectedProviders);
    }

    private void RequestUsageProviderRefresh(ProviderId providerId)
    {
        if (this._normalSessionStarted && this.CurrentSettings.EnabledProviders.Contains(providerId))
        {
            _ = this.RefreshUsageNowInBackgroundAsync((ProviderId[])[providerId]);
        }
    }

    private void NotifyProviderStatusStateChanged()
    {
        if (this._dispatcherQueue.HasThreadAccess)
        {
            this.ProviderStatusStateChanged?.Invoke();
            return;
        }

        _ = this._dispatcherQueue.TryEnqueue(() => this.ProviderStatusStateChanged?.Invoke());
    }

    internal void SetHighContrastEnabled(bool enabled)
    {
        if (!this._dispatcherQueue.HasThreadAccess)
        {
            _ = this._dispatcherQueue.TryEnqueue(() => this.SetHighContrastEnabled(enabled));
            return;
        }

        if (this._isHighContrastEnabled == enabled)
        {
            return;
        }

        this._isHighContrastEnabled = enabled;
        this._window?.RefreshAppearance(this.CurrentSettings);
        this._settingsWindow?.RefreshAppearance(this.CurrentSettings);
        this.AccessibilityChanged?.Invoke();
    }

    private void ShowPrimaryWindow(ProviderId? providerId = null)
    {
        if (this._requiresFirstRun)
        {
            this.ShowFirstRunPage();
            return;
        }

        this.StartNormalSession(providerId);
    }

    private void ShowFirstRunPage()
    {
        this._window ??= new MainWindow(isFirstRun: true);
        this._window.ShowFirstRunPage();
        this._window.AppWindow.Show();
        this._window.Activate();
    }

    private void StartNormalSession(ProviderId? providerId = null, bool showWindow = true)
    {
        bool isStarting = !this._normalSessionStarted;
        this._normalSessionStarted = true;
        this.PrepareMainWindow(providerId, showWindow);
        if (!isStarting)
        {
            return;
        }

        this.ConfigureProviderStatusMonitoring(this.CurrentSettings, forceRefresh: true);
        this.ConfigureUsageRefreshing(this.CurrentSettings, forceRefresh: true);
        this.ConfigureAutomaticUpdateChecks(this.CurrentSettings, checkImmediately: true);
    }

    private void PrepareMainWindow(ProviderId? providerId, bool showWindow)
    {
        this._window ??= new MainWindow(isFirstRun: false);
        this._window.ShowMainPage(providerId);

        if (showWindow)
        {
            this._window.AppWindow.Show();
            this._window.Activate();
        }
    }

    public void Shutdown()
    {
        if (this._isShuttingDown)
        {
            return;
        }

        this._isShuttingDown = true;
        this._shutdown.Cancel();
        this._providerStatusTimer.Stop();
        this._usageRefreshTimer.Stop();
        this._usageConfirmationTimer.Stop();
        this._updateCheckTimer.Stop();
        this._settingsWindow?.PrepareForShutdown();
        this._window?.PrepareForShutdown();
        this.Exit();
        this.Dispose();
    }

    internal void RestartForUpdate()
    {
        this.UpdateService.PrepareUpdateAndRestart();
        this.Shutdown();
    }

    internal void NotifyUpdateStateChanged() => this.UpdateStateChanged?.Invoke();

    public void Dispose()
    {
        if (this._isDisposed)
        {
            return;
        }

        this._isDisposed = true;
        this.UnhandledException -= this.App_UnhandledException;
        if (this._mainInstance is not null)
        {
            this._mainInstance.Activated -= this.MainInstance_Activated;
        }

        this.RefreshCoordinator.SnapshotChanged -= this.RefreshCoordinator_SnapshotChanged;
        this.StatusCoordinator.SnapshotChanged -= this.StatusCoordinator_SnapshotChanged;
        this._providerStatusTimer.Tick -= this.ProviderStatusTimer_Tick;
        this._usageRefreshTimer.Tick -= this.UsageRefreshTimer_Tick;
        this._usageConfirmationTimer.Tick -= this.UsageConfirmationTimer_Tick;
        this._updateCheckTimer.Tick -= this.UpdateCheckTimer_Tick;
        this._notificationService.Activated -= this.NotificationService_Activated;
        this._notificationService.Dispose();

        this._settingsManager.Dispose();
        this._openCodeGoApiKeys.Dispose();
        this._theClawBayApiKeys.Dispose();
        this._zaiApiKeys.Dispose();
        this._httpClient.Dispose();

        this._shutdown.Dispose();
        GC.SuppressFinalize(this);
    }
}
