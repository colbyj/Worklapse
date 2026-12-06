# Suggested projects: plan

Worklapse suggests projects for time that has none, from what was on screen, and the developer accepts or changes each
suggestion on Day review. This file is the plan agreed so far (2026-10-20), with the proof-of-concept results it rests on and
the choices still open. Mockups: the design canvas's **Round 7** page; stretches and breaks (2026-10-22): **Round 8**.

## What the proof of concept showed

Run outside the repo (a session scratchpad) on a copy of the real database. Each day was scored against the developer's own
hand-set ranges, with that day left out of training. June 17 was labelled frame by frame for this; the other days were
labelled as billing blocks. Unproductive time counts as no project (see Decisions).

| Method | June 17 | All 34 labelled days |
|---|---|---|
| App/site links and title rules (what Worklapse does today) | 55% | 39% |
| Text classifier: naive Bayes on app, site and window-title words, then blocks | 64% | 78% |
| Local vision model (Gemma 4 e2b in LM Studio) on each capture | 75% | – |
| Text classifier, the vision model where the classifier is unsure | 87% | – |
| **Text classifier + words read off the screen (Windows OCR)** | **94%** | 82%* |

\* Only every third capture of the other imported days was read, and the October days (AV1) not at all, so the overall OCR
figure understates it; June 17 is the only like-for-like day.

- The classifier's misses are windows whose title says nothing new, mostly Claude Code terminal sessions. The screen gives them away
  (`direct_thermal_preset`, `Presayo.Core/...`); OCR words recover them.
- Cost: Windows OCR took ~83 ms per picture on one thread (~37 ms each on four). At a 10 s capture interval, reading every
  capture is under 1% of one core. The vision model took ~1.6 s per capture (5 s at the 95th percentile) on the GPU and needs
  LM Studio running. **No language model** (decided): the classifier and OCR did better, and run anywhere.
- Training the classifier on all labelled history took milliseconds then; with a year of history and screen words it
  takes seconds (2026-11-29: ~3 s), so it is saved (see `ProjectClassifier` below).

## Decisions

- **What gets suggestions.** Only active time with no project from a hand-set range, an app/site link or a title rule.
  Suggestions never change time that already has one.
- **Suggestions are stretches of one project's time** (Round 8, 2026-10-22; were billing blocks). The classifier gives each
  frame a project; a stretch is one project's guessed time, joined only across glances away and time already set to that
  project, so projects worked on in turn never sit inside each other's suggestions. Accepting writes an ordinary hand-set
  range (`project_spans`), so the Timesheet and Overview need no change.
- **Breaks** are the time away between project time (set or suggested), from the glance limit (default 2 min) up to the
  split limit (default 30 min): inside one project's time, or between two. **Not counted** by default. Counting one (toward
  the project around it, or either of two) or leaving it out takes effect at once and is remembered; Accept All leaves out
  the ones not decided. Breaks include idle time (often waiting for a build), time in other apps and time not recorded.
- **Unproductive time is not project time**, even inside a hand-set range. For training and scoring, a capture whose Productive
  mark is off (the site's when it has one, else the app's) counts as no project. Between project time it is a break.
  Since 2026-10-29 (schema 16) time marked On-task or Off-task by hand in Day review decides over the app's and site's
  mark, for training, suggestions and totals alike.
- **Short switches to another project.** Inside a hand-set range, the developer sometimes labels a short stretch of another
  project's work as that project and sometimes leaves it in. So training leaves out a short stretch that clearly belongs to
  another project (its links or title rules) instead of learning it as the surrounding project, and scoring doesn't count
  those stretches against the classifier. Suggestions offer such a stretch as its own project's (a switch can be known for
  sure); changing its project keeps it in the surrounding one.
- **Rejecting is remembered**, so the same stretch isn't suggested again; so is leaving a break out.
- **Learn off** for an app or site: its windows neither teach nor sway suggestions; its time is guessed from what's around it.
- **Opting out.** Per app or site: *Read screen* (OCR its windows or not) and *Learn* (its windows teach and sway suggestions or
  not). Per project: *Suggest it* (off: never suggested, and its time teaches nothing) and *Read the screen during its time*.
  Turning reading off deletes the text already read. A globally excluded app is never recorded, so it has neither.
- **Privacy.** Read text follows the same rule as pictures: deleted content must be gone. It is deleted with its capture
  (deletes, reclaim), and when reading is turned off for its app, site or project. Only words are kept, never the text as read.
- **Day review panel** (Round 7, agreed): tabs Segments (was Recorded Segments, shortened so five fit) · Applications ·
  Suggestions · Time Log · Marked. Only Segments and Applications follow Day/Selection (a toggle at the top of those two tabs).
  Suggestions, Time Log and Marked are always the whole day; the day note lives on the Time Log tab. The selection gets a strip at the bottom of the panel (typeable ends, length, clear) above Set Project /
  Clear Project / Mark for Deletion, on any tab. The frame slice is headed **Current frame** with the playhead's red mark.
  The selection-only Projects tab goes (each project's time in the selection is no longer shown; accepted).
  *Redesigned 2026-12-06* (canvas "Day review sidebar redesign", page "One sidebar, four starts"): labelling on top,
  Review (Time Log, Marked) folded under it to a bar with the day's totals, with a splitter when open. Labelling is a
  progress line, the selection's typeable ends (Mark for Deletion and Clear beside them) and fill buttons (Suggested,
  Like before, Like after, Set Project ▾ with Clear Project in it), then Suggestions · Apps · Segments, always the
  whole day: rows in the selection tinted, a red ▸ on the playhead's row, Apps with a Sel. column. Day/Selection and
  the Current frame block go; double-clicking unlabelled time on the Projects lane selects all of it. A zoomed second
  timeline around the playhead was tried and taken out the same day: it didn't work.
