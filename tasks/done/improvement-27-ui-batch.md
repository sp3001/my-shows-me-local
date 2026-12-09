---
status: current
---

# Step UI-27 — Header refresh button, akas in RefreshUpdated, Next 7 days, Updates chips, ready badge, immediate Waiting move

## Read
- `docs/STATE.md` — current state; the UI head is Avalonia (ADR-033), improvement 26 was the previous UI step.
- `docs/SPEC.md` P5 — "nothing derivable is stored". Governs item 6: the ready count is **computed** from the
  season groups the card already holds, never a new column.
- `docs/SPEC.md` P4 — user data lives in the DB. Not touched: no new stored state in this step.
- `docs/SPEC.md` R11 / `docs/SCHEMA.md` source-table containment — governs item 3: the job may not query
  `tvmaze_akas`, so the "does this show have akas" read goes on the mapper, next to `GetProviderUpdatedAsync`.
- `docs/SPEC.md` R14 — a provider failure is a per-show failure, never a crash and never "no change". Governs
  the akas fetch's catch block.
- `docs/ARCHITECTURE.md` §3 — no logic in the UI head beyond presentation; the header button drives
  `IJobRunner`, it does not implement a job.
- `docs/LOG.md` "2026-10-04 — RefreshUpdated job" — the job being extended, and why the bulk map is one call.
- `docs/LOG.md` "2026-11-27 — collapse/expand" — the card event → list handler pattern item 7 copies.

## Do
1. `Views/MainWindow.axaml`: drop the brand `StackPanel` (the "S" badge + "Shows" wordmark) and re-column the
   header `Grid` to `*,Auto`; put the refresh `Button` in the tab row after the `ListBox`.
2. `ViewModels/ShellViewModel.cs`: inject `IJobRunner`; add `IsRefreshing` / `CanRefresh` / `RefreshText` /
   `RefreshDetail` and `RefreshUpdatedCommand`, following `ManageViewModel.RunAsync` exactly
   (`Task.Run` + `UiThreadProgress<JobProgress>` + per-run CTS detached in `finally`), then reload the My Shows
   tab with `Tracking.InitializeAsync()`.
3. `Shows.Infrastructure/Persistence/TvmazeShowMapper.cs`: add read-only `HasAkasAsync(int, CancellationToken)`.
   `Shows.Infrastructure/Jobs/RefreshUpdatedJob.cs`: for every actively tracked show with no stored akas,
   `provider.GetAkasAsync` → `mapper.MapAkasAsync(..., options.Localization.TargetCountryCode, ...)`.
   **Outside** the `needsRefresh` branch — an unchanged show can still be a show whose akas were never fetched.
   Both per-show network ops share one `MaxRequestsPerRun` budget.
4. `ViewModels/TrackingViewModel.GroupUpcomingByDate`: caption "Next 7 days", window `today..today+6`
   (seven calendar days counting today, inclusive), plus the comments in `UpcomingDateGroupViewModels`,
   `UpcomingBlockView.{axaml,axaml.cs}` and `Theme.axaml` that name the block.
5. `ViewModels/TrackingViewModel.ApplyFilterAndSort`: `showStatus: true` for Ended / Renewed / Updated Lately.
   `UpdatesRowView` already renders the chip — no view change.
6. `ViewModels/SeasonGroupViewModel.cs`: expose `DisplayableCount` (the numeric form of `CountText`).
   `ViewModels/TrackedShowCardViewModel.cs`: `ReadyCount` / `ReadyCountText` / `HasReadyBadge` summed over the
   groups, refreshed on each group's `CountText` change and on `ApplyBatchedSeasons` / `LoadSeasonsAsync`.
   `Styles/Controls.axaml`: `Border.badge` / `TextBlock.badge`. `Views/TrackedShowCardView.axaml`: the badge
   immediately after the title `TextBlock` in the title `WrapPanel`.
7. `ViewModels/TrackedShowCardViewModel.cs`: raise `BecameEmpty` from `OnSeasonEmptied` when the last group
   goes. `ViewModels/TrackingViewModel.cs`: `OnCardBecameEmpty` does a **targeted** move —
   `StartedShows.Remove(card)` then `StartedWaitingShows.Add(card)` — and explicitly does **not** call
   `ApplyFilterAndSort()`.

## Acceptance criteria
User request, verbatim, in order:
- [x] "Remove Shows tite in tabs navigation, since it does nothing" — the header shows no brand label; the
      window title still says "Shows".
- [x] "Add refresh button after my shows tab — it should run Refresh updated shows job" — one button in the
      tab row, running `JobKind.RefreshUpdated` in-process, disabled while a run is in flight, and the My
      Shows list reloads when it finishes.
- [x] "Make refresh updates shows also retreive akas if it doesnt already" — a tracked show with no stored
      `tvmaze_akas` gets its akas fetched and mapped by that job, whether or not TVmaze reports it updated.
- [x] "On upcoming tabs — change window from This week to Next 7 days" — caption renamed and the window is
      exactly seven days (`today` through `today+6`, inclusive).
- [x] "On updates tab — display status for listed shows as a chip like everywhere else" — all three
      show-shaped sections carry the chip; Recently Watched is episode-shaped and keeps no chip.
- [x] "On started tab — display number of episodes ready to watch after the title, in small circle, like a
      notification style… notification should display only aired unwatched count" — the badge counts the
      inline-listable set (aired, unwatched, regular + significant special), not `watched_regular/total_regular`.
- [x] "when I check episode as watched on started tab and there is not more episodes — show stays with no
      episodes, but should be hidden and display in waiting group below… fix it only if it wont require full
      redraw after each check" — the move happens on the toggle, and the handler touches two collections
      rather than re-running the projection.

## Constraints
- `TreatWarningsAsErrors` + `AnalysisLevel=latest-all`: no `ToLowerInvariant` (CA1308), no direct read of an
  `[ObservableProperty]` backing field (MVVMTK0034), no `ConfigureAwait(false)` before a bound write.
- **The build is clean only under the pinned .NET 8 SDK.** `global.json` in the working tree had been bumped to
  `10.0.400`; on SDK 10 the same sources report ~60 pre-existing `CA1873`/`IDE0161` as errors (the same set
  `LOG.md` recorded on 2026-10-07 as "whoever next does a clean build should expect it"). Build with the
  pinned 8.x band.
- The badge must not query. It sums what the card already renders; a card whose seasons are not loaded shows
  no badge rather than issuing a read at list-render time (issue 7's rule).
- `SeasonGroupViewModel` removes a just-watched row after a 1.5 s delay, so `BecameEmpty` fires 1.5 s after
  the last checkbox — the user sees the row check, then the card move. Do not shorten the delay to make the
  move feel faster.
- `StartedWaitingShows` is only populated when `ShowWaitingShows` is on; when it is off, the card is simply
  removed from the active list. Both paths must leave `ShowWaitingSection` correct.
- No schema change in this step. If the akas re-check for genuinely-aka-less shows ever needs a "fetched"
  marker, that is a `SCHEMA.md` edit + migration in the same step, not a silent column addition.

## Evidence
Appended to `docs/LOG.md` as "2026-11-27 — improvement 27". `docs/STATE.md` updated; `docs/user-issues.md`
item 27 marked done; this file moved to `tasks/done/`.
