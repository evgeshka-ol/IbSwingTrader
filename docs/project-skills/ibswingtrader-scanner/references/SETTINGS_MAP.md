# Settings Map

Main settings file:

- `IbSwingTrader/agentsettings.json`

## Indicator model

Since 2026-10-17, shared Bollinger is EMA20 center +/-2 population sigma20,
with an initial SMA20 seed. This is a code-level model change, not a setting
that reinterprets saved CSVs. New rows carry BollingerModel. See
[Bollinger EMA and recovery](BOLLINGER_EMA_AND_RECOVERY.md) for formula,
metadata, fresh H4 momentum and watch-ledger migration.

## High-impact scanner settings

### Gentle weekly-mid support (2026-10-29)

WeeklyMidSlope.MaximumDeclinePctPerWeek=1.5 and
ReversalGentleWeeklySupport.MinimumRoomPct=2 are code-level publication rules,
not a global redefinition of Up/Down/Flat or new probability coefficients.
The active-D1 and anticipatory-Stalled paths use full-precision weekly tails,
native D1 MACD, fresh H4 availability and the existing direct ScanPrice entry.
The anticipatory branch additionally needs2% room to D1 mid and no fresh break
of the last completed D1 low. See [exact rules](WEEKLY_MID_SLOPE.md).
The study's proxy1.5% target/3% stop are not live-plan settings.

### TWS universe price and volume filters

Since 2026-10-21, TwsStockUniverseProvider sends no `priceBelow` filter for
any live scan code. The former hardcoded $300 ceiling excluded expensive
tickers such as DELL before local pattern recognition. The lower `priceAbove`
filter remains $5 and `avgVolumeAbove` remains 1,000,000. RowsPerScan and
the TWS preset ranking still limit coverage; removing the ceiling does not
guarantee that any particular ticker is returned.

These request filters live in TwsStockUniverseProvider.cs. The legacy
`Market.MaxPrice` field is not consumed by this scanner provider or another
active price ceiling; it must not be interpreted as the live scan limit.

### `GetCandidates.PreFilter`

Use for universe hygiene and garbage filtering.

Important examples:

- recent daily price floor
- low-price / penny rejection

Be careful: these filters can improve safety but also reduce recall.

### `GetCandidates.WishListFilter`

Legacy scoring/filter settings; they do not gate enrollment in the persistent
loser watch universe restored on 2026-10-10. A fallen name must not already
be ready to trade in order to be watched.

### `GetCandidates.TradePlan`: ReversalHook publication entry

Admitted ReversalHook execution since2026-10-28 always uses the fresh ScanPrice.
Legacy TradePlan DeepPullback/SeriesEntryProfile entry discounts and recovery
discount caps cannot move its final publication entry. Since2026-10-30 its exit is the nearer of the completed native Daily EMA20
and+10% from entry, rounded down to cents. Generic5%/8% floors and momentum
buffering cannot override it. Existing risk parameters still build the stop. See
[direct reversal entry](REVERSAL_SCAN_PRICE_ENTRY.md).

Publication has a final freshness gate (M5 age<=5min; checked Reversal IB live
age<=Finder.ReversalLiveQuoteMaxAgeSeconds) after one bounded stale-plan retry.
BellUp historical ScanPrice fallback is removed; absent/expired trade references
become zero-plan Other. Volume>0 is required for an M5 execution reference.
These are correctness rules, with no new tuning setting.

### `GetCandidates.ReversalWatchList`

The wishlist is exclusively an active watch for ReversalHook after a meaningful
Daily-mid drop, not a general continuation/BellUp universe. The lifecycle was
changed at the user's request on 2026-10-17. Exact behavior and migration are in
[Reversal watch lifecycle](REVERSAL_WATCH_LIFECYCLE.md).

- `Enabled=true`: load/save Paths.WishListFile (Data/Tickers/wishlist.csv) and
  the adjacent wishlist.lifecycle.json ledger. Disabled leaves both intact.
- `MinimumBelowDailyMidPct=5`: enroll or renew from a configured loser code
  only if fresh current M5 price <= 0.95 * last completed native D1 Bollinger
  mid. Exactly 5% qualifies. Values must be >0 and <100. This is the user's
  universe rule, not an empirically calibrated admission or ranking threshold.
- `ScanCodes=["TOP_OPEN_PERC_LOSE", "TOP_PERC_LOSE"]`: only current sightings
  in these codes can enroll/renew. Watch-only processing never renews the
  loser date. A shallow crossing, above-mid price or unavailable fresh price
  does not enroll or renew.
