using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

// One clock for the motion that runs for minutes on end: the scrolling title and lyric (MusicMarquee), the karaoke sweep, the
// equalizer bars, the agents' spinners and pulses (CompactStacks), the collapsed readings' easing (MonitorStrip), and the glides
// of the rings, readings and parts too wide for their room (GlideCarousel, CompactScroll). The window is layered, and each frame
// it composes costs the render thread several milliseconds whatever changed in it. The glide's animation clocks and the sweep's
// CompositionTarget.Rendering made WPF compose at the display's 60 Hz while a song played, and the bars' and spinners' own
// timers added frames that fell between those: with a song playing, the render thread used about 40% of a core (2026-12-08).
// On one clock, everything that moves changes in the same frame.
// A step is given the time (Eased.Now) and returns whether it still moves. Each step has a rate, in frames a second, that the
// memory mode sets (MemoryPlan.GlideFrames and the others): 60, or a whole fraction of it such as 30, 15 or 10. The clock counts
// in sixtieths of a second and ticks only as often as the steps registered need (60 a second only while one of them runs at 60),
// and a step at 30 or 15 steps on the ticks that are whole thirtieths or fifteenths, so steps at different rates still change in
// the same frames. A change of the mode (Use) takes effect at once, for the steps already running too.
internal static class RowFrames
{
    // The fastest the clock runs, and what every rate divides.
    public const int MaxRate = 60;
    // The memory mode's plan the rates are read from; App.ApplyMemoryMode sets it at start and on every change of the mode.
    public static MemoryPlan Plan { get; private set; } = MemoryPlan.Balanced;
    private sealed class Entry(Func<double, bool> step, Func<MemoryPlan, int> rate)
    {
        public Func<double, bool> Step = step; public Func<MemoryPlan, int> Rate = rate;
        // How many sixtieths of a second apart the step is taken.
        public int Period = PeriodOf(rate(Plan));
    }
    private static readonly Dictionary<object, Entry> Steps = [];
    private static readonly List<object> Order = [];
    // The owners a frame goes over, taken again after a change; a step may start or stop others, itself included.
    private static object[] _pass = [];
    private static bool _changed;
    private static PromptTimer? _timer;
    // The time of the last tick in sixtieths of a second, and how many sixtieths the clock now ticks apart (the largest that
    // every registered step's period is a whole number of).
    private static long _at;
    private static int _tick = 2;

    // rate: the step's frames a second, read from the plan now and again whenever the mode changes. A lambda that captures nothing
    // (static p => p.GlideFrames) is made once by the compiler, so starting a step again allocates nothing for it.
    public static void Start(object owner, Func<double, bool> step, Func<MemoryPlan, int> rate)
    {
        if (Steps.TryGetValue(owner, out var entry)) { entry.Step = step; entry.Rate = rate; entry.Period = PeriodOf(rate(Plan)); }
        else { Steps[owner] = new Entry(step, rate); Order.Add(owner); _changed = true; }
        _timer ??= new PromptTimer(Dispatcher.CurrentDispatcher, Tick);
        Pace();
        if (!_timer.IsEnabled) _timer.Start();
    }

    public static void Stop(object owner)
    {
        if (!Steps.Remove(owner)) return;
        Order.Remove(owner); _changed = true;
        if (Order.Count == 0) _timer?.Stop(); else Pace();
    }

    // The memory mode changed: every step running takes its new rate, and the clock its new pace.
    public static void Use(MemoryPlan plan)
    {
        Plan = plan;
        foreach (var entry in Steps.Values) entry.Period = PeriodOf(entry.Rate(plan));
        Pace();
    }

    private static int PeriodOf(int rate) => Math.Clamp((int)Math.Round((double)MaxRate / Math.Max(1, rate)), 1, MaxRate);

    private static void Pace()
    {
        int tick = 0;
        foreach (var entry in Steps.Values) tick = Divisor(tick, entry.Period);
        if (tick == 0) return;
        _tick = tick;
        if (_timer is not null) _timer.Interval = TimeSpan.FromSeconds((double)tick / MaxRate);
    }
    private static int Divisor(int a, int b) { while (b != 0) (a, b) = (b, a % b); return a; }

    private static void Tick()
    {
        // The next whole tick: after a change of pace the clock moves to a time every step's period still falls on.
        long at = _at = (_at / _tick + 1) * _tick;
        double now = Eased.Now;
        if (_changed) { _pass = [.. Order]; _changed = false; }
        foreach (var owner in _pass)
        {
            if (!Steps.TryGetValue(owner, out var entry)) continue;
            if (at % entry.Period != 0) continue;
            if (!entry.Step(now) && Steps.TryGetValue(owner, out var still) && ReferenceEquals(still, entry)) Stop(owner);
        }
        if (Order.Count == 0) _timer?.Stop();
    }
}
