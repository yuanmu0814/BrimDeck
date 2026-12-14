namespace BrimDeck.Core;

// How much BrimDeck keeps in memory between uses (DeckSettings.MemoryMode). The app is in one of three states:
// - In use: a panel is open or the settings window is open. Nothing is released, in any mode: what is on screen would take its
//   pages back at once, and a collection would stop it for a moment.
// - Waiting: every panel collapsed and the screen seen. The mode's clean-ups run. Saver cleans up soon after use (TrimAfter) and
//   again every TrimEvery while nothing is used, and does less work while collapsed, saving processor time as well; Balanced
//   does the same after a few minutes, less often; Smooth keeps what it uses (only the heap's room that nothing uses any longer is
//   given back, TidyEvery), keeps readings, captures and caches longer and prepares the pages' code at start, so the panel and its
//   pages open without waiting, and lets go more once only after IdleRelease without input. In every mode the heap's pages are
//   taken out of the working set every 20 seconds and the heap is tidied after each usage refresh (App.Memory.cs).
// - Unseen: the display off or the session locked (Native.DisplayPower.Unseen). Every mode releases once (Saver and Balanced their
//   clean-up, Smooth its deep release), then nothing is scheduled until the user is back; the repeat then counts from the return.
// The monitor page's readings go on in Smooth for as long as the user is at the machine (KeepReading), and the other readings and
// captures that have not been used for a while still stop. In every mode, what a page switched off in the settings built and read with is let go a while after (ReleaseAfter).
// The mode also sets how often what moves for minutes on end is drawn (the karaoke sweep, the equalizer bars, the glides, the
// agents' spinners, the collapsed readings' easing) and how often the system is read while collapsed: each frame of the layered
// window costs the processor, so Saver draws fewer, Balanced draws what the app drew before the modes set it, and Smooth draws
// more. Measured with a song playing and agents working, the three came to about 18%, 27% and 37% of a core (2026-12-10).
public enum MemoryMode { Saver, Balanced, Smooth }

// What a mode does. App.Memory.cs, the samplers, the media sessions and the panels read it.
public sealed record MemoryPlan
{
    // Whether memory is given back while the panel sits collapsed: the heap is compacted, the room it no longer uses handed back to
    // Windows, and the process's pages taken out of its working set. Most of what BrimDeck holds is not on the heap (the windows'
    // pictures, the code in use, what Windows keeps for it), so compacting alone leaves the figure Task Manager shows as it was;
    // taking the pages out is what lowers it. What is taken out comes back on the next use, page by page, so the first opening
    // after a clean-up can be a little slower: the saver mode cleans up soon and often, the balanced mode only after a few minutes
    // without use. The smooth mode runs no such clean-up while the screen is seen, beyond the one owed after the start (TrimDue);
    // it gives back the heap's unused room (TidyEvery) and, like the other modes, the heap's pages every 20 seconds, and lets go
    // more only in its deep release (unseen, or IdleRelease without input).
    public bool TrimWhenIdle { get; init; }
    // The clean-up runs once nothing has been used for TrimAfter, and again every TrimEvery for as long as nothing is and the screen
    // is seen (NextTrim).
    public TimeSpan TrimAfter { get; init; }
    public TimeSpan TrimEvery { get; init; }
    // How long what a switched-off page built and read with is kept (its view, the system readings, the devices, the players), so
    // a page switched off and on again while its switch is tried comes back at once.
    public TimeSpan ReleaseAfter { get; init; }
    // How long the system readings and the devices' batteries keep being read after their page closes, so a page opened again within
    // it shows current figures at once.
    public TimeSpan ReadingsLinger { get; init; }
    // While the readings linger, what the monitor page asked for besides the usage (temperatures, drives, power, frame rate, the
    // graphics adapters' counters) stays asked for too, so it is not primed again when the page opens. The adapters' counters are
    // the costliest part of a reading.
    public bool LingerExtras { get; init; }
    // Once the monitor page has been opened, what it reads keeps being read after it closes, with no end to the linger, for as long
    // as the user is at the machine and a panel has the page, so every later opening shows current figures at once (the drives'
    // activity needs two collections and their temperatures a query to each drive). It stops while the user is away (the display
    // off, the session locked, IdleRelease without input) and starts again when they are back (App.KeepsPageReadings).
    public bool KeepReading { get; init; }
    // The process list's buffer and the programs' icons are kept while the readings pause instead of being read again.
    public bool KeepCaches { get; init; }
    // How long the equalizer's audio capture keeps running after nothing shows the bars (a song paused, the panel opened on another
    // page). Starting it again waits up to two seconds for the system, with flat bars meanwhile.
    public TimeSpan MediaLinger { get; init; }
    // How many recent songs' downloaded covers are kept, so switching back to one shows its cover without downloading it again.
    public int RecentCovers { get; init; }
    // The longest pause between checks of the pointer while it is far from the collapsed surface. The pause shrinks as the pointer
    // nears, so the panel opens as promptly either way; a longer one checks less often while the pointer is far away.
    public int PointerFarMilliseconds { get; init; }
    // The system readings' counters, and the code that builds the pages, are prepared at start, so the first opening does not wait.
    public bool WarmAtStart { get; init; }
    // How often the collapsed row's system readings are taken, in seconds, while no monitor page is open. An open page reads every
    // second in every mode (ReadingSeconds).
    public int CollapsedSeconds { get; init; } = 1;

