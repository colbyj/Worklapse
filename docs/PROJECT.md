# Worklapse — project notes

Worklapse is a successor to [TimeSnapper](https://timesnapper.com) for Windows and Linux. It takes a
capture of the screen every few seconds, logs which app and window had focus, and lets you play a day
back to work out how long you spent on what. The main workflow: drag across part of the day's timeline,
read how much of it was active, productive and idle, and delete noise (a game after hours, a video at
lunch) before totalling project hours.

This document records what has been decided, how the code is put together, where things stand, and
what to do next. It's meant to be enough to pick the work up again in a new session.

---

## Decisions so far

| Topic | Decision | Why |
|---|---|---|
| Platforms | Windows first, then Kubuntu 26.04 (KDE Plasma, Wayland). GNOME, XFCE, Mint/X11 later. | The developer dual-boots; Linux is the long-term home. |
| UI toolkit | .NET 10 + Avalonia 12 | Familiar stack, runs on both. |
| Look | **KDE Breeze-style with a little Windows flavour** (since 2026-12-28 the theme is its own package, [Windsock.Avalonia](https://github.com/colbyj/Windsock.Avalonia), shared with other apps; only the timeline and status colours are here, in `Theming/AppBrushes`): Breeze control styling, system font (9 pt Segoe UI / 10 pt Noto Sans), 4 px corners, Fluent System Icons, desktop control sizes (Fluent compact density plus own templates for scroll bars, tabs, check boxes, spinners). Colours follow the OS, live: Windows 11 light/dark with the system accent; on KDE the active colour scheme from kdeglobals; on GNOME and the other GTK desktops (XFCE, Cinnamon, MATE, Budgie, …) Adwaita light/dark (colours only, untested); elsewhere Breeze light/dark with the portal accent. On Windows the tool bars and timeline strip share the window colour, like Windows 11's own apps. Settings → Application can pick another desktop's look (Windows / KDE / GTK) and force light or dark; the desktop's accent is kept. Timeline meaning colours stay fixed (dark variants). A dense desktop-app layout (tool bars, status bars; no menu bar since 2026-10-19: it repeated the rail and tool bars), not a web-app look. | Asked for explicitly; an earlier pass with cards and big padding looked like a web app, and a later one still looked touch-sized (2026-10-18). |
| What to capture | Choice of active application, primary monitor, selected monitors, or all monitors. The developer uses all monitors. | Matches TimeSnapper's options; all monitors became practical once video compression was in. |
| Idle | Stop capturing after N minutes without input (default 5) and while the screen is locked. When the limit is hit, the captures since the last input are re-marked as idle. | Idle time should be time without input, not time after the threshold. |
| Video format | AV1 (libaom), one stream per monitor, 90-frame segments (15 min at 10 s), constant quantizer, default 40, adjustable 20–55 in Settings (warning from 48). | Measured: roughly 2.5× smaller than per-frame WebP or JPEG at the same readability. |
| Recording as images | **Optional, video stays the default.** Settings → Recording: Video (AV1), JPEG images or WebP images, each format with its own quality slider over its full range (JPEG 1–100, default 15, TimeSnapper's; WebP 0–100, default 20, agreed 2026-10-18). A file per changed capture and monitor, `images/YYYY-MM-DD/HHmmss-m<monitor>.jpg/.webp`, which other programs can open. Each choice has a one-line trade-off under it, and a preview (as in TimeSnapper) shows the primary monitor's most detailed part as stored, at 1:1, with a running estimate of the space: while Settings is open the primary monitor is captured every interval and stored as the recorder would (`StorageEstimate`), for the chosen format only, and the average per capture is shown, so video's falls from its key frame as captures come in. Agreed 2026-10-17/18. AVIF was measured (2026-10-18: clearest text at WebP 20's size, ~0.3 s per 3440×1440 image, ~+110 MB while encoding) and left out as not different enough; AV2 has only its slow reference encoder so far; JPEG XL was worse at that size. | Asked for, like TimeSnapper. WebP was checked by eye: text clearer at 10 than JPEG at 15 (developer). Images take far more disk (see Benchmarks) and WebP more CPU than JPEG, but each is exact for its moment (no stale small text), deleting is deleting files, and playback needs no decoder. |
| Encoding | **Batch encoding, in a process of its own.** Captures are converted to I420 (YUV 4:2:0, 1.5 bytes per pixel) at capture time and go into a staging file per segment (XOR against the previous capture, Brotli-compressed); full segments are encoded one at a time, at below-normal priority, by a child process (the same executable with `--encode`) that is started for each burst of segments and exits when the queue drains (built 2026-11-28; see How recording works). Staged segments left over by a crash or quit are encoded on the next start. libaom runs with 2 threads, `cpu-used` 6, and **intra block copy and global motion off** (`Av1Encoder.DefaultOptions`, 2026-11-28; this changes the bytes written for screen content, not the format or the quantizer). | Four live libaom encoders used about 850 MB (their frame-buffer pool is fixed; most options barely help). In the tray process an encode cost +230 MB at 3440×1440 and left memory behind; in the child it costs the tray process ~9 MB, all of libaom's memory goes back to the OS when the child exits, and a crash in libaom ends only the child. The two tools held 35% of the encoder's peak (the block hash for key frames of screen content) for no measurable gain in size or sharpness. Slower encoding was agreed as acceptable (developer, 2026-11-28), but nothing slower used less memory: fewer threads used more. |
| Encoding modes | One mode only (no battery mode, no quick encode). | The developer's laptop is effectively always plugged in; simplest to build. |
| Small-text accuracy | Accepted: at the default quantizer, small changes (a clock digit, a status label) can show the previous value for a while. The app/title log is exact regardless. A two-level fix exists (key frames q45, other frames q10) but costs 30–125 MB/hour during video playback, so it's not used. | Tracking relies on the log; the video is for context. |
| Screen capture (Windows) | GDI BitBlt in 64-row strips into one small shared bitmap; each strip is hashed (XxHash3, for change detection) and converted straight into one shared I420 frame. No `CAPTUREBLT` (it makes the cursor flicker and isn't needed with DWM). | DirectX Desktop Duplication needed Direct3D devices that cost ~90 MB+ of driver memory on the hybrid-GPU laptop; strips and I420 cut pixel buffers from ~105 MB to ~28 MB. |
| Playback decoding | One libaom decoder per monitor, single-threaded, closed after 15 s unused; a 64 MB cache of recent frames as I420 in pooled buffers, converted straight into the on-screen bitmap. | Each open decoder holds ~60 MB (1920×1080) to ~145 MB (3440×1440) of reference frames and buffers; every extra thread adds 30–40 MB for little speed. The old setup (8 decoders × 8 threads, 400 MB BGRA cache, a new 20 MB array per frame) reached ~3 GB. |
| Rendering (Windows) | Avalonia software rendering by default; `"UseGpuRendering": true` in `settings.json` switches to the GPU (ANGLE/Direct3D 11) at the next start. Agreed 2026-10-16; in Settings (General, "Draw with the GPU") since 2026-10-21. | Measured: GPU rendering cost ~80 MB more while recording, ~450 MB more while reviewing four monitors, and kept ~200 MB after the review closed, with no CPU saving in a normal-sized window. It may be smoother with Day review maximized on a very large or high-DPI screen (not measured). |
| Mica (Windows 11) | With the Windows look on Windows 11 22H2+, the main window's title bar, rail and the views' tool bars show Mica; nothing else does (developer's choice 2026-10-21, after trying more: Mica as a frame around Settings' solid tab page looked out of place). Those surfaces are transparent (`UiChromeBrush`, `UiChromeHeaderBrush`), each view's content below its tool bar sits on a solid panel, and DWM draws Mica behind (Windsock's `WindowBackdrop`, attached by `MainWindow`: Avalonia `Transparent`, frame extended over the client area, `DWMWA_SYSTEMBACKDROP_TYPE`). Settings and the dialogs are solid, like Windows' own tabbed dialogs. Text in the main window is antialiased in grey while Mica is on. | Avalonia's own Mica (`TransparencyLevelHint = Mica`) needs WinUI composition, so GPU rendering; DWM's works with software rendering too (checked both, light and dark, maximize/restore). ClearType text smears over a transparent background. |
| Deleting | Mark ranges in Day review → they're hidden from totals at once → confirm later to delete permanently. The batch encoder then removes the deleted frames from disk: a segment with no frame left in use is deleted; one with some is rebuilt from those frames (decoded and encoded again at its quantizer), however few frames were deleted; a segment still staged leaves the deleted frames out when it's encoded. | Matches the review workflow: decide at the end of the day. **The purpose is that deleted content is gone** (nothing a client could be shown by accident); disk space is a bonus (developer, 2026-10-17). So there is no "only when it saves enough" rule, despite the small quality cost of a rebuild. |
| Productive time (On-task / Off-task / Unclassified) | Shown as **On-task** and **Off-task** since 2026-10-29 (Productive and Other before). Since 2026-12-06 (schema 17, developer: orange only for time explicitly off-task) an app or site is on-task, off-task or **unclassified** (`apps.on_task` / `sites.on_task`: 1, 0 or NULL; until then `productive`, off-task by default, and the migration made those unclassified). Unclassified time is drawn in a neutral lavender-grey and counted on its own (Day review's stats, the Overview's No project rows); Settings → Applications' checkboxes are three-state (a dash = unclassified), and Day review's menus offer Mark X on Every Day as ▸ On-task / Off-task / Unclassified. **Day review's side panel checkboxes mark time, not the app** (developer, 2026-12-06: nothing beyond the day looked at should change): an Applications row's On-task marks that app's or site's time on the day (the selection's, on the selection's list), a segment row's (and the frame line's) that stretch, by hand as Mark Time as does. They show how that time counts, a dash when it's unclassified or mixed; a click on a dash checks it. Each has a tooltip saying so; the app's or site's default is set from the row's right-click menu. The same goes for an Applications row's **Project** box (developer, 2026-12-06): it sets that app's or site's time on the day by hand, as a segment row's does, and shows the one project over it (or Mixed); the link, every day, is right-click → Link X on Every Day to ▸, which decides only for time not already set to a project by hand or by a window title rule. The app's or site's class is a **default**: time can be marked On-task or Off-task by hand in Day review (right-click → Mark Time as ▸), which decides over it (`captures.task_mark`, schema 16; developer, 2026-10-29: so a tutorial video can be on-task without making the site on-task). Marked time just takes the colour (no other mark on the timeline); the frame line says "(marked)". Off-task and unclassified time teach suggestions "no project" and aren't suggested; on-task time teaches its range's project. A third level, "don't learn" (for a quick switch to another project inside a block), was considered and left out: title rules and the short-switch rule cover that. Apps (by exe name) and websites are marked on Settings → Programs or by right-clicking in Day review. **The more specific one decides** (developer, 2026-10-17): a capture with a site follows the site; otherwise its app. So a browser marked on-task covers its pages without a site, and (since schema 17) those whose site is unclassified. Classification is looked up when a day is read, so a change applies to all history. Kept in the database, not `settings.json` (it belongs with the history). | Decided 2026-10-16/17. |
| Excluded apps and sites | Marked on Settings → Programs (Excluded column, next to Productive). While an excluded app (by exe name) or site has the focus, **nothing is recorded** (no capture at all), so that time shows as *Not recorded*; once the idle limit passes it is recorded as idle as usual (an idle capture has no app or frames). Excluded if the app or the site is (a browser excluded covers all its pages). A browser tick whose site can't be read (private window, too slow) is recorded as the browser. Recorded history is left as it is. Kept in the database like the productive marks; an excluded app or site keeps its row when its captures are deleted. | Developer, 2026-10-18: nothing kept rather than time-and-name; the Programs list only (something must be recorded once before it can be excluded); no browser-specific handling for now. |
| Projects and the main window | **Designed and built 2026-10-18** (phases 1–6) — see Next steps, *1a*. One main window (Overview, Day review, Timesheet) replaces the status window; time is labelled with projects by linking apps/sites to them, overridden by hand in Day review; a timesheet holds one line per project per day with the hours to bill. | The developer logs contract hours; the status window was "somewhat useless". |
| Websites | Read from the browser's address bar through UI Automation at capture time (Chrome, Edge, Firefox), storing the **host name only, minus a leading `www.`** (mail.google.com and docs.google.com are separate; www.github.com is github.com). New captures only; older ones fall back to their browser's classification. Private windows record no site. | Agreed 2026-10-16/17. Measured: ~1 ms per capture, no measurable cost to the browsers' memory (see Benchmarks). |
| Plugging monitors in and out | Each capture records which monitors were attached (its *layout*), captured or not; Day review shows only those, and its Monitor list only those. Captures from before (schema < 6) get a layout worked out from their frames. *Selected monitors* are kept by the monitor's stable identity (Windows: device interface path, EDID model + connector), not `\\.\DISPLAYn`. Agreed 2026-10-17. | A replug on 2026-10-17 made Windows move and rename the monitors three times in 20 s; each arrangement became new `monitors` rows, and Day review drew all seven at once, on top of each other ("impossible to use"). |
| When a day starts | Settings → General → Days: *Day starts at*, any minute 00:00–23:59 typed as a 24-hour time (`DayStart` in `settings.json`, default midnight). A day is named by the date it starts on, so with 04:00 the hours after midnight belong to the day before, and with 22:00 Monday 21:00 is Sunday's. Applies to every view at once (Day review, Overview, Timesheet, "today"); nothing stored changes, and notes and logged time stay with their date. Timelines measure from the date's midnight, so a late night runs past 24 h (12 AM, 1 AM …). `Core/History/LocalDay`; `HistoryStore` takes the day start. | Developer, 2026-10-20: works into the early hours and wants them in the day before; asked for any time, not whole hours. |
| TimeSnapper history | Import it and play the old JPEGs back in place (referenced, not converted). | The goal is reviewing old days. |
| Shared history across OSes | **Works without app changes** (2026-11-05): point each OS's `DataFolder` (each OS has its own `settings.json`) at the same folder on a drive both can mount, for example the Windows data folder on an NTFS drive that Linux mounts with ntfs3 (a BitLocker drive is unlocked with `cryptsetup` `bitlk`, which can go in `/etc/crypttab`). Only one OS runs at a time, so SQLite's locking is enough. Windows Fast Startup must be off, or Linux sees a half-closed NTFS volume. If the drive isn't mounted when recording starts, the data folder can't be created and recording fails. Still open: program names differ by OS (`firefox` / `firefox.exe`, see HANDOFF-LINUX), so marks and links made on one OS don't cover the other. | The developer dual-boots. |
| Processes | **Two kinds of process from one executable** (built 2026-11-28; see *The host and the window process*): the **host** (a normal start: tray, recorder, encoder child, updates; never starts Avalonia) and the **window process** (`Worklapse --ui`), started by the host when a window is wanted and gone when its last window closes. | What the windows touch (code, Skia and font caches, GC space) stays resident in a long-lived process and no collection gives it back; an exit does. Measured on Linux: the tray-only host is ~90 MB resident instead of ~122 MB at start, and ~87–92 MB instead of ~160 MB after the window has been open. A window crash no longer stops recording. |
| Onboarding | **Built 2026-11-24** after a pilot user was lost. A **welcome window** (`WelcomeWindow`) opens over the main window at the first start that isn't a login start (`WelcomeShown` in `settings.json`; existing installs see it once too) and from the rail's question mark: three pages, *Welcome* (what is recorded, that it stays local, the tray and the rail's pause button), *Choose what's recorded* (Settings' Recording tab itself, the shared `RecordingSettings` control, on its own `SettingsViewModel`; there's no Cancel, so closing the window applies it) and *How a day goes* (projects and links, Day review's select → Set Project / Mark for Deletion / Suggestions, Time Log and Timesheet, with Set Up Projects… opening Settings on Projects). Each view (Overview, Day review, Timesheet) has a **tip bar** under its tool bar (`HintBar`, `Hints`) until it's closed (`DismissedHints`); the welcome window's last page can bring them back. While the welcome window is open, Settings brings it to the front instead of opening (two dialogs would apply settings over each other). | Developer, 2026-11-24: both a welcome window and tips in each view; the Recording settings shown in the welcome window must not be a second copy (DRY). |
| Compiling and globalization | **Native AOT and invariant globalization** (2026-11-28). Both OSes publish one executable compiled ahead of time (`PublishAot` in `Worklapse.App.csproj`), not a single-file JIT bundle; builds and tests still run on the JIT. No ICU: dates are shown as yyyy-MM-dd, times on a 24-hour clock, weekday and month names in English, and names sort ordinally ignoring case, whatever the user's locale. | Worklapse sits in the tray all day; on Linux at about 400 MB. AOT has no JIT, no executable-memory double mapping and no private memory for generated code: the code is file-backed, so the kernel can evict it. ICU was about 31 MB resident. Measured headless on Linux, same code, right after start: tray only 112 → 56 MB resident, with the Overview open on real data ~980 → ~860 MB. The developer chose ISO dates everywhere. |
| Reading screens on Linux | **Tesseract, linked statically into worklapse_native, in short-lived processes of its own** (2026-11-29; SUGGESTIONS.md, *Phase 5*). Tesseract 5.5.3 and Leptonica 1.87.0 through two trimmed overlay vcpkg ports (`native/ports`), the C++ runtime linked in too; `tessdata_fast` English (4 MB) beside the executable, fetched by the build and checked by its SHA-256, nothing downloaded at run time. Read in Worklapse started with `--read-screens`, one process per reading thread, exiting after 5 s without a picture. Page mode 11 (sparse text), scaled to 150%, words 60%+ sure. | Static, as for libaom: no dependency on the distribution's libtesseract or its language packs. In the host Tesseract kept 70–100 MB more resident while recording; in a child the host stays within ~10–15 MB (1080p) of not reading, and Tesseract's memory goes back when the child exits. The settings recover ~85% of the words Windows' OCR reads, and nearly all of the suggestion accuracy screen words add (see the evaluation). |
| The suggestion classifier on disk | **Saved in the data folder as `classifier.bin`** (2026-11-29), with the key it was trained under; a window process reads it when the key matches exactly and otherwise trains and saves again. Only the classifier: each day's worked-out stamps stay in memory. The key (`SuggestionEngine.Key`) is the in-memory cache's staleness rule, made exact where it wasn't and now surviving between window processes; see *Suggestions* in SUGGESTIONS.md. A file, not a table: the host writes the database every few seconds, and a 7–20 MB blob rewritten after every change of the labels would grow the WAL by as much each time, hold the write lock while it's written, and leave the database that much bigger (`secure_delete` also zeroes the old copy's pages); the file is written to a temporary file and renamed over the old one. Hand-written, little-endian, with a checksum, so Windows and Linux read each other's in a shared data folder. Unreadable or damaged: trained again (logged once). Training counts words by id: one lookup per word through a reused buffer, no string per word. | Every window process trained again: 3–4 s and ~1.4 GB of allocations with the developer's year of history before its first suggestions; reading the file takes ~30 ms (see Benchmarks). The developer didn't want per-day state kept. |

### Benchmarks behind these choices (4 monitors: 3440×1440, 2560×1600, 2×1920×1080)

- Per-capture size, quiet desktop work: whole-screen JPEG 15% ≈ 431 KB, WebP q25 ≈ 410 KB,
  changed-tiles-only WebP ≈ 40–55 KB, **AV1 low-delay q40 ≈ 22 KB** (all monitors together).
- AV1 above about q48 starts showing wrong/stale small text; SSIM does not catch this, only visual checks do.
- libaom keyframes cost about 12 CPU-seconds for all four monitors; ordinary frames 0.2–0.3 s.
- Memory: four live encoders ≈ 850 MB. After batch encoding and GDI capture, recording ran at
  ≈ 225–250 MB; with strip capture and I420 staging it runs at ≈ 160–170 MB (status window open;
  ≈ 88 MB since switching Avalonia to software rendering),
  with a short spike while a segment is encoded. Most of what is left is Avalonia/.NET.
- An 8-hour day (from the developer's first recordings, all four monitors): ≈ 75–100 MB, against
  ≈ 240 MB for TimeSnapper's active-window JPEGs (its archive averages 123 MB per calendar day).
- For comparison, TimeSnapper itself (a .NET Framework WinForms app) runs at ≈ 43 MB private memory.
- Reading screens on Linux (Tesseract, 2026-11-29): ~0.9 s CPU for a typical window on one core (Windows OCR: ~83 ms);
  in a nested KWin session recording a screen full of changing code, 0.97 s a capture at 1920×1080 and 1.41 s at
  3440×1440 (10–14% of one core at a 10 s interval), in a reading process of 54–132 MB that exits between captures;
  the host 63–69 MB against 52–53 MB not reading (in-process Tesseract: 121–203 MB). The AppImage grew from 32.9 MB to
  37.7 MB (worklapse_native.so 10.9 → 17.2 MB unstripped, plus the 4 MB language data).
- Playback decoding (libaom 3.15, screen content at q40): key frame 50–100 ms, inter frames ~12 ms single-threaded
  (~8 ms with 4 threads) for 3440×1440. Decoder memory grows by one ~9 MB frame buffer per frame until all 8
  reference slots are filled (the encoder uses them all); one decoder's memory is ~62 MB at 1920×1080 and
  ~144 MB at 3440×1440 with one thread, ~190 / ~225 MB with 2–8 threads.
- Day review, all four monitors (2026-10-16, software rendering, private memory): ~88 MB recording only →
  ~640 MB peak while stepping or playing → ~260 MB once decoders close after 15 s idle → ~100 MB after the window
  closes. Before the fix: up to ~2.8–3.1 GB, and memory stayed high after closing.
- Native memory on Linux (2026-11-26): glibc's malloc keeps what a thread frees in that thread's arena, so the
  batch encoder's memory stayed resident after every encode (the thread lives as long as the app), and the review's
  after its decoders closed; a day-old recorder was at ~705 MB, ~400 MB of it in malloc arenas. `NativeHeap.Trim`
  (`malloc_trim(0)`, 5–9 ms) now runs after an encoder is disposed, after decoders close and in `ReleaseMemory`.
  Measured on the four monitors' sizes (3 batches of 20 captures each, then a review of them): after each batch
  401/417/437 MB → 114/134/149 MB; after the review closed 669 → 165 MB; peaks 413–479 → 328–371 MB while
  encoding, 814 → 566 MB while reviewing. Windows' heap returns large blocks by itself.
  What is left after a batch (~155 MB, level from the third batch on over ten) is not a leak: native memory in use
  stays at ~2 MB, live managed data at ~18 MB (the sink's previous frame per monitor); the rest is ~70 MB of freed
  large-object space the GC keeps committed (each segment allocates a new frame-sized array for its staging writer
  and reader). An aggressive GC brings it to 89 MB. Reusing those arrays would cut it, if it ever matters.
  (Since 2026-11-28 the reader's arrays and libaom are in the encoder process; see the next paragraph.)
- The window process with a year of history (2026-11-28, Linux, AOT, a copy of the developer's database: 623k captures,
  52 days with ranges set by hand, 9.4M screen-word tokens on them; nested KWin at 1920×1080; RSS in MB, two runs each):

  | | Overview | Month | Week | Day review (busy day) | 10 min idle | peak |
  |---|---|---|---|---|---|---|
  | Before | 864–867 | 959–994 | 980–1001 | 1009–1035 | 1010–1037 | 1093–1119 |
  | Training streamed | 210–226 | 222–259 | 227–261 | 228–288 | 228–288 | 331–367 |
  | And `MemoryRelease.Soon` (chosen) | 130–132 | 142–149 | 139–145 | 191–194 | 193–196 | 274–276 |

  Live managed data was 42 MB on the Overview and 65 MB after Day review throughout; the rest was garbage. Training the
  classifier (the first suggestions worked out in each window process) collected every labelled day's examples into one
  list before training: ~600–700 MB of `"screen:"+word` strings, all alive at once, so that gen2 collection's survivors set
  a huge gen2 budget and no further full collection came (12 gen2 collections in the whole run); every later load (the
  Month view worked out 25 days' suggestions, +320 MB) piled onto it. Training now reads the examples a day at a time.
  What was still left was freed space the background collections don't compact (gen2 fragmentation 30–70 MB) and
  regions kept committed: `MemoryRelease.Soon` runs one aggressive compacting collection and `malloc_trim` 2 s after a
  period or a day's suggestions are done (42–74 ms each). Forcing another collection after that changes nothing. Of the
  ~130 MB on the Overview: GC regions 43 (the classifier ~20: 235k distinct words), the executable 32, malloc and other
  anonymous ~36, Skia, fonts and other files ~20.
- The suggestion classifier, words by id and saved (2026-11-29, a copy of the developer's database taken that day: 52
  labelled days, 632 ranges set by hand, 458k captures with screen words; 6 labels). Training alone, a scratch program
  (JIT, Release, `SuggestionEngine.Classifier` on a new engine, three runs): before 3.7–3.8 s, 1384 MB allocated, the
  classifier 30.7 MB live; words by id 3.1 s, 757 MB, 23.6 MB; read from `classifier.bin` (7.1 MB) instead, ~30 ms and
  28 MB allocated, 20.9 MB live. Saving takes ~20 ms. What training still allocates is mostly the screen words split into
  a string each (`ScreenWordStore.Get`). Every capture's probabilities on 67 days and every suggestion on them were
  bit for bit the same as before, and `LeaveOneDayOut` with the words in the database gave the same table (all days:
  rules 46.5%, guessed 91.8%, filled 89.4%). The key takes ~120 ms each time a day is worked out, ~85 ms of it the
  `count(*)` over `screen_words` that was in the stamp before (a scan of the table); the labelled days' captures add ~30 ms.
  The window process, as in the entry above (nested KWin, AOT, the same Overview → Month → Week → Day review sequence, a
  fresh copy of the database each run; RSS in MB, two runs each; *first suggestions*: from the window process's start to
  the Overview's first day of suggestions, *all*: to its last):

  | | Overview | Month | Week | Day review | 10 min idle | peak | first suggestions | all |
  |---|---|---|---|---|---|---|---|---|
  | Before (5df3e7b) | 131 | 141–143 | 138–141 | 152–156 | 154–158 | 243–260 | 4.2–4.3 s | 4.8–4.9 s |
  | Words by id | 123–127 | 139–142 | 137–139 | 150 | 152 | 224–236 | 3.5–3.6 s | 4.1–4.2 s |
  | And saved, first open (trains, saves) | 125–126 | 136–140 | 132–136 | 144–146 | 146–148 | 235–253 | 3.6–3.7 s | 4.4–4.5 s |
  | And saved, next open (reads it) | 118–121 | 130–135 | 125–130 | 140 | 142 | 201 | 0.5 s | 1.2–1.3 s |

  The peak is still Day review's (decoders) and the views' loading, not training, once the classifier is read.
- Encoding one segment (2026-11-28, Linux, i7-14700HX): 90 frames staged as the recorder does from the frames in
  `test-recording/` (52 and 67 distinct frames, played forwards then backwards to make 90), AV1 q40, `cpu-used` 6.
  A scratch program per run (encoding alone in a fresh process, as the encoder process does), peak private memory
  (`RssAnon`, sampled every 20 ms) and peak resident (`VmHWM`), 2 threads unless given:

  | Settings | 1920×1080: time, private, resident, size | 3440×1440: time, private, resident, size |
  |---|---|---|
  | **Before** (libaom defaults) | 6.0 s, 160–165 MB, 199–204 MB, 334 KB | 17.9 s, 355 MB, 394 MB, 1647 KB |
  | 1 thread | 9.7 s, 187 MB, 226 MB | 32.2 s, 271 MB¹ |
  | 4 / 8 threads | 4.4 / 4.0 s, 170 / 172 MB | |
  | `row-mt=0` | 9.8 s, 190 MB | 32.3 s, 271 MB¹ |
  | `enable-intrabc=0` | 5.8 s, 114 MB, 154 MB, 334 KB (same bytes) | 17.1 s, 253 MB, 292 MB, 1642 KB |
  | **`enable-intrabc=0`, `enable-global-motion=0` (chosen)** | 5.3 s, 104 MB, 144 MB, 335 KB | 16.1 s, 231 MB, 270 MB, 1639 KB |
  | the chosen two and `sb-size=64` | | 17.2 s, 221 MB, 259 MB, 1644 KB |
  | **Chosen, in `Worklapse --encode`** (single-file publish, the whole child) | 5.3 s, 101 MB, 136 MB | 16.0 s, 222 MB, 257 MB |
  | Before, on 2 efficiency cores (`taskset`, 3.9 GHz) | 9.7 s, 166 MB | 29.2 s, 361 MB |
  | Chosen, on 2 efficiency cores | 8.7 s, 106 MB | 25.8 s, 236 MB |
  | Chosen, 1 thread on 1 efficiency core | | 54.3 s, 252 MB |

  ¹ With `enable-intrabc=0`. One thread and `row-mt=0` give the same bytes (libaom's single-threaded path); 2, 4 and
  8 threads give the same bytes as each other. No change of more than ±7 MB, at either size: `enable-tpl-model=0`,
  `deltaq-mode=0`, `enable-restoration=0`, `enable-cdef=0`, `enable-warped-motion=0`, `enable-obmc=0`,
  `enable-keyframe-filtering=0`, `reduced-reference-set=1`, `max-reference-frames=3` (17% larger at 3440×1440),
  `tile-columns=1`, `min-partition-size=8` (same bytes; 16 was 17% larger), `enable-ref-frame-mvs=0`, and the .NET
  GC's `GCgen0size` and `gcConcurrent`. `lag-in-frames` is 0 already (`av1.c`), and `row-mt` on.
  Where the memory goes: intra block copy hashes every block position of a key frame that libaom detects as screen
  content (~90 MB at 1920×1080, ~205 MB at 3440×1440, the peak; libaom used it on two of the four test monitors and
  gained nothing measurable); global motion builds a pyramid of each frame (~20 MB at 3440×1440). What is left is
  mostly the 16 reference-frame buffers, which fill up over the first frames whatever the options.
  Quality, the four test monitors, before → chosen (PSNR over all planes, average / worst frame; size):
  1920×1080 busy 46.25 / 34.20 → 46.26 / 34.21 dB, 334 → 335 KB; 1920×1080 quiet 55.50 / 53.87 → 55.52 / 53.84 dB,
  186 → 186 KB; 3440×1440 45.67 / 42.70 → 45.66 / 42.82 dB, 1647 → 1639 KB; 2560×1600 (wallpaper; not detected as
  screen content, 193 → 175 MB) 52.64 / 52.33 dB both, 159 KB both. Not checked by eye.
  The recording process while a segment is encoded (a scratch recorder: `FrameSink` with 90 frames, then
  `CloseAll`, private memory): in the process, 20 → peak 123 → 31 MB after at 1920×1080 and 26 → 255 → 60 MB at
  3440×1440; with the encoder process, 20 → 23 → 23 MB and 26 → 35 → 35 MB. The child starts and exits in 0.03 s
  (31 MB resident when idle).
  A 15-minute segment of the largest monitor takes under a minute on one efficiency core, so a modest machine keeps
  up with four monitors comfortably.
- The developer's previous TimeSnapper archive: 415,736 captures (Dec 2025 – Oct 2026), 34.7 GB of JPEGs
  at ~85 KB each.
- Reclaiming space (2026-10-16, copy of real data): deleting 00:12–00:18 from a 90-frame 3440×1440 segment
  (2.06 MB) rebuilt it as 55 frames, 1.30 MB (37% freed), in 11–18 s. Peak while
  rebuilding: +320 MB private, the same as an ordinary staged encode (+302 MB measured the same way); back to
  baseline afterwards. Twice-encoded vs once-encoded frames: PSNR (luma) mean 48.3 dB, min 38.1 dB; the frames
  before the gap 47–63 dB, after it 38–48 dB (predicted across six minutes of change). Small text (taskbar clock,
  terminal, IDE file list, Notepad++ lists and status bar) reads the same at 1:1 in the worst frames, with some
  extra ringing at edges; no stale or wrong text seen. Recording memory unchanged (three alternating runs each:
  90/81/81 MB vs 92/82/82 MB before).
- Images (2026-10-17, one real capture of each monitor, single-threaded, libjpeg-turbo 3.2 / libwebp 1.6 method 4):

  | Monitor | JPEG 15 | JPEG 30 | WebP 10 | WebP 25 | WebP 50 | AV1 key frame q40 |
  |---|---|---|---|---|---|---|
  | 3440×1440 (IDE, browser) | 204 KB, 22 ms | 316 KB | 165 KB, 393 ms | 215 KB, 380 ms | 296 KB | 457 KB, 3.7 s |
  | 1920×1080 (busy) | 83 KB, 9 ms | 118 KB | 61 KB, 166 ms | 76 KB, 145 ms | 101 KB | 128 KB, 0.4 s |
  | 2048×1280 (wallpaper) | 36 KB, 11 ms | 62 KB | 23 KB, 182 ms | 33 KB, 192 ms | 51 KB | 97 KB, 0.9 s |

  Decoding: JPEG 4–16 ms, WebP 6–36 ms. AV1 inter frames are ~10–30 KB for all monitors together, so images are
  roughly 10–20× the disk of video for the same screens; WebP costs about as much CPU per changed frame as AV1 (~0.2–0.4 s
  for 3440×1440), JPEG about a twentieth of that.
- Recording memory by format (2026-10-17, recorder without the UI, all four monitors, 3 minutes each, run twice
  alternating, ~20 changed monitor captures per run): video 50 MB private (peak commit 58–60 MB), JPEG 15 25 MB
  (38–41), WebP 25 25–26 MB (38–39). Images need no staging (video keeps each monitor's previous frame for its
  deltas, ~17 MB here) and no encoder later (+300 MB for a while every 15 minutes). CPU over the 3 minutes: video
  5.1–5.4 s (before its AV1 encode), JPEG 5.3–5.4 s, WebP 9.0–9.7 s.
- Reading the site (2026-10-17, test windows): after the first read of a window, 0.2–1 ms (the address bar's
  element is remembered per window); the first read 10–30 ms, and up to ~250 ms for a Firefox whose
  accessibility tree isn't built yet (over the 300 ms limit that capture simply gets no site). Average over all
  test windows, popups included: 1.1 ms. UI Automation adds ~7 MB to the reading process; Worklapse recording
  all monitors stayed at 79–81 MB while reading sites. Browsers: a Firefox and a Chrome read every 2 s for 90 s
  against an identical untouched one: same memory growth (Firefox +66 vs +58 MB, Chrome flat), same CPU for
  Firefox, ~1 s more CPU for Chrome over the 90 s (with a full search every read; Worklapse reads a remembered
  element every 10 s). A browser turns its accessibility on when first read and keeps it on until it restarts.

---

## Code layout

```
native/
  src/av1.c                   C wrapper around libaom (encode I420, decode to I420 or BGRA, set options)
  src/image.c                 JPEG (libjpeg-turbo) and WebP (libwebp): encode I420, decode to I420 or BGRA
  src/color.c                 colour conversions (I420 is BT.709 full range; JPEG/WebP files BT.601)
  src/ocr.c                   Linux only: reads text in a grayscale picture with Tesseract (for suggestions)
  ports/                      overlay vcpkg ports: Leptonica and Tesseract trimmed to what ocr.c uses
  worklapse_native.targets    MSBuild: builds the native library when needed, libraries static via vcpkg:
                              native/win-x64/worklapse_native.dll (Windows), native/linux-x64/worklapse_native.so (Linux);
                              on Linux also fetches Tesseract's English data (tessdata_fast) once, by its SHA-256
src/
  Worklapse.Core/             settings, SQLite storage, recorder loop, platform interfaces, history reading,
                              TimeSnapper import (Import/), what a timelapse holds (Export/), the tray icon's interface,
                              menu and pictures (Tray/; the pictures are .ico files drawn by tools/TrayIconRenderer),
                              the host's loop, socket and protocol (Hosting/)
  Worklapse.TimeSnapperReader/ 32-bit .NET Framework 4.8 helper: reads TimeSnapper's Firebird database with TimeSnapper's
                              own engine and streams it to the import; copied next to Worklapse.exe
  Worklapse.Video/            native interop, IVF files, staging files, frame sink (video or images), batch encoder and
                              its encoder process, frame provider for playback, MP4 writer, reading past screens, and on
                              Linux the screen reading processes (TesseractReader, ScreenReaderProcesses)
  Worklapse.Capture.Windows/  GDI screen capture, foreground window, browser site (UI Automation), idle time, lock detection,
                              the tray icon (Win32Tray)
  Worklapse.Capture.Linux/    KDE Plasma (Wayland): KWin screenshots over D-Bus, a KWin script for the screens and the
                              active window, idle from the Wayland compositor, lock from the screen saver service; the
                              tray icon (StatusNotifierTray, DBusMenu) and notifications (DesktopNotifications)
  Worklapse.App/              the executable: Program picks the process; Host/ is the host (tray, recorder, updates; no
                              Avalonia); App and the rest are the window process's Avalonia windows (main window with its
                              rail: Overview, Day review, Timesheet; settings dialog)
tools/TrayIconRenderer/       draws the tray icon's pictures (Avalonia and Skia, headless); run by hand, see Tray icon
tests/Worklapse.Tests/        xUnit v3 tests (storage, recorder, staging, AV1 round trip, playback frames, history, reclaiming space, sites, monitor layouts, images, the tray)
docs/PROJECT.md               this file
docs/HANDOFF.md               briefs for the next tasks, for a new session
docs/HANDOFF-LINUX.md         the Linux port's brief: smoke testing and finishing it on Kubuntu
```

### How recording works

1. `Recorder` (Core) ticks every interval on a background task. It skips the tick when paused or locked,
   records an idle capture when there's been no input for the idle limit, and otherwise:
2. asks `IForegroundWindowProbe` for the focused window (app, title, bounds, and for a browser the site) and
   `IScreenSource` for the monitors attached; if the app or site is excluded (Settings → Programs) it records
   nothing for this tick; otherwise it records the monitors as the capture's layout (idle captures too), and
   captures each monitor chosen by the capture mode;
3. reuses a monitor's previous frame when the new capture's pixel hash equals that frame's (the recorder keeps the
   hash with the frame; comparing per device name went wrong after a replug), otherwise appends the
   capture to `FrameSink` (in active-application mode, everything outside the window is blacked out first), which
   stages it for video or writes it as an image (see How images are stored);
4. writes the capture, its layout and frame references in one SQLite transaction.
5. When a segment has 90 frames (or recording pauses), `BatchEncoder` encodes it to AV1 on its own thread,
   rewrites the frame offsets to point into the `.ivf` file, marks the segment encoded and deletes the staging file.
   The encoding itself runs in a child process (`EncoderProcess`; `App.CreateSink` passes
   `EncoderCommand.ThisExecutable()`: `Environment.ProcessPath` with `--encode`, or the dotnet host and the app's
   assembly in a development run). `Program.Main` checks for `--encode` before Velopack, the single-instance mutex,
   the log and Avalonia, and runs `EncoderWorker`: no window, no database, no log. The child is started for the first
   job of a burst and told to exit (its input closed) when the queue drains, before `Idle` is raised; the segments
   queued together go through one child, one after another. The parent keeps the database: for each segment it sends
   an `EncodeJob` (the staging file, the `.ivf.tmp` to write, size, quantizer, and each staged record with whether it is
   kept) over the child's standard input and reads back where each frame went (`EncoderProtocol`: hand-written binary,
   a handshake with a protocol version first, then one response per job, the result or the error's message). The
   parent then renames the `.tmp` and updates the database as before, so the video is the same bytes as an encode in
   the process (a test checks this) and written the same atomic way. Rebuilding a segment after deletes decodes it
   into its new staging file in the child too (`RestageJob`). A job that fails in the child is reported as before; a
   child that crashes or is killed fails the segment the same way (`EncodingProblem`, `EncodingFailed`, the log, with
   the end of its error output), its `.tmp` is deleted, the segment stays staged, and the next job starts a new child.
   Disposing the encoder (quit, a change of data folder) kills a child that is encoding; the segment stays staged and
   is encoded at the next start. A child whose input ends during a job (Worklapse crashed) stops at its next frame.
   The child sets its own priority to below normal, and on Windows turns off the crash dialog (`SetErrorMode`); it is
   started with `CreateNoWindow` and redirected standard streams, so no console appears. Without an `EncoderCommand`
   (most tests, `FrameSink`'s default) the same jobs run on the encoder thread.
   Frames whose captures were deleted while it was staged are left out (a frame no `frames` row refers to by then
   counts as deleted, so every appended frame must get its `frames` row in the same transaction).
   The host runs its release pass (a compacting collection, then `NativeHeap.Trim`) each time the encoder's queue
   drains (`BatchEncoder.Idle`), whether or not a window is open: the windows are in another process. (The pass that
   closing the main window ran, and letting go of the trained suggestion classifier first, went with the split: the
   window process exits instead.)

### The host and the window process (built 2026-11-28)

Worklapse runs as two kinds of process from the one executable, plus the encoder's (above). `Program.Main` picks:
`--encode` is the encoder; `--ui` is the **window process**; anything else is the **host**, after the single-instance
mutex. Only the window process starts Avalonia, so the host never maps Skia, HarfBuzz, fonts or X11 (checked in
`/proc/<pid>/maps`), and what the windows touched goes back to the OS when their process exits.

**Who owns what.**

| Host (`Host/HostApp`, on its `CommandLoop`) | Window process (`App`, Avalonia's UI thread) |
|---|---|
| The recorder, the platform's services (KWin session, GDI, idle, lock, the desktop entry KWin checks), the frame sink and batch encoder (and so its encoder process), the recording state, encoding problems and deleted content left on disk, pause | Every window and view model: main window, Day review, Overview, Timesheet, Settings, welcome window, error window, exports, TimeSnapper import, Video Files |
| The tray icon and notifications (*recording started*, *still running in the tray*) | The `SuggestionEngine` and its trained classifier (saved in the data folder, `classifier.bin`, so the next window process reads it) |
| Update checks, downloads and installs (`Updates/AppUpdates`) | Showing the update (`UpdatesViewModel`), *Update Now* |
| Read Past Days (`BackgroundScreenReading`; it goes on with no window) | Its progress window, through `RemotePastReading` |
| The single-instance mutex, the socket, `--autostart`, the release pass after encodes, the crash report at start | Writing the autostart entry or Run key when Settings applies (as before; same executable) |

Both open the same database, as the recorder and the UI did before as separate connections: WAL, `busy_timeout`
5 s, each connection used from one thread. Nothing caches what another process writes: the recorder reads exclusions
from the database each tick, the views read at each load, the suggestion engine's stamps come from the database. Both
read `settings.json`: whichever saves it tells the other (`SettingsStore.Saved` → `SettingsSaved`), which reads it
again (`SettingsStore.Reload`, raising `Changed`); so the recorder follows Settings (interval, data folder, frame
storage, pause when locked, all checked in the nested session) and the windows follow what the host saves (Read
Past Days' state). The two could only overwrite each other if both saved within the same moment.

**The socket.** A Unix domain socket (`Core/Hosting/HostEndpoint`): `$XDG_RUNTIME_DIR/Worklapse-<user>.sock` on Linux,
`%TEMP%\Worklapse-<user>.sock` on Windows (AF_UNIX, Windows 10 1803+). With `WORKLAPSE_CONFIG_DIR` set, the socket and
the mutex get a hash of that folder in their name, so a test run is a separate instance from the real one. The host
listens only while it holds the mutex, replaces a socket file a crashed host left, and refuses to replace one a live
host answers on.

**The protocol** (`Core/Hosting/HostProtocol`, `HostMessages`): hand-written binary, no reflection. Each message is its
length (4 bytes) and its body: a kind byte, then its fields in BinaryWriter's encoding. The client says `Hello`
(protocol version, role: window or second start, pid); the host answers `Welcome` (version, pid, whether the desktop
knows the primary monitor, whether the recording preview and Read Past Days are available). A version mismatch (an
update replaced the file while the old host runs) ends the connection. Requests carry an id and get a reply with it
(`HostClient.Request`); everything else is one-way.

| Host → window process | Window process → host |
|---|---|
| `RecordingChanged`: the recorder's status, paused, encoding problem, deleted content left (`RecordingSnapshot`, whose words the tray uses too) | `SetPaused` (the rail's button; shown at once, confirmed by the host) |
| `UpdatesChanged`: the version ready, or up to date | `UpdateNow`, `Quit` (Ctrl+Q) |
| `PastReadingChanged`: state, progress (every second while running), problem, threads | `PastReadingCommand`: start, stop, threads |
| `Show`: main window, Settings, or a start (main window and welcome) | `CapturesDeleted`: the encoder removes their video, and closes the segments being recorded if those were touched |
| `ShowError`: heading, message, explanation | `SettingsSaved` (also host → window) |
| `Quit`: close the windows and exit | `MainWindowClosed` (for *still running in the tray*), `Closing` (its last window closed) |
| `MonitorsReply`, `ScreenReply` | `GetMonitors` (Settings' monitor list), `CapturePrimary` (the recording preview), `PreviewDone` |

A second start sends only `Show` (with its activation token, if it has one).

**Lifecycle.** The host's main thread runs a `CommandLoop` (a channel of actions with a `SynchronizationContext`, so
`await` comes back to it); the tray's commands (on the tray's own threads), socket messages and the recorder's and
encoder's events are posted to it. A normal start asks for the main window at once (and the welcome window until it has
been seen); `--autostart` starts nothing but the host. The tray's *Show Worklapse* and *Settings…*, a second start,
and an error to show start the window process if none runs, or send it `Show` if one does; what is asked before it has
connected waits, and what is asked while it is exiting starts the next one once it has exited. It exits when its last
window closes (Avalonia's `OnLastWindowClose`; after 30 s if nothing was ever shown), and when the host goes away.
Quitting from either side quits both: the host tells the window process to quit, waits up to 10 s (then kills it),
closes down, and exits. SIGTERM, SIGINT and SIGHUP are handled by both on Linux (logging out sends them to both). On
Windows the tray's hidden window answers `WM_QUERYENDSESSION` and, on `WM_ENDSESSION`, waits on its thread while the
host closes down (the host has no Avalonia window to hear it any more). Measured in the nested session: a window
appears 1.1 s after the tray's click.

**Single instance.** The mutex is user-wide on Linux (`NamedWaitHandleOptions.CurrentSessionOnly = false`): .NET's
default is the process's session id, which differs between the desktop's autostart, its menu and a terminal, so two
hosts could run before (found while testing this). A second start (not `--autostart`) connects as a launcher, sends
`Show`, and exits (on Windows, after `AllowSetForegroundWindow(ASFW_ANY)`, since the user just started it). Before
2026-11-28 a second start simply exited.

**Focus.** Plasma sends `ProvideXdgActivationToken` before `Activate`, and the notification server an `ActivationToken`
before a click; the tray keeps the token (`IAppTray.TakeActivationToken`) and the host passes it to a new window
process as `XDG_ACTIVATION_TOKEN` and `DESKTOP_STARTUP_ID`, as it does its own start's token. Avalonia's X11 backend
reads neither, so on Plasma the window takes the focus only as KWin's focus rules allow an XWayland window (in the
nested session, which has no other windows, it was active). On Windows the tray calls `AllowSetForegroundWindow` on its
thread before running any command.

**Errors.** A window's exception on its UI thread is shown in its own `ErrorWindow`, as before. One on another thread
ends only the window process: it leaves `crash.txt` as before, and the host, seeing it exit with an error, logs it and
shows *Worklapse's window closed unexpectedly* (with *Recording isn't affected.*) in a new window process, unless the
last such crash was less than a minute before. A window process that's killed or exits with an error is logged. The
host's own crash is reported at the next start, as before, in a window process (alone, with `--autostart`). An
unreadable `settings.json` is found by the host, which runs `Worklapse --ui settings-error` and waits: exit code 0
means start from defaults (the file was set aside). Both processes write `Logs/worklapse.log`; the window process's
entries are marked `[window]`, every start names its pid, and a write retries briefly while the other process has the
file open.

**Updates.** Velopack runs first in `Main` for every kind of process (the installer's hooks), but the window process
turns its auto-apply off: only the host installs a downloaded update at start. `InstallAfterExit` runs after the host's
loop has ended, once the window process has exited.

**Memory** (Linux, the nested session below, single-file publishes of the same commit with and without the split,
`--autostart`, all monitors at 1920×1080 every 2 s; two runs each, alternating; MB):

| | One process (before) RSS / PSS | Host RSS / PSS | Window process RSS / PSS |
|---|---|---|---|
| 20 s after start, in the tray | 121–123 / 102–103 | 90 / 71–72 | — |
| Main window open on the Overview, 12 s | 175–177 / 155–156 | 92 / 55 (pages shared with the window process count half) | 175 / 133 |
| 12 s after the window closed | 159–162 / 139–141 | 92 / 73 | exited |
| After an encode (pause), 35 s after the encoder process exited | 162–164 / 141–143 | 87 / 68 | — |

Where the host's 92 MB went after the encode, against the one process's 165 MB: the executable's pages 42 (56), JIT code
and the runtime's native libraries 13 (33), thread stacks 8 (16), malloc 9 (27), GC regions 0.3 (5.6), Skia, HarfBuzz
and fonts none (6). These are minutes-old processes; the day-long growth in PLAN-TRAY-MEMORY.md came from the windows'
code and GC space, which now leave with the window process.

**Checked in a nested KWin session** (`kwin_wayland --virtual --xwayland` on a private D-Bus session, scratch
`WORKLAPSE_CONFIG_DIR` and XDG folders; `KWIN_SCREENSHOT_NO_PERMISSION_CHECKS=1` in that KWin only, since it doesn't
otherwise trust the scratch desktop file): a start in the tray runs the host alone; the tray's `Activate` (called over
that session's bus) starts the window process, with the token, and its window; pausing and resuming from the rail's
button (pressed through AT-SPI: XTEST clicks don't reach XWayland's clients there) pauses the host, closes the segment
and encodes it; closing the window (a KWin script) ends the window process; recording goes on throughout, also when
the window process is killed; Settings from the tray shows the host's monitor list and preview, and its changes reach the
recorder; a second start from another session opens the window; a window crash report is shown; tray Quit and SIGTERM
with the window open end both cleanly (no `-wal` left).

**Not tried:** anything on Windows (it builds): the socket under AF_UNIX on Windows, the tray's session-end handling,
`AllowSetForegroundWindow`, the window process's start and focus there, the installer's hooks and an update installed
after the host exits. On Linux: Read Past Days through the window (it reads with Tesseract since 2026-11-29; its reading code was run on
copies of real days, not from the window), *Update Now*, Ctrl+Q (keys can't be
sent in the nested session), and focus on a real Plasma desktop.

### How the suggestion classifier is kept (built 2026-11-29)

The window process's `SuggestionEngine` holds one trained `ProjectClassifier` (the design is in SUGGESTIONS.md) and
saves it in the data folder, `classifier.bin` (`ClassifierFile`), so the next window process reads it instead of
training again (with the developer's history: ~30 ms and 28 MB of allocations instead of seconds and ~760 MB).

**When it's trained again.** Under a key (`SuggestionEngine.Key`), a summary of everything training reads; the classifier
held in memory and the one saved are both used only while the key is exactly the same, and a key that differs means
training again and saving over the file. It is the in-memory cache's rule as before, made exact where it wasn't, and
now lasting between window processes. What's in it, and why:

| Part | Why |
|---|---|
| `ProjectClassifier.Version` | Bumped whenever training or the file's format changes (constants, word rules, examples): a classifier from another version is never read. |
| The history's identity: its first capture (id and time) and the schema version | So a `classifier.bin` beside another database isn't read. Not the folder's path: a data folder shared by Windows and Linux has a different path on each, and either OS's classifier serves both. |
| The day start | It decides which captures make up a labelled day. |
| `MaxCaptureLength` (from the interval) | Each example counts for its capture's length. |
| The opt-outs passed in (projects never suggested, apps and sites that don't teach) | They decide what is left out; the database columns behind them are in the key too. |
| The ranges set by hand, title rules, links, Learn, On-task, Read screen of apps and sites, the projects (name, archived, suggest, read screen, dates), on-task marks by hand | What every example's label and words come from. Read screen is there because turning it off deletes words training read. |
| The labelled days' captures: count, newest id, idle marking, marks for deletion | New, deleted, idle and marked captures change the examples (before, marking a labelled day's time for deletion kept the old classifier until the window closed). |
| The labelled days' captures with screen words, exactly | Words read on a labelled day (Read Past Days) change the examples. Until 2026-11-29 every capture with words was counted, in steps of 1000 (`WordsStep`), so up to 999 captures' words could come or go unnoticed (the review's finding 2: 180 words read, the running window kept its old classifier); words read on other days don't change training, and now don't change the key. ~35 ms on the developer's history, against ~88 ms for the old global count (the whole key: 63 ms, was 130). Each day's captures are looked up on their own (`UNION ALL`): one `OR` of the 53 days took 110 ms. An index on `screen_words` saved only 6 ms more, so there is none. |

One thing is not exact, on purpose: the current day's new captures, and the words read off them, count only from the
next day (a labelled day still being recorded would otherwise train again every 10 s; marks for deletion on it count
at once). Deleting words always changes the key too: deleting captures through their marks, Read screen through the
apps', sites' and projects' columns, time given to a project with reading off through the ranges, links and rules. Each day's worked-out stamps (`_workedOut`) are not saved: a new window process
works each day out again once, with the classifier it read.

**The file.** `WLCF`, the version, the key, then the classifier (labels, priors, totals, each word with its counts by
label) and an XxHash64 of it; written with `BinaryWriter` (little-endian on every OS), no reflection. It is written in the
engine's turn right after training (~20 ms for 7 MB on the developer's history), to `classifier.bin.<pid>.tmp`, flushed
to disk and renamed over the old one, so a reader sees the old file or the new. A missing file, another version or
another key means training again, silently; a damaged, cut-short or unreadable one too, logged once per window
process; a file that can't be written is logged once and the classifier is kept in memory.

**Deleted words and captures** (2026-11-29, after the outside review's finding 1). Words read off screens and window
titles are copied out of their captures in two places, and those copies go when they are deleted for good, in the
same transaction (`ScreenWordStore.Prune` and every store that calls it: Read screen turned off for an app, site or
project, time given to a project with reading off by hand, a link or a title rule; and `HistoryStore.DeleteMarked`):

- **`suggestions.evidence`** (up to 8 words a stretch, shown on the Suggestions tab): every stretch over a deleted
  capture's time, open or decided, keeps only the evidence words its time still holds (`SuggestionStore.ForgetDeleted`;
  a screen word still on one of its captures' screens, an app, site or title word still on one of its captures). Decided
  stretches stay, without those words: they are kept so what was decided isn't offered again, and when only part of
  a rejected stretch's time is deleted, the rest would otherwise be offered again. `Replace` checks the evidence it
  stores the same way, for words deleted while the day was being worked out. Day review's undo never keeps a
  suggestion's evidence (`UndoHistory`'s unkept columns), or undoing an edit that deleted words would put them back.
- **`classifier.bin`** (and any `classifier.bin.*.tmp` a write left) is deleted (`ClassifierFile.Delete`); the next
  window process trains again, and the one running trains again when its key changes. To make sure no window process
  saves a classifier trained on the deleted words after the file was deleted, the file is deleted inside the write
  transaction that deletes the words, and the engine saves only while holding the database's write lock, after working
  its key out again (`SuggestionEngine.Save`): a deletion committed first changes the key (it changes what training
  reads), so nothing is saved; one that comes later waits for the save and deletes the file. The database's lock works
  across processes, so this holds for two window processes overlapping (one closing as the next starts) and for the
  host, though only window processes delete or save today.

Nothing else keeps a read word: the log never holds words or titles, exports don't include evidence, `_workedOut`
holds counts, and the window process's views hold the evidence shown until they reload. What's left: the database's
write-ahead log holds the pages as they were before a prune until a checkpoint writes over them; only deleting
captures empties it (`SpaceReclaimer.TruncateLog`, run by the host's encoder after a delete).

### How plugging monitors in and out is handled

A `monitors` row is a monitor *as arranged*: device name, position, size and primary flag. Windows hands the
`\\.\DISPLAYn` names out again and moves monitors when displays come and go (on 2026-10-17: the laptop panel
alone as primary, then the ultrawide left of it, then the final arrangement, within 20 s), so a replug adds rows,
several of which can occupy the same place. Hence:

- every capture stores its layout (`layouts`: the ids of the monitors attached, captured or not);
- when a monitor leaves the layout, the recorder closes its open segment (`IFrameSink.Close`), so it's encoded
  then rather than at the next pause, and forgets its last frame (frames are only reused within an open segment);
- Day review shows the monitors of the current capture's layout. Its Monitor list is rebuilt when the layout
  changes; a monitor the user picked stays picked while attached, else the one in its place, else all monitors,
  and comes back when it's attached again;
- captures recorded before schema 6 get a layout from `MonitorLayouts.Guess`: a capture with frames of several
  monitors had exactly those; one with a single frame (active application, primary monitor) had that monitor plus
  the day's other monitors with frames, nearest in time first, skipping any that can't have been attached at the
  same time as one already in (overlapping it, sharing its device name, or a second primary); an idle capture takes
  the nearest earlier layout. On the 2026-10-17 recording this gives the real arrangement except during the 20 s of
  the replug and, until 13:39, without the lower-left monitor (its old device name was then the panel's);
- *Selected monitors* match `MonitorInfo.StableId` (Windows: `EnumDisplayDevices` with
  `EDD_GET_DEVICE_INTERFACE_NAME`, e.g. `\\?\DISPLAY#GSM77BE#5&3a2dcb36&0&UID4624#{…}`: the EDID model and the
  connector; ~0.3 ms per monitor per tick). The Settings dialog keeps selected monitors that aren't attached.

### How sites are read (Windows)

`Win32ForegroundWindowProbe` hands browser windows (chrome.exe, msedge.exe, firefox.exe) to `BrowserSiteReader`,
which talks to the browser through the UI Automation COM API (declared in `UiAutomationInterop.cs`; no WPF) on
an MTA thread of its own. A capture waits at most 300 ms; if the answer isn't there, or an earlier read is still
stuck in a hung browser, the capture has no site. Per window it finds the address bar once (Chromium: class
`OmniboxViewViews`; Firefox: id `urlbar-input`) and remembers it, so later reads are one or two property reads.
If the address bar gives no site (it has the focus, so it may hold typing; or Firefox shows search terms on a
search results page), it reads the URL of the page on screen instead (the visible Document element's value).
`SiteDomain.FromAddressBar` (Core, platform-neutral) turns the text into a host name: lower case, readable
internationalized names, no port, no leading `www.`; browser pages, files, extensions and searches give none.
Private windows give none: Firefox and Edge say so in the window title ("Private Browsing", "[InPrivate]");
Chrome only in its top view's UI Automation name ("(Incognito)"), read once per window. These are English
labels; a browser in another language needs its words added.

### How capture works on KDE Plasma (Linux; built 2026-10-19, not yet run on a real desktop)

Plasma Wayland only so far (`KdePlatform.Create`). Anywhere else, or when it can't start, the app runs on
`PlatformServices.Unavailable`: nothing is recorded, the status bar and message bar say why, and Day review, the
timesheet and Settings work as usual (decided 2026-10-19; this applies on Windows too). Avalonia 12 has no Wayland
backend, so the UI itself runs under XWayland; capture goes through KWin instead.

- **Permission.** KWin only answers `org.kde.KWin.ScreenShot2` for an executable named by the `Exec` of an
  installed desktop file that lists the interface under `X-KDE-DBUS-Restricted-Interfaces` (it compares canonical
  paths). `DesktopEntry` writes `~/.local/share/applications/worklapse.desktop` for the running executable at every
  start (only when it changed) and runs `kbuildsycoca6`. So run the `Worklapse` executable, not `dotnet Worklapse.dll`.
  The file also puts Worklapse in the application menu.
- **Screens and the active window.** `KWinSession` connects to the session bus and loads `KWinScript.js` into KWin
  (`org.kde.kwin.Scripting`), which reports the screens and the active window (pid, caption, class, frame) as JSON to
  Worklapse whenever they change; reports are only accepted from KWin's bus name. The program's name is the file name
  of `/proc/<pid>/exe` (`firefox`, `code`), or the window's class for programs that host others (python3, java,
  electron…).
- **Coordinates.** KWin works in logical units (a 150 % screen is smaller than its pixels). `ScreenLayout` places
  each screen at its logical position times the largest scale and gives it its own pixel size, so monitors never
  overlap and a window converts exactly within the screen showing most of it. The first capture of a screen fixes
  its exact pixel size. KWin doesn't tell scripts which screen is primary, so none is marked primary (monitors are
  just numbered) and Settings doesn't offer "Primary monitor" (`PlatformServices.KnowsPrimaryMonitor`; the
  developer's choice 2026-10-19: don't pretend to know).
- **Pixels.** `KWinScreenSource` calls `CaptureScreen(name, {native-resolution, no cursor}, pipe)`; KWin replies
  with the size, stride and format, then writes the image into the pipe, which is read a strip at a time (with a
  deadline), hashed and converted into the shared I420 frame like the GDI capture. KWin only takes screenshots
  while compositing with OpenGL.
- **Idle** from the compositor (`ext-idle-notify-v1` over a minimal managed Wayland client, version 2's input-only
  notifications when offered, as KWin 6.7 does); **lock** from `org.freedesktop.ScreenSaver` (KWin provides it).
- Not done: browser sites (Windows uses UI Automation; Linux would need AT-SPI), X11 sessions, GNOME and others.

### How images are stored

With JPEG or WebP chosen, `FrameSink` encodes each changed capture straight away (`ImageCodec`, native `image.c`) and
writes one file per monitor. Each image is a segment of its own (`segments.format` 1 = JPEG, 2 = WebP; one
`segment_frames` row), so frame references, deleting and playback work as for video:

- **Open while it may be shown again.** The recorder reuses a monitor's last frame when the screen hasn't changed, and
  only ever adds references to segments it is still writing. So an image stays *staged* until that monitor's next
  changed capture (or a pause, lock or unplug) closes it; the batch encoder then "encodes" it, which only marks it
  finished, or deletes it if its captures were deleted meanwhile. Deletes therefore treat open images like the video
  segment being recorded (`CloseSegmentsSoon`).
- **Named once committed.** An image is written as `….webp.tmp` and renamed when the capture showing it is committed.
  If the tick fails, the sink is disposed and deletes it; after a crash, the next sink renames the leftovers whose
  capture was committed and deletes the rest (it looks in the folder of the newest image, the day before, and later).
- **Colours.** Captures are BT.709 full range; JPEGs are written as BT.601 full range through BGRX rows (16 at a
  time), WebP as BT.601 limited range converted plane to plane, so other programs show the right colours (tested
  against the libraries' own decoding) without a full-size BGRA copy.
- **A change of format** applies at each monitor's next changed capture: its open video segment or image is closed
  then, so a day can mix video and images; Day review plays both.
- `FrameProvider` reads and decodes an image file per request (no decoder stays open); its cache works the same.

### How deleting removes video

The purpose is that deleted content is gone from the data folder, not disk space (see Decisions). An image is a
segment with one frame: once nothing refers to it, the same path deletes its file (never a rebuild).

`HistoryStore.DeleteMarked` deletes the captures (their `frames` rows cascade) and the apps left without
captures (unless marked productive), and, in the same transaction, queues the segments the captures used in
`reclaim_queue`. It reports whether any of those segments is still staged; if so the app calls
`Recorder.CloseSegmentsSoon`, and the recorder closes its open segments at the next tick (≤ 10 s), before
capturing, so they're encoded without the deleted frames instead of keeping them in staging for up to 15 minutes.
`BatchEncoder` works through the queue one segment per job, between encodes, when Day review asks
(`RequestReclaim`, through the app's current `FrameSink`) and when it starts (deletes made before a crash
or quit). The recorder opens its storage, and so the encoder, on every tick even while paused or locked, so
this doesn't wait for recording to resume. `SpaceReclaimer` then:

- leaves staged segments alone (their encode drops the unreferenced frames);
- deletes a segment no frame of which is referenced any more, with its file;
- rebuilds a segment with any frames unreferenced: decodes the
  frames still referenced (and the ones before them, which they depend on) into a new *staged* segment next to it
  (`<name>-r1.ivf`), then in one transaction inserts it, moves every `frames` row over and deletes the old rows; then
  deletes the old file and encodes the new segment like any other. Decoding to staging first keeps the decoder
  and encoder from being open together. Frame indexes keep their values, so segments can have gaps in them
  (`FrameProvider` maps index → position).

Segments are never changed in place. Files are only deleted through `dead_segment_files`: a file's path is
written there in the same transaction that lets go of it (or before a new one is written), and removed once the
file is gone, so a crash at any point leaves nothing orphaned and no referenced frame lost; the next pass
finishes the job. The recorder only adds references to the segment it is writing (staged), which is why frames
found unreferenced stay that way. Day review may hold references to a segment that was just rebuilt:
`FrameProvider` still serves them while it has the old file open, and otherwise throws
`FrameUnavailableException`, on which the window reloads the day (once per missing frame) and asks again.

The database: every connection sets `PRAGMA secure_delete`, so deleted rows (window titles, app names) are
zeroed rather than left in free pages; when a pass has nothing left to do, the encoder truncates the write-ahead
log (`wal_checkpoint(TRUNCATE)`), which otherwise keeps the pages as they were. The recorder looks apps up on
every capture instead of caching ids, since a delete can remove an app row. Whatever keeps deleted video on
disk after a pass (a segment that couldn't be rebuilt, retried at the next start; a file another program has
open, retried every minute) is in `BatchEncoder.DeletedContentLeft` and shown in a message bar under each view's tool bar until it's gone.

### How playback works

`HistoryStore` loads a day (captures with their layouts, frame references, monitors). `FrameProvider` decodes any frame,
whether its segment is staged or encoded; it keeps one single-threaded decoder per monitor positioned in
that monitor's current segment, so stepping forward decodes one frame. Stepping back restarts from the
segment's key frame; on the way it keeps the two frames before the target, so the next steps back are free.
Frames are `DecodedFrame`s: packed I420 in pooled buffers, reference-counted between the provider's 64 MB
cache and the window (each holder calls `Release`). `FrameRenderer` runs the provider on a background
thread, newest request wins, and closes decoders unused for 15 s. `DayReviewWindow` converts each frame
straight into its `WriteableBitmap`, and closing the window runs an aggressive GC so the memory goes back to
the OS. `TimelineControl` and `FrameView` are custom-drawn controls; `DayReviewViewModel` holds the playhead,
summaries and the mark/restore/confirm deletion logic. The selection's rules (snapping, Shift+arrow anchors, dragging
an edge, Shift-picking rows) are in `DaySelection`, over a `DayTimeline` (a day's captures as timeline positions and
the time each stands for), both in Core/History with no UI types, so they're tested directly (`DaySelectionTests`).
`DayReviewMenus` builds Day review's menus, which are made when they open; the view's handlers only hand off to it.

### Playing video files without their history (built 2026-11-24)

For `.ivf` files someone sent, without their `worklapse.db`. Other players (VLC) play a segment at its real
capture times, so they show a still every ten seconds or longer. Settings → About → Troubleshooting → **Open Video
Files…** opens `VideoFilesWindow`, its own window, not owned by Settings. The entry point is deliberately out of the
way (developer, 2026-11-24): a pilot user found Worklapse confusing, and this is close to a developer tool. The window
opens one file or a folder and the folders in it. `IvfLibrary` (Worklapse.Video) reads every AV1 IVF file, groups the
files by the monitor in their names (`HHmmss-m<n>[-r<k>].ivf`) and orders frames by timestamp. It works out the
recording's time zone from the file names, because a name is its first capture's local time. `IvfFrameSource` decodes
like `FrameProvider` does but without the database. `IvfRenderer` runs one per monitor on a thread. The window shows one
monitor, or **All monitors** (the default when there are several) side by side, left to right in monitor-number order
and top-aligned, because the files don't record how the monitors were arranged. `IvfPlaylist` steps through every moment
at which any monitor has a new frame. Each monitor shows its latest frame up to then, or "nothing recorded yet", and the
status bar names the monitors that changed. Playback goes at a fixed rate (1–30 frames/s), whatever the time between
frames. `FrameStrip`
marks each frame on a strip from the first frame to the last. The files carry no app, window title or idle data, so
the window shows none. There's no export and no file association; both were asked to be left out.

### How timelapse export works (built 2026-10-21)

Day review's tool bar has **Export Timelapse…** (icon only when the window is too narrow for its label). The dialog
(`TimelapseExportWindow`) picks the time (whole day, or the selection, which is the default when there is one;
"Only project" narrows either to one project's blocks within it, listing only projects with time there), speed (10/15/30/60 frames per second, one capture per frame), video size (720p to 4K: the
largest size, the picture keeps its shape), the time of day in the bottom right corner, and whether idle time is kept;
the choices are remembered in settings.json (`Timelapse*`). The picture is Day review's: its monitor choice (found
again by place after replugging; captures where it wasn't attached are left out) and Focus on Active App. Captures
marked for deletion are never exported. The developer chose all of this, and AV1 in MP4, on 2026-10-21.

- `CapturePictures` (Core/History) decides what a capture shows, for Day review and the export alike; `TimelapsePlan`
  (Core/Export) lists the frames and the video size (the largest picture of the export fitted in the chosen size, even
  sides; frames of other shapes get black bars).
- `TimelapseExporter` (App/Export) decodes and draws on one thread and encodes on another (two frames ahead). Drawing
  is SkiaSharp: each picture is first shrunk with `I420.Reduce` (box average) to at most twice its drawn size, then
  bilinear; Skia's mipmaps cost ~45 ms a frame at 3440×1440, rebuilt every frame. The frame then goes to limited
  range (`I420.ToLimitedRange`), what players assume.
- Encoder: libaom good quality, speed 6, quantizer 32, low delay, a key frame every 2 s for seeking, 4×2 tiles, up to
  12 threads; tagged BT.709 limited range (`wl_enc_create`'s `limited_range`, ABI 5). Realtime mode was 3× faster
  but blurred light grey text at the same quantizer and made ~1.6× larger frames.
- `Mp4Writer` (Video) writes the MP4 itself: ftyp, the frames in one mdat as they come (temporal delimiters left out),
  then moov with the index (co64, stss for key frames) and av1C/colr from the first sequence header (`Av1SequenceInfo`).
  The file is written as `<name>.tmp` and moved over the target at the end, so cancelling or failing leaves an
  earlier file as it was. Frames that moved meanwhile (space reclaimed, today's segment encoded) make it plan again
  from the reloaded day, once per missing frame.
- Measured 2026-10-21 on the developer's real 2026-10-20 (i7-14700HX): Focus on Active App, 3,829 frames at 1920×860:
  5 min (12.7 frames/s), 88 MB; encoding is the limit (~60 ms a frame), drawing ~28 ms. Checked: plays and seeks in
  Chromium; Windows reads its properties and Media Foundation decodes a frame with the right colours. Not tried: VLC,
  macOS/iOS (older Apple devices can't play AV1).
- Possible speed-up, not built: encode alternate 2-second chunks with two or three encoders at once (each chunk starts
  with a key frame anyway); needs its own decoders per encoder, or a chunk of frames held in memory.

### How Export Frame works (built 2026-10-29)

- Day review's tool bar has **Export Frame…** beside Export Timelapse… (both show only icons in a narrow window). It
  saves the frame shown as PNG or JPEG (the save dialog's file type; JPEG quality 92), with Day review's monitor choice
  and Focus on Active App, at the pictures' own resolution; zoom and pan are ignored. Marked and idle frames export as
  shown. Monitors with nothing recorded are grey, as in Day review, without the "Not recorded" label. The developer
  chose all of this on 2026-10-29.
- `TimelapsePlan.FrameAt` picks what a capture shows (shared with the timelapse's plan); `FrameImageExporter` decodes
  the pictures and draws them with `TimelapseComposer` at `FullSize` (on a scaled desktop, the sharpest picture's
  scale), written as `<name>.tmp` and moved over the target. A frame moved meanwhile (space reclaimed, today's
  segment encoded) is found again in the reloaded day, once. Measured on the developer's real data: about 1.5–4 s.

### How undo works in Day review (built 2026-10-23)

- The tool bar's Undo (and Ctrl+Z, except while typing) takes back Day review's edits one at a time, last first:
  projects set, cleared or replaced on time, suggestions accepted, rejected or given another project, breaks counted
  or left out, apps and sites marked Productive or Other or linked to a project, time marked for deletion or restored,
  notes, the day note and logged time. Its tip names the edit it would undo. No redo.
- Kept for the day shown (up to 100 edits). Cleared when another day is opened, another view is shown (the developer's
  choice), Settings open (they can delete projects and change links), or marked time is deleted for good.
- `UndoHistory` (Core): while an edit runs, temporary triggers on the tables it may change log the SQL that reverses
  each row change; undo runs one edit's log backward in a transaction. The triggers belong to Day review's connection
  and log only during an edit, so the recorder's captures and suggestions worked out in the background are never
  undone. An update is reversed only in the columns it changed, so a capture the recorder marked idle meanwhile
  stays idle.
- Screen words pruned because time went to a project whose screen isn't read don't come back with an undo (deleted
  content stays deleted).

### Storage

Default data folder `%LOCALAPPDATA%\Worklapse` (Linux: `~/.local/share/Worklapse`); settings in
`%APPDATA%\Worklapse\settings.json` (Linux: `~/.config/Worklapse`). The data folder holds
`worklapse.db`, `video/YYYY-MM-DD/HHmmss-m<monitor>.ivf` (plus `.ivf.staging` while a segment is open), when
recording images `images/YYYY-MM-DD/HHmmss-m<monitor>.jpg` or `.webp`, and `classifier.bin`, the trained suggestion
classifier (see Decisions; deleting it only means the next window trains it again).

SQLite schema (version 12, migrations in `WorklapseDatabase`; the project tables of 9–11 are described under 1a):

- `apps` (exe name, path, `on_task` (1 / 0 / NULL = unclassified, schema 17) and `excluded`; classified by exe name; deleted
  with their last capture unless classified or excluded)
- `sites` (domain, `on_task` and `excluded`; deleted with their last capture unless classified or excluded)
- `monitors` (device name and geometry; a monitor as arranged, so replugging adds rows, see above)
- `layouts` (the monitor ids attached at the same time, ascending, comma-separated; never deleted)
- `captures` (UTC ms + local offset, active/idle, app, site, layout (null before schema 6), window title and bounds, `pending_delete`,
  `task_mark`: on-task 1 / off-task 0 set by hand, NULL = as the app or site (schema 16))
- `segments` (monitor, relative path (indexed), size, quality, `state` 0 = staged / 1 = encoded, `format` 0 = AV1 video /
  1 = JPEG / 2 = WebP; an image is a segment with one frame)
- `segment_frames` (segment, frame index, file offset and length, key flag; indexes can have gaps after deletes)
- `frames` (capture × monitor → segment frame; unchanged monitors point at an earlier frame; indexed by segment frame)
- `reclaim_queue` (segments that may hold unreferenced frames, with a generation counter)
- `dead_segment_files` (segment paths whose files are to be deleted; see How deleting removes video)
- `timesnapper_imports` (TimeSnapper `ACTIVITY.ID` → the capture imported from it, NULL once deleted; schema 12).
  Imported pictures are image segments whose `path` is **absolute** (TimeSnapper's Snapshots folder), on a monitor
  named `TimeSnapper`; everything that resolves a segment path (`Path.Combine(dataFolder, path)`) handles that.

---

### Errors and the log

`Core/Diagnostics/Log`: `Logs/worklapse.log` beside `settings.json` (so `WORKLAPSE_CONFIG_DIR` moves it too), started
in `Program.Main` by the host and by the window process (whose entries are marked `[window]`); nothing is written
before that, so tests and tools write nowhere. Past 1 MB it starts over and keeps `worklapse.old.log`. Entries: start
(version, pid, OS, .NET), quit, errors with their stack traces. Compiled ahead of time, a stack trace names each method
with an offset (`+ 0x4f`) and no line numbers; the publish keeps the executable's native symbols (`Worklapse.dbg` on
Linux, `Worklapse.pdb` on Windows) in `bin/Release/net10.0/<runtime>/native`, outside the package, for looking an
address up.

- **Another thread's exception** ends the process (.NET can't prevent that): `AppDomain.UnhandledException` logs it as
  FATAL and leaves `crash.txt`. The host's: the next start shows *Worklapse closed unexpectedly* with its message and
  time (`ErrorWindow`, with Open Log Folder). The window process's: the host keeps recording and shows *Worklapse's
  window closed unexpectedly* at once (see *The host and the window process*). Unobserved task exceptions are logged.
- **A UI-thread exception** in the window process (`Dispatcher.UIThread.UnhandledException`) is logged and shown in
  `ErrorWindow`, and Worklapse carries on: recording doesn't depend on the windows. One that repeats while the window is
  open is logged once. During the window process's startup it isn't caught; it ends that process, and the host reports
  it. An exception while the host starts (before its tray exists) ends the host, and the next start reports it.
- **The recorder** logs each error once per distinct message (not every tick it lasts) and when it recovers.
- **The batch encoder**'s thread can't die from an error any more: its database is opened in the constructor (a
  failure there reaches the recorder, which retries), an encode failure sets `EncodingProblem`, and an error outside
  a segment's rebuild (the database busy, say) is reported like deleted content left on disk and retried every minute.
  Its encoder process writes no log: an error there comes back as the job's failure (an `EncoderProcessException`
  whose logged text includes the child's stack trace), and a child that stops unexpectedly is logged with its exit
  code and the end of its error output ("The encoder process stopped unexpectedly (exit code …): …").

### Tray icon and notifications

`IAppTray` (`Core/Tray`) with two implementations, neither using Avalonia (rewritten 2026-11-28 so that a process that
never starts Avalonia can have the tray; see *1b*). The menu is the same on both (`TrayMenu`): Show Worklapse, Pause or
Resume Recording, Settings…, a separator, Quit Worklapse.

- **Threads.** Each tray has a thread of its own (Windows) or works on its D-Bus connection's threads (Linux), and runs
  `TrayCommands` there; `Update` and `Notify` may be called from any thread. The host hands each command to its loop
  (`HostApp.CreateTray`), taking the click's activation token first (`TakeActivationToken`; Linux only). A command that
  throws is logged. On Windows the tray lets any process come to the front before each command (the window opens in the
  window process), and its hidden window tells the host the session is ending.
- **Windows, `Capture.Windows/Win32Tray`**: Shell_NotifyIcon directly (NOTIFYICON_VERSION_4) on a hidden top-level
  window (top-level so it hears `TaskbarCreated` and adds the icon again when Explorer restarts or wasn't up yet), on a
  thread of its own with its own message loop; `Update` and `Notify` post to it. Notifications are balloons (`NIF_INFO`,
  the app icon large, respecting quiet hours), which Windows 10/11 show as toasts; clicking one or the icon runs Show.
  The menu is a native popup menu (`TrackPopupMenuEx`, after `SetForegroundWindow`, with `WM_NULL` posted after it), so
  it has the system's look, not the app's theme (developer's choice, 2026-11-28).
- **Linux, `Capture.Linux/StatusNotifierTray`**: a StatusNotifierItem (`org.kde.StatusNotifierItem-<pid>-<n>`, object
  `/StatusNotifierItem`) with a com.canonical.dbusmenu menu (`DBusMenu`, `/MenuBar`), served with Tmds.DBus.Protocol on
  a session-bus connection of its own, and registered with `org.kde.StatusNotifierWatcher`. It watches that name's
  owner and registers again whenever it gets a new one (kded restarted, or the panel started after Worklapse); with no
  watcher it logs it and waits. Clicking the icon (`Activate`) runs Show; the menu's label change is announced with
  `ItemsPropertiesUpdated`, a new badge with `NewIcon`, a new tooltip with `NewToolTip`. The tooltip's title is the
  app's tray text; the item's Title is "Worklapse". Notifications go through org.freedesktop.Notifications
  (`DesktopNotifications`, its own session-bus connection; clicking one runs Show).
- **Badge**: a dot cut out of the .ico's picture for the size: red recording, amber paused, red with a cross on error,
  none when idle, locked, excluded or starting. Fixed colours (the task bar needn't match the windows' theme). Nothing
  is drawn at run time: `tools/TrayIconRenderer` draws every badge at every size once, with the drawing code the app
  used before (Avalonia and Skia, headless), into `Core/Tray/Icons/{none,recording,paused,error}.ico` (PNG pictures,
  embedded in Worklapse.Core; `TrayIcons`). Sizes: 16, 20, 22, 24, 28, 32, 36, 40, 48, 56, 64 (Windows' small icon at
  100–400 %, and panel sizes), plus 72–128 for the plain icon (Windows' large icon, for notifications). Windows takes
  the PNG as it is (`CreateIconFromResourceEx`); Linux sends 16, 22, 24, 32, 48 and 64 as ARGB pixmaps, read from the
  PNG by `Core/Tray/Png` (8-bit RGBA only). After changing the app icon or a badge:
  `dotnet run --project tools/TrayIconRenderer`, then commit the four .ico files.
- **Notifications**: *recording started* once per run, the first time recording is under way after starting by
  itself (not after the developer's own pause or resume); *still running in the tray* once per run, when the main
  window is closed (not when quitting).
- **Tests** (`TrayTests`, `StatusNotifierTrayTests`): the menu, the pictures (sizes, dot colours, the cut-out), and on
  Linux the item and menu on a private dbus-daemon with a stand-in watcher: properties, GetLayout with depths and
  property filters, clicks, the change signals, registering with a watcher that starts late or restarts, and giving
  the name up. `TheItemAppearsOnTheDesktopsSessionBus` is explicit (it shows a test icon in the real tray for two
  seconds, under its own name and id): `Worklapse.Tests -method "*TheItemAppearsOnTheDesktopsSessionBus" -explicit only`.
  Not tried yet: the Windows tray since the rewrite (built on Linux only), and the menu and clicks by hand in Plasma.

### Starting at login

`App/LoginStartup`. The OS holds the setting, not `settings.json`: read when Settings opens, written on Apply (only when
changed). Windows: the `Worklapse` value under `HKCU\…\CurrentVersion\Run`, `"<exe>" --autostart`; Task Manager's
Startup apps switch (`Explorer\StartupApproved\Run`, first byte odd = off) counts as off, and turning it on in Worklapse
clears that switch. Linux: `~/.config/autostart/worklapse.desktop` (`Capture.Linux/AutostartEntry`, the menu entry's
contents plus `--autostart`); `Hidden=true` or `X-GNOME-Autostart-enabled=false` counts as off. Not offered when
running through the dotnet host (no executable to start). The entry names the executable that applied it, so applying
from a debug build points login at that build. With `--autostart` only the host starts (no window process); the
*recording* notification says Worklapse is running (with *Record when Worklapse starts* off it starts silently, paused).

### Releases and updates (Velopack, set up 2026-10-29 for Windows, 2026-11-05 for Linux)

`release/release.ps1` makes a release: checks first (vpk 1.2.0 to match the Velopack package, `WORKLAPSE_GITHUB_TOKEN`,
a clean working tree, a `<Version>` above the latest GitHub release, `az login` and the .NET 8 runtime for signing),
then downloads the latest release (for the delta), publishes with FolderProfile, `vpk pack`s into
`src/Worklapse.App/bin/velopack` signed with Azure Trusted Signing (`release/azure-signing.json`, the same account and
profile as Presayo; no secrets), and uploads it as GitHub release `v<Version>` on the current commit. `-Unsigned` and
`-NoUpload` skip those steps. The version is `<Version>` in `Worklapse.App.csproj`, raised by hand before a release.

`release/release-linux.sh` (run on Linux; `--no-upload` stops after packing) does the same for Linux, unsigned: it
publishes with the Linux profile and `vpk pack`s an AppImage into `src/Worklapse.App/bin/velopack-linux`. Velopack
makes only AppImages on Linux, no installer: the user downloads `WorklapseApp.AppImage`, makes it executable and runs
it from where they keep it (somewhere they can write, such as `~/Applications`, since an update replaces that file).
The AppImage runtime (AppImage's type2-runtime, which vpk 1.2.0 ships) is static: it carries libfuse 3 and needs
only `fusermount3` (Ubuntu's `fuse3`), not `libfuse2`.

- **One GitHub release holds both OSes**, in Velopack's channels: `win` (`releases.win.json`, `RELEASES`, `Setup.exe`)
  and `linux` (`releases.linux.json`, `RELEASES-linux`, the AppImage). Each client reads its own OS's channel and skips
  releases without it, so `AppUpdates` needs nothing per OS. Either script may go first: the first needs a `<Version>`
  above the latest release and makes it; the second finds the latest release at the same version without its OS's
  files, checks it is tagged on HEAD (both OSes ship the same commit), and adds to it (`vpk upload github --merge`).

- The release is tagged on HEAD, which must be pushed: the script checks GitHub has it (otherwise vpk's upload fails
  with a bare "Validation Failed").
- **packId `WorklapseApp`, not `Worklapse`:** Velopack installs to `%LocalAppData%\<packId>` and deletes that folder
  on uninstall, and `%LocalAppData%\Worklapse` is the default data folder. Changing the packId later orphans installs.
- The package holds no symbols: a Native AOT publish has no managed `.pdb` files (the project leaves them out) and its
  native symbols stay outside the publish folder (see *Errors and the log*).
- **KWin and the AppImage:** KWin grants screenshots to a process whose executable (`/proc/<pid>/exe`) is the first
  word of `Exec=` in an installed desktop file with `X-KDE-DBUS-Restricted-Interfaces`. An AppImage runs Worklapse from
  a folder it mounts, a new one each run (`/tmp/.mount_…/usr/bin/Worklapse`). So when `$APPIMAGE` is set,
  `DesktopEntry` writes the menu entry (and `AutostartEntry` the autostart entry) to start the AppImage, copies the icon
  to `~/.local/share/icons/worklapse.png`, and writes a second, hidden (`NoDisplay=true`; KDE's lookup still finds it)
  `worklapse-kwin.desktop` naming this run's executable, rewritten each start. A run not from an AppImage deletes it.
  Tested on the developer's Plasma session 2026-11-05: screenshots record.
- `Program.Main` runs `VelopackApp` before the single-instance mutex (the installer's hooks start Worklapse.exe while
  it may be running), in every kind of process. Uninstalling removes the Run key (`LoginStartup.Disable`). An update
  downloaded by a run that ended without quitting (a crash, logging off) is applied by Velopack at the next start, but
  never by the window process (`SetAutoApplyOnStartup(false)`), which runs while the host does.
- `App/Updates/AppUpdates`, in the host: an installed Worklapse looks at the GitHub releases (public repo, no token; 60
  unauthenticated requests an hour per IP) at start and every 4 hours, downloads a newer one, and the window process
  then shows an icon on the main window's rail, above the recording button, whose menu names the version and offers
  *Update Now* (`UpdatesViewModel`). Quitting installs it silently; *Update Now* asks the host to quit the usual way,
  then the updater installs it with its progress window and starts Worklapse again. The host starts the updater only
  after its loop has ended and the window process has exited. Failures are only logged. A build or publish folder never
  looks.
- Settings' **About** page (`AboutViewModel`): the version, the waiting update or "up to date" (after a check found
  nothing), the GPLv3 line, and the third-party components with their licenses, with links that open `LICENSE.txt`
  and `THIRD-PARTY-NOTICES.txt` (copied beside the executable in builds as well as publishes). Its component list
  matches the list at the top of the notices file, without versions: change both together.

## Building, running, testing

Requirements: .NET 10 SDK, plus what the native library needs, which `dotnet build` builds when needed (several
minutes the first time; see `native/README.md`): on Windows, Visual Studio 2026 or its Build Tools with the C++
workload; on Linux, gcc and g++, nasm, pkg-config and a vcpkg clone (`VCPKG_ROOT`); the first Linux build also downloads
Tesseract's English language data (4 MB). From the repository root:

```sh
dotnet build
dotnet test tests/Worklapse.Tests
dotnet run --project src/Worklapse.App
```

Worklapse starts with its main window on the Overview and a tray icon; closing the window keeps it recording (the
window process exits, the host stays). Quit from the tray menu. Only one host runs at a time; starting Worklapse again
opens the window. A window process can't be started by hand (the host only accepts the one it started).

Testing without touching real data: set `WORKLAPSE_CONFIG_DIR` to a folder containing a `settings.json`
whose `DataFolder` points somewhere disposable (copy the real data folder there to test Day review on real
recordings). Captures are idle (no frames) while nobody uses the keyboard or mouse, so for unattended
test runs set `"IdleMinutes": 120` in that settings file.

**Native AOT** (since 2026-11-28). `dotnet publish src/Worklapse.App -p:PublishProfile=Linux` (on Linux) or
`-p:PublishProfile=FolderProfile` (on Windows) compiles Worklapse ahead of time; it takes about a minute. On Linux it links
with gcc (`CppCompilerAndLinker` in the profile; clang isn't needed), on Windows with Visual Studio's C++ workload, the
tools the native library needs already; it can't cross-compile between the OSes. `IsAotCompatible` on the libraries and
`PublishAot` on the app make trimming and AOT problems build warnings; a publish should have none. What that means
for the code:

- **Database calls** go through Dapper's API but are generated at build time by Dapper.AOT (`DapperAot.cs` in Core,
  Video and App). It can't fill value tuples: queries returning tuples use `QueryByPosition`
  (`Core/Storage/PositionalQuery`), which reads columns in order as Dapper did. Row types it fills can't be private to
  their class. Both are build errors (`.editorconfig`). It **silently** leaves a call made inside a constructor to
  Dapper's run-time code, which fails compiled ahead of time: make the call in a method. It sets every command's
  transaction to the one passed to the call, so `WorklapseDatabase`'s connection hands its commands the open one.
- **JSON** (`settings.json`) is read and written through a `JsonSerializerContext` (`SettingsJson`).
- **COM** (UI Automation, Windows OCR) is source-generated (`[GeneratedComInterface]`, ComWrappers); the built-in COM
  interop isn't available compiled ahead of time. VARIANTs go through `Variant`.
- **No reflection over types** that the trimmer can't see (Avalonia's compiled bindings, CommunityToolkit's source
  generators and the rest already avoid it).
- **Globalization is invariant** in builds, tests and publishes alike (`InvariantGlobalization`): format dates and
  times with explicit patterns and `CultureInfo.InvariantCulture`, and compare names with `StringComparer.OrdinalIgnoreCase`.
- **Avalonia 12.1.5 or later** (for Linux accessibility). In 12.1.4 the AT-SPI server, started after the first
  window was shown, went on to add that window from a thread-pool thread; that fails (a thread check, logged only at
  Debug level), so screen readers and AT-SPI tools saw no Worklapse window. The AOT build shows its window early enough
  to hit it on every start; the JIT build, slower to start, had its server up first (not measured). Fixed upstream in 12.1.5 (Avalonia #22379).
  Checked 2026-11-28 in a nested KWin session: the AOT window process is in the AT-SPI tree with its controls, and the
  rail's pause button works through AT-SPI.

The UI can be driven for screenshots with Windows UI Automation from PowerShell (find a button by name,
invoke it, render the window with `PrintWindow`); icon-only buttons carry `AutomationProperties.Name`
for this and for screen readers. Lessons from 2026-10-17: the developer may be using the machine, so never
take the focus or send keys; only the selected tab's controls are in the tree, so check which control you type
into (a script once typed into the History folder box and pointed a test run at the real data); and check the
test `settings.json` still points at the copy after each step.

---

## Status (2026-10-17, updated after image recording)

Working on Windows:

- Recording of all four capture modes, idle and lock detection, unchanged-frame reuse, batch AV1 encoding,
  crash recovery of staged segments.
- Status window and tray menu (pause/resume, Day review, settings, quit); Settings dialog (capture mode,
  monitors, interval, idle, lock, recording format and quality, history folder; an empty folder is refused, Default
  fills in the standard one, the folder button opens it in the file manager).
- Productive apps and websites (2026-10-17): sites read from Chrome, Edge
  and Firefox; Settings → Programs lists every app and site with its recorded time (filter, sort, checkbox,
  applied with Apply/OK); right-click in Day review on the frame (its site and app) or the timeline (each app and
  site in the selection, up to 12, with its time there); the site shows in Day review's status bar.
- Day review: timeline of the recorded hours, all or one monitor, zoom/pan, ← / → frame stepping,
  Shift+arrows and drag to select, playback at four speeds, selection/whole-day summary (length, active,
  productive, other, idle, not recorded, marked), mark for deletion / restore / delete permanently, F5 refresh.
- Deleted captures' video is removed from disk in the background (2026-10-16/17): whole segments deleted, partly deleted ones rebuilt, staged ones (including the one being
  recorded, closed at the next tick) encoded without the deleted frames, also while paused; titles and app
  names zeroed in the database; failures shown in the status window; crash-safe, and Day review reloads when a
  frame it shows has moved.
- Breeze-style theme across all windows, at desktop density, coloured to match the OS (Windows 11 light/dark + accent, KDE colour scheme, Adwaita on GTK desktops, Breeze elsewhere), switching live (2026-10-18; Windows high contrast is not handled yet).
- An unreadable `settings.json` (bad JSON, unknown value) no longer crashes at startup: a window shows the
  file and the error and offers Quit (to fix it by hand) or starting with defaults, which renames the file
  to `settings.json.broken-<date>`.

- Recording as JPEG or WebP images (2026-10-17): Settings → Recording, each choice
  with a one-line trade-off, a preview of the primary monitor as stored and a running average per capture (2026-10-18;
  measured on a 3440×1440 monitor: while Settings is open, ~+260 MB with Video chosen, the AV1 encoder, ~+45 MB with
  WebP; given back when it closes); a file per changed capture; deletes remove the files; crash-safe naming; Day
  review plays them. Checked with tests (codec
  round trip and colours as other viewers show them, recording, format switching, deletes, failed ticks, crash
  leftovers) and benchmarks on real captures (see Benchmarks); the Settings dialog checked as rendered off-screen
  (Avalonia headless), not clicked. Not yet done by hand: an image recording looked at in Day review.
- Plugging monitors in and out (2026-10-17): layouts recorded per capture,
  Day review and its Monitor list follow them, older captures' layouts worked out; selected monitors by stable
  identity. Checked with tests (recorder with a fake desktop, the guess) and in Day review on a copy of the
  2026-10-17 recording (screenshots at 10:51, 11:30, 14:00 and a capture recorded with the new build; Monitor
  list; picking a monitor across the replug).
- Day review panning and Focus on App (2026-10-18): scroll bars while the
  picture is larger than the view, drag with the left or middle button; a zoom keeps its magnification as frames
  change size (Fit stays fitted). Focus on App (tool bar monitor menu; remembered as `ReviewFocusOnApplication` in
  `settings.json`) shows only the focused window's rectangle (`captures.window_*`) on the monitors recorded, centred:
  for active-application recordings that is just what was recorded; idle captures use the last active one's window;
  a capture without a window, or whose window misses every recorded monitor, shows all monitors. Checked off-screen
  (Avalonia headless, synthetic two-monitor day: all monitors, app-only, idle; zoom, middle drag, scroll bars), not
  by hand.
- Excluded apps and sites (2026-10-18): Excluded column on Settings → Programs
  (schema 8); the recorder skips the tick while one has the focus and the status window shows *Excluded*. Tested
  with the recorder on a fake desktop (`ExclusionTests`) and the Programs page rendered off-screen; not tried in a
  real recording. Also fixed: Settings stayed dirty after Apply (Apply remained enabled).
- Errors, tray and notifications (2026-10-20; the developer chose each option offered): see *Errors and the log* and
  *Tray icon and notifications*. Settings → General → Startup and notifications: *Start with Windows* (*Start when I log in* on
  Linux; see *Starting at login*), *Record when Worklapse starts* (`RecordAtStartup`; off starts paused) and two
  notifications, *When recording starts* and *When closing the window leaves Worklapse in
  the tray*. Checked with tests (`LogTests`, the encoder failure in `ReclaimTests`), the badges, Settings, error
  window and menu rendered off-screen, and the Win32 structures' sizes and offsets against the native ones plus a real
  add and update of the icon; the notifications, the menu and clicks not tried on the desktop yet.
- Day start (2026-10-20): see *When a day starts*. Checked with tests (`DayStartTests`: days split at 04:00 and at
  22:00, summaries, settings to the minute) and Overview, Day review and Settings rendered off-screen on a synthetic
  late night, including Day review reopening on the same date when the setting changes. Also fixed: Day review's
  typed selection times crashed on text no format matched, such as "4" or "25:00" (`ParseClock`'s "H" format).

Tested less or not at all: active-application mode over a longer session, selected monitors (only the matching,
by tests; not the Settings dialog), an actual replug with the new build, rotated displays (GDI should handle them, untested), Store-app window detection,
drag selection and keyboard stepping by a person (only toolbar buttons were exercised automatically), the
Day review right-click menu (built and compiled, not clicked: it needs a real right-click), sites in Chrome and
Edge as the foreground app of a real recording (read correctly from test windows, which couldn't be brought to
the front while the developer was using the machine).

Known gaps and caveats:

- Sites: private windows are recognised by English labels only; Chrome and Edge don't expose the page while
  minimized, so a search-terms or typing fallback can't apply there (their address bar shows the URL anyway);
  other browsers (Brave, Opera, Vivaldi) aren't read; the first read of a Firefox can exceed the 300 ms limit.
  Window titles are recorded for private windows as before (only the site is left out).
- Images: WebP costs ~0.2–0.4 s of CPU per changed large monitor, on the recorder's thread inside the capture's
  transaction (all monitors of a tick are captured one after another, so up to ~1 s apart). A frame read in Day review
  in the instant between its capture being committed and its file being renamed shows "Couldn't read this frame".
- A video segment's staging file created in a tick that a crash interrupted (not an error: those are cleaned up) is
  left on disk with no segment (pre-existing; images have the cleanup described above).
- A segment that can't be encoded stays staged (with any deleted frames still in its staging file) and is retried
  at the next start; the main window's message bar says so (`BatchEncoder.EncodingProblem`) and the log has the
  error. Failures to remove deleted video are shown the same way.
- Deleted content that can still be found: deleted files aren't overwritten (recoverable with forensic tools
  from the unlocked drive; overwriting isn't reliable on SSDs, and BitLocker covers the drive at rest); deletes
  made before schema 4 (2026-10-16) may have left titles in the database's free pages (a `VACUUM` would clear
  them); a frame kept right after a deleted range can carry small stale fragments of the deleted screens (the
  small-text effect in Decisions); and a monitor that still shows the same picture in a kept capture keeps
  its frame, since that capture shows it.
- Monitors: for captures recorded before schema 6, the worked-out layout can keep a monitor that was unplugged
  without another taking its place (shown as "Not recorded", or its last picture while idle), and is rough during
  a replug itself. Device names in a `settings.json` written before stable ids (`\\.\DISPLAY3`) no longer match
  any monitor; choose the monitors again. Stable ids change if a monitor moves to another port or GPU.
- Small text can lag behind in the video (see Decisions).
- Native AOT on Windows (2026-11-28): the win-x64 compile was checked on Linux (no warnings) but not linked or run. UI
  Automation (sites) and Windows OCR now go through source-generated COM and haven't run on Windows yet; nor has the
  Velopack installer of an AOT build, nor a screen reader on the AOT build (Avalonia's own UI Automation provider, also
  source-generated COM).
- Invariant globalization: times are 24-hour only, and a time typed with the Canadian "a.m."/"p.m." no longer reads
  ("am"/"pm" do). The Settings and Day review calendars start weeks on Sunday (the invariant culture's), unlike the
  Overview's ISO weeks.
- Avalonia and .NET were the bulk of the footprint while recording (~88 MB in all on Windows with software rendering,
  measured shortly after start). Since the split (2026-11-28) the host doesn't load Avalonia; on Linux it is ~90 MB
  resident 20 s after start, against ~122 MB for one process (see *The host and the window process*), before Native
  AOT, which a tray-only run measured at 56 MB resident against 101–112 MB for the JIT build. Not measured on Windows.

---

## Next steps

The priority is a complete, usable Windows app. Alternatives and ports come after.

### 0. Memory while reviewing — done 2026-10-16

The Day review reached ~2.8 GB. Measured causes (no leak: everything was freed on dispose): ~1.4 GB of
native libaom decoders (8 open, 8 threads each), the 400 MB BGRA cache, ~1–2 GB of committed but unused
large-object heap from a new 20 MB array per decoded frame, and ~450 MB for GPU rendering. Fixed as listed
in Decisions (Playback decoding, Rendering). Now: ~640 MB peak with four monitors, ~260 MB idle, back to
~100 MB after closing.

Still open, if the peak matters:

- Most of the peak is the four open decoders (~380 MB), which hold the 8 reference frames the encoder fills.
  Encoding new segments with fewer reference slots would cut that for future recordings (a format/quality
  trade-off to measure first).
- After 15 s idle the first step costs ~0.7 s while decoders reopen and decode from the key frame; stepping
  back costs ~0.3–1 s every third step for the same reason.

### 1a. Projects, timesheet and a main window — designed and built 2026-10-18

Mockups (four rounds; "Round 4" is the approved one): https://claude.ai/artifact/2HyWXXPGWRR6bJR232Nomx
(private to the developer). Agreed with the developer over the design rounds:

**Main window.** Replaces the status window and the separate Day review window. A left rail of icons only
switches screens: at the top the three views — **Overview**, **Day review**, **Timesheet** — at the bottom
**recording** (state + start/stop) and **Settings** (stays a dialog). The app opens on Overview; closing the
window hides it to the tray and keeps recording. Recording state must be obvious on every screen: status bar
segment (red dot "Recording · capture mode"), rail button; when paused, an info bar under the tool bar
("Recording is paused… [Resume Recording]") and a paused rail icon. The status window's other messages
(recording errors, deleted content not yet removed, Excluded) move to the status bar and the tray tooltip.

**Projects.** Projects belong to categories; a category has a colour and a project uses it unless given its
own. Projects can be archived (hidden from lists, kept in history). Apps and sites get a project link (Settings →
Applications, or Day review); a link marks that app's/site's **active** time with the project (site beats
browser). Idle and unrecorded time stays unassigned unless set by hand. Ranges set by hand (a project, or
"no project") override the links. Projects never overlap. There is no suggestion system.

**Notes.** A note belongs to one project block, never spans projects. Stored with its project and a moment in
time; shown on whichever block of that project contains that moment (blocks are computed and change when links
or ranges change); two notes in one block are joined; a note whose block disappears is kept and listed in the
Projects tab. Plus one note per day.

**Times.** *Active* = time with input, productive or not. *Productive* = active time in productive apps/sites
(the existing per-app flag). *Assigned* = all time marked as the project, idle or not. *Logged* = what the
developer types (hh:mm) to bill, per project per day. Screens show h:mm; CSV export uses decimal hours.

**Screens.**
- *Overview* (home): week mode — one timeline per day (projects above activity), step a week at a time, click a
  day to open it in Day review; below, a tree of totals by category → project (day columns, Assigned, Logged)
  with a "No project" branch (productive / other), and day notes that expand to their block notes. Month mode
  swaps the timelines for a month grid; the tree's columns become weeks.
- *Day review*: as today, plus a Projects lane above the activity lane. Tool bar: day/frame/playback controls
  on the left; monitor menu (with Focus on Active App, which leaves the tool bar) and zoom on the right. Right
  side panel. With no selection, three tabs from raw to curated: **Applications** (the day's apps/sites:
  active time, Productive checkbox, project link), **Projects** (project blocks only, how each was assigned,
  its note; between two blocks of the same project less than 10 minutes apart, a spot offering to join them),
  **Time Log** (Project, Assigned, Logged — editable), and **Marked** (added 2026-10-19, replacing the tool bar's
  Marked button: ranges marked for removal with Go To / Restore, Delete Permanently below). Day note underneath. With a selection (a
  single frame is just a short range): **Recorded** (app runs in order, repeated when switching back, idle and
  not-recorded rows; per-app Productive and Project), **Projects and notes** (each project block in the
  selection with its note box; "No project" time), and an action bar: **Set Project ▾**, **Clear Project**,
  **Mark for Deletion**. The same commands on the timeline's right-click menu.
- *Timesheet*: one line per project per day — Project, Notes (block notes joined), Active, Productive,
  Assigned, Logged (editable cell). Week/month, totals by category, Export CSV.
- *Settings* tabs: General, **Applications** (was Programs; adds a Project column), **Projects** (categories,
  projects, colour, archived, linked apps), **Appearance** (was Application). The Defaults button only on
  General and Appearance. Renamed 2026-10-20 (developer): **Recording** (was General), **General** second (was
  Appearance; startup, notifications and the theme), Applications, Projects.

Desktop idiom (developer, 2026-10-18): no segmented pills (toggle tool buttons or combo boxes), framed tabs,
grids with editable cells rather than a text box per row, no accent buttons in tool bars, no cards or badges.

**Build order** (each phase reviewed before the next; commit only when asked):
1. Data and time calculations, no UI: schema 9 (`categories`, `projects`, `apps.project_id`, `sites.project_id`,
   hand-set `project_spans` with no overlaps, `notes`, `day_notes`, `timesheet`); a Core calculator for a day's
   project blocks and per-project Active/Productive/Assigned; CSV export. Most of the tests go here.
   **Built 2026-10-18** (153 tests pass). Code: `Worklapse.Core/Projects/`
   (`ProjectStore` — categories, projects, ranges set by hand, notes, day notes, logged time; `ProjectTimeline` —
   blocks and totals, `NotePlacement`; `Timesheet`, `TimesheetCsv`), `HistoryStore.SetProject`/`LoadSamples` (was `LoadActivity`, replaced in phase 6)/
   `DayRange`, `CaptureRecord.LinkedProjectId`. Choices made while building, to confirm: a site without a link
   leaves it to its browser's link (unlike Productive, where the site always decides); a note whose block no
   longer contains its moment goes on the nearest block of its project that day before becoming an orphan; deleting
   a project deletes its ranges, notes and logged time (archive keeps them). Agreed after building (developer,
   2026-10-18): **nothing is ever joined automatically** — `ProjectTimeline.JoinableGaps` lists gaps shorter than
   10 minutes between two blocks of the same project (no other project in between), the Projects tab offers to join
   each one, and joining sets the gap to that project by hand; **Clear Project** does what it says: the selection
   ends up with no project (a range set to "no project", overriding links); there is no "back to links" command.
   Schema 9 is one-way: once a build with it has opened the real data folder, older builds can't.
2. Settings tabs: Applications (Project column), Projects, Appearance; Defaults moved into its tabs.
   **Built 2026-10-18.** Tabs General / Applications / Projects / Appearance, since 2026-10-20 Recording / General /
   Applications / Projects (dialog 760 px wide). Defaults stays at the left of the button bar but only shows on
   Recording and General and resets only that page (as KDE's System Settings does). Projects tab (`ProjectsViewModel`): categories with their projects,
   then "No category"; New Project / New Category / Delete (asks first, `ConfirmWindow`, when it's in the history);
   Show archived; editors for name, category, colour (the category's or its own, from a 12-colour palette), linked
   apps and sites (read-only), Archived. Projects made in the dialog can be linked on the Applications tab before
   Apply; Apply saves projects first, then links. Renamed items are re-sorted the next time the dialog opens (re-sorting
   while typing would take the focus). Checked with headless screenshots (light and dark) and an Apply round trip on a
   scratch data folder; 153 tests pass.
3. Main window shell: rail, Day review moved in as a view, tool bar reordered, recording state everywhere,
   close-to-tray; the status window removed.
   **Built 2026-10-18.** `MainWindow` (rail with Overview / Day review / Timesheet, then
   recording and Settings at the bottom; no menu bar since 2026-10-19, its shortcuts are window key bindings:
   Ctrl+1/2/3, Ctrl+, Settings, Ctrl+W, Ctrl+Q, F5 in Day review), `MainViewModel`, `DayReviewView` (was `DayReviewWindow`; tool
   bar: day (with Refresh while it shows today), frames and playback on the left, monitor menu with Focus on Active App and zoom on the right),
   `RecordingViewModel` (was `StatusViewModel`) shown by `RecordingIndicator` (start of each view's status bar) and
   `RecordingMessages` (bars under the tool bar: paused with Resume Recording, not recording, deleted content still on
   disk); the tray menu is Show Worklapse / Pause–Resume / Settings / Quit and its tooltip says the state. Closing the
   window really closes it (its views and the Day review's memory go; recording carries on in the tray); Show
   Worklapse makes a new one. Overview and Timesheet are placeholders until phases 5–6, so the window opens on Day
   review for now. A change of data folder reopens Day review on the new folder. Checked with headless screenshots.
4. Day review labelling: Projects lane, side panel tabs, selection panel and actions, menus.
   **Built 2026-10-18.** The timeline has a Projects lane above the activity (lane names on the left). A selection
   is now a range of time, not whole captures: dragging snaps each end to the capture it falls in, or to the minute
   where nothing was recorded, and the selection panel's start and end can be typed — so time with no recording (a
   call while away, an evening call) can be selected and given a project; the timeline widens to show ranges set by
   hand. Deleting still acts on the captures inside the range. Side panel (toolbar toggle, 400 px, now 440): with no selection,
   tabs Applications (the day's apps and sites: active time, Productive, Project link — saved at once, all history),
   Projects (blocks with "via Code.exe" / "set by hand", a note box each, and a Join spot between blocks of the same
   project under 10 minutes apart) and Time Log (Assigned, Logged typed as 4:45 / 4.75 / 4h45 / 45m, saved to the
   timesheet), plus the day note. With a selection: start/end boxes and length, active/idle/not-recorded bar, the
   Recorded runs (an app listed again each time you switch back; Productive and Project per app or site), Projects
   and notes (one note box per block in the selection) and Set Project ▾ / Clear Project / Mark for Deletion. The same
   commands are on the timeline's right-click menu. Code: `DayReviewViewModel.Projects.cs`,
   `DayReviewView.axaml`, `TimelineControl` (`ProjectLaneBlock`). Checked with a headless harness on a scratch day.
   **Changed 2026-10-19 after the developer used it:** a recorded segment's Project (in a selection's Recorded list)
   sets that stretch of time only, as a range set by hand ("None": no project there), not the app's link for all
   history — linking stays on the Applications tab; the combo shows the stretch's project, or "Mixed" when it's partly
   one project and partly another or none; Productive is still the app's. The same segments for the whole day (first
   capture to last) are a new tab, **Recorded Segments**, after Applications. The side panel is 440 px (segment rows
   didn't fit), lengths in segment rows are h:mm. Fixed: Set Project ▾ and the monitor menu came up empty — Avalonia
   12's menu flyout takes its item collection when its popup is made, before Opening, so a collection handed over in
   Opening never showed; each flyout now keeps one collection, refilled when it opens. Also fixed: Day review played
   on its own when a day was opened from the Overview — its play timer was made with the `DispatcherTimer`
   constructor that takes a callback, which starts it; unseen while Day review opened at a day's last capture (the
   first tick stopped at the end), it played the day through once days opened at their first. The developer expects
   to iterate on how the side panel assigns time to projects: handed off as a design task in `docs/HANDOFF.md`
   (2026-10-19).
5. Timesheet view. (Phases 5–6 were handed off on 2026-10-18; that HANDOFF.md is in git history.)
   **Built 2026-10-18, committed (b903c08) after the developer looked at it.** `TimesheetView` / `TimesheetViewModel`: tool bar ‹ range ›,
   This Week (This Month), Week / Month (a radio pair drawn as toggle tool buttons, so clicking the one that's on
   leaves it on), Export CSV… (a save dialog; the range read again, written by `TimesheetCsv` as UTF-8 with a byte
   order mark for spreadsheets; a failure, such as the file open in a spreadsheet, shows in a bar under the tool
   bar). The grid: a heading row per day that has lines or a day note (the date is a link to Day review, as is
   double-clicking the row; the day note; the day's totals), then a line per project (colour, name with
   "(archived)", notes joined or *No notes*, Active, Productive, Assigned, Logged typed as on the Time Log and saved at
   once, empty clears it); week or month totals at the bottom; beside it, Totals by category → project (Assigned,
   Logged; projects without a category under "No category"). Loaded off the UI thread with a connection of its own
   (`TimesheetData.Load`; a newer load wins, a load finishing after the window closed is dropped), when the view is
   shown, when the window is activated (Day review and Settings share the database) and after a data folder change;
   rows are kept by day and project, so those still there are updated in place (today growing while recording) and a
   cell being typed in keeps its text (refresh rules and row keeping revised after review, see phase 6). Logged time typed for a project deleted meanwhile isn't saved; the view reloads. Shared grid
   styles (`Grid.gridHeader`, `Border.row`, `TextBox.cell`) and a `Button.link` style moved to `Styles/Breeze.axaml`.
   Measured: a month (30 days × 8 h at 10 s, 86,400 captures) loads in 140–190 ms with ~50 MB of short-lived
   allocations. Checked with a headless harness on a scratch October (screenshots light and dark, week, month, an
   empty month; toggles clicked; typing, clearing and invalid logged time; a project deleted while open; export and
   export to a locked file; opening a day). Not seen: the save dialog (headless can't show it).
6. Overview (week, month; month totals need a lighter query than loading every capture).
   **Built 2026-10-18.** The app opens on it (and so does the tray's Show Worklapse
   when the window was closed). `OverviewView` / `OverviewViewModel`: tool bar ‹ range ›, This Week (This Month),
   Week / Month (the radio pair as in the Timesheet). Week: a row per day (date and first–last time, a `DayStrip`
   — projects lane above a thin activity lane in the timeline's colours, on one axis for the week in whole hours,
   with today's time marked — and the day's Assigned · recorded); clicking a row opens the day in Day review.
   Month: a calendar of whole weeks, each day of the month with Assigned · recorded and a `ShareBar` of its time by
   category, time without a project hatched; days of the neighbouring months only show their number; clicking a day
   opens it. Below: the totals tree (category → project, then "No category", then **No project** with Productive and
   Other; categories expand and collapse and stay so across reloads), a column per day or per ISO week (only the
   month's days counted), then Assigned and Logged; footer rows Assigned and Recorded (time captured, active or idle).
   Beside it: the days with a day note or block notes, each expanding to its block notes (project, block time,
   note; notes whose block is gone, without a time). Status bar: recording, then the period's assigned, logged and
   active-without-a-project totals. Month cells show Assigned · recorded, as the week rows and the board do (the
   handoff said "logged and recorded"; the board's numbers were assigned time). **The lighter path:** measured
   first — building every day from `LoadActivity` took 140–190 ms and ~50 MB of short-lived allocations for a month
   (30 × 8 h at 10 s). Now `HistoryStore.LoadSamples(from, to)` reads the whole range in one query as small
   `ActivitySample` structs (time, kind, productive and linked project resolved in SQL, no names or titles) and
   `DaySummaries.Build` runs the same `ProjectTimeline.Build` per day on them, plus `ProjectTimeline.Activity` (runs
   for the lane) when asked: 90–140 ms and ~26 MB for a month, most of it the query itself, so no cache. The
   Timesheet uses the same path. `ProjectTime` gained `Recorded` and `Assigned`. Shared with the Timesheet: `Period`
   (week/month stepping and titles), `ProjectCatalog` (names with "(archived)", colours, categories). Loads like the
   Timesheet (own connection, newest wins, dropped after the window closes; on show, on activation, after a folder
   change). Checked with tests (samples equal the full day's captures; per-day summaries, extent, recorded,
   activity runs, a day with only a range set by hand, an empty day) and the headless harness (week, month, empty
   month, light, dark, recording paused; collapsing a category across Week → Month; clicking a month day and a week
   row opens the right day — this caught every month day opening the grid's last day, a loop variable captured
   by the commands).
   **Reviewed 2026-10-18** by two separate reviewers (correctness against this brief; engineering), then changed:
   - Opening a day from the Overview or Timesheet read it two or three times on the UI thread (Day review made on the
     latest day, then the day, then the refresh on show). Now Day review can be made on a day, and `MainViewModel`
     (`RefreshView`) skips the refresh of a Day review just read; the window only refreshes on a change of view (not
     when opening a day makes Day review in the background), and once when it's made (a window shown from the tray
     isn't always activated).
   - Refreshing: on show and after a folder change as before; after the Settings dialog closes (`App` asks the
     window; projects live in the history, not the settings file); on window activation only when the period holds
     today (a month was ~100 ms and ~26 MB of garbage per Alt-Tab; past periods change only through Day review and
     Settings, which refresh on their own).
   - `PeriodViewModel<TData>`: the stepping, Week/Month pair, background load (newest wins, dropped after close) and
     error handling the two views had twice. Read errors are SQLite, file and access errors and the new
     `DatabaseVersionException` (a data folder from a newer Worklapse used to throw a plain `InvalidOperationException`,
     which would have crashed the app from the views' `async void` refresh). A failed load clears what the view showed
     (the Overview kept the previous period's figures under the new title).
   - `Period` and the tree's arithmetic moved to Core and are tested (`PeriodTests`): `Period.ColumnOf`/`ColumnStart`/
     `GridStart`/`GridEnd`, `PeriodTotals.Build` (assigned per project per column, logged, no-project productive and
     other, recorded). Switching Week ↔ Month now keeps to the same time: the period holding today becomes the one
     holding today; otherwise a week becomes the month its Thursday is in and a month the week of its first Thursday,
     so switching back returns to where it was (before, a week straddling two months gave the earlier month even
     when today was in the later one, and March 2026 → week → month gave February).
   - Timesheet: a save starts a fresh load (a load begun before the save would have shown the old value); rows are
     synced by key with Insert/Remove/Move instead of rebuilt; `ProjectStore.ProjectExists` instead of listing
     projects; double-clicking the date link opens the day once.
   - `WorklapseSettings.MaxCaptureLength` (one and a half intervals) replaces five copies of the rule. A day's extent
     leaves out captures marked for deletion. The week's axis can reach 25 h (the day the clocks go back) and strips
     clip rather than squeeze what's outside it; hour labels are spaced by their measured width; project brushes are
     made once per colour; `ThemedControl` holds the theme subscription the custom controls shared.
   - Confirmed by the developer (2026-10-19): the Timesheet's day and footer totals add up the project lines only
     (time without a project is the Overview's business); Logged cells save when they lose the focus, as on Day
     review's Time Log; month cells show Assigned · recorded. Not handled: on a day the clocks change, the timelines
     measure elapsed time from midnight (as Day review does), so that day's strip is an hour off the week's hour
     labels; the developer's province (Saskatchewan) doesn't change its clocks.
   160 tests pass.

**Day review side panel, redesigned 2026-10-19 (agreed with the developer, not yet built).** Mockups: the canvas's
**Round 5** page. Agreed:
- *Scopes.* Two radio tool buttons at the top of the panel, **Day** and **Selection**. Selection is disabled without a
  selection. A selection made on the timeline switches the panel to Selection. Clearing it goes back to the scope
  shown before. Switching to Day keeps the selection on the timeline.
- *Day tabs:* Recorded Segments, Applications, Time Log, Marked (Recorded Segments first since 2026-10-19, "that
  seems to be where I'm living"); the day note underneath. The Projects tab goes, and
  with it the Join spots (selecting the gap and choosing Set Project does the same). Time Log and Marked exist only
  at day level.
- *Selection:* start and end boxes, the bar, then tabs Recorded Segments (clipped to the selection), Applications and
  Projects (each project's time inside the selection, no notes). The action bar is underneath: Set Project ▾,
  Clear Project, Mark for Deletion.
- *Frame:* always shown as a slice of the panel rather than a scope (developer's call: "always visible, as a small
  slice"). It shows the frame's time, app or site, its segment's range and length, Productive (the app, every day)
  and Project (that segment only). At the top of the panel. The status bar's frame line goes (the slice says it).
- *Notes:* one note per project per day, plus the day note. Block notes and `NotePlacement` go (schema 10; there are
  no notes in real data to migrate). On the Time Log, a note line under each project. In the Timesheet, the Notes
  column becomes editable.
- *Productive stays per app or site.* The developer never meant per stretch. (Revised 2026-10-29: the app's or site's is the default and time can be marked On-task/Off-task by hand; see Decisions.)
- *Highlighting.* Pointing at (or focusing) a control lights up on the timeline exactly the time it would change on
  this day: the rest of the lanes dim and a bar runs under each affected stretch.
  - Productive: the app's or site's own time. A browser's flag doesn't reach pages with a known site.
  - An app's link: its active time not set by hand, plus, for a browser, sites without a link of their own.
  - A segment's Project: that stretch.
  - A Time Log row: that project's time.
  - An open row menu: what it acts on.
- *Picking rows.* Click a segment row (Idle and Not recorded too) or a Marked row to select its time; Shift or
  Ctrl+click extends the range to cover everything between. **One range only**: the developer considered several and
  chose one. App rows and Time Log rows stand for scattered time, so they highlight but don't select. Picking rows in
  Day doesn't switch the panel to Selection.
- *Row menu (right-click).* Acts on the selection when the row is inside it, else on the row. Items: Select, Extend
  Selection to Here, Start Selection Here, End Selection Here, Set Project ▸, Clear Project, Mark for Deletion,
  Mark ‹app› as Productive/Other, Go To.
- *Timeline.*
  - A click inside the selection moves the playhead; a click outside also clears the selection.
  - Dragging near an edge moves that edge (↔ cursor).
  - Shift+click moves the nearer edge.
  - A drag elsewhere starts a new selection; Esc clears.
  - Double-clicking a project block or an activity run selects it.
  - Zoom (built 2026-10-20): the wheel zooms at the pointer, down to 5 minutes across; Shift+wheel or a sideways
    wheel scrolls, and so does the scroll bar under the lanes. A drag held past either end scrolls that way. Labels go
    down to minutes. The playhead is kept in view when it moves (to the middle after a long jump). Another day starts
    zoomed out; Refresh keeps the zoom.
- *Resizable panel.* Drag its left edge, 400–720 px (360 in the mockup left no room for names in segment rows); the width is remembered.

**Built 2026-10-19** (commits after 3a41ae3).
- *Notes:* `ProjectStore.GetNotes(from, to)` / `SetNote(day, project, text)` on `project_notes` (schema 10; the
  `notes` table is dropped). `TimesheetLine.Note` is one string; the Timesheet's Notes cells are typed in and saved like
  Logged. The Overview lists a day's project notes under its day note.
- *Reach:* `MarkReach.OnTask` / `MarkReach.Link` in Core (tested).
- *Panel:* `DayReviewViewModel.Panel.cs` holds the scope, the frame slice (`FrameSegment`, a `SegmentRow` worked out
  when the playhead leaves the one shown), picking, the row menu's actions and the reach.
- *Timeline:* `TimelineControl` raises `Clicked(seconds, shift)`, `EdgeDragged` and `DoubleClicked`; the view model
  decides (`Click`, `DragEdge`, `DoubleClick`). It's 5 px taller, for the bars under the time reached.
- *Width:* `WorklapseSettings.ReviewPanelWidth`, saved when a drag of the edge ends.

Choices made while building, to confirm:
- Time Log and Marked rows have no right-click menu; they show their reach on pointing, and Marked rows can be picked.
- Highlights follow the pointer, Tab focus and an open row menu; not focus from a click (it would outstay the pointer).
- Double-clicking where nothing was recorded selects that gap.
- Idle and Not recorded frames show no marks in the slice, as their rows have none.
- The Project column in the Applications and segment lists grows with the panel (120 px at its narrowest).
- With the status bar's frame line gone, the window title isn't shown anywhere.

Changed after the developer used it (2026-10-19):
- Shift or Ctrl+click on a picked row at either end of the selection lets it go (the last one clears it).
- The Day / Selection pair is a tool bar across the panel (icon and text tool buttons); its right side shows the
  day's span, or the selection's typeable ends, length and Clear (no longer a row of their own).
- Time set to a project while nothing was recorded is a row of its own on Recorded Segments, with its project shown
  (no list to change it in); the day's list, and its span, reach out to such time beyond the recording (an evening call).
- Applications rows have a right-click menu too (the developer wanted to remove all of a game's captures): Set
  Project ▸, Clear Project, Mark for Deletion, Mark as Productive/Other, Go To, acting on all of the app's time (a
  browser's pages of every site included, `MarkReach.TimeOf`) on the day, or inside the selection on its list. The
  selection's own items don't apply: an app's time is scattered, and the selection is one range.
- The Overview's week rows and month cells show Active · Assigned (was Assigned · recorded; idle time isn't wanted
  there), from `ProjectTime.Active`. **Changed 2026-11-27:** the developer asked for three, each with a tooltip
  saying what it means: Recorded (`ProjectTime.Recorded`), Assigned, and Logged (the Timesheet's, per day). The week
  has a header over the three; the totals table's Assigned / Logged headers and Recorded footer got the same tooltips.
- The selection's "No project" counts active time only (`MarkReach.Unassigned`), not idle or unrecorded time.
- **Set Unassigned to ▸** (Set Project button, the timeline's and the rows' menus): sets everything without a
  project in what it acts on to one by hand, idle and unrecorded gaps included, so blocks join (what Join did).
- Fixed: the monitor menu laid its items out in a row; the tool buttons' horizontal layout reached into the menu that
  drops from one (`:is(Button).tool > StackPanel` now).
- Day review's last capture lasts the maximum, as in Core's totals and project blocks (it lasted one interval, so a
  block ran 5 s past the end of the segments and the gap after it read "Mixed").

#### Window title rules (designed on the canvas, page "Round 6", and built 2026-10-19)

Asked for to mark IDE time by the open solution: VS ("Worklapse (Running) - File.cs - Microsoft Visual Studio") and
JetBrains ("Worklapse – File.cs") put it in the title. The developer chose general rules they write over per-IDE parsing.
- A project has a list of rules: *title contains* text, optionally *only in* one app (exe name). Case is ignored.
- A matching rule decides before the site's link and the app's (`CaptureRecord.RuleProjectId`, then `SiteProjectId`,
  then `AppProjectId`); time set by hand still decides over all of them; only active time, like links.
- Several rules matching one title: a rule for one app beats one for any app, then the longer text, then the older rule
  (`TitleRule.Precedence`). Per-project lists have no order across projects, hence this rather than "first listed".
- Looked up when history is read (`HistoryStore.LoadDay`, `LoadSamples`), like links, so rules apply to all history and
  nothing is stored per capture. Schema 11: `title_rules` (project, text, app or NULL, position), cascade-deleted with
  the project. `ProjectStore.SetTitleRules` keeps ids (they break ties).
- Settings ▸ Projects: a *Window titles* grid (Title contains, Only in, Matched = all-history time of the titles the rule
  matches) with Add / Remove, and under it the titles the selected rule matches (`HistoryStore.GetTitles`), each marked
  with the other project whose rule decides for it, if any. Works on the dialog's unsaved rules; saved on Apply.
- Day review: an app's or site's link no longer reaches time a rule decides (`MarkReach.Link`).

Choices made while building, to confirm:
- *Only in* is one app; the list holds "Any app" and every app with a recorded title.
- Text is trimmed; a rule left empty isn't saved.
- Matched counts a rule's own matches, including titles another project's rule decides for (they're marked in the list).

### 1. Make it usable day to day

Items 1 and 2 were handed off on 2026-10-16 (that HANDOFF.md is in git history); both are built (2026-10-17).

1. **Productive apps & sites — built 2026-10-17** (see Decisions, How sites are read). Checked end to end on a
   copy of real data plus a fresh recording with browsing: marking `google.ca` and `firefox.exe` on the Programs
   page changed Day review's totals for the new day (0 s → 6 m productive: google.ca and Firefox pages without a
   site; github.com, google.com, mail.google.com stayed Other) and for an old day (0 s → 2 m: old Firefox captures
   have no site), matching an independent SQL count. Still to try by hand: the right-click menu. Possible later:
   more browsers (Brave, Vivaldi and Opera are Chromium and would likely read the same way). TimeSnapper tracked
   domains as "programs" (`PROGRAM.PROGTYPE` 1 = website), relevant for the import.
2. **Remove deleted video from disk — built 2026-10-16/17** (see How deleting removes video). The purpose is
   that deleted content is gone, not space. Day review after a delete was checked through the UI before the
   rebuild and by decoding after it, not yet by stepping through it in the window afterwards (the test window
   was closed mid-run). Four gaps for that purpose, agreed with the developer 2026-10-17, are closed: the
   segment being recorded is closed and encoded at the next tick after a delete touches it; the encoder runs
   while recording is paused or locked; deleted rows are zeroed in the database and its log truncated; and
   what couldn't be removed is shown in the status window. The status-window line was checked by build and
   tests only, not looked at on screen. What remains is listed under Known gaps.
3. **TimeSnapper import — built 2026-10-19** (agreed 2026-10-17 as a one-time tool; the choices below agreed
   2026-10-19). Settings ▸ Recording ▸ Storage ▸ *TimeSnapper: Import history…* (shown on Windows when TimeSnapper is
   installed) opens a dialog: the database path (default `%LOCALAPPDATA%\TimeSnapper\Database\TIMESNAPPER.FDB`,
   Browse…), Import, a progress bar, a result line and what was left out; Stop / closing stops it, and importing
   again goes on from there. It imports into the history folder in use.
   - **Reading:** the Firebird 1.5 file opens only with TimeSnapper's own 32-bit `fbembed.dll` and its bundled
     FirebirdSql 2.1 (.NET 2.0) driver, from a 32-bit process (modern FirebirdClient fails with "user name and password
     are not defined"; a distro's `libfbclient` is Firebird 3+ and can't open it). So `Worklapse.TimeSnapperReader.exe`
     (net48, x86, loads both from `%ProgramFiles(x86)%\TimeSnapper` by reflection + `SetDllDirectory`) reads a **copy**
     of the database (`TimeSnapperSource` copies it to %TEMP% first: the engine writes to the file, and TimeSnapper
     may be running; the copy works while it is) and streams programs, classified ids and activities to stdout in
     `BinaryWriter` encoding (`Import/TimeSnapperStream.cs`, compiled into both). Windows only.
   - **Pictures stay where they are** (TimeSnapper's Snapshots folder): each becomes a JPEG image segment with an
     absolute path, on a monitor of its own named `TimeSnapper`; Day review draws such a picture at its own size and
     fits each one to the view (the developer chose "fit each picture", like TimeSnapper's Day Browser); its Monitor
     list calls it "TimeSnapper window". **Deleting an imported capture deletes its JPEG** (developer's choice:
     same privacy rule as Worklapse's own images; TimeSnapper's Day Browser then shows those rows without a picture).
     Moving the pictures into the data folder later is still only an idea.
   - **What comes in:** every capture as *active* (TimeSnapper has no idle rows) with its app (exe name and
     `PROGRAM.PATH`), title and site. Left out: captures whose picture is gone (deleted in TimeSnapper's Day Browser)
     — except "(Unknown)" programs, which come in without a picture and without an app; captures falling in the time
     one of Worklapse's own counts for (until its next, at most 1.5 × the interval; idle ones too), so Worklapse
     decides wherever it recorded and TimeSnapper only fills what it didn't (not running, paused, an excluded app),
     with no interleaving at longer intervals (agreed 2026-10-19); captures imported before (`timesnapper_imports`, kept after a delete so it doesn't come back).
     A picture that isn't a JPEG (the three first PNGs) comes in without a picture; one that can't be opened now is
     left for the next import. The 2025-12 → 2026-01 block (pictures only) comes in as active time with no app.
   - **Productive:** `CLASSIFICATION`'s programs and sites are marked productive by exe name / site in Worklapse
     (only apps and sites Worklapse has; nothing is unmarked). Worklapse's rule still applies (the site decides),
     so imported days can total differently from TimeSnapper's grade, which counted exe *or* site.
   - **Sites:** `TimeSnapperImport.SiteName`: the name read as an address bar (`SiteDomain`), kept only if it has a dot
     (or is localhost) and the name starts with the host it gives; page titles ("GITHUB - GITHUB.COM", "X - VISIT"),
     paths ("C:/USERS"), words ("SETTINGS") and numbers ("1720") are dropped, leaving the browser.
   - Checked 2026-10-19 by a full import of the real archive into a scratch copy of the history (410,548 captures in
     about 4–5 min; a second run 7 s, adding nothing) and headless screenshots of the dialog and of Day review on
     imported days. Not yet clicked through in the real app. That run found a bug the tests can't reach (they don't
     run the helper): it sent one program instead of ~2,000.

   What the data holds (read-only look, 2026-10-17, at the 2026-10-15 copy):
   - **Productive** = the program or site is in `CLASSIFICATION` (90 rows, one per `PROGRAM.ID`, `KEYWORDS` all
     empty; no unproductive or neutral class). TimeSnapper's daily grade counts a row productive if its exe *or* its
     site is classified (Worklapse: the site decides). Map by lower-case exe name / domain: `PROGRAM` has a row per
     path or version (Rider ×4, Presayo ×9).
   - **Programs and sites:** `PROGRAM.NAME` is the upper-case exe name (`ACTIVITY.PROGRAM` the original case),
     sites (`PROGTYPE` 1) the upper-case host without `www.`, port kept; `WEBPROGID` links a row to its site
     (firefox, msedge, chrome only). `URL` is scraped address-bar text, often junk, can hold login tokens: use the
     site's name, not the URL. 77 old site names are page titles (181 rows) and need cleaning or dropping.
   - **Time:** `SNAPDATE` is local wall-clock time; this machine is on Saskatchewan time (UTC−6 all year, no DST).
     `DURATION` is a fixed 10 s credit, not a measurement; idle time is simply no rows. Rows are 10 s apart.
   - **Images:** all 400,286 files exist (34.7 GB), absolute paths under `%LOCALAPPDATA%\TimeSnapper\Snapshots`,
     one per row, baseline 4:2:0 JPEGs of the active window (6,725 different sizes); 3 PNGs of the whole desktop
     (the first three rows) that the image code can't read yet. Use `FILENAME` as stored (two are in the next
     day's folder).
   - **The 15,450 rows without a file:** 4,215 are "(Unknown)" programs TimeSnapper couldn't identify (games, Task
     Manager, installers; titles kept); 11,104 are ordinary rows in 102 runs (Jan–May 2026: YouTube, Facebook,
     OpenCode overnight, Parsec, games) whose images were most likely deleted in TimeSnapper's Day Browser, which
     keeps the row; 131 belong to the block below. (Imported: the "(Unknown)" ones, without a picture; see above.)
   - **An earlier import inside TimeSnapper:** rows 48,295–64,810 (2025-12-01 to 2026-01-06, before TimeSnapper was
     installed) are 15 s apart with no program or title, `DURATION` 1: only pictures.
   - **Titles:** characters outside Windows-1252 were stored as `?` (lost); titles are cut at 254 characters.
4. **Day review polish:** day picker (calendar) and Alt+←/→ for days if wanted; showing which segment
   is still being encoded; remember window size and monitor choice; a frame-accurate time readout when
   dragging.
5. **Everyday app behaviour (confirm each with the developer before building):** a second launch bringing up the
   main window (see 1a; built with the split, 2026-11-28). Done 2026-10-20: the log file, crash reports, *Start with Windows* (in the tray when started
   that way), *Record when Worklapse starts*, the tray badge and notifications.
6. **Packaging:** a self-contained publish with the native DLL, and an installer or zip. Done 2026-10-21: the
   developer's FolderProfile (win-x64, self-contained, single file; compiled ahead of time instead since 2026-11-28)
   works from Visual Studio and `dotnet publish`
   (`RuntimeIdentifiers` in the App project; without it VS failed with NETSDK1047), keeps
   Worklapse.TimeSnapperReader.exe outside the bundle (and the helper ignores the win-x64 runtime VS passes to every
   project: `TreatAsLocalProperty`), leaves out the packages' native .pdb files, and
   worklapse_native.dll links the C runtime statically (`x64-windows-static`), so no Visual C++ Redistributable is
   needed. Velopack installer, updates and signing set up 2026-10-29 (see *Releases and updates*); a GitHub
   page/website later. PRIVACY.md is written.
   **License: GPLv3** (developer's choice 2026-10-20, `LICENSE`): it can still be relicensed more permissively later
   while the developer holds all the copyright (outside contributions would need a CLA). `THIRD-PARTY-NOTICES.txt`
   (2026-10-29; Linux added 2026-11-05) is made from what the Windows publish ships: the vcpkg `share/<port>/copyright` files of the three
   libraries linked into worklapse_native (libaom with the AOM patent license, libjpeg-turbo, libwebp with its patent
   grant; zlib and libspng are installed but not linked), the license and notices files inside the NuGet packages
   (.NET runtime pack, SkiaSharp/HarfBuzzSharp, ANGLE, CommunityToolkit), and the upstream license files for packages
   that carry none (Avalonia, FluentIcons and Fluent UI System Icons, Tmds.DBus, MicroCom, Velopack, Dapper,
   SQLitePCLRaw, Microsoft.Data.Sqlite). The Linux publish ships the same packages' Linux files (their license and
   notices files are the same as Windows', and so are the vcpkg copyright files apart from line endings); ANGLE is
   Windows-only, and the AppImage adds Velopack's type2-runtime with musl, libfuse 3 (LGPL-2.1), squashfuse, zstd and
   zlib linked in (the list is printed by `WorklapseApp.AppImage --appimage-help`; versions read from its strings).
   Since 2026-11-29 the Linux worklapse_native.so also has Tesseract (Apache-2.0), Leptonica (BSD-2-Clause) and the GCC
   runtime libraries Tesseract's C++ needs (GPL-3.0 with the GCC Runtime Library Exception) linked in, and
   `tessdata/eng.traineddata` (tessdata_fast, Apache-2.0) ships beside the executable.
   The About page lists ANGLE on Windows and the AppImage's parts and the screen reading parts on Linux. It names each one's version: after a package, runtime or vcpkg update, update
   it. The IJG sentence at its top is a condition of libjpeg's license. A publish puts it and `LICENSE` (as LICENSE.txt)
   beside Worklapse.exe. The app icon is a placeholder, per the developer (its black frame nearly vanishes on a
   dark task bar); after changing it, run `tools/TrayIconRenderer` to draw the tray badges from it again.

### 1b. Memory: split the recorder from the UI — built 2026-11-28 as one executable

A host process (capture, staging, batch encoding through its encoder process, the tray; no Avalonia) with the
Avalonia windows in a window process of the same executable, started when a window is wanted and gone with its last
window; a window crash no longer stops recording. See *The host and the window process* for the design, the
measurements and what was checked. The host is ~90 MB resident on Linux at start (one process: ~122 MB) and stays
there after the window has been open (one process: ~160 MB); the "60–80 MB" estimated here was optimistic for Linux,
where the runtime's own libraries and the executable's pages are most of what is left. Those figures are JIT builds;
the whole app is compiled ahead of time since 2026-11-28, which should cut the host further (not yet measured with the
split).

### 2. Linux (Kubuntu first) — built 2026-10-19, needs a smoke test on Kubuntu

Built from Windows (WSL and containers) while the developer was away; see *How capture works on KDE Plasma* and
`docs/HANDOFF-LINUX.md`, which has what was verified, what wasn't, and what to do next on Kubuntu. In short: the native
library builds on Linux with the same pinned static libraries (the developer chose static over the distro's), the
whole solution builds and all tests pass on Linux, and against a real KWin 6.7 (headless) the script, the screens,
the active window, idle, lock and the screenshot permission all work and the app starts; only a real screenshot
couldn't be taken there (no GPU). The C code was also rewritten for readability, with output checked byte-identical.

Later: X11 (XFCE, Mint, MATE) is simpler: `_NET_ACTIVE_WINDOW`, `XGetImage`/XShm, XScreenSaver idle. Shared history
with Windows: works by sharing the data folder (see the decisions table); program names still differ by OS.

### 3. Experiments (after the app is usable)

- Storing only the changed parts of the screen as WebP tiles (about 2× the disk of video instead of 10–20× for
  whole images) — not TimeSnapper-like (the files aren't pictures of the screen), so not part of image recording.
- Two-level quality (key q45 / other frames q10) as an option, for those who need small text exact.
- Hardware AV1 encoding (NVENC) — needs a newer NVIDIA driver, and wakes the discrete GPU.
