# Plan: less memory in the tray-only process

Written 2026-11-28 for a new session. **A plan only: no code has been changed.** It covers two small changes, *step 1*
and *step 2* below, and records what was measured so nobody has to measure it again.

Everything below was measured on Linux (KDE Plasma, Ubuntu 26.04, glibc 2.43) with Worklapse 0.1.4 as the installed
AppImage (.NET 10.0.15, single file), four monitors, active-application mode, AV1 at quantizer 40. Nothing was measured
on Windows; see *Windows* at the end.

Read `docs/PROJECT.md` first: *Decisions* (Encoding, Playback decoding), *Benchmarks behind these choices* including the
"Native memory on Linux" paragraph, and *Next steps → 1b*. The developer's working rules are in `docs/HANDOFF.md`,
*Before you start*, item 4; they still apply.

## What happens today

With the main window closed and recording going on, the process grows all day.

| When (2026-11-27, started 12:05) | Resident | GC heap, as the GC counts it | Resident in the GC's regions |
|---|---|---|---|
| 17 minutes: the window opened at the start and was closed at 12:11 | 318–330 MB | 90 MB | not separable (see the note) |
| 7 hours, no window since | 557–589 MB | 126 MB, 34 MB of it free objects | 195 MB |
| 7 hours, after two ordinary full collections | 528 MB | 69 MB | 195 MB |
| 11 h 25 min, after opening and closing the window (the app's own release pass) | 442 MB | 80 MB | 108 MB |
| 40 minutes after that | 476 MB | | 128 MB |

Counting shared pages once (PSS), the 7-hour figure is 489 MB and the one after the pass 374 MB.

*Note.* One breakdown made during this investigation labelled every anonymous mapping that starts on a 64 MB boundary
as a glibc arena. .NET's GC regions start the same way, so that bucket was mostly the GC. The malloc arenas are 30–60 MB
(depending on whether an encode is running), of which about 15 MB is live.

Live managed objects don't grow: 62 MB at 17 minutes, 54 MB at 7 hours, both after a full collection. Of those 54 MB,
**31.3 MB is the trained suggestion classifier**: 263,641 objects, of which six `Dictionary<string, double>` count
tables are 9.4 MB, a `HashSet<string>` vocabulary 5.2 MB, and the rest the word strings. No UI objects survive the
window close: the largest Avalonia object left is 65 KB.

So the increase, about 237 MB resident (318 → 557), is:

| Part | About | Covered by |
|---|---|---|
| GC space beyond live data: free and dead objects, and committed region space | 85 MB | Step 2 |
| Code read from disk as the UI was used: the app file 63 → 119 MB, ICU data 3 → 31 MB, Skia and fonts 10 → 23 MB, libaom 4.5 → 9 MB | 95 MB | Nothing here: only a split (PROJECT.md *1b*) or an exit gives it back |
| Thread stacks touched by the UI | 10–20 MB | Nothing here |
| Malloc heaps and small items | the rest | Very little |

Most of the code is clean file pages, which the kernel evicts under memory pressure, so resident memory overstates its
real cost.

## Step 1: release the trained classifier when the window closes

**Why.** `SuggestionEngine._trained` (`src/Worklapse.Core/Suggestions/SuggestionEngine.cs`, line 29) is trained the
first time Day review or the Overview asks for it and kept until what it learns from changes. `App` owns the one engine
(`App.axaml.cs`, line 30), so once any window has been used, the model stays in the tray process for the rest of the
day. On Windows screen reading is on, so the vocabulary is probably larger there.

**Change.**

1. Add to `SuggestionEngine`:

   ```csharp
   /// <summary>Lets go of the trained classifier; it is trained again when next needed. Waits for a training under way.</summary>
   public async Task ForgetAsync()
   {
       await _turn.WaitAsync().ConfigureAwait(false);
       try { _trained = null; }
       finally { _turn.Release(); }
   }
   ```

   Taking the turn matters: a training in progress would otherwise put the model back a moment later. Don't wait on the
   turn synchronously from the UI thread, because training loads every labelled day and can take seconds.

2. In `App`, the main window's `Closed` handler (line 324) calls `ReleaseMemory()` at once. Before that, forget the
   classifier, and run the pass once that has completed (at once when no training is under way). A small method started
   by the handler without awaiting does it: `await _suggestionEngine.ForgetAsync();` then `ReleaseMemory();`, with a
   failure logged. The existing pass (two aggressive, compacting, blocking collections with the finalizers in between,
   then `NativeHeap.Trim()`, on the UI thread at Background priority) then collects the model.

**Why it is safe.** Nothing uses the classifier while no window is open. Work the views started is dropped when the
window closes: Day review bumps `_suggestionVersion` in its `Dispose` and the Overview checks `IsDisposed`, so a
`WorkOutAsync` or `RefreshAsync` waiting for its turn returns without training. `PastScreenReading` uses only the
static `SuggestionEngine.LabelledDays`.

**Cost.** The next time a view asks, the classifier is trained again. Its own comment says that takes milliseconds;
building its examples reloads the labelled days, which already happens whenever the labels, links, title rules, projects
or another 1,000 screen words change. It runs on a background thread, so the window doesn't wait: Day review shows the
stored suggestions until the new ones arrive, as it does today.

**Test.** In `tests/Worklapse.Tests/SuggestionStoreTests.cs`, beside the test that holds a classifier (line 218):
after `await engine.ForgetAsync()`, `engine.Classifier(history, SuggestionOptOuts.None, settings.MaxCaptureLength)`
returns a new instance although nothing it learns from changed, and a second call returns that same instance.

**Not included:** dropping `_vocabulary` in favour of asking `_counts` whether a word is known (another 5.2 MB, for six
lookups per word instead of one). Leave it unless 5 MB matters.

## Step 2: run the release pass after each encode

**Why.** The pass the window close runs is the only thing found that gives the GC's committed space back to the OS. At
11 h 25 min, opening and closing the window brought the process to 442 MB and the GC's regions to 108 MB, the lowest
the 11-hour process ever got; it had been 528–589 MB during the day, with 128–195 MB in the regions. Two ordinary full
collections just before had cut the GC's own figure from 126 to 69 MB, but only 30 MB of resident memory and nothing in
the regions. And it climbs back: 20 MB in the regions in the 40 minutes after the pass. So the pass has to run while
nobody opens a window. After each encode is the natural moment, every 15 minutes or so per monitor, and the encoder's
native memory is trimmed there already (`Av1Encoder.Dispose`).

**Change.** In `App.CreateSink` (`App.axaml.cs`, line 243), where the encoder's events are wired, subscribe to
`encoder.SegmentEncoded`. It is raised on the encoder thread after a segment is encoded; nothing uses it yet. Schedule
one `ReleaseMemory()` per burst: the segments of several monitors finish within seconds of each other (three at
23:46:20–24), and a pass posted at Background priority would otherwise run between them. A `DispatcherTimer` with a 30 s
interval does it: restart it on each event (through `Dispatcher.UIThread.Post`, since the event comes from another
thread) and stop it when it fires. Stop it in `CloseDownAsync` too.

**How long the pass takes.** It is the work the window close already does. Measure it once by hand, with a
`Stopwatch` around the two collections while the window is open, and put the number in PROJECT.md. If it is longer than
about 100 ms, run it only while the main window is closed (`_mainWindow is null`): that is where the memory sits for
hours. While Day review is playing, a pass may cost a frame; if that shows, skip it then as well.

**What it doesn't do.** It doesn't touch the code read from disk or the thread stacks, and it doesn't stop the staging
buffers from being allocated. That is step 4 below, which is optional.

## Not in this plan

- **Step 3, cap glibc's arenas: rejected.** They hold about 15 MB of live allocations. The batch encoder's arena keeps
  329 MB of address space in five 64 MB heaps, but no pages between encodes. A cap (`mallopt(M_ARENA_MAX, 2)`, or
  `MALLOC_ARENA_MAX=2` in the environment) could recover at most the fragmentation between arenas, 25 MB or so, and
  would move the encoder's allocations into the main heap. The experiment needs no code, if anyone wants it: start
  Worklapse once from a terminal with `MALLOC_ARENA_MAX=2 ~/Applications/WorklapseApp.AppImage` and compare after a
  few hours.
- **Step 4, reuse the staging buffers: optional, later.** Each 15-minute segment allocates frame-sized arrays that die
  at the encode: the writer's previous-frame copy (`StagingFile.cs`, line 90) and its `MemoryStream` payload, the
  reader's frame buffer (lines 154–159), and `SpaceReclaimer.cs`, line 134. They are 3.1 MB each at 1920×1080 and
  7.4 MB at 3440×1440. A pool keyed by length, rented in the constructors and returned in `Dispose`, would remove that
  churn; `FramePool` (`DecodedFrame.cs`, line 62) is the pattern, and `FrameProvider`'s reader keeps its buffer for the
  cursor's life and copies frames out, as now. It recovers the same bytes as step 2 and doesn't remove the need for the
  pass, since other garbage builds up too.
  *2026-11-28:* the reader's buffers and `SpaceReclaimer`'s are now allocated in the encoder process (PROJECT.md, *How
  recording works*), which exits after each burst; only the writer's are left in the tray process.
- **Splitting the recorder from the UI (PROJECT.md *1b*).** The numbers for it: with steps 1 and 2, an 11-hour-old
  process sits at about 410 MB instead of 528–589 MB. What is left over a day is the 95 MB or so of code read from
  disk, the GC's live data, and the runtime's own 57 MB of native libraries, which a recorder-only process keeps too.
  §1b's "60–80 MB" recorder is optimistic on Linux for that reason.

## Verification

The scripts below only read `/proc` and the runtime's counters. Never quit or restart the installed Worklapse for a
measurement; only one instance runs, so measuring a new build means switching to it, which is the developer's call.
Use a copy of the data folder for anything that records (`WORKLAPSE_CONFIG_DIR`, see PROJECT.md *Building, running,
testing*).

1. Use the app for a few hours with recording on. Open the main window once and close it: that trains the classifier,
   which step 1 should then release.
2. Resident memory and where it is. The `GC regions (blocks of 12 MB and up)` row is the one to watch.

   ```bash
   P=$(pgrep -n -x Worklapse); echo "pid $P, $(ps -o etime= -p $P | tr -d ' ') up"
   python3 - "$P" <<'EOF'
   import collections, re, sys
   PID = sys.argv[1]; H = 64 << 20
   recs = []; cur = None
   for line in open(f'/proc/{PID}/smaps'):
       m = re.match(r'([0-9a-f]+)-([0-9a-f]+) (\S+) ([0-9a-f]+) \S+ \S+\s*(.*)', line)
       if m: cur = dict(s=int(m[1],16), e=int(m[2],16), perms=m[3], path=m[5].strip(), rss=0, pss=0); recs.append(cur)
       elif cur is not None:
           if line.startswith('Rss:'): cur['rss'] = int(line.split()[1])
           elif line.startswith('Pss:'): cur['pss'] = int(line.split()[1])
   guards = {r['e'] for r in recs if r['perms'] == '---p'}
   c = collections.Counter()
   for r in recs:
       n, kb, ln = r['path'], r['rss'], (r['e'] - r['s']) / 1024
       if not kb: continue
       if n == '':
           if ln >= 12000: c['GC regions (blocks of 12 MB and up)'] += kb
           elif r['s'] % H == 0: c['malloc arenas'] += kb
           elif r['s'] in guards and ln >= 1000: c['thread stacks'] += kb
           else: c['other anonymous'] += kb
       elif n == '[heap]': c['main malloc heap'] += kb
       elif 'doublemapper' in n: c['runtime native libraries'] += kb
       elif n.endswith('/Worklapse'): c['app file'] += kb
       elif 'libicudata' in n: c['ICU data'] += kb
       else: c['other files (Skia, fonts, libc, libaom, SQLite...)'] += kb
   tot = sum(r['rss'] for r in recs); pss = sum(r['pss'] for r in recs)
   print('RSS %.0f MB   PSS %.0f MB' % (tot / 1024, pss / 1024))
   for k, v in c.most_common(): print('  %6.1f MB  %s' % (v / 1024, k))
   EOF
   xwininfo -root -tree 2>/dev/null | grep -c -i '"Worklapse"' | sed 's/^/Worklapse windows open: /'
   ```

3. The GC's own figures: `dnx dotnet-counters monitor --process-id <pid> --counters System.Runtime`. Read
   `dotnet.gc.last_collection.heap.size` and `...fragmentation.size` per generation. Piped, its table comes out
   garbled and only prints rows that changed; strip the escape codes and keep the last value of each row.
4. Last, because it triggers a full collection: `dnx dotnet-gcdump collect --process-id <pid> --output
   /tmp/opencode/wl.gcdump`, then `dnx dotnet-gcdump report /tmp/opencode/wl.gcdump`. The first line is the live
   total; the listing shows only objects of 1 KB and up. Delete the file afterwards. (`dotnet-dump`'s `dumpheap -stat`
   lists dead objects too; don't read it as live.)

**Target.** After several hours with the window closed: the `GC regions` row at about 130 MB or less, resident memory
about 410 MB or less, and in the gcdump no `ProjectClassifier`, with a live total of 25–40 MB.

**Windows.** Not measured. PROJECT.md has the whole app at 88–100 MB and the recorder alone at 50 MB private, so both
steps gain less there. Compare Task Manager's *Memory (private working set)* after a few hours, before and after.

## Afterwards

Update `docs/PROJECT.md`:

- *Benchmarks behind these choices*, after the "Native memory on Linux" paragraph: the two tables above
  (2026-11-27/28), the note about the mislabelled arenas, and how long the release pass takes.
- *Next steps → 1b*: the corrected estimate under *Not in this plan*.
- *Known gaps*: "Avalonia and .NET are the bulk of the remaining footprint while recording (~88 MB in all…)" is a
  Windows figure. On Linux the tray-only process is 318 MB after 17 minutes and, with these steps, about 410 MB after
  a day.
- *How recording works* or *Errors and the log*: a sentence that the release pass also runs after each encode, and
  that the classifier is let go of when the window closes.