- `RetentionCalendarDays=30`: expire at scan start when the latest qualifying
  loser sighting is at least this many calendar dates old. Nonpositive disables
  expiry. Recognition ends the cycle independently of this maximum age.
- `UseWishListFirst=true`: prepare watched names before live scanner names.
- `MaxWishListItems=0`: process all active watches. Positive values rotate by
  oldest attempted evaluation and retain overflow. Newly observed recent hooks
  get a one-run publication attempt in addition to that watch budget.

A completed D1/H4 ReversalHook seed consumes its drop cycle even if readiness,
price freshness or higher-scale support prevents a playable trade. Retired
rows leave the active CSV. The separate ledger retains hook/cycle timestamps,
rearm state and inspected history cursors, so inactive names make no direct
broker requests merely to remember them. A new cycle requires a NEW excursion
into the >=5%-below-mid zone after an observed exit from that zone, a current
loser-code sighting and fresh M5 price. A repeated loser while still in the
same consumed deep-drop zone cannot immediately re-enroll.

Cache-only preflight recognizes historical seeds with the same shared
classifier before requesting watched history. Indicator calculation uses the
existing feature engine primitives in a single native-timeframe pass. Only
completed bars establish a seed; partial bars, a guessed rebound, Win/Loss
or later extrema do not. Recognition does not bypass publication checks.
Current live scanner sources retain the normal BellUp-first pipeline;
watch-only contexts cannot publish BellUp and are omitted when a live context
already exists for the same ticker.

Enrollment and legacy validation still require at least 20 native completed
D1 bars with the latest date matching the local trading schedule (16:00 D1
completion), and a bounded ten-minute fresh M5 request accepting current or
immediately preceding bucket. No historical close, provisional D1, H4 mid,
stale cached quote or live-quote fallback replaces this enrollment price.
Price, source/time, Daily mid/date, threshold and qualification are logged.
Existing validated active cycles may recover toward/above mid while awaiting
a hook; current depth is an enrollment/renewal rule, not a hook admission gate.

First-run migration drops legacy non-loser rows, consumes already-observed
hook cycles from cached history and revalidates remaining legacy watches
against fresh M5 and the new depth. Missing fresh data retains a pending row
but skips watch-only candidate processing until it can be validated. Existing
LastDropSeenAt is not renewed merely by validation. Files change only when
the user runs the updated application. See the lifecycle reference for
persistence boundaries and user-run checks.

### `GetCandidates.Finder.ReversalSupplementalDiagnostics`

Default `true`. Save exact provisional OHLC/Bollinger/MACD/RSI and gradual
recovery diagnostics in `PatternVerdictReason` and the Reversal episode log.
Reuses the bounded M5 bridge; adds no separate M5 request. Closed points reuse
the run feature cache; only the new provisional point needs calculation.
These values do not influence admission, ranking or Win probability.

Since 2026-10-16 it also emits closed H4/D1 `ReversalLowerBandBody`
observations: exact lower-versus-body position, four recent candle records,
and body/range ratios against up to five preceding bars. These distinguish
the user's abrupt-drop/pause hypothesis from gradual drift for later research.
They neither confirm another ReversalHook seed nor require Lower above body
for admission. No new request is made. See SERIES_PLAYBOOK.md.

### `GetCandidates.Finder.ReversalLiveQuoteFallback`

Default `true`. Only when recognized ReversalHook publication lacks fresh M5,
request streaming IB top-of-book + RTVolume, then cancel the subscription.
No regulatory snapshot is requested. This does not configure or purchase
market-data subscriptions; live entitlement is still required.

- `ReversalLiveQuoteTimeoutSeconds=8`: bounded request wait, clamped to 1–30.
- `ReversalLiveQuoteMaxAgeSeconds=60`: maximum quote receipt age or exchange
  trade age, checked again after constructing the publication plan.
- `ReversalLiveQuoteMaxSpreadPct=2.0`: `(ask-bid)/bid*100` limit for a current
  positive book; ask is the buy reference. Crossed/wide books reject even if
  a recent trade is present. Without a valid book, use an atomic RTVolume
  price/timestamp pair; no previous-day close or untimestamped Last fallback.