- **Timeline.** Set projects filled, suggested stretches outlined in the project's colour with a faint tint (hatched when
  unsure), undecided breaks dashed with a "?" (in the project's colour inside one project's time, grey between two).
  Pointing at a stretch, a project's group or a break lights up its time, like the panel's other controls.

- **Overview** shows each day's count of open suggestions, so days needing review stand out.
- **Right-click on the timeline**: Accept, Accept as ▸, Change Suggestion to ▸ and Reject on an outlined stretch; Count This
  Break toward (either side) and Don't Count This Break on a break; next to the timeline's other right-click actions.

- **No suggestions on time a link or title rule already gave a project**, for now (e.g. June 17, 14:47: the `Frankensystem`
  title rule took a terminal the developer set to Homelab by hand). Links and rules are deliberate, and wrong ones are rare and
  quick to fix by hand.

No choices are open.

## Design

### Data (schema 13)

```sql
-- Words read off a capture's active window (lower case, each once), for suggestions only.
CREATE TABLE screen_words (
    capture_id  INTEGER PRIMARY KEY REFERENCES captures (id) ON DELETE CASCADE,
    words       TEXT NOT NULL                    -- space-separated
);

ALTER TABLE apps     ADD COLUMN read_screen INTEGER NOT NULL DEFAULT 1;
ALTER TABLE apps     ADD COLUMN learn       INTEGER NOT NULL DEFAULT 1;
ALTER TABLE sites    ADD COLUMN read_screen INTEGER NOT NULL DEFAULT 1;
ALTER TABLE sites    ADD COLUMN learn       INTEGER NOT NULL DEFAULT 1;
ALTER TABLE projects ADD COLUMN suggest     INTEGER NOT NULL DEFAULT 1;
ALTER TABLE projects ADD COLUMN read_screen INTEGER NOT NULL DEFAULT 1;

-- A suggested block and what became of it. Open ones are recomputed; decided ones are kept so a rejected block
-- isn't suggested again and an accepted one isn't offered twice.
CREATE TABLE suggestions (
    id          INTEGER PRIMARY KEY,
    start_ms    INTEGER NOT NULL,
    end_ms      INTEGER NOT NULL,
    project_id  INTEGER NOT NULL REFERENCES projects (id) ON DELETE CASCADE,
    confidence  REAL NOT NULL,
    evidence    TEXT NOT NULL,                   -- the words that decided it, for the panel
    state       INTEGER NOT NULL                 -- 0 = open, 1 = accepted, 2 = rejected
);

-- Breaks and switches inside a suggestion, and the developer's decision on each.
CREATE TABLE suggestion_parts (
    suggestion_id  INTEGER NOT NULL REFERENCES suggestions (id) ON DELETE CASCADE,
    start_ms       INTEGER NOT NULL,
    end_ms         INTEGER NOT NULL,
    kind           INTEGER NOT NULL,             -- 0 = break, 1 = switch
    project_id     INTEGER REFERENCES projects (id) ON DELETE SET NULL,   -- a switch's project
    counted        INTEGER NOT NULL,             -- break: counted toward the block; switch: kept in the block
    PRIMARY KEY (suggestion_id, start_ms)
) WITHOUT ROWID;
```

Settings (settings.json): `SuggestProjects`, `ReadScreenText`, `GlanceMinutes` (2), `SplitMinutes` (30).

### Core: `Worklapse.Core/Suggestions`

