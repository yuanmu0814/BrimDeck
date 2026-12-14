using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BrimDeck;
using BrimDeck.Core;
using BrimDeck.Native;

namespace ReadmeMedia;

// Renders the README images with BrimDeck's own panel code and invented data. Nothing is read from this computer:
// every snapshot, song and cover below is made up, the usage service points at an empty folder, the network is
// replaced by a handler that always fails, and media detection is never started. The panel window stays transparent
// and off screen; each image is taken from its visual tree with RenderTargetBitmap.
//
// Usage: ReadmeMedia <output folder> [zh-CN|en-US] [stills,themes,monitor,hero,settings,screen-edges]  (last two only when named)
internal static class Program
{
    internal const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    [STAThread]
    private static int Main(string[] args)
    {
        var output = Path.GetFullPath(args.Length > 0 ? args[0] : "readme-media");
        var language = args.Length > 1 ? args[1] : Loc.Chinese;
        Directory.CreateDirectory(output);
        int exit = 0;
        var app = new App();
        app.InitializeComponent();
        // App raises Startup as soon as the dispatcher runs, even without Application.Run. BrimDeck's OnStartup would
        // start a real instance with real data, or ask the running one to open its settings. OnStartup calls the base
        // method first, so an exception from the Startup event ends it before anything else happens.
        app.Startup += (_, _) => throw new StartupSkipped();
        Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { if (e.Exception is StartupSkipped) e.Handled = true; };
        // The one setting OnStartup applies before anything else: the narrow scroll bars of the panel and settings.
        app.Resources[SystemParameters.VerticalScrollBarWidthKey] = 7.0;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            try { await new Renderer(app, output, language, args.Length > 2 ? args[2].Split(',') : []).RunAsync(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); exit = 1; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        Dispatcher.Run();
        return exit;
    }

    internal static object? Field(object target, string name) => target.GetType().GetField(name, Any)!.GetValue(target);
    internal static void SetField(object target, string name, object? value) => target.GetType().GetField(name, Any)!.SetValue(target, value);
    internal static object? Call(object target, string name, Type[] types, params object?[] args)
        => (target.GetType().GetMethod(name, Any, types) ?? throw new MissingMethodException(target.GetType().Name, name)).Invoke(target, args);
    internal static void SetProperty(object target, string name, object? value) => target.GetType().GetProperty(name, Any)!.SetValue(target, value);
}

internal sealed class StartupSkipped : Exception;

internal sealed class Offline : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => throw new HttpRequestException("The README renderer works offline.");
}

internal sealed class NoDesktop : IDesktopSources
{
    public string? ReadCursorToken(string database) => null;
    public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
}

internal sealed record Frame(BitmapSource Image, double Time);

internal sealed class Renderer(App app, string output, string language, string[] scenes)
{
    private bool Wants(string scene) => scenes.Length == 0 || scenes.Contains(scene);
    private MainWindow _deck = null!;
    private FrameworkElement _stage = null!;
    private DeckSettings _settings = null!;
    private readonly DateTimeOffset _now = DateTimeOffset.Now;
    private BitmapSource _cover = null!;
    private MediaTrack _track = null!, _other = null!;
    private readonly List<Frame> _frames = [];
    // Called with the clip's time before each frame of a recording is taken.
    private Action<double>? _onFrame;
    private readonly Dictionary<string, object> _marks = [];
    private double _clock;
    private bool _english;