    // What moves on the row clock (RowFrames), in frames a second; each is 60 or a whole fraction of it, so they all change in
    // the same frames. The karaoke sweep of the collapsed lyric and of the open music page's line.
    public int RowKaraokeFrames { get; init; }
    public int PageKaraokeFrames { get; init; }
    // The equalizer bars, collapsed and on the open music page.
    public int RowBarsFrames { get; init; }
    public int PageBarsFrames { get; init; }
    // The glides: the scrolling title and lyric (MusicMarquee), the quota rings' and readings' carousels (GlideCarousel) and
    // the parts too wide for their room (CompactScroll). Not below 30: a scroll at fewer frames moves visibly in steps.
    public int GlideFrames { get; init; }
    // How many whole cycles the collapsed title and the parts too wide for their room scroll before they rest at their start
    // (MarqueeCycle.Done). Saver scrolls once, as fewer frames would make the scroll uneven.
    public int ScrollLaps { get; init; }
    // Whether the carousels glide from one ring or reading to the next; without, they jump there, as with the app's animations off.
    public bool CarouselGlides { get; init; }
    // The agents' spinners, the waiting pulse and the ringing call's wave (CompactStacks). At 60 the spinner has twice the
    // pictures, so each frame still turns it.
    public int AgentFrames { get; init; }
    // How the collapsed readings' dials and core columns move to a new reading.
    public CompactSmoothing Smoothing { get; init; }
    // How often the heap is checked for room it no longer uses while the panels sit collapsed and the screen is seen, in the mode
    // whose clean-up does not repeat (TrimWhenIdle false); null for never. The modes that clean up have their full clean-up compact
    // the heap instead. Every mode also tidies the heap after each usage refresh and takes the heap's pages out of the working set
    // every 20 seconds (App.TidyAfterUsageRefresh, HeapPages); those are not this check. Between full collections the heap's old
    // generations keep what died in them, and the collector seldom runs one on its own: the smooth mode's heap was measured at
    // 110 MB holding 60 MB that was still used (2026-12-04). The check compacts the heap and hands the room back to Windows once
    // that room is TidyAbove or more, without taking the pages still used out of the working set, so nothing opens more slowly
    // afterwards.
    public TimeSpan? TidyEvery { get; init; }
    public const long TidyAbove = 12L << 20;
    // In the smooth mode, how long with no keyboard or mouse input (GetLastInputInfo) while the screen is seen before its deep
    // release runs once; the user may be listening or watching, so the waiting clean-ups go on. Null in the modes that clean up
    // on their own (TrimWhenIdle), which need no such threshold: they clean up every TrimEvery anyway. The display going off or
    // the session locking runs the release of every mode regardless (the unseen state, App.Memory.cs).
    public TimeSpan? IdleRelease { get; init; }

    // The interval the system readings are taken at, in seconds: every second while a monitor page is open, so the page's figures
    // and graphs move at the same pace in every mode.
    public const int PageSeconds = 1;
    public int ReadingSeconds(bool pageOpen) => pageOpen ? PageSeconds : CollapsedSeconds;

    // A clean-up that is owed in every mode (none since the start, or something was let go since the last) runs this long after the
    // last use at most: what starting leaves behind (the code and data only the start needs, the room the first read of the usage
    // grew into) is most of what an idle panel holds.
    public static readonly TimeSpan OwedAfter = TimeSpan.FromMinutes(1);