- `CaptureFeatures`: the words of a capture. App, site, title words (split on anything not a letter or digit, so
  `bride-of-frankensystem` gives `bride`, `frankensystem`), and screen words (from `screen_words`), each kind kept apart.
  Screen words weigh 0.3 of a title word (tuned on June 17); an app or site with Learn off contributes no words.
  Guessing, such a window scores every project (and none) alike (2026-11-29, the review's finding 4), so the time around
  it decides: asked with no words, the classifier answered with the priors, so 2.5 minutes or more of Slack inside B's
  work was offered as the project with the most labelled time. A stretch of nothing but such windows isn't offered, and
  they don't count toward a stretch's certainty. The evaluation doesn't move: nothing has Learn off in the developer's
  data, and it runs without opt-outs.
- `TrainingSet`: what history teaches. A capture's label is its hand-set range's project, else its link or rule's project; none
  if unproductive or the range has no project. Left out: captures without any of those, projects with Suggest off, apps/sites
  with Learn off, short switches inside a longer range (above). Accepted suggestions are hand-set ranges, so they count.
  Each project's name, links and title-rule texts are added as starter examples, so a new project can be suggested at all.
- `ProjectClassifier`: multinomial naive Bayes over those words, weighted by each capture's duration; retrained from scratch
  when Day review asks for suggestions and what it learns from has changed since. Gives a probability per project and for
  "no project". Words are counted by id (a word becomes a string once, when first seen), and it is saved in the data
  folder (`classifier.bin`) under the key it was trained with, which the next window process reads instead of training
  again: see PROJECT.md, *How the suggestion classifier is kept* (2026-11-29).
- `BlockBuilder`: per-capture probabilities → blocks, by a Viterbi pass that charges for switching projects (cost 6 in log
  units in the POC; to tune), then the glance and split limits, then breaks and switches as parts. A block whose best
  probability is low is still offered, marked unsure. Its certainty is calibrated since 2026-11-29: see *Certainty*.
  Since 2026-11-29 (the review's finding 5) each capture's log probabilities count by its length, in 10-second units,
  against the cost of 6 (`SuggestionBuilder.SwitchCost`, tuned at 10 s captures), as training counts each capture by
  its length: charged per capture, the same 20 minutes leaning toward another project were their own stretch at 10 s
  captures and swallowed at 30 s. At exactly 10 s nothing changes. A capture cut short by the next counts less; one
  before a gap, idle time or the day's end counts for as long as it's taken to last (at most 1.5 intervals, as in
  training), so up to 1.5 times. On the developer's 53 labelled days (nearly all at 10 s, ~4% of captures before a
  gap) guess 91.799% → 91.801%, filled 89.388% → 89.383%, both 91.8% / 89.4% rounded; four days move by under half a
  point. Counting the captures before a gap as one interval instead leaves every figure as it was.
- `SuggestionStore`: reads and writes the two tables; `Accept` (writes `project_spans` for the block, counting the breaks and
  switches as decided, in one transaction), `Reject`, `SetPart`; recomputes a day's open suggestions, keeping decided ones.
- `SuggestionEvaluation` (test project): the leave-one-day-out score, runnable on a copy of real data, so a change to the
  classifier is measured, not guessed. It also fits the certainty's calibration and prints it (see *Certainty*).

### Certainty

Since 2026-11-29 (the review's finding 3) a stretch's certainty is calibrated: of the stretches shown as about X% sure,
about X% were right, on days the fit didn't see. Naive Bayes counts every word as a clue of its own, but the words of one
screen are nearer one clue seen many times. The classifier called 99.9% sure stretches that were right 86% of the time,
and the review's probe D (150 words, each on 55% of A's screens and 45% of B's) 99.99%.

- **How.** The path still chooses from the classifier's probabilities as they are, so stretches and scores don't move
  (guess 91.8%, filled 89.4%, every day the same). Dividing them before the path would be the same as multiplying the
  switch cost, and would move the stretches. Only certainty is worked out again (`SuggestionBuilder.Certainty`): each
  guessed capture's log probabilities divided by **T·√n**, then made to add up to 1 again. n is the words it rests on:
  those seen in training, a screen word counting 0.3 (at least 1). T = **1.80** (`Calibration.FittedTemperature`). A
  stretch's certainty is still the average over its guessed time. Probe D is now a test: 1 word 51%, 20 words 57%,
  150 words 68%.
- **Fitted on** one person's data, the developer's (2026-11-29): the 51 labelled days with stretches to score. Each
  day was guessed by a classifier trained on the others, twice: with the words read off the screen (893 stretches) and
  with the window titles alone (992), as on Linux or for an app with Read screen off. Each stretch worth offering at
  any certainty is scored by how much of what it adds is right, by time, where the truth is known. T is the value with
  the least log loss over both kinds. For the figures below, each day is scored at the T fitted on the other days.
  That is cross-fitting, with a small leak: those days' guesses came from classifiers that had seen the day's labels.
  `SuggestionEvaluation` does all of this and prints the values to copy into the constants.
- **Why this form.** One temperature for every capture fitted neither kind. On its own, each kind wanted its own: 12.6
  with screen words, 4.0 with titles alone (4.3 trained without screen words); fitted on both, 6.17. At 12.6,
  title-only stretches showed 24–45% and were right 60–85% of the time. Two temperatures did better, but not well
  enough: one for the screen words' share of the log probabilities (23.0) and one for the rest (4.7). What fits both is
  a temperature that grows with the words. Fitted with its exponent free, the exponent came out 0.51 (T 1.75). So it's
  the square root: one constant, as with one temperature.

Held out (each day at what was fitted on the others). ECE: how far shown is from right in each band below, by time.

| | Screen words: ECE | log loss | Brier | Titles alone: ECE | log loss | Brier |
|---|---|---|---|---|---|---|
| As before (the classifier's own) | 14.5% | 1.280 | 0.092 | 18.1% | 1.046 | 0.151 |
| One temperature | 8.6% | 0.560 | 0.074 | 20.8% | 0.629 | 0.161 |
| Two temperatures (screen words, the rest) | 7.5% | 0.484 | 0.084 | 10.9% | 0.569 | 0.131 |
| **T·√n** | **4.0%** | **0.440** | **0.071** | **8.9%** | **0.555** | **0.123** |

Stretches by certainty, with screen words, before and after (after: held out). Min: what they add where the truth is
known; right: how much of it is right.

| Certainty | Before: stretches | min | right | After: stretches | min | shown | right |
|---|---|---|---|---|---|---|---|
| under 30% | 1 | 1 | 100% | 1 | 1 | 29% | 0% |
| 30–40% | 1 | 2 | 100% | 6 | 8 | 35% | 60% |
| 40–50% | 1 | 1 | 0% | 24 | 61 | 47% | 48% |
| 50–60% | 5 | 7 | 58% | 51 | 135 | 56% | 66% |
| 60–70% | 9 | 22 | 36% | 72 | 292 | 65% | 76% |
| 70–80% | 16 | 57 | 68% | 176 | 904 | 76% | 75% |
| 80–90% | 46 | 191 | 71% | 278 | 1958 | 86% | 88% |
| 90–95% | 63 | 337 | 62% | 209 | 1315 | 92% | 86% |
| 95–99% | 107 | 894 | 86% | 70 | 307 | 96% | 89% |
| 99–100% | 644 | 3498 | 86% | 6 | 27 | 100% | 95% |

With the window titles alone:

| Certainty | Before: stretches | min | right | After: stretches | min | shown | right |
|---|---|---|---|---|---|---|---|
| under 30% | 3 | 4 | 100% | 16 | 44 | 27% | 53% |
| 30–40% | 6 | 23 | 84% | 72 | 232 | 37% | 47% |
| 40–50% | 10 | 16 | 72% | 132 | 381 | 46% | 48% |
| 50–60% | 28 | 86 | 72% | 166 | 697 | 55% | 61% |
| 60–70% | 48 | 147 | 45% | 129 | 857 | 65% | 85% |
| 70–80% | 77 | 246 | 56% | 169 | 966 | 75% | 80% |
| 80–90% | 183 | 779 | 55% | 195 | 1226 | 84% | 88% |
| 90–95% | 128 | 856 | 83% | 88 | 414 | 92% | 78% |
| 95–99% | 138 | 1156 | 85% | 23 | 103 | 97% | 63% |
| 99–100% | 371 | 1613 | 80% | 2 | 4 | 99% | 100% |

What's left is mostly in what the classifier can tell apart, not in the scale. Stretches over about 80% are right
85–90% of the time, near what billing-block labels allow. The titles-alone stretches from 60 to 80% are right more
often than shown.

**Thresholds**, read off the held-out figures:

- **Unsure below 75%** (`Suggestion.UnsureBelow`, was 95%): wrong more than one time in four. Accept Sure takes about
  as much as before, as often right. Of the offered stretches with screen words, 666 are sure (4,157 min, 86% right)
  and 192 unsure (770 min, 73%). At 95% before, it was 751 (4,391 min, 86%) and 139 (612 min, 65%). With titles alone,
  402 sure (2,294 min, 84%) and 358 unsure (1,938 min, 75%), against 509 (2,769 min, 82%) and 463 (2,112 min, 66%).
  95% calibrated would leave 76 stretches sure.
- **Offer when 51%** (`MinimumCertainty`, default unchanged): it now means what it says, more likely right than wrong.
  The stretches under it were right 44% of the time with screen words (35 stretches, 81 min) and 48% with titles
  alone (232, 693 min). Before, 51% hid 3 stretches with screen words and 20 with titles alone.
- **The saved setting** keeps its number, which now means calibrated certainty. Nothing is migrated, since the default
  is the same number. A higher number set by hand offers far fewer than before: at 90%, 285 of the 893 stretches with
  screen words.
- **What shows differently.** Certainty reads lower: most stretches from 99–100% to 80–95%, none above 99% for long. On
  screen-read days a few more are unsure (192 of 858 offered, against 139 of 890), and 32 fewer stretches are offered
  (76 min). With titles alone (Linux), 212 fewer are offered (650 min, right about half the time), and fewer of those
  offered are unsure (358 of 760, against 463 of 972).

### Reading the screen

- `IScreenTextReader` in `Platform`: words from a picture of the active window.
  - Windows: `Windows.Media.Ocr` (built in; the user's languages), reached without changing the project's target framework
    (the build folder must stay `bin/<config>/net10.0/`).
  - Linux: Tesseract 5 (LSTM, tessdata_fast English), linked into worklapse_native, run in short-lived processes of its
    own (`ScreenReaderProcesses`); see *Phase 5* under Status (2026-11-29).
- What is read: the active window's rectangle (`captures.window_*`) of each capture whose picture changed, not whole
  monitors. Skipped when Read screen is off for its app, site or (when already known from a link or rule) project.
- When: on the recorder's low-priority background thread, like batch encoding, from the frame while it is still staged
  (I420 → BGRA crop), so nothing is decoded again. Imported TimeSnapper days and older own days: a one-off "Read past days"
  job, decoding JPEGs or AV1 segments, cancellable.
- Words kept: lower case, 3+ characters, not all digits, each once per capture.
- Deleted: with the capture (cascade, so deletes and reclaim cover it), and for every capture of an app, site or project whose
  reading is turned off, and when time is set to a project with reading off. Their copies go with them (2026-11-29, the
  review's finding 1): the evidence words of the stretches over that time, decided ones too, and the saved classifier
  (`classifier.bin`); see PROJECT.md, *How the suggestion classifier is kept*.

### Day review

As on the Round 7 boards: the Projects lane draws suggestions and parts; the Suggestions tab lists open suggestions with project
(changeable), block, length, Accept/Reject, what it adds, evidence, and its parts with Count boxes; Accept All in the footer;
the current-frame header; the tab and scope changes; the selection strip. Suggestions are worked out when a day opens and
after Refresh, in the background, and redrawn when they arrive.

### Settings

- New **Suggestions** tab: suggest projects on/off, what it learns from (blocks and days), read text on the screen on/off,
  the glance and split limits.
- Applications tab: *Read screen* and *Learn* columns.
- Projects tab: a *Suggestions* row in a project's details with *Suggest it* and *Read the screen during its time*.

## Phases

Each phase ends with tests passing and, where there's UI, headless screenshots for the developer to walk.

1. **Classifier and scoring, no UI.** `CaptureFeatures`, `TrainingSet`, `ProjectClassifier`, `BlockBuilder`, unit tests on
   made-up days, and `SuggestionEvaluation`. Done when the leave-one-day-out score on a copy of real data matches the POC's
   title-only figures (~78% overall, 64% on June 17).
2. **Reading the screen.** Schema 13, `IScreenTextReader` on Windows, the background reader on new captures, the opt-out
   columns and their deletion rules, the past-days job. Done when June 17 scores ~94% again from inside the app's code,
   deleting a range removes its words (tested), and recording CPU and memory are measured before and after.
3. **Suggestions in Day review.** `SuggestionStore`, the Suggestions tab, the lane drawing, Accept/Reject/Count, and the panel
   restructure (tabs, scope toggle, selection strip, current-frame header).
4. **Settings.** The Suggestions tab and the opt-out controls on Applications and Projects.
5. **Linux.** Tesseract behind `IScreenTextReader`, its own cost and quality test on Kubuntu. Built 2026-11-29 (below).

## Status

**Phase 1 built 2026-10-20** (not committed yet): `Worklapse.Core/Suggestions` (`CaptureWords`, `ScreenWords`, `TrainingSet`,
`SuggestionOptOuts`, `ProjectClassifier`, `SuggestionBuilder`, `BlockPath`), `SuggestionTests` (14 tests on made-up days) and
`SuggestionEvaluation`, an explicit test run on a copy of the data:

```
WORKLAPSE_EVAL_DATA=<folder with a COPY of worklapse.db> [WORKLAPSE_EVAL_OCR=<.jsonl of {id, text}>]
  tests/Worklapse.Tests/bin/Debug/net10.0/Worklapse.Tests.exe -method "*SuggestionEvaluation*" -explicit only -showliveoutput
```

Leave-one-day-out on the 34 labelled days (2 s without OCR, 10 s with the POC's OCR text). *Guess*: the classifier guesses
every active capture. *Filled*: as in use, the day's ranges not set yet, links and rules kept, the rest guessed, scored where
nothing was linked.

| | Links and rules | Guess | Filled | Guess, OCR | Filled, OCR |
|---|---|---|---|---|---|
| June 17 | 56% | 72% | 54% | **96%** | **96%** |
| All days | 40% | 81% | 77% | 84%* | 81%* |

\* With OCR on every third capture of the imported days and none on the October ones.

Better than the POC (64% / 78% without OCR) because unproductive time is now no project by definition, links and rules
outside ranges teach too, and each project starts from its name, links and rules. Details settled while building:
- Short switches left out of training are those found by links and rules (another project's linked windows inside a range set
  by hand, in a run under 10 minutes). Leaving out *guessed* switches too would need the classifier first; not done.
- A block is offered when it adds at least a minute or has breaks or switches to decide.
- Time set to no project by hand is left alone: neither added nor a break, and a block can continue around it.
- Time not recorded inside a block (under the split limit) is a break.
- Below 70% average certainty a suggestion is unsure.
- Archived projects are to be treated like projects with Suggest off (the caller adds them to the opt-outs).

**Phase 2 built 2026-10-20** (reading the screen; no UI yet):
- Schema 13 as designed above (`suggestion_parts.counted` is named `decided`: a break counted, a switch kept).
- `ScreenWordStore`: words per capture, refused where reading isn't allowed (`MayRead`), and `Prune`. The stores that
  change what's allowed prune by themselves, so words never outlive their permission: `ProjectStore.SetSpan` (that
  range), `SetTitleRules` and `SetSuggestionOptOuts` for a project with reading off, `HistoryStore.SetProject` (a link to
  such a project) and `SetReadScreen`. Deleting captures deletes their words (cascade). An app or site with reading or
  learning off keeps its row when its captures are deleted, and new copies of an app (another path) inherit both.
- `IScreenTextReader` on `PlatformServices.TextReader`. The first Windows reader used `Windows.Media.Ocr` through a
  Windows-only target framework (`net10.0-windows10.0.19041.0`), which moved the build to another folder; the developer
  didn't want that, so it was taken out (bf10122). Now `WindowsScreenTextReader` calls the same WinRT API through COM
  (`WindowsOcrInterop.cs`, as `UiAutomationInterop.cs` does for UI Automation) on plain `net10.0`: activation factories
  from `combase.dll`, a Gray8 `SoftwareBitmap` from a `CryptographicBuffer`, and its own completion handler for
  `RecognizeAsync`. Each reading thread gets its own engine (the recorder's queue and Read Past Days can run at once).
  Checked on a copy of the evaluation data: June 17 read again gave the same words as the earlier reader for all 543
  captures, in 45 s; scores unchanged (June 17 95% guess / 95% filled, all days 86.4% / 83.6%).
- The recorder crops the focused window from the luma (Y) plane of the captured I420 frame, on the monitor showing most of
  it, and queues it after the commit (`ScreenReadingQueue`: one lowest-priority thread, at most 4 pictures waiting,
  dropping new work when full). A capture showing the same frame and window copies the words instead.
- `PastScreenReading` (Worklapse.Video): reads the captures of a time range that have no words from their stored frames
  (AV1, images, imported TimeSnapper pictures), once per distinct frame and window, on `PastReadingThreads` lowest-priority
  threads (default 4; each its own decoder and OCR engine). A screen with no words is stored as an empty row, so it counts
  as read; a frame that can't be decoded, or a reader failure, leaves the capture for another run. First the segments holding a capture training learns
  from (`TrainingSet.Assignments` on the labelled days; a video segment whole, a picture is its own segment), then the
  rest; oldest first, each segment's frames in order. Reading a video's frames backward (the first version went newest
  first) restarted the decoder at the key frame every few frames: 412 ms a capture on Oct 19 against 128 ms in order on
  one thread, 19 ms on 8. Imported TimeSnapper pictures: ~110 ms on one thread, ~21 ms on 8 (OCR is ~90% of it). On the
  developer's history (2026-10-20): 404k captures unread, 32k of them training data.
- `BackgroundScreenReading` (Worklapse.Video), owned by the app: runs Read Past Days on its own thread until done or
  stopped, whatever windows are open. `PastReadingRunning` (settings) makes it go on at the next start, quietly;
  `PastReadingReadUpTo` records what a finished run covered. After that, every 5 minutes, one thread catches up the
  captures since then (older than 2 minutes) that the recorder's queue dropped; each gets one try (the mark moves on).
  Turning reading off stops it; another data folder starts the run again there. Changing threads starts the workers again
  (~1 s), counts carried over. When a run's threads have ended (done, stopped, failed) the app collects (finalizers in
  between: the OCR engines are COM objects) — about 550 MB back to ~50 MB after 8 threads.
- Progress window (`PastReadingWindow`): time with a project ✓/▸/·, everything else, a bar, "N of M · about X" (speed over
  the last 2 minutes, shown after 20 s), threads changeable while running (applied 1 s after the last click), Stop or
  Read Past Days, Close (reading goes on). Opened from Settings' Read Past Days, which reads "Show Progress" while it runs.
- Settings: `SuggestProjects`, `ReadScreenText` (both on), `GlanceMinutes` (2), `SplitMinutes` (30).
- Measured while recording (Active application mode, 10 s interval, real screen, alternating runs of 3 minutes): CPU
  25.8% / 27.3% of one core with reading against 27.1% / 29.5% without (within the noise; capture and AV1 encoding are
  most of it), private memory about +15–30 MB (46–64 MB against 32–33 MB average). Every active capture got words.
- Scores with every imported labelled day read (the scratch OCR, before the pipeline run): guess 87% and filled 84% over
  all days (81% and 77% without words). Read again through the app's own pipeline (`PastScreenReading` with
  `WindowsScreenTextReader`, grayscale crops of the window): June 17 94% guess / 93% filled, as with the scratch OCR, and
  87% / 85% over all days. Reading the 34 labelled days took ~70 minutes of OCR (~23,000 captures).
- Evaluation: `WORKLAPSE_EVAL_OCR=db` scores with the words stored in the database copy.
- With every capture of the 34 labelled days read through the pipeline (the October AV1 days took 4–16 minutes each):
  86% guess / 84% filled over all days, 95% / 95% on June 17. October 15 dropped (78% → 70% guess) where the others
  rose: worth a look.

**Phase 3 built 2026-10-20** (suggestions in Day review, and the Overview count):
- `SuggestionStore` and `SuggestionEngine` (Core), as designed. Also `SuggestionState.Chosen`: an open suggestion whose
  project the developer changed. It's kept when the day is worked out again (otherwise any edit would undo the choice),
  and stands for its time whatever project is computed there.
- Block building, settled on June 17's real interleaving of two projects:
  - A project's stretches are joined while the time away stays within the split limit, the other projects' work in each
    stretch away within 10 minutes (`SuggestionLimits.Switch`), and the block is still mostly its own project. Without the
    last two, whichever project started first swallowed the other's work as switches.
  - One part per stretch away without a project (split only at time that has one): a switch when mostly another
    project's work, else a break. Parts under a minute aren't asked about (they go with the block).
  - Evidence words shorter than 4 letters aren't shown.
- Day review: the five tabs, the Day/Selection pair inside Segments and Applications, the selection strip at the bottom, the
  day note on Time Log, the "Current frame" header, the Suggestions tab (project changeable, Accept/Reject, Count/Keep,
  Accept All, what it adds, the words it rests on, a count on the tab), suggestions drawn on the lane (outlined; undecided
  breaks dashed with "?"; switches split out in their project's colour), and the timeline's right-click on a suggestion
  (Accept, Reject, and Count/Keep for the part clicked). Suggestions are worked out in the background whenever the day's
  projects change; the stored ones show at once. The selection's activity bar and per-project breakdown went (the status
  bar shows the selection's totals).
- Overview: week mode works out the week's suggestions in the background and shows "N suggestions" under each day; month
  mode shows the stored counts beside the day numbers (working out 35 days on every visit would be slow).
- Checked in headless screenshots on a copy of June 17 with its ranges removed: three suggestions matching the developer's
  frame labels (12:01–12:17 Frankensystem with the DBeaver minutes as a switch to Presayo; 2:36–4:11 Presayo with the
  Facebook breaks); accepting the Presayo block added exactly the 0:47 it said, and its switch went to Frankensystem.

**Phase 4 built 2026-10-20** (Settings):
- A Suggestions tab: suggest projects on or off, what it learns from ("Time you set by hand: 164 blocks over 18 days"), text
  on the screen on or off, Read Past Days (reads the screens of everything recorded before, what training learns from first,
  in the background with its own progress window; it goes on after the dialog closes and after a restart; only where the
  platform has a reader), and the glance and split limits. Turning reading off here stops it but keeps the words read so far; turning
  it off for an app, site or project deletes them.
- Applications: Read screen and Learn columns (sortable, greyed while the app is excluded), saved on Apply.
- Projects: a Suggestions row in a project's details, Suggest it and Read the screen during its time, saved on Apply.

**Review and fixes 2026-10-20** (after the developer's first use on real data):
- A suggestion is drawn in pieces (the stretches between its breaks and switches, and those), so accepting it from one
  piece looked like accepting every Presayo bar around it (June 18). Now a thin bar along the lane's bottom joins a
  suggestion's pieces, and the right-click names what it takes: *Accept Whole Suggestion: Presayo, 11:31 AM – 1:02 PM*
  and *Accept This Piece Only* (the piece clicked, as the project it's drawn in; the rest stays open). Also *Change
  Suggestion to* (its project, as on the Suggestions tab).
- Working a day out again kept no ids (every open suggestion was deleted and inserted), so a click made just after a
  window activation could find nothing and do nothing. An unchanged suggestion now keeps its id; a click on one that
  changed meanwhile shows the new one.
- Decisions on breaks and switches are matched by overlap, not exact ends (a capture arriving moved them).
- A decided block hides a new one when they overlap by half of the *new* block (was: of the shorter, so a small rejected
  block hid a large one around it); a chosen block still by the shorter.
- A day's suggestions are those starting in it (neighbouring days' showed and were accepted after a day-start change).
- Accept and Accept All read the day's captures as stored now (on today, the ones shown can be older than the suggestion).
- A switch whose project was deleted is drawn as a break, as Accept treats it.
- Screen words: the permission check and the write are one transaction (reading turned off in between left words);
  Read Past Days logs a reader failure once and goes on instead of failing.
- "No suggestions for this day" no longer shows beside "Suggestions are off"; "Working out suggestions…" no longer sticks
  when they're turned off mid-run.

**After the review, 2026-10-20** (the developer's answers):
- *Accept This Piece as ▸* (any piece, a break too) on the timeline's right-click; *Accept as ▸* when the suggestion is one
  piece.
- A certainty limit, `MinimumCertainty` (51%, Settings → Suggestions → "Offer when"): a block less sure than that isn't
  offered. A block that guesses no time (only breaks to decide around linked time) counts as sure. (The figures here are
  the classifier's own certainty; it's calibrated since 2026-11-29, with the same 51%: see *Certainty*.) Evidence from the
  evaluation's new table (offered blocks by certainty, all labelled days with words): under 51%, 3 blocks adding 5 minutes,
  almost all wrong; 60–70% right 100% (1 min), 70–80% 94%, 80–90% 74%, 90%+ 86%.
- Once the developer picks a suggestion's project, its evidence words are hidden and it's no longer shown as unsure.
- One `SuggestionEngine` for the app (made by `App`, shared by Day review and the Overview), taking one call at a time.
  It remembers what each day was worked out from (the classifier's stamp, the day's captures and words, the settings) and
  reads the stored suggestions instead when nothing changed.
- The Overview, week and month alike, shows the stored counts at once, then works out again (newest first, in the
  background) each day with time without a project or open suggestions, updating each count as it's done. On a copy of
  the developer's data, October (1–20, only 13–20 worked out before) took 13 s the first time.
- Settings text: the Applications hint is back to what it was (the Read screen and Learn notes moved to their column
  tips); "Accepted suggestions teach it too"; "some CPU while recording" (was "after"); shorter hints elsewhere.

**Project dates, 2026-10-20** (schema 14, `projects.starts_on` / `ends_on`, both optional and inclusive): a project is
never suggested on a day outside its dates. On such a day the classifier leaves it out and the projects running share its
probability, so the next likeliest wins rather than the time going unsuggested. Set under a project's Suggestions row
in Settings → Projects (first day, last day; blank: no limit). Changing the dates works the affected days out again.

**New suggestions wait after an edit, 2026-10-20**: accepting retrains (the accepted time is a range set by hand) and
works the day out again, which replaced the list a while after the click, mid-way through it. Now, after an edit in Day
review (an accept, a range set by hand), suggestions worked out again that change the blocks wait behind *Suggestions
changed · Refresh* above the list; the lane keeps drawing the ones listed. Only certainty or evidence changing is shown at
once, as is anything when no suggestion is open. Window activation reloads the day, so the wait also holds through
reloads of the same day; opening another day, or Refresh, ends it. What waits isn't stored
(`SuggestionEngine.WorkOutAsync`, then `Store` on Refresh), so rejecting, Count/Keep and changing a project meanwhile act
on the suggestions shown, and Refresh keeps those decisions as working a day out again always does. Rejecting and
changing a project don't work the day out again: the classifier learns only from time with a project.

**Stretches and breaks, 2026-10-22/23** (Round 8; schema 15). On interleaved days a block reached across another project's
time (a Presayo block 12:42–1:07 around six minutes the Frankensystem title rule had, joined by a two-minute Presayo guess),
and its outline and reach read as if it took that time. The developer chose per-frame guesses (Round 8 B) plus certainty (C):
- `SuggestionBuilder.ForDay` returns `DaySuggestions`: stretches (`Suggestion`, with `LeastSure`, the capture it was least
  sure of) and breaks (`SuggestedBreak`, with the project before and after). A stretch adds at least a minute and is at
  least `MinimumCertainty` sure. A guess not offered (too short, too unsure) counts as time away for the breaks around it;
  time set to none by hand ends a break.
- Schema 15: open blocks deleted (worked out again), `suggestion_parts` dropped, `suggestions.least_sure_ms`, and
  `suggestion_breaks` (before/after project, `counted_to`, state open / counted / left out). Decided blocks from before stay,
  so a rejected one still hides a stretch overlapping half of it.
- Suggestions tab: one row per project with open stretches (count, time, Accept / Reject all of them), its stretches below
  (project list: choosing another accepts the stretch as it; time, what it adds, certainty, ✓ / ✕), then Breaks (Count, or Count ▾ toward either project between
  two; ✕ leaves it out). Footer: Accept Sure and Accept All. The tab's count, and the Overview's, count stretches and breaks.
- Tool bar: *Unsure ◂ n of m ▸* steps through the open unsure stretches: selects the stretch, puts the playhead on its least
  sure capture, and shows its words on the Suggestions tab.
- Clicking a stretch's row (not its project or buttons) checks it the same way, sure or not; stepping goes on from there
  (2026-10-23, the developer: two clicks in the same place instead of scrubbing the timeline).
- A stretch or break whose time all has a project now (set by hand since, to any project) leaves the list, the counts
  and the timeline's menu at once, without waiting for the day to be worked out again; one set in part shows what's left.
- Unsure is now below 95% (was 70%; 75% since 2026-11-29, calibrated: see *Certainty*). Naive Bayes is overconfident; offered stretches by certainty, all labelled days with
  words: 99–100% 570 stretches 82% right, 95–99% 108 83%, 90–95% 67 64%, 80–90% 64 70%, 70–80% 19 67%. Below 95% about a
  fifth of the stretches, wrong a third of the time against under a fifth above it. Scores unchanged (guess 87%, filled 85%).
- On a copy of 22 October: 38 stretches, 19 breaks; the Presayo stretch is 12:42–12:54 and the YouTube break after it sits
  between Presayo and Frankensystem.

**Phase 5 built 2026-11-29** (reading screens on Linux; the review's finding 7):
- `TesseractReader` (Worklapse.Video): Tesseract 5.5.3 with Leptonica 1.87.0, linked statically into worklapse_native
  (`native/src/ocr.c`; two overlay vcpkg ports trim them: no image file formats, libcurl, libarchive, legacy engine,
  viewer or training tools), and `tessdata_fast`'s English data (4.1.0, 4 MB) beside the executable in `tessdata/`, fetched
  once by the build and checked by its SHA-256. Settings, chosen on 200 random captures with Windows OCR words (8 days,
  half recorded on Windows, half on KDE), counting words as `ScreenWords` keeps them, against Windows' words:

  | | precision | recall | CPU per window |
  |---|---|---|---|
  | page mode 3 (columns), as is, words 60%+ sure | 92% | 79% | 1.4 s* |
  | page mode 11 (sparse text), as is, 60%+ | 92% | 82% | 1.4 s* |
  | **page mode 11, 150%, 60%+ (chosen)** | **92%** | **85%** | 1.75 s* |
  | page mode 11, 200%, 60%+ | 92% | 86% | 1.9 s* |
  | page mode 11, 150%, all words | 87% | 87% | |
  | `tessdata_best` (15 MB), page mode 3, as is, 60%+ | 92% | 78% | 2.6x fast's |
  | Leptonica's adaptive Otsu or Sauvola instead of Otsu | 90–91% | 74–84% | |

  \* With 16 readers on the machine at once; alone, ~0.9 s at 150%. "Precision" counts words Windows missed as wrong,
  so it understates. Without trying inverted text (`tessedit_do_invert=0`) recall fell to 40%: dark themes need it.
  At 60% the word count is about Windows' (142 against 153 a capture on the days below), so the classifier sees
  comparable input. Both give lower-case words split the same way (`ScreenWords.Of`), so the database holds the same
  kind of words from either OS. Of the words only one side has, about a third are one-letter misreadings of the other's.
- Read again through `PastScreenReading` (the app's own pipeline: frames decoded, window cropped from the luma plane):
  35,516 captures of October 21–29 (Windows, labelled) and November 5–10 (KDE), compared with the Windows OCR words
  stored for them: precision 90.6%, recall 84.3% (Windows days 87–93% / 82–88%, KDE days 89–93% / 70–85% (November 10 only partly read)); words per
  capture 142 against 153; mean per-capture overlap (Jaccard) 0.76.
- Leave-one-day-out (`SuggestionEvaluation`) on a copy of the data, with the words of October 21–29 (3,588 labelled
  minutes) removed, read with Tesseract, or Windows' as stored (the other days keep Windows' words):

  | | October 21–29, guess / filled | All 53 labelled days |
  |---|---|---|
  | No screen words on those days | 96.5% / 94.6% | 91.0% / 88.3% |
  | **Tesseract's words** | **97.5% / 96.3%** | **91.8% / 89.4%** |
  | Windows OCR's words | 97.7% / 96.9% | 91.8% / 89.4% |

  October 29 89/76% → 97/96% (Windows 98/97%), October 22 92/89% → 94/92% (96/95%). June 17 was not read again (its
  pictures are TimeSnapper's, on the Windows drive).
- **In processes of their own** (`ScreenReaderProcesses`): Worklapse started with `--read-screens`, sent pictures over
  its standard input (`ScreenReaderProtocol`), at below-normal priority like the encoder; one per reading thread, each
  told to exit after 5 s without a picture. At a 10 s interval the recorder's queue starts one per changed capture
  (~70 ms of start-up and loading); Read Past Days keeps one per thread busy. Measured in a nested KWin session,
  recording an xterm full of changing code (a worst case: ~150–200 words a capture) for 10 minutes:

  | | host RSS (PSS) | reading process RSS | CPU per capture | words |
  |---|---|---|---|---|
  | reading off, 1920×1080 | 52–53 MB (46–47) | – | – | – |
  | child, 1920×1080 | 61–84 MB (50–73), mostly 63–69 | 54–63 MB, while it lives | 0.97 s | every capture |
  | in the host, 1920×1080 | 121–149 MB (115–143) | – | 1.04 s | every capture |
  | child, 3440×1440 | 78–136 MB (67–125), mostly 80–96 | 63–132 MB | 1.41 s | 60 of 61 |
  | in the host, 3440×1440 | 143–203 MB (137–197) | – | 1.46 s | every capture |

  In the host Tesseract kept 70–100 MB more; in a child the host keeps only the cropped windows waiting for a
  collection (2 MB at 1080p, 5 MB at 1440p each, as on Windows). Reading took 10–14% of one core in this worst case
  (Windows OCR: under 1%), well inside the interval: nothing was dropped.
- Read Past Days, catching up and the Settings button work on Linux unchanged (the host offers them whenever the
  platform has a reader); no Windows-only gating remained in the UI.

**Short stretches offered, 2026-12-06**: the developer saw short on-task segments with no project and no suggestion. Over
the last ten days 130 of 167 such bits were stretches adding under a minute, dropped by `MinimumAdds` (51 touched the same
project's time; the rest were isolated or next to another project); 28 were guessed as no project, 6 were below *Offer
when*. The developer chose to offer every stretch however short (rather than only those touching the project's time):
`MinimumAdds` is gone, and a guess too short to offer no longer counts as time away for the breaks around it.

## Risks and unknowns

- Hand labels are noisy (billing blocks, inconsistent short switches); scores are a guide, not a guarantee.
- OCR cost was measured on window-sized TimeSnapper JPEGs; very large windows (3440×1440) cost more, still to measure.
- Tesseract reads about 85 of every 100 words Windows' OCR reads off the same screens, terminals and code included,
  and costs far more CPU (see *Phase 5*).
- A project with no history and no links or rules has nothing to learn from; it gets suggestions only after some time is set to it.