    public async Task RunAsync()
    {
        Loc.Use(language); _english = Loc.IsEnglish;
        var folder = Path.Combine(Path.GetTempPath(), "BrimDeck.ReadmeMedia." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var offline = new HttpClient(new Offline());
        _settings = BuildSettings();
        Profiles.Normalize(_settings);
        Program.SetProperty(app, "Settings", _settings);
        Program.SetProperty(app, "Store", new SettingsStore(folder));
        Program.SetProperty(app, "Prices", new Pricing(folder, offline));
        Program.SetProperty(app, "Secrets", new ProviderSecrets(folder));
        Program.SetProperty(app, "Usage", new UsageService(new NoDesktop(), DataLocations.Resolve(folder, folder, folder, folder, folder, folder), offline));
        // The panel subscribes to the lyrics as it is made; this one finds none offline and reads no Apple Music cache.
        Program.SetProperty(app, "Lyrics", new LyricsService(offline, () => [], Path.Combine(folder, "apple-music-lyrics.json")));
        // The toolbar reads the update notice on every render.
        var backend = Type.GetType("BrimDeck.Updates.GitHubUpdates, BrimDeck")!.GetMethod("Create", [typeof(string)])!.Invoke(null, [folder]);
        Program.SetProperty(app, "Updates", new AppUpdates((IAppUpdateBackend)backend!, folder));

        _deck = new MainWindow(app) { Opacity = 0, IsHitTestVisible = false };
        Program.SetProperty(app, "Deck", _deck);
        // The window's own Loaded handler starts media detection, pointer tracking and the first read of real data;
        // none of that may run here. Loaded may also never come while the displays are off, so nothing waits for it.
        var store = typeof(UIElement).GetProperty("EventHandlersStore", Program.Any)!.GetValue(_deck);
        var handlers = (RoutedEventHandlerInfo[]?)store?.GetType().GetMethod("GetRoutedEventHandlers", Program.Any)!.Invoke(store, [FrameworkElement.LoadedEvent]);
        foreach (var handler in handlers ?? []) _deck.RemoveHandler(FrameworkElement.LoadedEvent, handler.Handler);
        // Foreground-window changes would re-apply the settings in the middle of a capture.
        Program.SetField(Program.Field(_deck, "_host")!, "ContextChanged", null);
        // Keep the transparent window off screen; ApplySettings centres it on the primary screen each time.
        _deck.LocationChanged += (_, _) => { if (_deck.Left > -10000) _deck.Left = -20000; };
        // The one-minute read would overwrite the invented state. The timer itself still runs for the countdown ring.
        Program.SetField(Program.Field(_deck, "_refresh")!, "Tick", null);
        _deck.ApplySettings();
        await Settle();
        _stage = (FrameworkElement)_deck.Content;

        _cover = Cover();
        (_track, _other) = Tracks();
        _deck.SetSnapshots(Snapshots());
        Program.Call(_deck, "ApplyMediaUpdate", [typeof(MediaTrack), typeof(IReadOnlyList<MediaTrack>), typeof(BitmapSource), typeof(bool)], _track, new List<MediaTrack> { _track, _other }, _cover, false);
        Program.SetField(_deck, "_trackNoticeUntil", default(DateTimeOffset));
        _deck.ApplySettings();
        await Settle();

        if (Wants("stills")) await Stills();
        if (Wants("themes")) await Themes();
        if (Wants("monitor")) await Monitor();
        if (Wants("hero")) await Hero();
        // The "配额与统计" page: one row per application with its sources, name and colours.
        // Not used by the README at present; rendered only when asked for by name.
        if (scenes.Contains("settings")) await SettingsPage("settings", 3);
        if (scenes.Contains("upstream-settings"))
        {
            await SettingsPage("settings-general", 0);
            await SettingsPage("settings-shortcuts", 11);
        }
        // The music page at its presets and at the ends of its size range; for checking layout changes, not for the README.
        if (scenes.Contains("music-sizes")) await MusicSizes();
        // Exercises the real panel's placement with synthetic data; no account or media session is read.
        if (scenes.Contains("screen-edges")) await ScreenEdges();
        if (scenes.Contains("ai-activity")) await AiActivityScenes();
        if (scenes.Contains("fans")) await FanScenes();
        if (scenes.Contains("fan-page")) await FanPageScenes();
        if (scenes.Contains("usb-storage")) await FanPageScenes(usb: true);
        if (scenes.Contains("ai-width")) await AiWidthScenes();
        if (scenes.Contains("quota-forecast")) await QuotaForecastScenes();
        if (scenes.Contains("selected")) await SelectedScenes();
        if (scenes.Contains("power-details")) await PowerDetailScenes();
        Directory.Delete(folder, true);
    }

    private async Task SelectedScenes()
    {
        Program.SetProperty(app, "Exiting", true);
        _settings.Animations = _settings.AiStatusAnimations = _settings.QuotaAlerts = false;
        _settings.Style = CompactStyle.Capsule; _settings.UsagePage = true;
        _settings.Apps = [new() { QuotaSource = ProviderId.Codex, UsageSource = ProviderId.Codex }, new() { QuotaSource = ProviderId.Claude, UsageSource = ProviderId.Claude }];
        Program.SetField(_deck, "_aiTasksPage", false);
        SelectPage(DeckPage.Usage);
        var today = DateTime.Today;
        TokenEntry Record(int daysAgo, string model, long tokens, decimal? cost) =>
            new(daysAgo + ":" + model, new DateTimeOffset(today.AddDays(-daysAgo).AddHours(daysAgo == 0 ? 0 : 12)), model, tokens, 0, 0, 0, 0, cost);
        var codex = new ProviderSnapshot(ProviderId.Codex) { UsageAvailable = true, Entries =
        [
            Record(6, "gpt-example", 18_000_000, 4.20m), Record(5, "gpt-example", 24_000_000, 2.80m),
            Record(4, "example-unknown-price", 8_000_000, null), Record(3, "gpt-example", 11_000_000, 1.70m),
            Record(1, "example-free", 5_000_000, 0m), Record(0, "gpt-example", 32_000_000, 6.20m),
            .. Enumerable.Range(0, 8).Select(index => Record(0, "model-" + index, 100_000 * (index + 1), .05m))
        ] };
        var claude = new ProviderSnapshot(ProviderId.Claude) { UsageAvailable = true, UsageComplete = false,
            Entries = [Record(0, "claude-example", 48_000_000, 3.50m)] };
        static IEnumerable<DependencyObject> Nodes(DependencyObject parent)
        {
            yield return parent;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                foreach (var child in Nodes(VisualTreeHelper.GetChild(parent, i))) yield return child;
        }
        var shown = (FrameworkElement)_deck.FindName("UsageContent")!;
        FrameworkElement Find(string id) => Nodes(shown).OfType<FrameworkElement>().Single(node =>
            System.Windows.Automation.AutomationProperties.GetAutomationId(node) == id);
        void Click(string id) => ((System.Windows.Controls.Button)Find(id)).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        _settings.Width = 820; _settings.Height = 320;
        Refresh(); _deck.SetExpanded(true, true); _deck.SetSnapshots([codex, claude]);
        Program.Call(_deck, "OpenModelDetails", [typeof(ProviderId), typeof(int)], ProviderId.Codex, 7);
        Program.Call(_deck, "ToggleModelApp", [typeof(ProviderId)], ProviderId.Claude);
        await Settle();
        foreach (string mode in new[] { "day", "hour", "cost", "tokens" })
        {
            Click("model-trend-" + mode); await Settle();
            if (Find("model-usage-trend-graph").ActualWidth <= 0) throw new InvalidOperationException("Empty trend plot");
            await SaveAiIsland("trend-" + mode);
        }
        Program.SetField(_deck, "_details", false);
        var activity = AiActivitySnapshot.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ai-activity-fixture.json")));
        Program.SetProperty(app, "Activity", activity); Program.SetProperty(app, "ActivityState", "ready");

        _settings.AiActivityEnabled = true;
        Program.SetField(_deck, "_aiTasksPage", true);
        foreach (var state in Enum.GetValues<ActivityFilter>())
        {
            Program.SetField(_deck, "_aiFilter", state);
            _deck.RenderUsage(); await Settle();
            if (state is ActivityFilter.All or ActivityFilter.Running) await SaveAiIsland("tasks-" + state);
        }
        Console.WriteLine("PASS: stacked trend, time and cost switches, five task filters.");
        Program.SetField(_deck, "_preview", true);
        Program.SetField(_deck, "_previewExpanded", true);
        bool usb = true;
        _settings.Animations = false; _settings.MonitorFans = true; _settings.CapsuleMonitor = false;
        const ulong gb = 1UL << 30;
        StorageDrive[] drives = [new(0, "Demo SSD", [new("C:", "System", 476 * gb, 104 * gb)]) { Temperature = new("Demo SSD", 43) },
            new(1, "Demo SSD", [new("E:", "Data", 1740 * gb, 205 * gb)]) { Temperature = new("Demo SSD", 42) }];
        if (usb)
        {
            _settings.MonitorTemperatures = true;
            drives = [.. drives, new(2, "USB disk", [new("D:", "", 11175 * gb, 8800 * gb)]) { External = true, Temperature = new("USB disk", 39) },
                new(3, "USB disk", [new("F:", "", 11175 * gb, 4120 * gb)]) { External = true, Temperature = new("USB disk", 41) }];
        }

        drives = drives.Select((d, i) => d with { Activity = new DiskActivity(0.1 * (i+1), 75_000_000 / (i+1), 8_000_000 * i) }).ToArray();
        _settings.MonitorPower = _settings.MonitorStorage = true;
        var sample = MonitorSample() with { Fans = new FanSample(4760, 4607), Power = new PowerSample(53, PowerOrigin.Estimated, PowerSource.Components, []), Storage = drives };
        // Seed a paused sampler with invented hardware states. Exiting prevents its worker from starting.
        var samplerType = Type.GetType("BrimDeck.Native.SystemSampler, BrimDeck")!;
        using var sampler = (IDisposable)Activator.CreateInstance(samplerType, Program.Any, null,
            [Dispatcher.CurrentDispatcher, (Func<(string?, string?)>)(() => (null, null))], null)!;
        var storage = Program.Field(sampler, "_storage")!;
        Program.SetField(storage, "_count", drives.Length); Program.SetField(storage, "_drives", SensorState.Found); Program.SetField(storage, "_temperatures", SensorState.Found);
        var fanProvider = Activator.CreateInstance(Type.GetType("BrimDeck.Native.ClevoFans, BrimDeck")!, Program.Any, null, [null], null)!;
        Program.SetProperty(fanProvider, "State", SensorState.Found); Program.SetField(sampler, "_fans", fanProvider);
        Program.SetProperty(sampler, "Latest", sample); Program.SetProperty(app, "Monitor", sampler);
        SelectPage(DeckPage.Monitor); _deck.SetExpanded(true, true);


        foreach (bool grid in new[] { false, true })
        {
            if (grid) _settings.ExpandedGridTiles = ExpandedGrid.Seed(_settings, ["C:", "D:", "E:", "F:"]);
            _settings.ExpandedCustomCards = grid;
            _settings.MonitorSort = ProcessSort.Gpu;
            foreach (var (width, height, scale) in new[] { (1008, 340, 100), (760, 265, 125), (440, 260, 150) })
            {
                _settings.PanelScale = scale; _settings.MonitorWidth = width; _settings.MonitorHeight = height;
                Refresh(); SelectPage(DeckPage.Monitor); _deck.SetExpanded(true, true); await Settle();
                Program.Call(_deck, "MonitorUpdated", [typeof(MonitorSnapshot)], sample); await Settle();
                if (!(bool)Program.Field(_deck, "_expanded")!) throw new InvalidOperationException("Expected expanded view");
                var fans = (FrameworkElement?)Program.Field(_deck, "_monitorFans");
                if (fans is null || fans.ActualHeight < 10) throw new InvalidOperationException("Missing fan row");
                await SaveAiIsland($"monitor-{grid}-{width}");
                Program.Call(_deck, "OpenPowerDetails", []); await Settle();
                if (Program.Field(_deck, "_powerDetail") is null) throw new InvalidOperationException("Missing power details");
                Program.Call(_deck, "ClosePowerDetails", []); await Settle();
                var host = (System.Windows.Controls.Panel)_deck.FindName("MonitorContent")!;
                if (!host.Children.Contains((UIElement)Program.Field(_deck, "_monitorView")!)) throw new InvalidOperationException("Could not return from power details");
            }
        }
        Console.WriteLine("PASS: automatic and grid layouts, USB drives, fan readings and power details at three panel scales.");
        Program.SetProperty(app, "Monitor", null);
        foreach (int index in Enumerable.Range(0, 13))
            await SettingsPage("selected-settings-" + index, index);
    }

    private async Task PowerDetailScenes()
    {
        Program.SetProperty(app, "Exiting", true);
        _settings.Animations = false; _settings.MonitorPage = _settings.MonitorPower = _settings.MonitorFans = _settings.MonitorTemperatures = true;
        _settings.CapsuleMonitor = false;
        var type = Type.GetType("BrimDeck.Native.SystemSampler, BrimDeck")!;
        using var sampler = (IDisposable)Activator.CreateInstance(type, Program.Any, null,
            [Dispatcher.CurrentDispatcher, (Func<(string?, string?)>)(() => (null, null))], null)!;
        Program.SetProperty(app, "Monitor", sampler);
        var storage = Program.Field(sampler, "_storage")!;
        Program.SetField(storage, "_count", 0); Program.SetField(storage, "_drives", SensorState.None); Program.SetField(storage, "_temperatures", SensorState.None);
        var theme = Type.GetType("BrimDeck.PanelTheme, BrimDeck")!;
        static IEnumerable<DependencyObject> Nodes(DependencyObject parent)
        {
            yield return parent;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                foreach (var node in Nodes(VisualTreeHelper.GetChild(parent, i))) yield return node;
        }
        MonitorSnapshot Sample(string state)
        {
            bool estimated = state == "estimated";
            double total = state == "battery" ? 24.7 : state == "shortfall" ? 68.2 : estimated ? 31.4 : 41.8;
            var parts = new List<PowerPart> { new("cpu", "CPU", state == "shortfall" ? 39.4 : 24.6, "CPU meter"), new("gpu", "GPU", state == "shortfall" ? 17.3 : 6.8, "GPU meter") };
            if (state == "battery") parts = [new("cpu", "CPU", 11.2, "CPU meter"), new("gpu", "GPU", 3.1, "GPU meter")];
            var battery = new BatterySample(64, state is "battery" or "shortfall" ? BatteryState.Discharging : BatteryState.Charging, 1)
            { HasRate = true, Watts = state == "battery" ? total : state == "shortfall" ? 9.6 : 8.6, AcOnline = state != "battery", Health = .91, Mode = PowerMode.Balanced };
            var sample = MonitorSample() with
            {
                Power = state == "missing" ? Reading<PowerSample>.Unavailable("No readable meter") : new PowerSample(total, estimated ? PowerOrigin.Estimated : PowerOrigin.Measured, estimated ? PowerSource.Components : state == "battery" ? PowerSource.Battery : PowerSource.SystemMeter, parts),
                Battery = state == "missing" ? Reading<BatterySample>.Unavailable("no battery") : battery,
                PowerHistory = state == "missing" ? [] : Enumerable.Range(0, 60).Select(i => total + Math.Sin(i * .5) * 3).ToArray(),
                PowerSummary = new(total + 5, total - 1, 60, 59), Fans = new FanSample(2185, 1960),
                Gpu = new GpuSample(35, 0UL) { Temperature = 48 }
            };
            return sample with { Cpu = sample.Cpu.Map(cpu => cpu with { Temperature = 62 }) };
        }
        var seeded = Sample("charging"); Program.SetProperty(sampler, "Latest", seeded);
        _settings.MonitorWidth = 1008; _settings.MonitorHeight = 300; SelectPage(DeckPage.Monitor); Refresh(); _deck.SetExpanded(true, true); await Settle();
        var monitor = Program.Field(_deck, "_monitorView")!;
        var link = (FrameworkElement)Program.Field(monitor, "_power")!;
        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(link)!;
        if (peer.GetAutomationControlType() != System.Windows.Automation.Peers.AutomationControlType.Hyperlink || !link.Focusable)
            throw new InvalidOperationException("The power row is not an accessible details link.");
        ((System.Windows.Automation.Provider.IInvokeProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)).Invoke();
        await Settle();
        if (Program.Field(_deck, "_powerDetails") is not true || DeckPages.Order.Count != 3) throw new InvalidOperationException("Power details must open inside Monitor without a new tab.");
        Program.Call(app, "UpdateMonitorExtras", []);
        if (Program.Field(sampler, "_powerWanted") is not true || Program.Field(sampler, "_batteryWanted") is not true || Program.Field(sampler, "_storageWanted") is not false)
            throw new InvalidOperationException("Power details requested the wrong sensor set.");
        int rendered = 0;
        foreach (string palette in new[] { PanelThemes.Light, PanelThemes.Dark })
        foreach (int scale in PanelScales.Choices)
        foreach (var (width, height) in new[] { (1008, 300), (760, 240), (440, 140) })
        foreach (string state in new[] { "charging", "battery", "shortfall", "estimated", "missing" })
        {
            _settings.PanelTheme = palette; theme.GetMethod("Use", Program.Any)!.Invoke(null, [_settings, false, false]);
            _settings.PanelScale = scale; _settings.MonitorWidth = width; _settings.MonitorHeight = height;
            var sample = Sample(state); Program.SetProperty(sampler, "Latest", sample); Refresh(); await Settle();
            var view = (FrameworkElement)Program.Field(_deck, "_powerDetail")!;
            Program.Call(view, "Update", [typeof(MonitorSnapshot), typeof(bool?)], sample, state == "missing" ? (bool?)null : state != "battery");
            await Settle();
            var back = (FrameworkElement)view.GetType().GetProperty("BackButton", Program.Any)!.GetValue(view)!;
            if (back.ActualWidth < 55 || back.ActualHeight < 24) throw new InvalidOperationException("Power return control is clipped.");
            foreach (var field in new[] { "_status", "_source", "_batteryInfo", "_fanValue", "_cpuHeat", "_gpuHeat" })
            {
                var line = (FrameworkElement)Program.Field(view, field)!;
                var bounds = line.TransformToAncestor(view).TransformBounds(new Rect(line.RenderSize));
                if (bounds.Bottom > view.ActualHeight + .5) throw new InvalidOperationException($"{field} clipped by power content.");
            }
            var nodes = Nodes(view).OfType<FrameworkElement>().Where(e => System.Windows.Automation.AutomationProperties.GetAutomationId(e).StartsWith("power-node-", StringComparison.Ordinal)).ToList();
            if (nodes.Count != 6) throw new InvalidOperationException("Power details lost a node.");
            foreach (var node in nodes)
            {
                var box = node.TransformToAncestor(view).TransformBounds(new Rect(node.RenderSize));
                if (box.Left < -.5 || box.Top < -.5 || box.Right > view.ActualWidth + .5 || box.Bottom > view.ActualHeight + .5) throw new InvalidOperationException($"Power node exceeds content at {width}x{height}.");
                var value = (System.Windows.Controls.TextBlock)Program.Field(node, "<Value>k__BackingField")!;
                if (value.TextTrimming != TextTrimming.None) throw new InvalidOperationException("Power numeric value can be ellipsized.");
                if (state == "missing" && value.Text != "—" && !System.Windows.Automation.AutomationProperties.GetAutomationId(node).EndsWith("ac")) throw new InvalidOperationException("Missing telemetry became a value.");
            }
            var scroll = (System.Windows.Controls.ScrollViewer)Program.Field(_deck, "_powerDetailScroll")!;
            if (height == 140 && scroll.ScrollableHeight <= 0) throw new InvalidOperationException("Short panels must make all content reachable by scrolling.");
            if (height == 140)
            {
                scroll.ScrollToBottom(); await Settle();
                if (scroll.VerticalOffset <= 0) throw new InvalidOperationException("Short power details did not scroll.");
                scroll.ScrollToTop();
            }
            if (state == "estimated" && ((System.Windows.Controls.TextBlock)Program.Field(view, "_origin")!).Text != Loc.T("组件估算", "Component estimate")) throw new InvalidOperationException("Component sum mislabeled as measured system power.");
            rendered++;
            if (scale == 100 && (width == 1008 || width == 440 && state == "charging")) await SaveAiIsland($"power-{state}-{palette}-{width}x{height}");
        }
        var detail = (FrameworkElement)Program.Field(_deck, "_powerDetail")!;
        var ribbons = (FrameworkElement)Program.Field(detail, "_ribbons")!;
        Program.Call(detail, "SetActive", [typeof(bool)], true);
        if (((TranslateTransform)Program.Field(ribbons, "_forwardPhase")!).HasAnimatedProperties is false) throw new InvalidOperationException("Power flow animation did not start.");
        Program.Call(detail, "SetActive", [typeof(bool)], false);
        if (((TranslateTransform)Program.Field(ribbons, "_forwardPhase")!).HasAnimatedProperties) throw new InvalidOperationException("Hidden power animation remains active.");
        ((System.Windows.Controls.Button)detail.GetType().GetProperty("BackButton", Program.Any)!.GetValue(detail)!).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Settle();
        if (Program.Field(_deck, "_powerDetails") is not false) throw new InvalidOperationException("Back button did not restore monitor overview.");
        // Actual pointer activation also uses the row's details callback, including its battery region.
        _settings.MonitorWidth = 1008; _settings.MonitorHeight = 300; Refresh(); await Settle();
        monitor = Program.Field(_deck, "_monitorView")!; link = (FrameworkElement)Program.Field(monitor, "_power")!;
        link.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        await Settle();
        if (Program.Field(_deck, "_powerDetails") is not true) throw new InvalidOperationException("Clicking power did not navigate to details.");
        var keySource = System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(_deck).EnsureHandle())!;
        _deck.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, keySource, 0, System.Windows.Input.Key.Escape) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
        await Settle();
        if (Program.Field(_deck, "_powerDetails") is not false) throw new InvalidOperationException("Esc did not return to monitor overview.");
        monitor = Program.Field(_deck, "_monitorView")!; link = (FrameworkElement)Program.Field(monitor, "_power")!;
        link.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, keySource, 0, System.Windows.Input.Key.Space) { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent });
        await Settle();
        if (Program.Field(_deck, "_powerDetails") is not true) throw new InvalidOperationException("Space did not activate the focused power link.");
        SelectPage(DeckPage.Usage); await Settle();
        if (Program.Field(_deck, "_powerDetails") is not false) throw new InvalidOperationException("Leaving Monitor retained its nested route.");
        Program.Call(_deck, "ClosePowerDetails", []); await Settle();
        if (((FrameworkElement)_deck.FindName("MonitorContent")!).Visibility == Visibility.Visible) throw new InvalidOperationException("A stale return callback reopened monitor details.");
        Program.SetProperty(app, "Monitor", null);
        Console.WriteLine($"PASS: {rendered} power detail layouts ({language}); link, return, scrolling, sensor demand, animation cleanup and unchanged top-level tabs.");
    }

    private async Task QuotaForecastScenes()
    {
        _settings.Animations = _settings.AiStatusAnimations = _settings.QuotaAlerts = false;
        _settings.Style = CompactStyle.Capsule; _settings.PanelScale = 100; _settings.UsagePage = true;
        Program.SetField(_deck, "_aiTasksPage", false);
        Program.Call(_deck, "SelectPage", [typeof(DeckPage), typeof(bool)], DeckPage.Usage, false);
        static IEnumerable<DependencyObject> Nodes(DependencyObject parent)
        {
            yield return parent;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                foreach (var node in Nodes(VisualTreeHelper.GetChild(parent, i))) yield return node;
        }
        var theme = Type.GetType("BrimDeck.PanelTheme, BrimDeck")!;
        int rendered = 0;
        foreach (string palette in new[] { PanelThemes.Light, PanelThemes.Dark })
        foreach (var (width, height) in new[] { (1008, 300), (760, 240), (440, 280), (440, 140) })
        foreach (string state in new[] { "weekly", "two-windows", "multi", "early", "stale" })
        {
            var now = DateTimeOffset.Now;
            ProviderSnapshot Snapshot(ProviderId id, params Quota[] quotas) => new(id)
            {
                Plan = "pro", LiveQuota = true, QuotaTime = now, Quotas = [.. quotas], UsageAvailable = true,
                Status = Loc.T("已连接", "Connected"), StatusLabel = Loc.T("已连接", "Connected")
            };
            var codex = Snapshot(ProviderId.Codex, new Quota("每周额度", 44, now.AddHours(86), 10080));
            if (state == "two-windows") codex.Quotas = [new("5 小时额度", 80, now.AddHours(2.5), 300), new("每周额度", 70, now.AddDays(3.5), 10080)];
            if (state == "early") codex.Quotas = [new("每周额度", 2, now.AddHours(166), 10080)];
            if (state == "stale") { codex.IsStale = true; codex.QuotaTime = now.AddMinutes(-6); }
            var claude = Snapshot(ProviderId.Claude, new Quota("5 小时额度", 70, now.AddHours(2.5), 300), new Quota("每周额度", 20, now.AddDays(3.5), 10080));
            _settings.Apps = [new() { QuotaSource = ProviderId.Codex, UsageSource = ProviderId.Codex }];
            if (state == "multi") _settings.Apps.Add(new() { QuotaSource = ProviderId.Claude, UsageSource = ProviderId.Claude });
            _settings.Width = width; _settings.Height = height; _settings.PanelTheme = palette;
            theme.GetMethod("Use", Program.Any)!.Invoke(null, [_settings, false, false]);
            Refresh(); _deck.SetSnapshots([codex, claude]); _deck.SetExpanded(true, true);
            Program.SetField(_deck, "_usageBuilt", null); _deck.RenderUsage(); await Settle();
            var content = (FrameworkElement)_deck.FindName("UsageContent")!;
            var island = (FrameworkElement)_deck.FindName("Island")!;
            var predictions = Nodes(content).OfType<System.Windows.Controls.TextBlock>()
                .Where(node => System.Windows.Automation.AutomationProperties.GetAutomationId(node).StartsWith("quota-forecast-", StringComparison.Ordinal)).ToArray();
            bool singleQuota = height < 168 && (state == "multi" || width < 480);
            int expected = state == "stale" ? 0 : state == "two-windows" ? singleQuota ? 1 : 2 : state == "multi" ? singleQuota ? 2 : 3 : 1;
            if (predictions.Length != expected) throw new InvalidOperationException($"Forecast count {predictions.Length}, expected {expected}: {state} {width}x{height}.");
            foreach (var prediction in predictions)
            {
                if (prediction.Text.Length == 0 || prediction.TextTrimming != TextTrimming.None || prediction.ToolTip is not string help || !help.Contains(Loc.T("重置时间", "Resets")))
                    throw new InvalidOperationException("A visible forecast lost its full hover details.");
                var origin = prediction.TranslatePoint(new Point(), content);
                if (origin.X < -.5 || origin.Y < -.5 || origin.X + prediction.ActualWidth > content.ActualWidth + .5 || origin.Y + prediction.ActualHeight > content.ActualHeight + .5)
                    throw new InvalidOperationException($"A forecast escaped the usage page: {state} {width}x{height}.");
                var natural = new FormattedText(prediction.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    new Typeface(prediction.FontFamily, prediction.FontStyle, prediction.FontWeight, prediction.FontStretch), prediction.FontSize, prediction.Foreground, 1);
                if (natural.WidthIncludingTrailingWhitespace > prediction.ActualWidth + 1)
                    throw new InvalidOperationException($"A forecast was clipped: {state} {width}x{height}, {prediction.Text}.");
            }
            foreach (var bar in Nodes(content).OfType<FrameworkElement>().Where(node => node.GetType().Name == "QuotaBar"))
            {
                var origin = bar.TranslatePoint(new Point(), island);
                if (origin.Y < 0 || origin.Y + bar.ActualHeight > island.ActualHeight + .5)
                    throw new InvalidOperationException($"A quota bar was clipped by the panel: {state} {width}x{height}.");
            }
            if (singleQuota && state == "two-windows")
            {
                var surface = Nodes(content).OfType<System.Windows.Controls.Border>().First(node => Equals(node.Tag, _settings.Apps[0].InstanceId));
                surface.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left)
                    { RoutedEvent = System.Windows.Input.Mouse.MouseUpEvent });
                await Settle();
                var pages = (Dictionary<Guid, int>)Program.Field(_deck, "_quotaPages")!;
                if (pages.GetValueOrDefault(_settings.Apps[0].InstanceId) != 1) throw new InvalidOperationException("The short panel's quota pager did not advance.");
                var second = Nodes((FrameworkElement)_deck.FindName("UsageContent")!).OfType<System.Windows.Controls.TextBlock>()
                    .Single(node => System.Windows.Automation.AutomationProperties.GetAutomationId(node).StartsWith("quota-forecast-", StringComparison.Ordinal));
                if (!System.Windows.Automation.AutomationProperties.GetName(second).Contains(Loc.T("1 天", "1d"))) throw new InvalidOperationException("The next quota page did not show the weekly forecast.");
                // Grow within the Tiny tier, without clearing the build cache, then shrink again. The page capacity must follow.
                _settings.Height = 180; Refresh(); await Settle();
                int afterResize = Nodes((FrameworkElement)_deck.FindName("UsageContent")!).OfType<System.Windows.Controls.TextBlock>()
                    .Count(node => System.Windows.Automation.AutomationProperties.GetAutomationId(node).StartsWith("quota-forecast-", StringComparison.Ordinal));
                if (afterResize != 2) throw new InvalidOperationException("Growing the short panel did not restore both quota windows.");
                _settings.Height = height; Refresh(); await Settle();
            }
            if (height >= 240 || state == "two-windows" || state == "early") await SaveAiIsland($"quota-{state}-{palette}-{width}x{height}");
            rendered++;
        }
        Console.WriteLine($"PASS: {rendered} quota forecast layouts fit both themes, all widths, independent windows and stale/early states ({language}).");
    }

    private async Task AiWidthScenes()
    {
        var activity = AiActivitySnapshot.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ai-activity-fixture.json")));
        _settings.Style = CompactStyle.Capsule; _settings.CapsuleAutoWidth = true;
        _settings.Animations = _settings.AiStatusAnimations = false;
        _settings.CapsuleMonitor = true;
        _settings.CapsuleMusic = _settings.CapsuleEqualizer = _settings.CapsuleClock = false;
        _settings.CapsuleOrder = [CompactPart.Monitor, CompactPart.Rings, CompactPart.Music, CompactPart.Equalizer, CompactPart.Clock];
        Program.SetProperty(app, "ActivityState", "ready");
        double dpi = VisualTreeHelper.GetDpi(_deck).DpiScaleX;
        int checks = 0;
        var failures = new List<string>();
        foreach (var formatting in new[] { TextFormattingMode.Ideal, TextFormattingMode.Display })
        foreach (int scale in PanelScales.Choices)
        foreach (double height in new[] { 24d, 32, 64 })
        {
            TextOptions.SetTextFormattingMode(_deck, formatting);
            _settings.PanelScale = scale; _settings.CapsuleHeight = height;
            bool first = true;
            foreach (var (count, rate) in new (int, double?)[] { (4, 95), (12, 1295), (3, null), (1, 7), (1024, 999999), (1, 9) })
            {
                Program.SetProperty(app, "Activity", activity with { RunningCount = count, WaitingCount = 0, Requests = [], TotalTokensPerSecond = rate, RateIsFresh = rate is not null });
                if (first) { Refresh(); _deck.SetExpanded(false, true); first = false; }
                Program.Call(_deck, "MonitorUpdated", [typeof(MonitorSnapshot)], MonitorSample(checks));
                Program.Call(_deck, "ActivityChanged", []); await Settle(); _stage.UpdateLayout();
                var badge = (System.Windows.Controls.Border)Program.Field(_deck, "_activityBadge")!;
                var label = (System.Windows.Controls.TextBlock)badge.Child;
                if (Math.Abs(VisualTreeHelper.GetDpi(label).DpiScaleX - dpi) > .001)
                    throw new InvalidOperationException("The width fixture's text and window have different DPI contexts.");
                double shown = label.ActualWidth;
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double wanted = label.DesiredSize.Width;
                label.InvalidateMeasure();
                var compact = (FrameworkElement)_deck.FindName("Compact")!;
                var bounds = badge.TransformToAncestor(compact).TransformBounds(new Rect(badge.RenderSize));
                if (shown + .01 < wanted || bounds.Right > compact.ActualWidth + .01 || bounds.Left < -.01)
                {
                    failures.Add($"{formatting}, DPI {dpi}/{VisualTreeHelper.GetDpi(label).DpiScaleX}, scale {scale}, height {height}: {label.Text}, shown {shown}, wanted {wanted}, badge {badge.Width}/{badge.ActualWidth}, right {bounds.Right}, row {compact.ActualWidth}");
                }
                checks++;
                if (formatting == TextFormattingMode.Ideal && scale == 100 && height == 24 && (rate == 95 || rate is null))
                    await SaveAiIsland(rate is null ? "ai-width-placeholder" : "ai-width-speed");
            }
        }
        if (failures.Count > 0) throw new InvalidOperationException($"AI text clipped in {failures.Count}/{checks} transitions: " + string.Join("; ", failures.Take(12)));
        Console.WriteLine($"PASS: {checks} live AI text width transitions across panel scales, capsule heights and text-formatting modes at {dpi * 100}% display DPI.");
    }

    private async Task AiActivityScenes()
    {
        var activity = AiActivitySnapshot.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ai-activity-fixture.json")));
        AiActivitySnapshot Stage(string symbol, bool fresh = true) => activity with
        {
            RunningCount = 1, WaitingCount = 0, Requests = [], RateIsFresh = fresh, TotalTokensPerSecond = fresh ? 42 : null,
            Presentation = activity.Presentation! with
            {
                Rows = [activity.Presentation!.Rows.First(row => row.Phase == "running") with { Symbol = symbol, Unread = false, Failed = false, Attention = null }],
                Header = activity.Presentation.Header with { ActiveCount = 1, CoreSymbol = symbol, Orbit = new Dictionary<string, int> { ["codex"] = 1 }, Attention = null, Ending = null }
            }
        };
        Program.SetProperty(app, "Activity", activity); Program.SetProperty(app, "ActivityState", "ready");
        _settings.Animations = false; _settings.AiStatusAnimations = false; _settings.Style = CompactStyle.Capsule; _settings.PanelScale = 100;
        _settings.CapsuleAutoWidth = true; _settings.CapsuleHeight = 32;
        _settings.CapsuleOrder = [CompactPart.Music, CompactPart.Monitor, CompactPart.Equalizer, CompactPart.Clock, CompactPart.Rings];
        _settings.Width = 760; _settings.Height = 360;
        Program.Call(_deck, "SelectPage", [typeof(DeckPage), typeof(bool)], DeckPage.Usage, false);
        var theme = Type.GetType("BrimDeck.PanelTheme, BrimDeck")!;
        foreach (string palette in new[] { PanelThemes.Light, PanelThemes.Dark })
        {
            _settings.PanelTheme = palette; theme.GetMethod("Use", Program.Any)!.Invoke(null, [_settings, false, false]);
            foreach (int scale in PanelScales.Choices)
            {
                _settings.PanelScale = scale;
                Refresh(); _deck.SetExpanded(true, true);
                Program.SetField(_deck, "_aiTasksPage", true); Program.SetField(_deck, "_aiProvider", null);
                _deck.RenderUsage(); await Save($"ai-tasks-{palette}-{scale}", 1);
                if (palette == PanelThemes.Light && scale == 100) await SaveAiIsland("ai-tasks-preview");
                if (palette == PanelThemes.Light && scale == 100)
                {
                    var scroll = (System.Windows.Controls.ScrollViewer)Program.Field(_deck, "_aiScroll")!;
                    scroll.ScrollToVerticalOffset(80); await Settle(); _deck.RenderUsage(); await Settle();
                    if (((System.Windows.Controls.ScrollViewer)Program.Field(_deck, "_aiScroll")!).VerticalOffset < 1)
                        throw new InvalidOperationException("A live AI refresh reset the task scroll position.");
                }
                if (scale == 100)
                {
                    Program.SetProperty(app, "Activity", AiActivitySnapshot.Empty);
                    Program.SetProperty(app, "ActivityState", "reconnecting");
                    Program.SetField(_deck, "_aiProvider", null);
                    _deck.RenderUsage(); await Save($"ai-reconnecting-{palette}", 1);
                    if (palette == PanelThemes.Light) await SaveAiIsland("ai-reconnecting-preview");
                    Program.SetProperty(app, "Activity", activity); Program.SetProperty(app, "ActivityState", "ready");
                    foreach (string provider in AiActivity.Providers)
                    {
                        Program.SetField(_deck, "_aiProvider", provider); _deck.RenderUsage(); await Save($"ai-{provider}-{palette}", 1);
                    }
                    Program.SetField(_deck, "_aiTasksPage", false); Program.SetField(_deck, "_usageBuilt", null);
                    _deck.RenderUsage(); await Save($"ai-usage-{palette}", 1);
                    if (palette == PanelThemes.Light) await SaveAiIsland("ai-usage-preview");
                }
                _deck.SetExpanded(false, true); await Settle();
                foreach (var (name, value) in new[]
                {
                    ("running", Stage("sparkle")),
                    ("tool", Stage("terminal")),
                    ("reply", Stage("text.bubble")),
                    ("thinking-no-rate", Stage("sparkle", false)),
                    ("tool-no-rate", Stage("terminal", false)),
                    ("reply-no-rate", Stage("text.bubble", false)),
                    ("waiting", activity with { RunningCount = 2, WaitingCount = 1 }),
                    ("idle", AiActivitySnapshot.Empty)
                })
                {
                    Program.SetProperty(app, "Activity", value); Program.Call(_deck, "ActivityChanged", []); await Save($"ai-capsule-{name}-{palette}-{scale}", 1);
                    if (palette == PanelThemes.Light && scale == 100 && name == "running") await SaveAiIsland("ai-capsule-preview");
                    var panel = (System.Windows.Controls.StackPanel)_deck.FindName("CompactRings")!;
                    var row = panel.Children.OfType<System.Windows.Controls.Grid>().First();
                    if (name != "idle" && row.Children.OfType<FrameworkElement>().LastOrDefault() is not { } badge)
                        throw new InvalidOperationException("Missing compact activity badge.");
                    var icon = Program.Field(_deck, "_compactActivityIcon");
                    if (name == "idle" ? icon is not null || Program.Field(_deck, "_quotaCarousel") is null : icon is null || Program.Field(_deck, "_quotaCarousel") is not null)
                        throw new InvalidOperationException("Activity must replace the quota ring only while active.");
                    if (icon is not null && (bool)icon.GetType().GetProperty("HasMotion", Program.Any)!.GetValue(icon)!)
                        throw new InvalidOperationException("Motion remained active with animations disabled.");
                    if (Program.Field(_deck, "_activityBadge") is System.Windows.Controls.Border textBadge
                        && (textBadge.Background is not null || textBadge.Padding.Right != 0 || textBadge.Width - textBadge.Child.DesiredSize.Width > 1))
                        throw new InvalidOperationException("Compact activity regained its fill or reserved trailing space.");
                    if (name.EndsWith("-no-rate", StringComparison.Ordinal))
                    {
                        string expected = name switch
                        {
                            "tool-no-rate" => _english ? "Calling tools" : "调用工具",
                            "reply-no-rate" => _english ? "Responding" : "输出回复",
                            _ => _english ? "Thinking" : "正在思考"
                        };
                        if (Program.Field(_deck, "_activityBadge") is not System.Windows.Controls.Border { Child: System.Windows.Controls.TextBlock label }
                            || label.Text != "1 · " + expected || icon is null
                            || (string)icon.GetType().GetProperty("Symbol", Program.Any)!.GetValue(icon)! != value.Presentation!.Header.CoreSymbol)
                            throw new InvalidOperationException("A no-rate stage transition did not update both the label and icon.");
                    }
                }
                Program.SetProperty(app, "Activity", activity);
            }
        }
        _settings.PanelScale = 100; _settings.Style = CompactStyle.Notch;
        foreach (var edge in new[] { ScreenEdge.Left, ScreenEdge.Right })
        {
            _settings.NotchEdge = edge; Refresh(); _deck.SetExpanded(false, true); await Settle();
            await Save($"ai-column-{edge}", 1);
        }
        // Exercise actual Loaded/Visible/Unloaded clocks independently of the
        // off-screen stills. Only invented data is ever attached to this host.
        _settings.Style = CompactStyle.Capsule; _settings.NotchEdge = ScreenEdge.Top;
        _settings.PanelTheme = PanelThemes.Light; _settings.Animations = false; _settings.AiStatusAnimations = true;
        Program.SetProperty(app, "Activity", Stage("sparkle")); Refresh(); _deck.SetExpanded(false, true);
        Program.Call(_deck, "ActivityChanged", []);
        Program.SetProperty(app, "WindowDrags", Activator.CreateInstance(Type.GetType("BrimDeck.Native.WindowDrags, BrimDeck")!, true));
        _deck.Show(); await Settle();
        var moving = Program.Field(_deck, "_compactActivityIcon")!;
        bool Motion(object icon) => (bool)icon.GetType().GetProperty("HasMotion", Program.Any)!.GetValue(icon)!;
        if (SystemParameters.ClientAreaAnimation && !Motion(moving)) throw new InvalidOperationException("Visible active icon did not animate.");
        // Also exercise the clock driver on machines whose Windows preference
        // disables motion; this override affects this synthetic control only.
        if (!SystemParameters.ClientAreaAnimation)
            Program.Call(moving, "Update", [typeof(string), typeof(IReadOnlyDictionary<string, int>), typeof(Brush), typeof(bool)], "sparkle", new Dictionary<string, int> { ["codex"] = 1 }, Brushes.Black, true);
        if (!Motion(moving)) throw new InvalidOperationException("The active icon's animation clock did not start.");
        _settings.AiStatusAnimations = false; Program.Call(_deck, "UpdateActivityIcon", [moving.GetType()], moving);
        if (Motion(moving) || (string)moving.GetType().GetProperty("Symbol", Program.Any)!.GetValue(moving)! != "sparkle")
            throw new InvalidOperationException("The AI animation setting did not retain a static status icon.");
        _settings.AiStatusAnimations = true; Program.Call(_deck, "UpdateActivityIcon", [moving.GetType()], moving);
        if (SystemParameters.ClientAreaAnimation && !Motion(moving)) throw new InvalidOperationException("The AI animation setting did not restart motion.");
        Program.SetProperty(app, "Activity", Stage("terminal")); Program.Call(_deck, "ActivityChanged", []); await Settle();
        if (!ReferenceEquals(moving, Program.Field(_deck, "_compactActivityIcon")) || (string)moving.GetType().GetProperty("Symbol", Program.Any)!.GetValue(moving)! != "terminal")
            throw new InvalidOperationException("A stage change with identical count and throughput did not update the existing icon.");
        _deck.Hide(); await Settle();
        if (Motion(moving)) throw new InvalidOperationException("Hidden activity icon retained its clock.");
        Program.SetProperty(app, "Activity", AiActivitySnapshot.Empty); Refresh(); await Settle();
        if (Motion(moving) || Program.Field(_deck, "_compactActivityIcon") is not null || Program.Field(_deck, "_quotaCarousel") is null)
            throw new InvalidOperationException("Ending activity did not release motion and restore quotas.");
        Console.WriteLine("PASS: AI task filters, quota page and compact states at both scales and themes.");
        Console.WriteLine("PASS: Activity icon transitions, reduced motion, hide/unload cleanup and idle quota restoration.");
    }

    private async Task SaveAiIsland(string name)
    {
        await Settle();
        var island = (FrameworkElement)_deck.FindName("Island")!;
        var origin = island.TranslatePoint(new Point(), _stage);
        const double scale = 2;
        var bitmap = Capture(scale);
        int x = Math.Max(0, (int)Math.Floor((origin.X - 12) * scale)), y = Math.Max(0, (int)Math.Floor((origin.Y - 12) * scale));
        int right = Math.Min(bitmap.PixelWidth, (int)Math.Ceiling((origin.X + island.ActualWidth + 12) * scale));
        int bottom = Math.Min(bitmap.PixelHeight, (int)Math.Ceiling((origin.Y + island.ActualHeight + 12) * scale));
        Write(new CroppedBitmap(bitmap, new Int32Rect(x, y, right - x, bottom - y)), Path.Combine(output, name + ".png"));
    }

    private async Task ScreenEdges()
    {
        var (bounds, work, dpi) = WindowsHost.PrimaryScreen();
        double width = bounds.Width / dpi, height = bounds.Height / dpi;
        _settings.Animations = false;
        _settings.CapsuleAutoWidth = false;
        _settings.CapsuleWidth = 640;
        _settings.CapsuleHeight = 32;
        _settings.NotchAnchor = _settings.LineAnchor = null;
        foreach (int scale in PanelScales.Choices)
        foreach (var edge in new[] { ScreenEdge.Top, ScreenEdge.Bottom })
        {
            _settings.PanelScale = scale;
            _settings.NotchEdge = _settings.LineEdge = edge;
            _settings.CapsuleTop = edge == ScreenEdge.Top ? 0 : Math.Min(CollapsedLimits.CapsuleTopMax, height - 32 * scale / 100d - CollapsedMove.Gap);
            foreach (var style in Enum.GetValues<CompactStyle>())
            {
                _settings.Style = style;
                Refresh();
                await Settle();
                _deck.SetExpanded(false, true);
                await Settle();
                var frame = (EdgeFrame)Program.Field(_deck, "_frame")!;
                var shape = (CollapsedShape)_deck.GetType().GetProperty("Collapsed", Program.Any)!.GetValue(_deck)!;
                var surface = frame.ToScreen(shape.Surface);
                if (frame.Edge != edge || frame.Line != (edge == ScreenEdge.Top ? 0 : height) || surface.X < 0 || surface.Right > width
                    || surface.Y < 0 || surface.Bottom > height)
                    throw new InvalidOperationException($"{style} at {scale}% did not use the physical screen edge: {surface}, {frame}");
                if (edge == ScreenEdge.Bottom && work.Bottom < bounds.Bottom && surface.Bottom <= (work.Bottom - bounds.Top) / dpi)
                    throw new InvalidOperationException($"{style} at {scale}% stopped above the taskbar: {surface}");
                if (edge == ScreenEdge.Top && work.Top > bounds.Top && surface.Y >= (work.Top - bounds.Top) / dpi)
                    throw new InvalidOperationException($"{style} at {scale}% stopped below the taskbar: {surface}");
                if (style == CompactStyle.Capsule && scale == 100) await Save($"taskbar-capsule-{edge}", 1);
                _deck.SetExpanded(true, true);
                await Settle();
                var island = (FrameworkElement)_deck.FindName("Island")!;
                if (island.ActualHeight <= shape.Surface.Height || island.ActualWidth <= 0)
                    throw new InvalidOperationException($"{style} at {scale}% did not expand from the screen edge.");
                if (style == CompactStyle.Capsule && scale == 100) await Save($"taskbar-expanded-{edge}", 1);
                _deck.SetExpanded(false, true);
                Console.WriteLine($"PASS: {style} at {scale}% uses the physical {edge} edge and expands.");
            }
        }
    }

    private DeckSettings BuildSettings()
    {
        var settings = new DeckSettings
        {
            Language = language, Style = CompactStyle.Notch, UsagePage = true, MusicPage = true, Width = 760, Height = 240,
            MusicWidth = 440, MusicHeight = 200, OpenDelay = 0, CloseDelay = 3_600_000, AnimationDuration = 360, Animations = true,
            Maximized = WindowBehavior.Normal, Borderless = WindowBehavior.Normal, Exclusive = WindowBehavior.Normal,
            MusicTrackNotice = false, QuotaAlerts = true, UsageAutoSync = true, MusicText = CompactMusicText.None,
            Apps =
            [
                new AppEntry { QuotaSource = ProviderId.Claude, UsageSource = ProviderId.Claude },
                new AppEntry { QuotaSource = ProviderId.Codex, UsageSource = ProviderId.Codex },
                new AppEntry { QuotaSource = ProviderId.Cursor, UsageSource = ProviderId.Cursor },
                new AppEntry { QuotaSource = ProviderId.Antigravity, UsageSource = ProviderId.Antigravity },
            ]
        };
        return settings;
    }

    // ---------- Invented data ----------

    // Five models in all, so the model details list fits the panel without a scroll bar.
    private List<ProviderSnapshot> Snapshots()
    {
        DateTimeOffset In(double days, double hours, double minutes) => _now.AddDays(days).AddHours(hours).AddMinutes(minutes).AddSeconds(30);
        ProviderSnapshot Snapshot(ProviderId id, string plan, params Quota[] quotas) => new(id)
        {
            Plan = plan, Quotas = quotas.ToList(), LiveQuota = true, QuotaTime = _now, UsageAvailable = true,
            StatusLabel = Loc.T("已连接", "Connected"), Status = Loc.T("已连接", "Connected")
        };
        var claude = Snapshot(ProviderId.Claude, "max",
            new Quota("5 小时额度", 34, In(0, 2, 13), 300), new Quota("每周额度", 58, In(3, 5, 0), 10080));
        claude.Entries = Entries(1, ["claude-opus-5-5", "claude-sonnet-5"], [.65, .35], 26_400_000, 17.84m);
        var codex = Snapshot(ProviderId.Codex, "plus",
            new Quota("5 小时额度", 22, In(0, 3, 41), 300), new Quota("每周额度", 41, In(4, 2, 0), 10080));
        codex.Entries = Entries(2, ["gpt-5.5-codex"], [1], 11_200_000, 6.37m);
        var cursor = Snapshot(ProviderId.Cursor, "pro",
            new Quota("Cursor 模型", 76, In(12, 6, 0)), new Quota("其他模型", 18, In(12, 6, 0)));
        cursor.Entries = Entries(3, ["auto"], [1], 3_900_000, 2.41m);
        var antigravity = Snapshot(ProviderId.Antigravity, "Google AI Pro",
            new Quota("Gemini · 5 小时", 12, In(0, 4, 5), 300), new Quota("Gemini · 每周", 29, In(5, 1, 0), 10080),
            new Quota("Claude · 5 小时", 47, In(0, 1, 26), 300), new Quota("Claude · 每周", 63, In(5, 1, 0), 10080));
        antigravity.Entries = Entries(4, ["gemini-3-pro"], [1], 5_600_000, 3.12m);
        return [claude, codex, cursor, antigravity];
    }

    // Today's records add up to the given totals; the six days before hold between 3.5 and 6.5 times as much in all.
    private List<TokenEntry> Entries(int seed, string[] models, double[] shares, long todayTokens, decimal todayCost)
    {
        var random = new Random(seed);
        var result = new List<TokenEntry>();
        var today = DateTime.Today;
        double todayHours = Math.Max(.5, (DateTime.Now - today).TotalHours - .1);
        for (int day = 0; day < 7; day++)
        {
            double factor = day == 0 ? 1 : .6 + random.NextDouble() * .5;
            long dayTokens = (long)(todayTokens * factor);
            decimal dayCost = Math.Round(todayCost * (decimal)factor, 2);
            for (int m = 0; m < models.Length; m++)
            {
                const int pieces = 6;
                for (int i = 0; i < pieces; i++)
                {
                    long total = (long)(dayTokens * shares[m] / pieces);
                    long output = total / 40, input = total / 12, cacheWrite = total / 20, cacheRead = total - output - input - cacheWrite;
                    var time = day == 0 ? today.AddHours(todayHours * (i + .5) / pieces) : today.AddDays(-day).AddHours(9 + i * 2 + random.NextDouble());
                    result.Add(new TokenEntry($"{seed}:{day}:{m}:{i}", new DateTimeOffset(time), models[m], input, cacheRead, cacheWrite, 0, output,
                        Math.Round(dayCost * (decimal)shares[m] / pieces, 4)));
                }
            }
        }
        return result;
    }

    private (MediaTrack Playing, MediaTrack Paused) Tracks()
    {
        var utc = DateTimeOffset.UtcNow;
        string lyrics = _english ? EnglishLyrics : ChineseLyrics;
        var playing = new MediaTrack
        {
            Id = "demo:netease", Source = "网易云音乐", Title = Loc.T("晚风邮局", "Evening Post"), Artist = Loc.T("纸灯乐队", "Paper Lanterns"),
            Album = Loc.T("海边来信", "Letters from the Shore"), EmbeddedLyrics = lyrics, State = MediaState.Playing,
            CanToggle = true, CanPrevious = true, CanNext = true, CanSeek = true, CanShuffle = true, CanRepeat = true, Repeat = MediaRepeat.List, CanLike = true, Liked = true,
            Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(232), MaxSeek = TimeSpan.FromSeconds(232),
            ReportedPosition = TimeSpan.FromSeconds(83), PositionAt = utc, Rate = 1
        };
        var paused = new MediaTrack
        {
            Id = "demo:qq", Source = "QQ 音乐", Title = Loc.T("慢车", "Slow Train"), Artist = Loc.T("白日梦", "Daydreamers"),
            State = MediaState.Paused, CanToggle = true, CanPrevious = true, CanNext = true, CanSeek = true,
            Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(201), ReportedPosition = TimeSpan.FromSeconds(40), PositionAt = utc
        };
        return (playing, paused);
    }

    private const string ChineseLyrics = """
        [00:00.00]晚风邮局 - 纸灯乐队
        [00:18.00]黄昏把街道慢慢折起
        [00:26.00]路灯一盏一盏替我数着
        [00:34.00]信封里装着整个夏天
        [00:42.00]还有没说完的那句话
        [00:52.00]把今天的晚风寄给你
        [01:00.00]寄到你窗前的那棵树
        [01:08.00]如果它轻轻敲你的窗
        [01:16.00]那是我在说晚安
        [01:24.00]海浪替我盖上邮戳
        [01:32.00]星星在信纸上排成一行
        [01:40.00]不必急着拆开回信
        [01:48.00]等潮水退了再读
        [01:58.00]把今天的晚风寄给你
        [02:06.00]寄到很远很远的地方
        [02:14.00]如果你刚好也在想念
        [02:22.00]就把灯留给我
        """;

    private const string EnglishLyrics = """
        [00:00.00]Evening Post - Paper Lanterns
        [00:18.00]Dusk folds the street up slowly
        [00:26.00]The lamps count the hours for me
        [00:34.00]A whole summer in one envelope
        [00:42.00]And the words I never said
        [00:52.00]I'm mailing you tonight's breeze
        [01:00.00]To the tree outside your window
        [01:08.00]If it taps upon the glass
        [01:16.00]That's me saying goodnight
        [01:24.00]The waves press on the postmark
        [01:32.00]Stars line up across the page
        [01:40.00]No need to write back yet
        [01:48.00]Read it when the tide goes out
        [01:58.00]I'm mailing you tonight's breeze
        [02:06.00]To somewhere far away
        [02:14.00]If you're missing me as well
        [02:22.00]Leave a light on for me
        """;

    // A made-up album cover: an evening sky over the sea.
    private static BitmapSource Cover()
    {
        const int size = 512;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var sky = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromRgb(0x2A, 0x2D, 0x52), 0), new(Color.FromRgb(0x7C, 0x4E, 0x78), .45), new(Color.FromRgb(0xE8, 0x8F, 0x6E), .72), new(Color.FromRgb(0xF4, 0xC0, 0x8A), .78)
            }, new Point(0, 0), new Point(0, 1));
            dc.DrawRectangle(sky, null, new Rect(0, 0, size, size));
            var glow = new RadialGradientBrush(Color.FromArgb(0x90, 0xFF, 0xD9, 0xA8), Color.FromArgb(0, 0xFF, 0xD9, 0xA8)) { RadiusX = .5, RadiusY = .5 };
            dc.DrawEllipse(glow, null, new Point(size * .5, size * .66), 190, 150);
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xFF, 0xE2, 0xB6)), null, new Point(size * .5, size * .66), 70, 70);
            var sea = new LinearGradientBrush(Color.FromRgb(0x3A, 0x3F, 0x6E), Color.FromRgb(0x18, 0x1B, 0x33), 90);
            dc.DrawRectangle(sea, null, new Rect(0, size * .7, size, size * .3));
            var shine = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xD2, 0xA0));
            double[] widths = [110, 84, 60, 40, 26, 14];
            for (int i = 0; i < widths.Length; i++)
            {
                double y = size * .72 + i * 14;
                dc.DrawRoundedRectangle(shine, null, new Rect(size * .5 - widths[i] / 2, y, widths[i], 4), 2, 2);
            }
            var hill = new StreamGeometry();
            using (var g = hill.Open())
            {
                g.BeginFigure(new Point(0, size * .7), true, true);
                g.BezierTo(new Point(size * .08, size * .6), new Point(size * .2, size * .58), new Point(size * .3, size * .7), true, true);
            }
            dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x24, 0x22, 0x40)), null, hill);
        }
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual); bitmap.Freeze();
        return bitmap;
    }

    // ---------- Scenes ----------

    private async Task Stills()
    {
        const double scale = 2;
        _deck.SetExpanded(true, true);
        await Settle(); SetSyncRing(.4);
        await Save("usage", scale);

        Program.Call(_deck, "OpenModelDetails", [typeof(ProviderId), typeof(int)], ProviderId.Claude, 7);
        foreach (var id in new[] { ProviderId.Codex, ProviderId.Cursor, ProviderId.Antigravity })
            Program.Call(_deck, "ToggleModelApp", [typeof(ProviderId)], id);
        await Settle();
        await Save("details", scale);
        Program.Call(_deck, "ShowModelDetails", [typeof(bool)], false);

        SelectPage(DeckPage.Music);
        await Settle();
        await Save("music", scale, 1.3);
        SelectPage(DeckPage.Usage);

        _deck.SetExpanded(false, true);
        await Settle();
        await Save("compact-notch", scale, .7);

        _settings.MusicText = CompactMusicText.Lyrics; Refresh();
        await Settle();
        await Save("compact-notch-lyrics", scale, .9);
        _settings.MusicText = CompactMusicText.None;

        _settings.Style = CompactStyle.Capsule; Refresh();
        await Settle();
        await Save("compact-capsule", scale, 1.1);

        _settings.Style = CompactStyle.Line; Refresh();
        await Settle();
        await Save("compact-line", scale);

        _settings.Style = CompactStyle.Notch; Refresh();
        await QuotaAlert(scale);
        await ClockStyles();
    }

    // The quota notice replaces the collapsed row and is cut off when the row is too short (the reset time goes first), so it
    // is shown on a notch just wide enough for the whole notice plus a 12 DIP margin, with the same invented data.
    private async Task QuotaAlert(double scale)
    {
        var claude = _settings.Apps[0];
        var alert = (System.Windows.Controls.Panel)_deck.FindName("CompactAlert")!;
        async Task Show(double width)
        {
            _settings.NotchWidth = width; Refresh();
            Program.Call(_deck, "ShowAlert", [typeof(AppEntry), typeof(string), typeof(double), typeof(DateTimeOffset?)],
                claude, Loc.T("5 小时", "5-hour"), 91.0, (DateTimeOffset?)_now.AddHours(2).AddMinutes(13).AddSeconds(30));
            await Settle();
        }
        double fit = 0;
        for (double width = CollapsedLimits.NotchWidthDefault; width <= CollapsedLimits.NotchWidthMax && fit == 0; width += 2)
        {
            await Show(width);
            var regions = alert.Children.OfType<FrameworkElement>().ToList();
            if (regions.Count == 4 && regions.All(region => !region.ClipToBounds)) fit = width;
        }
        if (fit == 0) throw new InvalidOperationException("No notch width shows the whole quota notice.");
        await Show(fit + 12);
        await Save("compact-alert", scale);
        Program.Call(_deck, "ClearAlert", []);
        _settings.NotchWidth = CollapsedLimits.NotchWidthDefault; Refresh();
        await Settle();
    }

    // Compact → usage page → music page → system monitor page → compact, with the configured animations. The panel's own animations run
    // slower while they are captured; frame times are recorded on the normal time scale.
    private async Task Hero()
    {
        const double scale = 1.5;
        const int slow = 6;
        _frames.Clear(); _clock = 0;
        _settings.AnimationDuration = 360 * slow;
        _deck.SetExpanded(false, true);
        await Settle(); SetSyncRing(.3);

        await Record(1.6, 1, scale);
        _marks["expand"] = _clock;
        _deck.SetExpanded(true);
        await Record(.5, slow, scale);
        await Record(2.4, 1, scale, fps: 4);

        _marks["musicButton"] = Point(_deck.FindName("MusicPageButton"));
        _marks["switch"] = _clock;
        SelectPage(DeckPage.Music);
        await Record(.5, slow, scale);
        _marks["musicPanel"] = Bounds();
        await Record(2.8, 1, scale);

        // As in Monitor(): App.Exiting keeps the real sampler from starting. The page gets the invented reading as soon as it
        // is built and draws it without easing, as a page that opens on the latest reading does.
        Program.SetProperty(app, "Exiting", true);
        _settings.MonitorWidth = MonitorSizes.Default.Width; _settings.MonitorHeight = MonitorSizes.Default.Height;
        _marks["monitorButton"] = Point(_deck.FindName("MonitorPageButton"));
        _marks["monitorSwitch"] = _clock;
        SelectPage(DeckPage.Monitor);
        Program.Call(Program.Field(_deck, "_monitorView")!, "Update", [typeof(MonitorSnapshot), typeof(bool)], MonitorSample(), false);
        // A new reading every second of the clip, handed over as the sampler would, so the page eases to it and the list reorders.
        double opened = _clock; int fed = 0;
        _onFrame = time =>
        {
            int tick = (int)Math.Floor(time - opened);
            if (tick > fed) { fed = tick; Program.Call(_deck, "MonitorUpdated", [typeof(MonitorSnapshot)], MonitorSample(tick)); }
        };
        await Record(.5, slow, scale);
        _marks["monitorPanel"] = Bounds();
        await Record(2.8, 1, scale);
        _onFrame = null;

        _marks["collapse"] = _clock;
        _deck.SetExpanded(false);
        await Record(.6, slow, scale);
        await Record(1.2, 1, scale);
        _marks["end"] = _clock;
        SelectPage(DeckPage.Usage);
        Program.SetProperty(app, "Exiting", false);

        var folder = Path.Combine(output, "hero");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        var list = new List<object>();
        for (int i = 0; i < _frames.Count; i++)
        {
            var name = $"{i:0000}.png";
            Write(_frames[i].Image, Path.Combine(folder, name));
            list.Add(new { file = name, time = Math.Round(_frames[i].Time, 4) });
        }
        _marks["scale"] = scale;
        _marks["stage"] = new { width = _stage.ActualWidth, height = _stage.ActualHeight };
        _marks["usagePanel"] = new { width = _settings.Width, height = _settings.Height };
        File.WriteAllText(Path.Combine(folder, "frames.json"), JsonSerializer.Serialize(new { frames = list, marks = _marks }, new JsonSerializerOptions { WriteIndented = true }));
        _settings.AnimationDuration = 360;
    }

    // Collapsed notches showing the clock at a fixed invented date and time (2026-09-27 15:25): three styles in different
    // preset colors beside the quota rings, and one shown alone, centred. compose.py arranges them in a labelled grid as
    // compact-clock.png.
    private async Task ClockStyles()
    {
        const double scale = 2;
        var face = Type.GetType("BrimDeck.ClockFace, BrimDeck")!;
        var time = new DateTime(2026, 9, 27, 15, 25, 0);
        (ClockStyle Style, ClockColor Color, bool Alone)[] samples =
        [
            (ClockStyle.Minimal, ClockColor.White, false), (ClockStyle.Segment, ClockColor.Lime, false),
            (ClockStyle.Serif, ClockColor.Amber, false), (ClockStyle.Neon, ClockColor.Pink, true)
        ];
        _deck.SetExpanded(false, true);
        _settings.Style = CompactStyle.Notch; _settings.NotchClock = true; _settings.NotchMusic = false;
        var list = new List<object>();
        for (int i = 0; i < samples.Length; i++)
        {
            var (style, color, alone) = samples[i];
            // Alone means no quota rings and no music, so the clock is centred.
            _settings.ClockStyle = style; _settings.ClockColor = color; _settings.NotchSummary = !alone; Refresh();
            await Settle();
            if (Program.Field(_deck, "_compactClock") is { } clock) Program.SetProperty(clock, "Time", time);
            await Settle();
            var name = $"clock-{i}";
            Write(Capture(scale), Path.Combine(output, name + ".png"));
            string title = alone ? Loc.T("单独显示", "Shown alone") : (string)face.GetMethod("Title")!.Invoke(null, [style])!;
            list.Add(new { file = name + ".png", style = style.ToString(), alone, title });
        }
        File.WriteAllText(Path.Combine(output, "clocks.json"), JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("compact-clock");
        _settings.NotchClock = false; _settings.NotchMusic = true; _settings.NotchSummary = true;
        _settings.ClockStyle = default; _settings.ClockColor = ClockColor.White; Refresh();
        await Settle();
    }

    // The usage page in built-in panel themes that look clearly different, and in an invented custom theme. compose.py
    // arranges them in a labelled grid as themes.png. The theme folder is never read: PanelTheme is marked as loaded and its
    // custom themes are the one below, written to a folder of this run.
    private const string CustomTheme = """
        {
          "id": "warm-paper",
          "name": "暖纸",
          "nameEn": "Warm paper",
          "base": "light",
          "colors": { "surface": "#F3EBDC", "accent": "#B4532A", "clock": "#8A4B2A" }
        }
        """;

    private async Task Themes()
    {
        const double scale = 2;
        var folder = Path.Combine(Path.GetTempPath(), "BrimDeck.ReadmeThemes." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "warm-paper.json"), CustomTheme);
        string[] ids = [PanelThemes.Dark, PanelThemes.Light, "night-owl", "dracula", PanelThemes.Demo, "warm-paper"];
        var theme = Type.GetType("BrimDeck.PanelTheme, BrimDeck")!;
        theme.GetField("_loaded", Program.Any)!.SetValue(null, true);
        theme.GetProperty("UserThemes", Program.Any)!.SetValue(null, PanelThemes.LoadFolder(folder));
        var use = theme.GetMethod("Use", Program.Any)!;
        _settings.Width = 620; _settings.Height = 200;
        SelectPage(DeckPage.Usage);
        _deck.SetExpanded(true, true);
        var list = new List<object>();
        for (int i = 0; i < ids.Length; i++)
        {
            _settings.PanelTheme = ids[i];
            use.Invoke(null, [_settings, false, false]); Refresh();
            await Settle(); SetSyncRing(.4);
            var name = $"theme-{i}";
            await Save(name, scale);
            string title = PanelThemes.BuiltIn(ids[i])?.DisplayName ?? Loc.T("自定义主题示例：暖纸", "Custom theme example: Warm paper");
            list.Add(new { file = name + ".png", title });
        }
        File.WriteAllText(Path.Combine(output, "themes.json"), JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
        Directory.Delete(folder, true);
        _settings.PanelTheme = PanelThemes.Dark;
        use.Invoke(null, [_settings, false, false]);
        _settings.Width = 760; _settings.Height = 240;
        _deck.SetExpanded(false, true); Refresh();
        await Settle();
    }

    // The system monitor page and the readings in the notch, from one invented reading. App.Exiting keeps PresentMonitor from
    // starting the real sampler; the reading is handed to the panel as the sampler would.
    private async Task Monitor()
    {
        const double scale = 2;
        Program.SetProperty(app, "Exiting", true);
        // The page eases new readings in; without animations the first reading is drawn as it is.
        _settings.Animations = false;
        var snapshot = MonitorSample();
        void Feed() => Program.Call(_deck, "MonitorUpdated", [typeof(MonitorSnapshot)], snapshot);

        // The usage page's size, so the two images show at the same scale in the README.
        _settings.MonitorWidth = 760; _settings.MonitorHeight = 240;
        SelectPage(DeckPage.Monitor);
        _deck.SetExpanded(true, true);
        await Settle(); Feed();
        await Save("monitor", scale);
        SelectPage(DeckPage.Usage);

        _settings.NotchMonitor = true; _settings.NotchMusic = false;
        _deck.SetExpanded(false, true); Refresh();
        await Settle(); Feed();
        await Save("compact-monitor", scale);
        _settings.NotchMonitor = false; _settings.NotchMusic = true; Refresh();
        Program.SetProperty(app, "Exiting", false);
        _settings.Animations = true;
        await Settle();
    }

    // A 14-core processor (6 performance cores with two threads each, 8 efficiency cores), 32 GB of memory and a graphics card,
    // read once a second: tick counts the seconds, and tick 0 is the reading of the still image. Every figure moves around its
    // value at tick 0 from one second to the next, and the minute of history is the same figures for the 59 seconds before, so
    // the lines scroll on as the readings come in.
    private async Task FanScenes()
    {
        Program.SetProperty(app, "Exiting", true);
        _settings.Animations = false; _settings.CompactSmoothing = CompactSmoothing.Off;
        _settings.Style = CompactStyle.Capsule; _settings.CapsuleAutoWidth = true; _settings.CapsuleHeight = 32;
        _settings.CapsuleMonitor = true; _settings.CapsuleSummary = true;
        _settings.CapsuleMusic = _settings.CapsuleEqualizer = _settings.CapsuleClock = false;
        _settings.CapsuleOrder = [CompactPart.Monitor, CompactPart.Rings, CompactPart.Music, CompactPart.Equalizer, CompactPart.Clock];
        _settings.CompactReadings = CompactMonitor.Normalize([
            new() { Item = CompactMonitorItems.Cpu }, new() { Item = CompactMonitorItems.Memory }, new() { Item = CompactMonitorItems.Gpu },
            new() { Item = CompactMonitorItems.Fans }, new() { Item = CompactMonitorItems.Download }, new() { Item = CompactMonitorItems.Upload }, new() { Item = CompactMonitorItems.Power }]);
        var snapshot = MonitorSample() with { Fans = new FanSample(4760, 4607), Power = new PowerSample(53, PowerOrigin.Estimated, PowerSource.Components, []) };
        void Feed() => Program.Call(_deck, "MonitorUpdated", [typeof(MonitorSnapshot)], snapshot);
        var fan = _settings.CompactReadings.First(reading => reading.Item == CompactMonitorItems.Fans);
        var theme = Type.GetType("BrimDeck.PanelTheme, BrimDeck")!;
        foreach (string palette in new[] { PanelThemes.Light, PanelThemes.Dark })
        {
            _settings.PanelTheme = palette; theme.GetMethod("Use", Program.Any)!.Invoke(null, [_settings, false, false]);
            foreach (int scale in new[] { 100, 150 })
            foreach (string mode in new[] { "ratio", "rpm", "ring" })
            {
                _settings.PanelScale = scale; fan.Figures = mode == "rpm" ? [CompactFans.Rpm] : null; fan.ShowValue = mode != "ring";
                Refresh(); _deck.SetExpanded(false, true); await Settle(); Feed(); await Settle(); Feed(); await Settle();
                var strip = (FrameworkElement)Program.Field(_deck, "_compactStrip")!;
                double preferred = (double)strip.GetType().GetProperty("PreferredWidth")!.GetValue(strip)!;
                if (strip.ActualWidth + 1 < preferred) throw new InvalidOperationException($"Fan {mode} row clipped: {strip.ActualWidth} < {preferred}");
                await SaveAiIsland($"fans-{mode}-{palette}-{scale}");
            }
        }
        fan.ShowValue = true;
        await SettingsPage("fans-settings", 9);
        Console.WriteLine("Fan dial, RPM and ratio widths passed in both themes at 100% and 150%.");
    }

    private async Task FanPageScenes(bool usb = false)
    {
        Program.SetProperty(app, "Exiting", true);
        _settings.Animations = false; _settings.MonitorFans = true; _settings.CapsuleMonitor = false;
        const ulong gb = 1UL << 30;
        StorageDrive[] drives = [new(0, "Demo SSD", [new("C:", "System", 476 * gb, 104 * gb)]) { Temperature = new("Demo SSD", 43) },
            new(1, "Demo SSD", [new("E:", "Data", 1740 * gb, 205 * gb)]) { Temperature = new("Demo SSD", 42) }];
        if (usb)
        {
            _settings.MonitorTemperatures = true;
            drives = [.. drives, new(2, "USB disk", [new("D:", "", 11175 * gb, 8800 * gb)]) { External = true, Temperature = new("USB disk", 39) },
                new(3, "USB disk", [new("F:", "", 11175 * gb, 4120 * gb)]) { External = true, Temperature = new("USB disk", 41) }];
        }
        var sample = MonitorSample() with { Fans = new FanSample(4760, 4607), Power = new PowerSample(53, PowerOrigin.Estimated, PowerSource.Components, []), Storage = drives };
        // Seed a paused sampler with invented hardware states. Exiting prevents its worker from starting.
        var samplerType = Type.GetType("BrimDeck.Native.SystemSampler, BrimDeck")!;
        using var sampler = (IDisposable)Activator.CreateInstance(samplerType, Program.Any, null,
            [Dispatcher.CurrentDispatcher, (Func<(string?, string?)>)(() => (null, null))], null)!;
        var storage = Program.Field(sampler, "_storage")!;
        Program.SetField(storage, "_count", drives.Length); Program.SetField(storage, "_drives", SensorState.Found); Program.SetField(storage, "_temperatures", SensorState.Found);
        var fanProvider = Activator.CreateInstance(Type.GetType("BrimDeck.Native.ClevoFans, BrimDeck")!, Program.Any, null, [null], null)!;
        Program.SetProperty(fanProvider, "State", SensorState.Found); Program.SetField(sampler, "_fans", fanProvider);
        Program.SetProperty(sampler, "Latest", sample); Program.SetProperty(app, "Monitor", sampler);
        SelectPage(DeckPage.Monitor); _deck.SetExpanded(true, true);
        var theme = Type.GetType("BrimDeck.PanelTheme, BrimDeck")!;
        foreach (string palette in new[] { PanelThemes.Light, PanelThemes.Dark })
        {
            _settings.PanelTheme = palette; theme.GetMethod("Use", Program.Any)!.Invoke(null, [_settings, false, false]);
            foreach (var (width, height) in new[] { (871, 320), (760, 240), (400, 280) })
            {
                _settings.MonitorWidth = width; _settings.MonitorHeight = height; Refresh(); await Settle();
                var view = (FrameworkElement)Program.Field(_deck, "_monitorView")!;
                Program.Call(view, "Update", [typeof(MonitorSnapshot), typeof(bool)], sample, false); await Settle();
                var fans = Program.Field(_deck, "_monitorFans") as FrameworkElement ?? throw new InvalidOperationException($"Missing fan row at {width}×{height}.");
                var readings = (FrameworkElement)_deck.FindName("Island")!;
                var position = fans.TranslatePoint(new Point(), readings);
                if (position.Y < 0 || position.Y + fans.ActualHeight > readings.ActualHeight + 1) throw new InvalidOperationException("Fan row extends beyond the monitor page.");
                if (fans.ToolTip is not string help || !help.Contains("CPU 4760 RPM") || !help.Contains("GPU 4607 RPM")) throw new InvalidOperationException("Fan details missing one of the physical fans.");
                Program.Call(app, "UpdateMonitorExtras", []);
                if (Program.Field(sampler, "_fansWanted") is not true) throw new InvalidOperationException("Expanded page did not request fan sampling independently of the capsule.");
                if (usb && width == 871)
                {
                    var diskView = (FrameworkElement)Program.Field(view, "_storage")!;
                    var rows = (IReadOnlyList<StorageRow>)Program.Field(diskView, "_rows")!;
                    if (!rows.Select(row => row.Label).Order().SequenceEqual(["C:", "D:", "E:", "F:"])) throw new InvalidOperationException("USB capacity rows are missing.");
                    if (rows.First(row => row.Label == "D:").Celsius != 39 || rows.First(row => row.Label == "F:").Celsius != 41) throw new InvalidOperationException("USB temperatures are missing from the page.");
                }
                await SaveAiIsland($"{(usb ? "usb-storage" : "fan-page")}-{palette}-{width}x{height}");
                Program.Call(_deck, "MonitorUpdated", [typeof(MonitorSnapshot)], sample with { Fans = Reading<FanSample>.Unavailable("temporary") });
                if (fans.ToolTip is not string unavailable || unavailable.Contains("0 RPM")) throw new InvalidOperationException("Missing telemetry became zero RPM.");
            }
        }
        Program.SetProperty(fanProvider, "State", SensorState.None); Refresh(); await Settle();
        if (Program.Field(_deck, "_monitorFans") is not null) throw new InvalidOperationException("Unsupported fan hardware kept an empty row.");
        Program.SetProperty(fanProvider, "State", SensorState.Found);
        _settings.MonitorFans = false; Refresh(); await Settle();
        if (Program.Field(_deck, "_monitorFans") is not null) throw new InvalidOperationException("Fan visibility switch did not hide the page row.");
        Program.SetProperty(app, "Monitor", null);
        if (usb)
        {
            await SettingsPage("usb-temperature-settings", 9);
            Console.WriteLine("Internal and USB rows show C:, D:, E: and F: with their temperatures; all page sizes rendered in both themes.");
        }
        Console.WriteLine("Expanded fan rows fit all page sizes; both fan readings, missing telemetry and the visibility switch passed.");
    }

    private static MonitorSnapshot MonitorSample(int tick = 0)
    {
        // A slow wander between -2 and 2 and a jump between -1 and 1 that changes every second; both are 0 at tick 0.
        static double Drift(double t, int k)
        {
            static double Wave(double t, int k) => Math.Sin(t * (.4 + k % 7 * .09) + k * 1.7) * .6 + Math.Sin(t * (1.1 + k % 5 * .13) + k * .9) * .4;
            return Wave(t, k) - Wave(0, k);
        }
        static double Jump(int t, int k) => t == 0 ? 0 : new Random(t * 7919 + k * 104729).NextDouble() * 2 - 1;
        double[] performance = [.62, .48, .71, .35, .54, .27, .44, .19, .58, .31, .23, .12];
        double[] efficiency = [.22, .09, .15, .31, .06, .12, .18, .04];
        int count = performance.Length + efficiency.Length;
        double Core(int i, int t) => Math.Clamp((i < performance.Length ? performance[i] : efficiency[i - performance.Length]) + .05 * Drift(t, i) + .1 * Jump(t, i) + .06 * Drift(t, 98) + .1 * Jump(t, 99), .02, 1);
        double Cpu(int t) => Enumerable.Range(0, count).Average(i => Core(i, t));
        double Gpu(int t) => Math.Clamp(.36 + .05 * Drift(t, 40) + .08 * Jump(t, 40), .02, 1);
        double Down(int t) => Math.Max(60_000, 3_400_000 * (1 + .2 * Drift(t, 50) + .35 * Jump(t, 50)));
        double Up(int t) => Math.Max(20_000, 420_000 * (1 + .2 * Drift(t, 51) + .35 * Jump(t, 51)));

        var cores = new List<CoreSample>();
        for (int i = 0; i < count; i++)
        {
            bool fast = i < performance.Length;
            double usage = Core(i, tick);
            cores.Add(new CoreSample(i, fast ? 0 : 1, fast ? CoreTier.Performance : CoreTier.Efficiency, fast ? i + 1 : i - performance.Length + 1, usage,
                fast ? 3600 + usage * 1700 : 2800 + usage * 1500, fast ? 5400 : 4200));
        }
        var cpu = new CpuSample(cores, 4300);
        const ulong GB = 1UL << 30, MB = 1UL << 20;
        var memory = new MemorySample(32 * GB, (ulong)((18.4 + .1 * Jump(tick, 60)) * GB), (ulong)(24.6 * GB), (ulong)(37.8 * GB), (ulong)(8.9 * GB));
        var network = new NetworkSample(Down(tick), Up(tick));
        double gpuUsage = Gpu(tick);
        var gpu = new GpuSample(gpuUsage, (ulong)(5.2 * GB))
        {
            Name = "NVIDIA GeForce RTX 4070", DedicatedTotal = 12 * GB, SharedBytes = (ulong)(0.4 * GB),
            Engines = [new("3D", gpuUsage), new("Copy", Math.Max(0, .07 + .04 * Jump(tick, 41))), new("VideoDecode", Math.Max(0, .21 + .08 * Jump(tick, 42))),
                new("VideoEncode", 0), new("Compute", Math.Max(0, .03 + .02 * Jump(tick, 43)))]
        };
        // The icons are the only thing taken from this computer: each app's icon is read from its executable where it is
        // installed, as BrimDeck does. An app that is not installed shows its initial instead.
        var prepare = Type.GetType("BrimDeck.ProcessIcons, BrimDeck")!.GetMethod("Prepare", Program.Any)!;
        // Each app's processor use over five seconds, repeated. The figures change every second, and once in the clip (at tick 2)
        // Chrome overtakes Visual Studio Code, so the list reorders once. Tick 0 is the still image.
        ProcessSample App(int pid, string name, string exe, double[] cpuPercents, double memoryMb, int members = 1, params string[] places)
        {
            var path = Installed(exe, places);
            if (path is not null) prepare.Invoke(null, [path]);
            double cpuPercent = cpuPercents[tick % cpuPercents.Length];
            return new(pid, name, cpuPercent, (ulong)(memoryMb * MB), name.ToLowerInvariant(), path) { Members = Folded(name, cpuPercent, memoryMb, members) };
        }
        IReadOnlyList<ProcessMember> Folded(string name, double cpuPercent, double memoryMb, int members) =>
            members > 1 ? [.. Enumerable.Range(0, members).Select(i => new ProcessMember(name, cpuPercent / members, (ulong)(memoryMb / members * MB)))] : [];
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows), system = Environment.SystemDirectory;
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        List<ProcessSample> apps =
        [
            App(4120, "Visual Studio Code", "Code.exe", [182, 170, 120, 115, 118], 1460, 9, Path.Combine(local, @"Programs\Microsoft VS Code\Code.exe")),
            App(6388, "Google Chrome", "chrome.exe", [126, 135, 168, 172, 165], 2380, 14),
            App(9012, "Cursor", "Cursor.exe", [74, 78, 80, 76, 79], 890, 6, Path.Combine(local, @"Programs\cursor\Cursor.exe")),
            App(1876, Loc.T("桌面窗口管理器", "Desktop Window Manager"), "dwm.exe", [41, 44, 39, 42, 40], 210, 1, Path.Combine(system, "dwm.exe")),
            App(7740, Loc.T("Windows 资源管理器", "Windows Explorer"), "explorer.exe", [18, 16, 19, 17, 18], 330, 1, Path.Combine(windows, "explorer.exe")),
            App(5320, Loc.T("网易云音乐", "NetEase Cloud Music"), "cloudmusic.exe", [12, 13, 12, 14, 13], 410, 4),
            App(3304, "Windows PowerShell", "powershell.exe", [9, 8, 9, 8, 9], 160, 2, Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe")),
            App(2210, "Microsoft Edge", "msedge.exe", [6, 7, 6, 7, 6], 720, 5)
        ];
        var processes = ProcessSample.FoldedRanks(apps.Select((sample, i) => sample with { GpuPercent = (i * 17 % 33) / 10d }), null);
        double[] History(Func<int, double> reading) => [.. Enumerable.Range(tick - 59, 60).Select(reading)];
        return new MonitorSnapshot(DateTimeOffset.Now, count, cpu, memory, network, gpu, processes)
        {
            CpuHistory = History(Cpu), GpuHistory = History(Gpu), DownHistory = History(Down), UpHistory = History(Up)
        };
    }

    // Where an executable is installed: the places given, then the App Paths that installers register.
    private static string? Installed(string exe, string[] places)
    {
        foreach (var place in places) if (File.Exists(place)) return place;
        foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
        {
            using var key = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + exe);
            if (key?.GetValue(null) is string path && File.Exists(path.Trim('"'))) return path.Trim('"');
        }
        return null;
    }

    private async Task MusicSizes()
    {
        (double Width, double Height)[] sizes = [(440, 140), (440, 170), (440, 200), (520, 200), (540, 250), (600, 240), (760, 300), (900, 350), (1200, 400), (440, 400), (1200, 140)];
        SelectPage(DeckPage.Music);
        _deck.SetExpanded(true, true);
        foreach (var (width, height) in sizes)
        {
            _settings.MusicWidth = width; _settings.MusicHeight = height; Refresh();
            await Save($"music-{width}x{height}", 1.5);
        }
        // NetEase read from its log, with and without SMTC, and a song without lyrics or a timeline.
        var log = _track with { Id = "demo:log", IsNeteaseLog = true, CanShuffle = false, CanRepeat = false, CanSeek = false, CanLike = false, Liked = false };
        var variants = new (string Name, MediaTrack Track)[]
        {
            ("entry", log), ("hint", log with { CanToggle = false, CanPrevious = false, CanNext = false }),
            ("plain", _track with { Id = "demo:plain", EmbeddedLyrics = "", PositionKnown = false })
        };
        foreach (var (name, track) in variants)
        {
            Program.Call(_deck, "ApplyMediaUpdate", [typeof(MediaTrack), typeof(IReadOnlyList<MediaTrack>), typeof(BitmapSource), typeof(bool)], track, new List<MediaTrack> { track }, _cover, false);
            foreach (var (width, height) in new[] { (440d, 140d), (760d, 300d) })
            {
                _settings.MusicWidth = width; _settings.MusicHeight = height; Refresh();
                await Save($"music-{name}-{width}x{height}", 1.5);
            }
        }
        Program.Call(_deck, "ApplyMediaUpdate", [typeof(MediaTrack), typeof(IReadOnlyList<MediaTrack>), typeof(BitmapSource), typeof(bool)], _track, new List<MediaTrack> { _track, _other }, _cover, false);
        _settings.MusicWidth = 440; _settings.MusicHeight = 200; Refresh();
        SelectPage(DeckPage.Usage);
    }

    // The settings window is built without being shown: its content is taken out, laid out at the default size and
    // captured with the window's resources.
    private async Task SettingsPage(string name, int page)
    {
        const double scale = 1.5, width = 960, height = 640;
        _settings.Theme = SettingsTheme.Dark;
        var window = new SettingsWindow(app);
        window.ShowPage(page);
        var root = window.RootVisual;
        var resources = window.Resources;
        window.Content = null;
        root.Resources = resources;
        TextOptions.SetTextFormattingMode(root, TextFormattingMode.Ideal);
        root.Measure(new Size(width, height)); root.Arrange(new Rect(0, 0, width, height));
        await Settle();
        if (name == "fans-settings")
        {
            static IEnumerable<DependencyObject> Descendants(DependencyObject node)
            {
                yield return node;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    foreach (var child in Descendants(VisualTreeHelper.GetChild(node, i))) yield return child;
            }
            var nodes = Descendants(root).ToList();
            var unit = nodes.OfType<System.Windows.Controls.ComboBox>().First(control => System.Windows.Automation.AutomationProperties.GetName(control) == (_english ? "Fan figure unit" : "风扇数值单位"));
            if (unit.SelectedIndex != 0) throw new InvalidOperationException("Fan default must be the speed ratio.");
            unit.SelectedIndex = 1;
            _settings = app.Settings;
            if (!CompactFans.ShowsRpm(_settings.CompactReadings.First(reading => reading.Item == CompactMonitorItems.Fans))) throw new InvalidOperationException("Fan RPM selector did not update settings.");
            unit.SelectedIndex = 0;
            _settings = app.Settings;
            if (CompactFans.ShowsRpm(_settings.CompactReadings.First(reading => reading.Item == CompactMonitorItems.Fans))) throw new InvalidOperationException("Fan ratio selector did not update settings.");
            var row = nodes.OfType<FrameworkElement>().First(control => control.Tag is CompactMonitorItems.Fans);
            var scroll = (System.Windows.Controls.ScrollViewer)Program.Field(window, "_scroll")!;
            scroll.ScrollToVerticalOffset(row.TranslatePoint(new Point(), (UIElement)scroll.Content).Y - 220);
            await Settle();
        }
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)(width * scale), (int)(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(root); bitmap.Freeze();
        Write(bitmap, Path.Combine(output, name + ".png"));
        Console.WriteLine(name);
        window.Close();
    }

    private object Point(object? element)
    {
        var target = (FrameworkElement)element!;
        var point = target.TranslatePoint(new Point(target.ActualWidth / 2, target.ActualHeight / 2), _stage);
        return new { x = point.X, y = point.Y };
    }

    private object Bounds()
    {
        var island = (FrameworkElement)_deck.FindName("Island")!;
        var point = island.TranslatePoint(new Point(0, 0), _stage);
        return new { x = point.X, y = point.Y, width = island.ActualWidth, height = island.ActualHeight };
    }

    // Captures for the given length of normal time; slow is how much slower the panel's animations run meanwhile.
    private async Task Record(double seconds, int slow, double scale, double fps = 30)
    {
        var watch = Stopwatch.StartNew();
        double start = _clock, last = double.NegativeInfinity;
        while (true)
        {
            double time = watch.Elapsed.TotalSeconds / slow;
            if (time > seconds) break;
            if (time - last >= 1 / fps / 3)
            {
                Equalizer(start + time);
                _onFrame?.Invoke(start + time);
                _frames.Add(new Frame(Capture(scale), start + time)); last = time;
            }
            await Task.Delay(8);
        }
        _clock = start + seconds;
    }

    private void Refresh() { _deck.ApplySettings(); Program.Call(_deck, "RenderCompact", []); }
    private void SelectPage(DeckPage page) => Program.Call(_deck, "SelectPage", [typeof(DeckPage), typeof(bool)], page, false);

    private void SetSyncRing(double fraction)
    {
        // The window never loads here, so ApplySettings stops the timer; the ring is shown only while it runs.
        ((DispatcherTimer)Program.Field(_deck, "_refresh")!).Start();
        Program.SetField(_deck, "_syncCycleStart", DateTime.UtcNow.AddSeconds(-60 * fraction));
        Program.Call(_deck, "RenderSyncButton", []);
    }

    // Equalizer bars follow an invented signal that flows from left to right, 75 ms per bar, like the real ones.
    private void Equalizer(double time)
    {
        static double Signal(double t) => Math.Clamp(.52 + .22 * Math.Sin(t * 7.1) + .16 * Math.Sin(t * 12.7 + 1.3) + .12 * Math.Sin(t * 3.3 + .4)
            + .25 * Math.Pow(Math.Max(0, Math.Sin(t * Math.PI * 2 * 1.05)), 12), .08, 1);
        foreach (var name in new[] { "_musicEqualizer", "_compactEqualizer" })
        {
            if (Program.Field(_deck, name) is not { } equalizer) continue;
            var levels = (double[])Program.Field(equalizer, "_levels")!;
            for (int i = 0; i < levels.Length; i++) levels[i] = Signal(time - i * .075);
            Program.SetProperty(equalizer, "Playing", true);
            Program.Call(equalizer, "Redraw", [typeof(bool)], true);
        }
    }

    private BitmapSource Capture(double scale)
    {
        _stage.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(_stage.ActualWidth * scale), (int)Math.Ceiling(_stage.ActualHeight * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(_stage); bitmap.Freeze();
        return bitmap;
    }

    // The equalizer is set just before the capture; the panel's own tick would otherwise bring the bars to rest.
    private async Task Save(string name, double scale, double equalizer = 1.3)
    {
        await Settle();
        Equalizer(equalizer);
        Write(Capture(scale), Path.Combine(output, name + ".png"));
        Console.WriteLine(name);
    }

    private static void Write(BitmapSource image, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0)));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    // Lets layout, bindings and the first render pass finish.
    private static async Task Settle()
    {
        for (int i = 0; i < 3; i++) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Task.Delay(120);
        for (int i = 0; i < 2; i++) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
}