Only confirmed live marketDataType=1 is eligible. Source is
`IBLiveAskObserved` (receipt time, not exchange quote time) or
`IBLiveLastTrade` (exchange trade time). Existing trade reference provenance
fields and `PriceSource` retain it; publication status is
`ReversalLiveQuoteFallback`. No M5 body projection or fabricated bar timestamp
is attached. Failure still produces Other with explicit rejection and IB
reason logs. Default adds at most eight seconds per fallback attempt;
successful bid/ask can complete earlier.

See `docs/implementation/implementation-2026-10-10-reversal-live-quote-fallback.md`.

### `GetCandidates.CandidateFilter`

Controls legacy candidate filtering; watch enrollment itself does not imply
candidate admission. Current pattern/readiness checks apply to both sources.

Useful when too many names are seen but not promoted.

### `GetCandidates.Finder`

Performance guards since 2026-10-09:

- `ReversalM5BridgeMaxCalendarDays=7`: if the end of the last completed H4
  is older than this calendar window, skip the M5 bridge and keep the setup
  non-playable with a stale-history reason. Never fill months of H4 gaps via M5.
- `HistoricalMaxConsecutiveEmptyChunks=3`: scanner range loading aborts after
  this many consecutive empty chunks in expected trading periods, counting
  after existing request retries. Off-session empty periods do not count;
  a nonempty chunk resets the streak. Empty responses include possible
  timeouts; the provider does not expose a distinct timeout result here.
  A nonpositive value disables this guard; other service callers retain
  their previous behavior unless they explicitly pass a positive limit.
- Prepared history/signal snapshots are reused by ticker within the current
  run until the next possible H4 completion boundary. Preset-specific scoring
  and filtering still run. Feature prefixes/recent series are memoized by
  input list; mutation during publication refresh invalidates their cache.
  M5 bridge results are reused only within the same five-minute bucket.
  Failed H4 preparations and failed M5 bridges are not retried for every
  preset in the same run. All run caches reset at the next FindAsync.
- Since2026-11-17 `HistoricalCache.BuildPatternSnapshot` reuses each H4-prefix
  FeatureSet across its21 Daily/Weekly/H4 output series within that one snapshot.
  The cache is local to the call; it does not survive a changed history or a
  subsequent save. Sampling, nullable Weekly filtering, EMA prefixes and rounding
  are unchanged. This removes repeated calculations, not price freshness checks
  or broker requests. See the [dated diagnosis](../../../investigations/2026-11/investigation-2026-11-17-bellup-ranking-and-empty-scan.md)
  and user-run HistoricalSnapshotChecks for output parity and timing validation.
  On2026-11-18 the user supplied a passing16-check run: all21 series matched,
  including changed/short/empty histories. Initial full-prefix snapshot timings
  improved about7.8–9.9x. The first user-run follow-up scan on November18 took
  1:04:25 versus November17's2:21:21, with155 versus159 unique tickers and
  more HistLoads. This is an observational result across different days/cache
  states, not an isolated causal benchmark; see the
  [follow-up](../../../investigations/2026-11/investigation-2026-11-18-snapshot-speed-followup.md).

Logs contain `In-run reuse summary`, `Historical empty-chunk streak`, and
explicit stale/failed bridge reasons. Final fresh publication pricing remains
an independent broker request. See the dated 2026-10-09 performance record.

Further gap-check optimization (2026-10-09): HistoricalDataService rejects
intervals below the existing tolerance/missing-bar thresholds before calling
the asynchronous schedule analyzer. Reportable-gap criteria are unchanged.
MarketGapAnalyzer memoizes observed slot patterns using exact reference time,
symbol, timeframe, timezone and extended-hours mode. The source historical
file version (write timestamp + size) invalidates results after saves/updates.
Version is checked before and after calculation; unsupported version tracking
disables memoization. Cache is bounded to 4096 entries. No daily rounding of
reference time or additional future candles enters the observed-pattern window.

- **Current output categories (since 2026-09-23):** `BellUp`, `ReversalHook`,
  and `Other`. The migration is recorded in commit `d4a4f1d`.
  - BellUp and ReversalHook are the playable pattern groups. `Other` retains
    unconfirmed or confirmed-but-not-ready diagnostics, with a rejection
    reason and no active trade plan. `CandidateGroups.IsOther` also recognizes
    legacy `DiagnosticRejected` sources.
  - Pattern classification is independent of the former Daily-mid
    `Runaway`/`Reversal` split. BellUp is checked first; a BellUp that fails
    readiness remains `Other` and is not relabeled ReversalHook.
  - Current console and CSV output use the new group names. Historical CSV
    rows may still contain `Runaway`/`Reversal`; join candidate and evaluation
    records by ticker and scan timestamp, and prefer their saved
    `CandidateGroup`, `CandidateSource`, and `PatternVerdictReason` over
    inferring the pattern from legacy family fields.
  - Playable rows use `CandidateSource=BellUp` or `ReversalHook`; rejected
    rows use `Other` (older rows can retain `DiagnosticRejected`). The writer
    places the categories in separate console/CSV sections.
  - Rejected setups are retained regardless of `EmitAllSeenCandidates`. The
    setting still affects scan-context breadth and deduplication.

