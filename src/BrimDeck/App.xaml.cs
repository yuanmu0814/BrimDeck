using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

public partial class App : Application
{
    private Mutex? _mutex;
    private EventWaitHandle? _settingsEvent;
    private RegisteredWaitHandle? _listener;
    private TrayIcon? _tray;
    private SettingsWindow? _settingsWindow;
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(400) };
    public DeckSettings Settings { get; private set; } = new();
    public SettingsStore Store { get; private set; } = null!;
    public UsageService Usage { get; private set; } = null!;
    public ProviderSecrets Secrets { get; private set; } = null!;
    public Pricing Prices { get; private set; } = null!;
    public AppUpdates Updates { get; internal set; } = null!;
    // The main panel. It owns the tray icon, reads the usage data and takes the settings preview; every other chosen
    // monitor gets a panel that shows the same data.
    public MainWindow Deck { get; private set; } = null!;
    private readonly Dictionary<string, MainWindow> _otherDecks = [];
    public IEnumerable<MainWindow> Decks => _otherDecks.Values.Prepend(Deck);
    public IReadOnlyList<DisplayInfo> Displays { get; private set; } = [];
    private bool _arrangePending;
    // Every panel shows the one set of players, and their lyrics are looked up once.
    internal MediaSessions? Media { get; private set; }
    internal event Action? MediaChanged;
    internal LyricsService Lyrics { get; private set; } = null!;
    // A window being dragged by its title bar or edge; the panels do not open on it (see MainWindow.TrackPointer).
    internal WindowDrags WindowDrags { get; private set; } = null!;
    private readonly HashSet<MainWindow> _presentingMedia = [], _presentingSystemAudio = [];
    // The system monitor page's readings, shared by every panel; created when a panel first shows the page.
    internal SystemSampler? Monitor { get; private set; }
    internal event Action<MonitorSnapshot>? MonitorUpdated;
    private readonly HashSet<MainWindow> _presentingMonitor = [], _stripMonitor = [];
    // The panels whose open monitor page shows the power line (PresentMonitor): the power is read for those, and for a row that chose it.
    private readonly HashSet<MainWindow> _presentingPower = [];
    // The panels whose collapsed row shows readings or is only hidden for now (the panel open, a notice in it, PresentMonitor): the
    // temperatures the row shows are read for these, so a row shown again has them in its first readings and not a dash.
    private readonly HashSet<MainWindow> _heldStrip = [];
    public CancellationTokenSource Lifetime { get; } = new();
    public bool Exiting { get; private set; }

    // Tooltip delays are not inherited, so the defaults are replaced for every element before any window exists.
    // The system hover time on some machines is a full second; every tooltip here opens after the same short pause.
    static App()
    {
        System.Windows.Controls.ToolTipService.InitialShowDelayProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(120));
        System.Windows.Controls.ToolTipService.BetweenShowDelayProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(400));
        System.Windows.Controls.ToolTipService.ShowDurationProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(20000));
    }

    // The element whose tooltip opens next (OnStartup).
    private WeakReference<DependencyObject>? _toolTipOwner;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Menus and tooltips take the text rendering of what they open from as they open (PanelTheme.Text). A tooltip opened by
        // the service has no placement target, so its owner is noted as the service raises ToolTipOpening on it.
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.ToolTipOpeningEvent,
            new System.Windows.Controls.ToolTipEventHandler((_, args) => _toolTipOwner = new WeakReference<DependencyObject>((DependencyObject)args.OriginalSource)), true);
        EventManager.RegisterClassHandler(typeof(System.Windows.Controls.ToolTip), System.Windows.Controls.ToolTip.OpenedEvent, new RoutedEventHandler((sender, _) =>
        {
            var tip = (System.Windows.Controls.ToolTip)sender;
            PanelTheme.Text(tip, tip.PlacementTarget ?? (_toolTipOwner?.TryGetTarget(out var owner) == true ? owner : null));
        }));
        EventManager.RegisterClassHandler(typeof(System.Windows.Controls.ContextMenu), System.Windows.Controls.ContextMenu.OpenedEvent,
            new RoutedEventHandler((sender, _) => PanelTheme.Text((System.Windows.Controls.ContextMenu)sender, ((System.Windows.Controls.ContextMenu)sender).PlacementTarget)));
        Resources[SystemParameters.VerticalScrollBarWidthKey] = 7.0;
        var suffix = Environment.UserName;
        var eventName = "Local\\BrimDeck.Settings." + suffix;
        _mutex = new Mutex(true, "Local\\BrimDeck.Instance." + suffix, out var first);
        if (!first)
        {
            try { using var existing = EventWaitHandle.OpenExisting(eventName); existing.Set(); } catch (WaitHandleCannotBeOpenedException) { }
            Shutdown(); return;
        }
        SetCurrentProcessExplicitAppUserModelID("BrimDeck.Desktop");
        try
        {
            if (LocalDataFolder.Current.Initialize() is { } warning)
                MessageBox.Show(warning, "BrimDeck", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Text.Json.JsonException or InvalidDataException)
        {
            MessageBox.Show(Loc.T("无法打开 BrimDeck 数据目录。请检查目录并重新启动。", "Check the BrimDeck data folder and restart.") + Environment.NewLine + ex.Message,
                "BrimDeck", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }
        RecordCrashes();
        var folder = BrimDeck.Core.LocalDataFolder.Current.Root;
        Store = new SettingsStore(folder); Settings = Store.Load();
        Profiles.Normalize(Settings);
        ReturnFromRule();
        if (Settings.NvidiaDisplayCompatibility) Native.Direct3D9Block.Install();
        RowFrames.Use(MemoryPlan);
        UsbTemperatureAccess.Enabled = Settings.UsbTemperatureServiceEnabled;
        // Before anything is read: a reading left unanswered when the last run ended stops now (SensorGuard).
        SensorGuard.Start(folder);
        UseLanguage();
        PanelTheme.Use(Settings);
        ScheduleDaylight();
        // "跟随系统" follows the Windows app theme while BrimDeck runs.
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemThemeChanged;
        // The language a first start takes from Windows is kept, even if the display language changes later.
        if (Store.IsFirstStart) FlushSettings();
        try
        {
            Settings.LaunchAtStartup = StartupRegistration.IsEnabled();
            // When moving from the old EXE to an installed copy, keep an enabled startup entry at the new stable path.
            if (Settings.LaunchAtStartup) StartupRegistration.SetEnabled(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        Prices = new Pricing(folder);
        Updates = new AppUpdates(BrimDeck.Updates.GitHubUpdates.Create(folder), folder);
        Secrets = new ProviderSecrets(folder);
        Lyrics = new LyricsService(appleLyricsFile: Path.Combine(folder, "apple-music-lyrics.json"));
        Usage = new UsageService(new DesktopSources(), secrets: Secrets, quotaCache: Path.Combine(folder, ClaudeQuotaCache.FileName),
            kimiQuotaCache: Path.Combine(folder, KimiQuotaCache.FileName));
        WindowDrags = new WindowDrags();
        Deck = new MainWindow(this); MainWindow = Deck;
        Displays = Native.Displays.Current(); AssignDisplays();
        Deck.Show();
        ApplyActivitySettings();
        Microsoft.Win32.SystemEvents.PowerModeChanged += ActivityPowerChanged;
        InitializeHotkeys();
        _dataKey = DataKey();
        ApplyProfileRules();
        StartBackgroundUpdates();
        // Only for a user who has the monitor page with its power line: the rest never open it.
        if (Settings.MonitorPage && Settings.MonitorPower) PowerWarm.Start(Dispatcher);
        WarmSettingsWriter();
        DisplayPower.Install(Dispatcher);
        _save.Tick += (_, _) => FlushSettings();
        ApplyTray();
        _settingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
        _listener = ThreadPool.RegisterWaitForSingleObject(_settingsEvent, (_, _) => Dispatcher.BeginInvoke(ShowFromRelaunch), null, Timeout.Infinite, false);
        if (e.Args.Contains("--settings")) OpenSettings();
        // A portable update that kept this version says why on the About page.
        else if (Updates.RestartFailed) OpenUpdateSettings();
        if (e.Args.Contains("--allow-usb-temperatures")) _ = AllowUsbTemperaturesAsync();
    }

    private async Task AllowUsbTemperaturesAsync()
    {
        try { await UsbTemperatureAccess.EnableAsync(); Settings.UsbTemperatureServiceEnabled = true; FlushSettings(); OpenSettings(); _settingsWindow?.ShowPage(SettingsWindow.MonitorSettingsPage); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or OperationCanceledException or TimeoutException)
        { OpenSettings(); _settingsWindow?.ShowPage(SettingsWindow.MonitorSettingsPage); }
    }
    // A resident app must not vanish without a trace. Unhandled errors are appended to crash.log in the data folder;
    // errors on the UI thread are logged and the app keeps running, and unobserved task errors are only logged.
    private void RecordCrashes()
    {
        var log = Path.Combine(BrimDeck.Core.LocalDataFolder.Current.Root, "crash.log");
        void Write(object error)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                // The log keeps only recent entries.
                if (File.Exists(log) && new FileInfo(log).Length > 1_048_576) File.Delete(log);
                File.AppendAllText(log, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {ApplicationVersion.Current}\n{error}\n\n");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        DispatcherUnhandledException += (_, args) => { Write(args.Exception); args.Handled = !Exiting; };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Write(args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) => { Write(args.Exception); args.SetObserved(); };
    }
    // Names used by XAML templates follow the language through these resources.
    private void UseLanguage()
    {
        Loc.Use(Settings.Language);
        Resources["PinSourceName"] = Loc.T("固定显示", "Pin");
        Resources["UnpinSourceName"] = Loc.T("取消固定", "Unpin");
    }
    internal void OpenSettingsPage(int page) { OpenSettings(); _settingsWindow?.ShowPage(page); }
    public void OpenSettings() => ShowSettings(false);
    internal void OpenActivitySettings()
    {
        ShowSettings(false);
        _settingsWindow?.ShowPage(3);
    }
    // Starting BrimDeck while it runs shows the hidden panels as well as the settings, so the panels come back even without
    // the tray icon.
    private void ShowFromRelaunch()
    {
        if (Exiting) return;
        SetUserHidden(false); OpenSettings();
    }
    // Adds or removes the tray icon to match the settings.
    private void ApplyTray()
    {
        if (Settings.ShowTrayIcon && _tray is null) _tray = new TrayIcon(Deck, OpenSettings, ExitApplication, ToggleHidden, () => UserHidden, ToggleClickThrough, () => Settings.ClickThrough,
            () => Settings.Profiles.Count < 2 ? [] : Settings.Profiles.Select(profile => (Profiles.Name(profile), profile.Id == Settings.CurrentProfile, (Action)(() => ChooseProfile(profile.Id)))).ToList(), ReclaimMemory);
        else if (!Settings.ShowTrayIcon && _tray is not null) { _tray.Dispose(); _tray = null; }
    }
    // The panel ends a collapsed preview when the pointer reaches it. The settings window clears its own preview state; the
    // panel is resumed either way, in case the two disagree (ResumeAfterPreview does nothing when no preview is on).
    internal void EndPreviewFromDeck()
    {
        _settingsWindow?.EndPreview();
        foreach (var deck in Decks.ToList()) deck.ResumeAfterPreview();
    }
    // The panel's update dot opens the About page with the update dialog.
    internal void OpenUpdateSettings() => ShowSettings(true);
    // After an update the gear's dot opens the About page with the What's new window.
    internal void OpenReleaseNotes() => ShowSettings(false, notes: true);
    private void ShowSettings(bool update, bool notes = false)
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(this);
            // What the window built is garbage once it closes: given back like a panel's after it collapses.
            _settingsWindow.Closed += (_, _) => { _settingsWindow = null; RequestTrim(); };
            _settingsWindow.Show();
            if (Store.LoadWarning is { } warning) _settingsWindow.SaveStatus(warning, true);
        }
        if (_settingsWindow.WindowState == WindowState.Minimized) _settingsWindow.WindowState = WindowState.Normal;
        _settingsWindow.Activate();
        _ = notes ? _settingsWindow.ShowReleaseNotesAsync() : update ? _settingsWindow.ShowUpdateNoticeAsync() : _settingsWindow.CheckUpdatesOnOpenAsync();
    }
    public void UpdateSettings(DeckSettings settings)
    {
        foreach (var previous in Settings.Apps)
        {
            var next = settings.Entry(previous.InstanceId);
            if (previous.SecretRevision != Guid.Empty && (next is null || next.QuotaSource != previous.QuotaSource))
            {
                try { Secrets.Delete(previous.InstanceId); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                { _settingsWindow?.SaveStatus(Loc.T("密钥文件无法更新，请检查本机设置目录后重试。", "The key file could not be updated. Check the local settings folder and try again."), true); return; }
            }
        }
        bool syncEnabled = settings.UsageAutoSync && !Settings.UsageAutoSync;
        // A new collapsed style morphs every panel's surface into its form (MainWindow.MorphShape).
        var styles = Decks.ToDictionary(deck => deck, deck => deck.PanelSettings.Style);
        bool profileChanged = Settings.CurrentProfile != settings.CurrentProfile;
        _profileSettings.Clear();
        settings.Normalize(); Settings = settings;
        RefreshHoldingRule();
        RowFrames.Use(MemoryPlan);
        UsbTemperatureAccess.Enabled = settings.UsbTemperatureServiceEnabled;
        ApplyHotkeys();
        ApplyTray();
        // A panel whose collapsed row changes asks again as it is built (PresentMonitor).
        UpdateMonitorExtras();
        // Statuses and notes are worded when the data is read, so a new language reads the data again.
        bool languageChanged = Loc.Normalize(settings.Language) != Loc.Language;
        if (languageChanged) UseLanguage();
        PanelTheme.Use(settings);
        ScheduleDaylight();
        AssignDisplays();
        ApplyToDecks(styles);
        bool dataChanged = _dataKey != DataKey();
        _dataKey = DataKey();
        ApplyActivitySettings();
        QueueSave();
        CollapsedChanged();
        ApplyProfileRules();
        if (profileChanged) _settingsWindow?.ProfilesChanged();
        if (dataChanged || syncEnabled || languageChanged) _ = Deck.RefreshAutomaticallyAsync(queueIfBusy: true);
    }
    // The settings window's size group follows changes made on the panel (a drag, or content that changed the auto width).
    internal void CollapsedChanged() => _settingsWindow?.CollapsedChanged();
    private void SystemThemeChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (Exiting) return;
            // High contrast turned on or off, or its scheme changed, shows the system's colors on the panel (PanelLook.HighContrast).
            if (ShownSettings.Append(Settings).Any(settings => PanelThemes.NormalizeId(settings.PanelTheme) == PanelThemes.SystemId)
                || SystemParameters.HighContrast || Decks.Any(deck => deck.Look.HighContrast))
                ApplyPanelTheme(systemChanged: true);
            // The theme page's "System" card shows the Windows mode whichever theme is chosen.
            else _settingsWindow?.PanelThemeChanged(onlyThemePage: true);
        });
    }
    // Makes the chosen panel theme current (reading the theme folder again when asked) and repaints every panel if it changed.
    // When Windows switches "system" between dark and light, a preset clock gradient carries over as it does when a theme is chosen.
    internal void ApplyPanelTheme(bool reload = false, bool systemChanged = false)
    {
        var previous = PanelTheme.Current;
        bool wasHigh = PanelTheme.HighContrast;
        bool changed = PanelTheme.Use(Settings, reload, systemChanged);
        // A panel that shows another profile has a look of its own, which changes on its own.
        var own = Decks.Where(deck => deck.UseLook(reload, systemChanged)).ToList();
        ScheduleDaylight();
        if (!changed && own.Count == 0) return;
        // Into or out of high contrast the theme itself has not changed, so the clock's gradient stays as the user left it.
        if (changed && systemChanged && !wasHigh && !PanelTheme.HighContrast && PanelThemes.CarryGradient(previous, PanelTheme.Current, Settings)) QueueSave();
        foreach (var deck in Decks.ToList()) if (changed || own.Contains(deck)) deck.ApplySettings();
        if (changed && !reload) _settingsWindow?.PanelThemeChanged();
    }
    // A theme with a night look changes look at its hours (PanelThemes.IsNight): the timer is set for the next change, and at
    // most ten minutes ahead, so a clock changed by hand or a machine that slept past the hour catches up soon after. The switch
    // carries a preset clock gradient over, as Windows switching "system" between dark and light does.
    private DispatcherTimer? _daylight;
    internal void ScheduleDaylight()
    {
        // The next change of any look on screen: the main one's, or a panel's own (MainWindow.Look).
        var changes = Decks.Where(deck => deck is not null && deck.Profile is not null).Select(deck => deck.Look.NextDaylightChange(deck.PanelSettings)).Append(PanelTheme.NextDaylightChange(Settings));
        if (changes.Where(change => change is not null).Min() is not { } next) { _daylight?.Stop(); return; }
        if (_daylight is null)
        {
            _daylight = new DispatcherTimer(DispatcherPriority.Background);
            _daylight.Tick += (_, _) => { _daylight.Stop(); if (!Exiting) ApplyPanelTheme(systemChanged: true); };
        }
        var wait = next - DateTime.Now;
        _daylight.Interval = TimeSpan.FromMilliseconds(Math.Clamp(wait.TotalMilliseconds + 500, 1000, TimeSpan.FromMinutes(10).TotalMilliseconds));
        _daylight.Stop(); _daylight.Start();
    }
    // A panel reports display changes (monitors added or removed, the primary changed, a work area or scale changed).
    // Each panel receives the same messages, so they are handled once, after Windows has moved the windows to the new layout.
    internal void DisplaysChanged()
    {
        if (_arrangePending || Exiting) return;
        _arrangePending = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            _arrangePending = false;
            if (Exiting) return;
            var styles = Decks.ToDictionary(deck => deck, deck => deck.PanelSettings.Style);
            Displays = Native.Displays.Current(); AssignDisplays();
            ApplyToDecks(styles);
            StartMedia(); UpdateMonitorExtras(); ApplyActivitySettings();
            if (_dataKey != DataKey()) { _dataKey = DataKey(); _ = Deck.RefreshAutomaticallyAsync(queueIfBusy: true); }
            _settingsWindow?.DisplaysChanged();
        });
    }
    // Gives the main panel its monitor and opens or closes the panels of the other monitors. A panel that keeps its
    // monitor is kept, with its state.
    // Each panel shows the profile chosen for its monitor, or one a holding rule gives it (DisplayLayout.Plan.Profiles).
    internal void AssignDisplays()
    {
        var plan = DisplayLayout.Arrange(Settings.Display, Settings.DisplayMonitors, HoldingRule, Displays.Select(d => (d.Id, d.Primary)).ToList());
        Guid? Shown(string monitor) => plan.ProfileOf(monitor) is { } id && id != Settings.CurrentProfile && Profiles.Find(Settings, id) is not null ? id : null;
        Deck.Display = Displays.FirstOrDefault(d => d.Id == plan.Main);
        Deck.Profile = Shown(plan.Main); Deck.UseLook();
        if (plan.Hidden != RuleHidesAll) { RuleHidesAll = plan.Hidden; if (Deck.IsLoaded) Deck.UserHiddenChanged(); }
        foreach (var id in _otherDecks.Keys.Except(plan.Others).ToList())
        { var deck = _otherDecks[id]; _otherDecks.Remove(id); deck.Retire(); }
        // Panels are opened only once the main panel runs, so that they can take its data.
        if (!Deck.IsLoaded) return;
        foreach (var id in plan.Others)
        {
            var display = Displays.First(d => d.Id == id);
            if (_otherDecks.TryGetValue(id, out var deck)) { deck.Display = display; deck.Profile = Shown(id); deck.UseLook(); continue; }
            deck = new MainWindow(this, Deck) { Display = display, Profile = Shown(id) };
            deck.UseLook();
            _otherDecks[id] = deck; deck.Show();
        }
    }
    internal void StartMedia()
    {
        bool wanted = ShownSettings.Any(settings => settings.MediaWanted);
        if (wanted && Media is null) { Media = new MediaSessions(Dispatcher); Media.Changed += RaiseMediaChanged; Media.SetPresentationActive(_presentingMedia.Count > 0, _presentingSystemAudio.Count > 0); _ = Media.StartAsync(); }
        else if (!wanted && Media is not null) { Media.Changed -= RaiseMediaChanged; Media.Dispose(); Media = null; RaiseMediaChanged(); }
        // Switching the setting off leaves full control on until BrimDeck restarts.
        if (Settings.AppleMusicFullControl && Media is { AppleMusicFullControl: false } media) media.EnableAppleMusicFullControl();
        if (Media is not null) { Media.NeteaseAutoFullControl = Settings.NeteaseAutoFullControl; Media.NeteaseFileControlWanted = Settings.NeteaseFullControl; Media.KugouFullControlWanted = Settings.KugouFullControl; }
    }
    private void RaiseMediaChanged() => MediaChanged?.Invoke();
    // Audio levels are read while any panel shows music: the player's while it shows a song's bars, the whole system's while
    // it shows collapsed bars at all times and no song plays.
    internal void PresentMedia(MainWindow deck, bool active, bool system)
    {
        if (active) _presentingMedia.Add(deck); else _presentingMedia.Remove(deck);
        if (system) _presentingSystemAudio.Add(deck); else _presentingSystemAudio.Remove(deck);
        Media?.SetPresentationActive(_presentingMedia.Count > 0, _presentingSystemAudio.Count > 0);
    }
    // The system is read while any panel shows the monitor page open (and briefly after; see SystemSampler) or shows readings in
    // its collapsed row. Processes are listed only for an open page.
    internal MemoryPlan MemoryPlan => MemoryPlan.For(Settings.MemoryMode);
    internal void PresentMonitor(MainWindow deck, bool page, bool strip, bool power = false, bool heldStrip = false, ExpandedDemand? demand = null)
    {
        if (page) { _presentingMonitor.Add(deck); _pageDemands[deck] = demand ?? EveryDemand; } else { _presentingMonitor.Remove(deck); _pageDemands.Remove(deck); }
        if (power) _presentingPower.Add(deck); else _presentingPower.Remove(deck);
        if (strip) _stripMonitor.Add(deck); else _stripMonitor.Remove(deck);
        if (strip || heldStrip) _heldStrip.Add(deck); else _heldStrip.Remove(deck);
        ApplyMonitorDemand(lingered: false);
    }
    // What the open pages read (the layout of each keeps only the items the table chooses, ExpandedPlan.Demand); a page just closed keeps
    // asking for what it did while its extras linger. An empty table reads nothing.
    private const ExpandedDemand EveryDemand = (ExpandedDemand)511;
    private readonly Dictionary<MainWindow, ExpandedDemand> _pageDemands = [];
    private bool _monitorSettingsDrives;
    private bool FindDrivesForLayout => _monitorSettingsDrives && !DisplayPower.Off;
    internal void WatchMonitorGridDrives(bool open)
    {
        if (_monitorSettingsDrives == open) return;
        _monitorSettingsDrives = open;
        ApplyMonitorDemand(lingered: false);
    }
    private void UpdateMonitorSettingsDemand()
    {
        if (_monitorSettingsDrives) ApplyMonitorDemand(lingered: false);
    }
    private ExpandedDemand PageDemand()
    {
        if (_presentingMonitor.Count > 0)
        {
            var all = ExpandedDemand.None;
            foreach (var deck in _presentingMonitor) all |= _pageDemands.GetValueOrDefault(deck, EveryDemand);
            return all;
        }
        return ExpandedDemand.None;
    }
    // lingered: the page's linger just ran out (LingerPageExtras), so a sampler no longer wanted stops at once instead of lingering again.
    private void ApplyMonitorDemand(bool lingered)
    {
        // Process enumeration and per-process GPU PDH only run while a monitor page is actually open.
        var pageDemand = PageDemand();
        bool listing = _presentingMonitor.Count > 0 && (pageDemand & ExpandedDemand.Processes) != 0;
        bool wanted = _presentingMonitor.Count > 0 || _stripMonitor.Count > 0 || FindDrivesForLayout;
        if (Exiting || Monitor is null && !wanted) return;
        if (Monitor is null)
        {
            Monitor = new SystemSampler(Dispatcher, () => (Settings.MonitorGpu, Settings.MonitorGpuName));
            Monitor.Updated += snapshot => MonitorUpdated?.Invoke(snapshot);
            // A choice saved under an older key is kept under the adapter's key from now on (GpuChoice.Resolve).
            Monitor.GpuKeyUpgraded += (old, key) => { if (Settings.MonitorGpu == old) { Settings.MonitorGpu = key; QueueSave(); } };
        }
        // What is read besides the usage is set before the sampler starts, so its first collection already holds it.
        UpdateMonitorExtras();
        Monitor.UsePlan(MemoryPlan);
        Monitor.SetDemand(wanted, MemoryPlan.ReadingSeconds(_presentingMonitor.Count > 0), listing, immediate: lingered);
    }
    // Temperatures and drives are read for an open page with them on; also for a collapsed row showing them: the processor's and
    // the graphics adapter's temperatures for a ring showing its own, the drives for the drive reading, and their temperatures when
    // it shows those. The processor's and the adapter's temperatures also while the row is only hidden for now, as long as the sampler
    // runs for something else (the page, or the pause after it): the row shown again then takes readings that have them.
    internal void UpdateMonitorExtras()
    {
        bool page = _presentingMonitor.Count > 0;
        bool strip = _stripMonitor.Count > 0;
        // Each panel's collapsed row shows its own profile's readings; what any of them shows is read.
        var rows = _heldStrip.Select(deck => deck.PanelSettings).Distinct().ToList();
        var held = rows.Aggregate(CompactMonitorItems.None, (items, settings) => items | Core.CompactMonitor.Shown(settings.CompactReadings));
        // A row that shows its readings is among the held ones (PresentMonitor).
        var shown = strip ? _stripMonitor.Select(deck => deck.PanelSettings).Distinct().Aggregate(CompactMonitorItems.None, (items, settings) => items | Core.CompactMonitor.Shown(settings.CompactReadings)) : CompactMonitorItems.None;
        bool Heat(CompactMonitorItems item, CompactMonitorItems among) => (among & item) != 0 && rows.Any(settings => settings.CompactReadings.FirstOrDefault(reading => reading.Item == item) is { } reading
            && reading.ShowValue && CompactFigures.Shows(reading, CompactFigures.Temperature));
        bool stripDrives = (shown & CompactMonitorItems.Storage) != 0;
        // The drives' activity for a row that shows their rates or whose boxes trace their busy share.
        bool stripActivity = _stripMonitor.Any(deck => deck.PanelSettings.CompactReadings.Any(reading => reading.Item == CompactMonitorItems.Storage && reading.Visible
            && (reading.ShowValue && (CompactFigures.Shows(reading, CompactFigures.Speed) || CompactFigures.Shows(reading, CompactFigures.Activity)) || reading.Gauge == DriveGauge.Activity)));
        if (Monitor is not null) { Monitor.GpuUsage = Settings.MonitorGpuUsage; Monitor.TrafficPeriod = Settings.MonitorTrafficPeriod; }
        var pageDemand = PageDemand();
        bool Page(ExpandedDemand what) => page && (pageDemand & what) != 0;
        // The cpu, memory and network are read only when shown by an open page or by the collapsed row's chosen items.
        Monitor?.SetReads((held & (CompactMonitorItems.Columns | CompactMonitorItems.Cpu)) != 0 || Page(ExpandedDemand.Cpu),
            (held & CompactMonitorItems.Memory) != 0 || Page(ExpandedDemand.Memory),
            (held & (CompactMonitorItems.Download | CompactMonitorItems.Upload | CompactMonitorItems.DownloadTotal | CompactMonitorItems.UploadTotal)) != 0 || Page(ExpandedDemand.Network));
        Monitor?.SetExtras(Page(ExpandedDemand.Temperatures) || Heat(CompactMonitorItems.Cpu, held) || Heat(CompactMonitorItems.Gpu, held),
            Page(ExpandedDemand.Storage) || stripDrives || FindDrivesForLayout,
            Page(ExpandedDemand.Storage) && Page(ExpandedDemand.Temperatures) || Heat(CompactMonitorItems.Storage, shown),
            // The watts (the counters, NVIDIA's helper) only for a page that shows the power line or a row that chose the reading; the battery
            // alone also for the row's charge reading.
            (_presentingPower.Count > 0) && Page(ExpandedDemand.Power) && PowerKnownToExist || (shown & CompactMonitorItems.Power) != 0,
            _presentingMonitor.Any(deck => deck.ShowingPowerDetails) || (shown & CompactMonitorItems.Charge) != 0,
            // The frame rate for a row that shows it, or an open page with room for its line.
            (shown & CompactMonitorItems.Frames) != 0 || Page(ExpandedDemand.Frames) && (_presentingMonitor.Any(deck => deck.PageShowsFrames)),
            // The graphics adapters for the page and the row's GPU reading (the power asks for them itself); also for the process list,
            // whose rows show each app's GPU.
            Page(ExpandedDemand.Gpu) || (shown & CompactMonitorItems.Gpu) != 0 || Page(ExpandedDemand.Processes),
            // The drives' activity for the page's drives, which show it, and for a row that shows it.
            Page(ExpandedDemand.Storage) || stripActivity);
        Monitor?.SetFans(((shown | held) & CompactMonitorItems.Fans) != 0 || _presentingMonitor.Any(deck => deck.PageShowsFans), Settings.FanMaximumRpm);
    }
    // The page reads the machine's power only where there may be something to read: not once the sampler knows there is neither a power
    // source nor a battery (a desktop with nothing), so such a page does not keep asking.
    private bool PowerKnownToExist => Monitor is null || Monitor.PowerSensor != SensorState.None || Monitor.BatterySensor != SensorState.None || Native.BatteryProvider.SystemHasBattery;
    // The first save of a session took about 115 ms on the UI thread (the serializer's first use), which landed 400 ms after the first opening
    // of a page (the last page is saved then) as a stall in its animation. Once the app is idle a pool thread serializes a copy of the
    // settings once, so the first real save finds the serializer ready.
    private void WarmSettingsWriter()
    {
        var copy = Settings.Copy();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => ThreadPool.QueueUserWorkItem(_ =>
        {
            try { copy.Normalize(); System.Text.Json.JsonSerializer.SerializeToNode(copy); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine(ex); }
        }));
    }
    // Settings changed outside UpdateSettings are written after the same short pause instead of immediately.
    public void QueueSave() { _save.Stop(); _save.Start(); }
    // The settings are turned into text here, where they live, and written on the thread pool: writing the file (and the virus
    // scan that follows a write) took 60 ms and more, which showed as a stall after every page switch. Writes run one after
    // another in the order they were asked for, so the newest settings always land last.
    private Task _writing = Task.CompletedTask;
    public void FlushSettings()
    {
        _save.Stop();
        // The profile in use keeps every change, including those made in place (PanelSettingsEdited).
        Profiles.Keep(Settings);
        string text = Store.Serialize(Settings);
        _writing = _writing.ContinueWith(_ =>
        {
            string? error = null;
            try { Store.Write(text); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = Loc.T("保存失败，请检查设置目录权限。", "Saving failed. Check the permissions of the settings folder."); }
            Dispatcher.BeginInvoke(() => { if (error is null) _settingsWindow?.SaveStatus(""); else _settingsWindow?.SaveStatus(error, true); });
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }
    // Before the process ends, the last write must have reached the disk.
    private void FinishWriting() { try { _writing.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { } }
    // The settings window records its size before the final save; closing it during shutdown would be too late.
    // Every panel powers off first (MainWindow.Lifecycle.cs): the islands draw back into dots that sink down through the floor, then the process ends. The
    // settings window goes at once, so the exit answers immediately. A panel that never reports back cannot hold the exit up:
    // the process ends anyway once the longest power-off would have finished.
    public void ExitApplication()
    {
        if (Exiting) return;
        Exiting = true; Lifetime.Cancel(); _settingsWindow?.RememberSize(); FlushSettings();
        _settingsWindow?.Hide();
        var decks = Decks.ToList();
        int waiting = decks.Count;
        var fallback = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BrimDeck.MainWindow.PowerOffLength(Settings.AnimationDuration) + 500) };
        bool done = false;
        void End() { if (done) return; done = true; fallback.Stop(); FinishWriting(); Shutdown(); }
        fallback.Tick += (_, _) => End();
        fallback.Start();
        foreach (var deck in decks) deck.PowerOff(() => { if (--waiting <= 0) End(); });
        if (decks.Count == 0) End();
    }
    internal void InstallUpdate()
    {
        if (Updates.PrepareRestart(() => { FinishWriting(); Profiles.Keep(Settings); Store.Save(Settings); })) ExitApplication();
    }
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (e.Cancel || Exiting || Store is null) return;
        _settingsWindow?.RememberSize();
        FlushSettings();
        FinishWriting();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Microsoft.Win32.SystemEvents.PowerModeChanged -= ActivityPowerChanged;
        _ruleTimer?.Stop();
        _activityEngine?.Dispose();
        Exiting = true; Lifetime.Cancel(); _save.Stop(); FinishWriting(); StopBackgroundUpdates(); DisplayPower.Uninstall(); Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemThemeChanged; _tray?.Dispose(); DisposeHotkeys(); WindowDrags?.Dispose(); _listener?.Unregister(null); _settingsEvent?.Dispose();
        Media?.Dispose(); Monitor?.Dispose(); UsbTemperatureAccess.Stop(); SensorGuard.Finish(); Lyrics?.Dispose(); Prices?.Dispose(); _mutex?.Dispose(); base.OnExit(e);
    }
    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern int SetCurrentProcessExplicitAppUserModelID(string id);
}