    // When the next clean-up is due, or null for none. usedAt: the last use (a panel closed, the settings closed, the mode changed);
    // work BrimDeck does on its own (reading the usage every minute) is not a use and does not put the clean-up off. trimmedAt: the
    // last clean-up, or null while one is owed. An owed one runs OwedAfter after the last use, or sooner in a mode that cleans up
    // sooner; the others TrimAfter after the last use and no sooner than TrimEvery after the last clean-up, in the modes that clean up.
    public DateTime? TrimDue(DateTime usedAt, DateTime? trimmedAt)
    {
        if (trimmedAt is not { } last) return usedAt + (TrimWhenIdle && TrimAfter < OwedAfter ? TrimAfter : OwedAfter);
        if (!TrimWhenIdle) return null;
        DateTime quiet = usedAt + TrimAfter, again = last + TrimEvery;
        return again > quiet ? again : quiet;
    }

    // When the scheduled clean-up runs, or null for none. While the screen is unseen nothing is scheduled: the release on going
    // unseen (ReleasesWhenUnseen) was the last until the user is back. seenAt: when the screen was last seen again after being
    // unseen (DateTime.MinValue if it never was); the repeat counts TrimEvery from it, as from a clean-up, so a return is not met
    // by a clean-up at once. An owed clean-up is not held back by it.
    public DateTime? NextTrim(DateTime usedAt, DateTime? trimmedAt, DateTime seenAt, bool unseen)
    {
        if (unseen || TrimDue(usedAt, trimmedAt) is not { } due) return null;
        if (trimmedAt is not null && seenAt + TrimEvery > due) due = seenAt + TrimEvery;
        return due;
    }

    // Whether the clean-up runs as the screen becomes unseen, in the modes that clean up (the smooth mode runs its deep release
    // instead). It does unless the last clean-up was itself the release for an earlier unseen stretch and nothing has been used
    // since: the screen came back and went again with nothing to give back. unseenReleasedAt: when that release last ran, or null.
    public static bool ReleasesWhenUnseen(DateTime usedAt, DateTime? trimmedAt, DateTime? unseenReleasedAt) =>
        trimmedAt is not { } last || last != unseenReleasedAt || usedAt > last;

    public static readonly MemoryPlan Saver = new()
    {
        TrimWhenIdle = true, TrimAfter = TimeSpan.FromSeconds(45), TrimEvery = TimeSpan.FromMinutes(2), ReleaseAfter = TimeSpan.FromSeconds(30),
        ReadingsLinger = TimeSpan.FromSeconds(3), LingerExtras = false, KeepCaches = false, MediaLinger = TimeSpan.Zero, RecentCovers = 4,
        PointerFarMilliseconds = 320, WarmAtStart = false, CollapsedSeconds = 2,
        RowKaraokeFrames = 15, PageKaraokeFrames = 30, RowBarsFrames = 15, PageBarsFrames = 15, GlideFrames = 30, ScrollLaps = 1,
        CarouselGlides = false, AgentFrames = 15, Smoothing = CompactSmoothing.Off
    };
    public static readonly MemoryPlan Balanced = new()
    {
        TrimWhenIdle = true, TrimAfter = TimeSpan.FromMinutes(3), TrimEvery = TimeSpan.FromMinutes(5), ReleaseAfter = TimeSpan.FromMinutes(2),
        ReadingsLinger = TimeSpan.FromSeconds(10), LingerExtras = true, KeepCaches = false, MediaLinger = TimeSpan.FromSeconds(5), RecentCovers = 16,
        PointerFarMilliseconds = 160, WarmAtStart = false, CollapsedSeconds = 1,
        RowKaraokeFrames = 30, PageKaraokeFrames = 60, RowBarsFrames = 15, PageBarsFrames = 30, GlideFrames = 30, ScrollLaps = 3,
        CarouselGlides = true, AgentFrames = 30, Smoothing = CompactSmoothing.Ten
    };
    public static readonly MemoryPlan Smooth = new()
    {
        TrimWhenIdle = false, ReleaseAfter = TimeSpan.FromMinutes(5),
        ReadingsLinger = TimeSpan.FromMinutes(1), LingerExtras = true, KeepReading = true, KeepCaches = true, MediaLinger = TimeSpan.FromSeconds(30), RecentCovers = 32,
        PointerFarMilliseconds = 160, WarmAtStart = true, TidyEvery = TimeSpan.FromMinutes(3),
        IdleRelease = TimeSpan.FromMinutes(10), CollapsedSeconds = 1,
        RowKaraokeFrames = 60, PageKaraokeFrames = 60, RowBarsFrames = 30, PageBarsFrames = 60, GlideFrames = 60, ScrollLaps = 3,
        CarouselGlides = true, AgentFrames = 60, Smoothing = CompactSmoothing.Thirty
    };

    public static MemoryPlan For(MemoryMode mode) => mode switch { MemoryMode.Saver => Saver, MemoryMode.Smooth => Smooth, _ => Balanced };
}