- `EmitAllSeenCandidates`: **deliberately `true`, not a bug.** The current
  behavior retains rejected candidates under `Other`, separately from the
  playable `BellUp` and `ReversalHook` sections. The setting still affects
  scan-context breadth and deduplication; it is not a switch for hiding all
  rejected diagnostics.
  - Origin: earlier rounds of tightening the admission filter kept collapsing
    the visible list to empty or 1-2 tickers, while the broker and outside
    sites (e.g. Yahoo Finance) kept showing real high-amplitude movers on the
    same days — a sign the filter was cutting recall, not just noise. The user
    made this deliberate: return every ticker, ranked best-to-worst by the
    scanner's own quality opinion, rather than let a filter silently hide
    winners.
  - **Do not treat "rank #1 is sometimes a rejected candidate" as something to
    fix by adding a filter here.** The condition for turning this back to
    `false` (i.e. letting the admission gate decide what's shown, not just
    ranking) is empirical and set by the user: only once the top of the list
    meets the [current success criteria](../../../guides/success-criteria.md)
    consistently (entered winners, profit and confidence agreement). The old
    amplitude >=10% milestone is superseded as of 2026-10-17. Until then,
    ranking quality (`RankingQualityScore` / `AdjustedRank`) is the lever to
    improve, not admission strictness.
  - Historical 2026-09-01 rank-1 analysis used `Runaway`/`Reversal`; its
    percentages describe the old family model and must not be read as current
    BellUp/ReversalHook group performance. Recompute on current group labels
    before using those figures for a present-day decision.

### `GetCandidates.NextDayRanking`

Controls final ordering.

Use this when the right names are present but top summary is wrong.

Since 2026-07-13, final order is driven by a template-free quality score
(`CalculateRunawayLaunchQualityScore` / `CalculateReversalHookQualityScore` in
`CandidateFinder.cs`, weighted by the hardcoded `QualityScoreRankWeight = 50`
constant, not a settings knob). See `SCANNER_MODEL.md` "Shared
classifier implementation status" / `SKILL.md` "Ranking (current state)" for
what actually decides order today.

### `GetCandidates.NextDayRanking.SeriesSimilarity` — removed 2026-09-01

This settings block (`FullMatchDistance`/`WeakMatchDistance`,
`FullMatchBonus`/`WeakMatchBonus`, `EnableLowAmplitudePenalty` and its
amplitude-band/weight knobs, point-tolerance settings) controlled literal
row-shape template matching. It had already been audit-only since 2026-07-13
(disproven as a ranking driver — see `SCANNER_MODEL.md` "Series-template
matching"), and was deleted from `agentsettings.json`/`GetCandidatesSettings.cs`
entirely on 2026-09-01 once the audit trail itself was shown to be
uninformative: the diagnostic column it fed (`TemplateRankTier`) recorded a
real match on zero rows across its entire history in `candidates.csv`
(2306+ rows). If this section is referenced in older notes, it no longer
exists in code — check `RankingQualityScore` instead.

`FinalTopCandidates`, `SecondPassWindowMultiplier`, and
`SecondPassMinimumWindow` were removed on 2026-07-11. Ranking now runs on the
current BellUp and non-BellUp pools without a top-window cap; see the scanner
skill for the legacy score formulas used by those pools.

### `GetCandidates.TradePlan`

BellUp Recent boost uses `BellUpRecentBoostRangeLookbackBars=5` and
`BellUpRecentBoostRangeMultiplier=2` (range model since2026-10-07). Since
2026-10-31 its checked candle is the latest observation, including a separately
built as-of forming H4/Daily when available. Green and High-Low>=multiplier *
median(previous N closed ranges) still veto. The checked observation is excluded
from the median. With a current observation, N native closed bars suffice;
without one, N+1 closed bars are required as before. Both settings must be positive.
The same policy serves confirmed-Daily cross-frame timing and the selected frame.
Recognition and body-based exit boost selection remain closed/native. No new
threshold or reentry setting was added. See SERIES_PLAYBOOK.md for coverage,
missing-current fallback, as-of evidence and final publication recheck.

Since 2026-10-07, evaluation ScanPrice preserves the same saved
TradePlan.LiveReferencePrice exported as candidates.csv ScanPrice. The first
future M5 open is no longer substituted into this field. Historical indicator
prices can still be stale: ResolveScanPrice reconstructs the last historical
daily close from its Bollinger-mid distance, not a real-time market quote.

Use these controls for demonstrated execution problems. Assess the saved
candidate and plan together against current Win/profit objectives; amplitude
alone does not decide whether plan or ranking work takes priority.

`BellUpBoostExitMinProfitPct` is the minimum target return for the BellUp
boost-body exit override. It is a decimal fraction (`0.015` = 1.5%). If the
average previous boost body produces a smaller target, the exit target is
raised to this floor; entry and stop remain unchanged. This avoids labeling a
sub-commission move as a useful BellUp win while retaining candidates whose
price may reach the more meaningful target.

Since 2026-10-05, `BellUpProfitReductionThresholdPct` (default `0.10` = 10%)
and `BellUpProfitReductionDivisor` (default `2`) reduce the final playable
BellUp profit target. Profit **equal to or above** the threshold qualifies.
The exit becomes `entry + (exit - entry) / divisor`, rounded to cents; this
divides the profit distance, not the absolute exit price. Both momentum and
boost-body exit profiles are covered, after the boost override. Entry, stop,
ranking and candidate group are unchanged. The existing
`BellUpBoostExitMinProfitPct` floor also protects reduced targets, without
raising the original target. A divisor of `1` disables reduction; values
below `1` or a negative threshold also skip it. A zero threshold applies it
to every positive BellUp target. Publication refresh rebuilds the base plan
before applying reduction once. Modified profiles get `-profit-reduced` and
the log records original/new targets and percentages. Existing saved plans
and evaluation rows are not retrospectively rewritten.

The supporting historical screen is
`docs/investigations/2026-10/investigation-2026-10-05-half-profit-targets.md`. That study used a
strictly greater-than-10% condition; the implemented inclusive threshold is
the user's subsequent explicit choice.

### Experimental Win estimate (2026-10-05)

Retired for publication since2026-11-10 after the saved-outcome audit found
material overconfidence. New signals have null percent and blank model/scope;
Win~ displays n/a. Existing display tie-breakers apply when forecasts are absent.
The original formula remains `EstimateUncalibratedForResearch`; the production
`Estimate` returns null. No new coefficients or probability cap were fitted.
Historical saved predictions remain available for feedback. The following
describes the frozen historical model, not current publication behavior.

`DiagnosticsEstimatedHitRatePct` estimated Win instead of amplitude.
`BellUpWinProbability` uses final target profit, stop distance, relative volume
and three-interval H4 RSI change. It applies only to playable BellUp with
valid prices and RSI history; other groups receive null. Ranking is unchanged.
Diagnostics include `EstimatedHitRateModel` and `EstimatedHitRateScope`.

Frozen model v1 uses 46 resolved replay plans across 28 tickers, with reduced
targets and equal total training weight per ticker. It is a ridge logistic
model (L2=4, symmetric intercept prior), with scaled/clipped inputs.
Coefficients: `docs/artifacts/model-2026-10-05-bellup-win.json` and
`BellUpWinProbability.cs`. Reproduction: `tools/fit_bellup_win_probability.py`
reads the two dated analysis JSON artifacts; it does not deploy coefficients.

Scope is `WinGivenEntryAndResolution`: Open/NoEntry were excluded from fitting.
This is not unconditional ten-day P(Win) for all candidates. It is experimental,
not independently calibrated, and resolved-outcome selection introduces bias.
A wider stop can increase estimated Win without improving expected profit.
Console uses `Win~` with an explanatory legend. The frozen v1 fit predates the EMA migration; compare calibration by
BollingerModel and plan policy. No coefficient refit is implied.
The estimate is assigned after
publication refresh, including singleton pools. Historical values are unchanged;
execution policy changes require revisiting labels and calibration.

## Research settings

### `Research.RecentScanDays`

Use rolling day windows for the research output retention cutoff.

`0` or a missing/negative value keeps all existing research rows and appends
new daily oracle rows after de-duplication. `1` means today's research rows
only and will drop older rows from `research_top_gainers.csv`.

### `Research.RecentEvaluationScanDays`

Limits ticker universe taken from `evaluation-dataset.csv`.

### `Research.MaxParallelTickers`

Performance lever for research generation.

## Evaluation dataset settings

### `GetCandidates.KeepRecentScanDates`

Default 30 distinct exchange dates with scans in `Tickers/candidates.csv`.
Premarket and after-hours on a date share one slot in retention. Zero disables
trimming. The CLI writes `Tickers/candidates-archive.csv` first and replaces
the working CSV atomically. Increasing the window can restore dates on the next
scan. Evaluation, dataset rebuilds and research read both files by saved plan key.
Expanding the working window also keeps the recoverable archive copies.

The CLI applies `.ibst-terminal.json` report column preferences when writing
working candidate, watchlist and evaluation dataset CSVs. Archive order is
independent of these preferences.

### `BuildEvaluationDataset.KeepRecentScanRuns`

Default30. Retains complete latest distinct ScanTime batches and actionable
unresolved playable plans in the working CSV. Supersedes legacy date/amplitude
filters when positive; null/zero enables legacy behavior. Complete history,
including forecasts and current rows, is written to
datasets/evaluation-dataset-archive.csv before replacing the reduced report.
Entered Open persist regardless of age; unfilled plans outside the window
persist only within CandidateEvaluation.ForwardEvaluationDays. Expired rows
are archived, not relabeled. Sort-only does not load or truncate the archive.
See evaluation CONFIDENCE_FEEDBACK.md for recovery and calibration rules.

### `BuildEvaluationDataset.RecentScanDays`

Legacy mode only (KeepRecentScanRuns null/zero). Limits active rebuild window, applied in `EvaluationDatasetBuilder.UpsertAsync`
(the path used by `evaluate-candidates`).

Since 2026-08-11 the cutoff is anchored to the latest `ScanTime` already
present in `evaluation-dataset.csv` before the run, not to wall-clock "now".
A gap between runs longer than `RecentScanDays` must not retroactively prune
already-saved history that was inside the window when it was last written —
the window only advances with actual run activity, as if the gap had not
happened. (Previously it used `Now()`, so a long gap between runs silently
dropped an entire block of older history in one run instead of aging it out
gradually; this cost a month of `evaluation-dataset.csv` history on
2026-08-11, recovered from a stale `Data/evaluation-dataset.xlsx` export.)

`EvaluationDatasetBuilder.RunAsync` (used by the currently-unreachable
`NormalizeEvaluationsCommand`, not wired to any CLI command in `Program.cs`)
has its own, different `RecentScanDays` filter on the raw evaluations input
and was not touched by this fix — it isn't reachable today, so it isn't an
active risk, but revisit it if that command ever gets wired up.

### `BuildEvaluationDataset.BackfillLegacyNoEntryZeroAmplitudeDays`

Temporary repair switch for legacy `NoEntry` rows with zero amplitude.
Turn it off after backfill is done.

### `CandidateEvaluation.ForwardEvaluationDays`

Controls only the forward price-history window used to evaluate each candidate.
For example, `10` means inspect up to ten days of future price history for a
candidate. It does not control how many scan dates are selected.

### `CandidateEvaluation.RecentScanDatesToEvaluate`

Controls how many most recent eligible scan dates are reevaluated. The default
is `2`; newly discovered scan dates newer than the latest date in the dataset
are also included. Keep this independent from the forward history window.

On 2026-09-29, before this setting existed, `ForwardEvaluationDays` was raised
from `1` to `10`. The old coupled behavior selected 11 trading scan dates and
2,511 candidates in the 2026-09-30 run, before open/incomplete retries. The
current configuration uses a ten-day forward window and two recent scan dates.

`ReevaluateOpenCandidates` is separate: when enabled, previously saved open
rows older than the selected date window are added for another evaluation,
while their scan date is still within `ForwardEvaluationDays`. Open rows whose
forward window has elapsed are not retried.

### `CandidateEvaluation.AllowedOutcomesToEvaluate`

An array of saved evaluation outcomes eligible for reevaluation. Candidates
with no saved evaluation are evaluated once so new scans enter the report.
Existing rows are reevaluated only when their latest saved outcome is in this
list. The current value is `["Open"]`; add another quoted outcome as a
comma-separated array item to include it. The same filter applies to incomplete
metric retries. Open rows are retried only while their forward window remains
active.
