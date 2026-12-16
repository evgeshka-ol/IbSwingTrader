using IbSwingTrader.Common.Time;

namespace IbSwingTrader.App.Commands
{
    public class EvaluateCandidatesCommand(
        ITwsConnection twsConnection,
        ICandidateEvaluator candidateEvaluator,
        IEvaluationDatasetBuilder evaluationDatasetBuilder,
        ICandidateFileService candidateFileService,
        ICandidateEvaluationSettingsProvider candidateEvaluationSettingsProvider,
        ILocalMarketScheduleProvider localMarketScheduleProvider,
        ITextLogger logger,
        IAgentPathService pathService,
        ITwsSettingsProvider twsSettingsProvider) : ICommand
    {
        private readonly ITwsConnection _twsConnection = twsConnection;
        private readonly ICandidateEvaluator _candidateEvaluator = candidateEvaluator;
        private readonly IEvaluationDatasetBuilder _evaluationDatasetBuilder = evaluationDatasetBuilder;
        private readonly ICandidateFileService _candidateFileService = candidateFileService;
        private readonly ICandidateEvaluationSettingsProvider _candidateEvaluationSettingsProvider = candidateEvaluationSettingsProvider;
        private readonly ILocalMarketScheduleProvider _localMarketScheduleProvider = localMarketScheduleProvider;
        private readonly ITextLogger _logger = logger;
        private readonly IAgentPathService _pathService = pathService;
        private readonly ITwsSettingsProvider _twsSettingsProvider = twsSettingsProvider;

        public async Task RunAsync()
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var twsSettings = _twsSettingsProvider.Get();

            var candidatesPath = _pathService.GetCandidatesFile();

            EnsureConnected(twsSettings);

            var (evaluated, datasetMerged) = await EvaluateCandidatesAsync(candidatesPath);

            _logger.Info(
                $"Candidate evaluation finished. " +
                $"Evaluated={evaluated}, DatasetMerge={(datasetMerged ? "Completed" : "NotPerformed")}, " +
                $"Elapsed={ElapsedTimeFormatter.Format(stopwatch.Elapsed)}");
        }

        private async Task<(int Evaluated, bool DatasetMerged)> EvaluateCandidatesAsync(
            string candidatesPath)
        {
            var candidates = await LoadCandidatesAsync(candidatesPath);
            _logger.Info($"Candidates found: {candidates.Count}");
            var evaluationSettings = _candidateEvaluationSettingsProvider.Get();
            var existingDatasetRows = await _evaluationDatasetBuilder.ReadCurrentAsync();
            var canonicalByScanKey = existingDatasetRows
                .GroupBy(BuildScanKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    x => x.Key,
                    x => x
                        .OrderByDescending(y => y.EvaluatedAt)
                        .First(),
                    StringComparer.OrdinalIgnoreCase);

            var marketNow = MarketTime.Now();
            var marketToday = marketNow.Date;
            var availableNow = marketNow.AddMinutes(-Math.Max(0, evaluationSettings.FreshDataSafetyLagMinutes));
            var eligibleCandidates = candidates
                .Where(x => EvaluationScanPolicy.IsEligible(x.Scan.ScanTime, marketNow, availableNow))
                .ToList();
            _logger.Info(
                $"Evaluation eligibility: deferredCurrentDayOrFuture={candidates.Count(x => x.Scan.ScanTime.Date >= marketToday)}, " +
                $"deferredBySafetyLag={candidates.Count(x => x.Scan.ScanTime.Date < marketToday && x.Scan.ScanTime >= availableNow)}. " +
                "Current exchange-day scans are evaluated starting the next day.");
            var evaluableScanDates = eligibleCandidates
                .Select(x => x.Scan.ScanTime.Date)
                .Distinct()
                .OrderByDescending(x => x)
                .ToList();
            var tradingScanDates = FilterTradingScanDates(evaluableScanDates);
            var latestEvaluatedScanDate = existingDatasetRows.Count == 0
                ? DateTime.MinValue
                : existingDatasetRows.Max(x => x.ScanTime.Date);
            var recentScanDateCount = Math.Max(1, evaluationSettings.RecentScanDatesToEvaluate);
            var recentScanDates = tradingScanDates
                .Take(recentScanDateCount)
                .ToHashSet();
            var selectedScanDates = tradingScanDates
                .Where(x => recentScanDates.Contains(x) || x > latestEvaluatedScanDate)
                .OrderBy(x => x)
                .ToList();

            if (selectedScanDates.Count == 0)
            {
                _logger.Info(
                    $"Nothing to evaluate. Current market date={marketToday:yyyy-MM-dd}, " +
                    $"availableUntil={availableNow:yyyy-MM-dd HH:mm:ss}, " +
                    $"latestEvaluatedScanDate={FormatDate(latestEvaluatedScanDate)}, " +
                    $"candidates={candidates.Count}");
                return (0, false);
            }

            var selectedScanDateSet = selectedScanDates.ToHashSet();
            var selectedDateCandidates = eligibleCandidates
                .Where(x => selectedScanDateSet.Contains(x.Scan.ScanTime.Date))
                .ToList();
            var allowedOutcomes = new HashSet<string>(
                evaluationSettings.AllowedOutcomesToEvaluate ?? [],
                StringComparer.OrdinalIgnoreCase);
            var selectedScanCandidates = selectedDateCandidates
                .Where(x => !canonicalByScanKey.TryGetValue(BuildScanKey(x), out var row) ||
                            (IsAllowedOutcome(row, allowedOutcomes) &&
                             IsWithinOpenEvaluationWindow(row, evaluationSettings, marketToday)) ||
                            IsWaitingForEntry(row, evaluationSettings, marketToday))
                .ToList();
            var newestSelectedScanDate = selectedScanDates.Max();
            var oldestSelectedScanDate = selectedScanDates.Min();
            var newerCandidates = candidates.Count(x => x.Scan.ScanTime.Date > newestSelectedScanDate);
            var olderCandidates = candidates.Count(x => x.Scan.ScanTime.Date < oldestSelectedScanDate);
            var betweenSkippedCandidates = candidates.Count -
                                           selectedScanCandidates.Count -
                                           newerCandidates -
                                           olderCandidates;

            _logger.Info(
                $"Evaluating available scan dates: {string.Join(", ", selectedScanDates.Select(x => x.ToString("yyyy-MM-dd")))}. " +
                $"Selected candidates={selectedScanCandidates.Count}, " +
                $"skipped older candidates={olderCandidates}, " +
                $"skipped between candidates={betweenSkippedCandidates}, " +
                $"skipped newer candidates={newerCandidates}, " +
                $"allowedOutcomes={string.Join(",", allowedOutcomes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}, " +
                $"latestEvaluatedScanDate={FormatDate(latestEvaluatedScanDate)}, " +
                $"availableUntil={availableNow:yyyy-MM-dd HH:mm:ss}");

            var candidatesToEvaluate = selectedScanCandidates
                .GroupBy(BuildScanKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);

            // A morning NoEntry does not end a playable plan's forward window.
            // Include older pending scans too, using their exact original snapshots.
            var waitingCandidates = eligibleCandidates.Where(x => canonicalByScanKey.TryGetValue(BuildScanKey(x), out var row) &&
                IsWaitingForEntry(row, evaluationSettings, marketToday)).ToList();
            foreach (var waiting in waitingCandidates)
                candidatesToEvaluate.TryAdd(BuildScanKey(waiting), waiting);
            _logger.Info($"Waiting-for-entry reevaluation: candidates={waitingCandidates.Count}");

            if (evaluationSettings.ReevaluateAllCandidatesWithSeries)
            {
                var candidatesWithSeries = selectedScanCandidates
                    .Where(HasRecentSeries)
                    .GroupBy(BuildScanKey, StringComparer.OrdinalIgnoreCase)
                    .Select(x => x.First())
                    .ToList();

                foreach (var withoutSeries in selectedScanCandidates.Where(x => !HasRecentSeries(x)))
                    candidatesToEvaluate.Remove(BuildScanKey(withoutSeries));

                _logger.Info(
                    $"Selected-date reevaluation with series enabled: selected={candidatesToEvaluate.Count}, " +
                    $"ignoredWithoutSeries={selectedScanCandidates.Count - candidatesWithSeries.Count}, " +
                    $"skippedOtherSeriesCandidates={candidates.Count - selectedScanCandidates.Count}");
            }

            if (evaluationSettings.ReevaluateOpenCandidates)
            {
                var oldestSelectedDate = selectedScanDates.Min();
                var openCandidates = existingDatasetRows
                    .Where(x =>
                        string.Equals(x.Outcome, "Open", StringComparison.OrdinalIgnoreCase) &&
                        allowedOutcomes.Contains(x.Outcome) &&
                        EvaluationScanPolicy.IsEligible(x.ScanTime, marketNow, availableNow) &&
                        !x.IsStaleOpen &&
                        IsWithinOpenEvaluationWindow(x, evaluationSettings, marketToday) &&
                        x.ScanTime.Date < oldestSelectedDate)
                    .GroupBy(BuildScanKey, StringComparer.OrdinalIgnoreCase)
                    .Select(x => x
                        .OrderByDescending(y => y.EvaluatedAt)
                        .First())
                    .Select(RebuildCandidateFromDatasetRow)
                    .ToList();

                foreach (var openCandidate in openCandidates)
                    candidatesToEvaluate[BuildScanKey(openCandidate)] = openCandidate;

                _logger.Info($"Open reevaluation enabled: additionalOpenCandidates={openCandidates.Count}");
            }

            var incompleteCandidates = existingDatasetRows
                .Where(x => EvaluationScanPolicy.IsEligible(x.ScanTime, marketNow, availableNow))
                .Where(x => allowedOutcomes.Contains(x.Outcome))
                .Where(x => IsWithinOpenEvaluationWindow(x, evaluationSettings, marketToday))
                .Where(NeedsPostScanMetricsReevaluation)
                .GroupBy(BuildScanKey, StringComparer.OrdinalIgnoreCase)
                .Select(x => x
                    .OrderByDescending(y => y.EvaluatedAt)
                    .First())
                .Select(RebuildCandidateFromDatasetRow)
                .ToList();

            foreach (var incompleteCandidate in incompleteCandidates)
                candidatesToEvaluate[BuildScanKey(incompleteCandidate)] = incompleteCandidate;

            if (incompleteCandidates.Count > 0)
            {
                _logger.Info(
                    $"Incomplete evaluation retry enabled: additionalCandidates={incompleteCandidates.Count}");
            }

            _logger.Info(
                $"Candidate evaluation selection: pending={candidatesToEvaluate.Count}, " +
                "already evaluated rows will be overwritten");

            if (candidatesToEvaluate.Count == 0)
            {
                _logger.Info(
                    $"Nothing to evaluate. Current market date={marketToday:yyyy-MM-dd}, " +
                    $"selected scan dates={string.Join(", ", selectedScanDates.Select(x => x.ToString("yyyy-MM-dd")))}, " +
                    $"candidates={candidates.Count}");
                return (0, false);
            }

            var orderedCandidates = candidatesToEvaluate.Values
                .OrderBy(x => selectedScanDateSet.Contains(x.Scan.ScanTime.Date) ? 0 : 1)
                .ThenBy(x => x.Scan.ScanTime)
                .ThenBy(x => x.Ticker, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var results = await _candidateEvaluator.EvaluateAsync(orderedCandidates);
            _logger.Info($"Evaluation step: candidate evaluator returned {results.Count} results");

            foreach (var result in results)
            {
                if (canonicalByScanKey.TryGetValue(BuildScanKey(result), out var canonical))
                {
                    result.CandidateScore = canonical.CandidateScore ?? result.CandidateScore;
                }
            }

            if (ShouldSkipDatasetMergeDueToDataFailures(results, evaluationSettings, out var dataFailures, out var dataFailureRatio))
            {
                _logger.Error(
                    $"Evaluation dataset merge skipped because data failure ratio is too high. " +
                    $"DataFailures={dataFailures}/{results.Count}, " +
                    $"Ratio={dataFailureRatio:P1}, " +
                    $"MaxAllowed={evaluationSettings.MaxDataFailureRatioBeforeSkipMerge:P1}. " +
                    "TWS historical data is likely unavailable or too unstable.");

                LogCandidateSummary(Path.GetFileName(candidatesPath), results);
                return (results.Count, false);
            }

            _logger.Info($"Evaluation step: merging {results.Count} rows directly into evaluation dataset");
            await _evaluationDatasetBuilder.UpsertAsync(results);
            _logger.Info("Evaluation step: evaluation dataset merge completed");
            LogCandidateSummary(Path.GetFileName(candidatesPath), results);
            return (results.Count, true);
        }

        private void EnsureConnected(TwsSettings twsSettings)
        {
            if (_twsConnection.IsConnected)
                return;

            _logger.Info("Connecting to TWS...");

            _twsConnection.Connect(twsSettings.Host, twsSettings.Port, twsSettings.ClientId);

            var connected = _twsConnection.Ready.Task
                .Wait(TimeSpan.FromSeconds(twsSettings.ConnectTimeoutSeconds));

            if (!connected || !_twsConnection.IsConnected)
                throw new InvalidOperationException("Failed to connect to TWS.");

            _logger.Info("TWS connected.");
        }

        private List<DateTime> FilterTradingScanDates(List<DateTime> scanDates)
        {
            if (scanDates.Count == 0)
                return [];

            var scheduleStartUtc = DateTime.SpecifyKind(scanDates.Min().AddDays(-1), DateTimeKind.Utc);
            var scheduleEndUtc = DateTime.SpecifyKind(scanDates.Max().AddDays(2), DateTimeKind.Utc);
            var schedule = _localMarketScheduleProvider.BuildSchedule(scheduleStartUtc, scheduleEndUtc);
            var tradingDates = schedule.Days
                .Where(x => x.IsTradingDay)
                .Select(x => x.Date)
                .ToHashSet();
            var skipped = scanDates
                .Where(x => !tradingDates.Contains(DateOnly.FromDateTime(x)))
                .OrderBy(x => x)
                .ToList();

            if (skipped.Count > 0)
            {
                _logger.Info(
                    $"Skipping non-trading scan dates: " +
                    $"{string.Join(", ", skipped.Select(x => x.ToString("yyyy-MM-dd")))}");
            }

            return scanDates
                .Where(x => tradingDates.Contains(DateOnly.FromDateTime(x)))
                .ToList();
        }

        private static string FormatDate(DateTime value)
        {
            return value == DateTime.MinValue
                ? "none"
                : value.ToString("yyyy-MM-dd");
        }

        private void LogCandidateSummary(
            string sourceFileName,
            List<CandidateEvaluationResult> results)
        {
            var plans = results.Where(x => x.EntryPrice > 0m && x.ExitPrice > x.EntryPrice &&
                x.StopLoss > 0m && x.StopLoss < x.EntryPrice &&
                !string.Equals(x.CandidateSource, "Other", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(x.CandidateSource, "DiagnosticRejected", StringComparison.OrdinalIgnoreCase)).ToList();
            var wins = plans.Count(x => x.Outcome == "Win");
            var losses = plans.Count(x => x.Outcome == "Loss");
            var open = plans.Count(x => x.Outcome == "Open");
            var noEntry = plans.Count(x => x.Outcome == "NoEntry");
            var diagnosticNoEntry = results.Count(x => x.Outcome == "NoEntry") - noEntry;
            var incomplete = results.Count(x => x.Outcome == "IncompleteHistory");
            var noData = results.Count(x =>
                x.Outcome == "NoData" ||
                x.Outcome == "NoDataAfterScan");
            var errors = results.Count(x =>
                x.Outcome != null &&
                x.Outcome.StartsWith("Error:", StringComparison.OrdinalIgnoreCase));

            _logger.Info(
                $"Done {sourceFileName} | Total={results.Count} Plans={plans.Count} Entered={plans.Count(x => x.EntryTime.HasValue)} " +
                $"Win={wins} Loss={losses} Open={open} NoEntry={noEntry} DiagnosticNoEntry={diagnosticNoEntry} " +
                $"IncompleteHistory={incomplete} NoData={noData} Errors={errors}");
        }

        private static bool ShouldSkipDatasetMergeDueToDataFailures(
            List<CandidateEvaluationResult> results,
            CandidateEvaluationSettings settings,
            out int dataFailures,
            out decimal dataFailureRatio)
        {
            dataFailures = results.Count(IsDataFailure);
            dataFailureRatio = results.Count == 0
                ? 0m
                : dataFailures / (decimal)results.Count;

            return settings.MaxDataFailureRatioBeforeSkipMerge > 0m &&
                   dataFailureRatio > settings.MaxDataFailureRatioBeforeSkipMerge;
        }

        private static bool IsDataFailure(CandidateEvaluationResult result)
        {
            return result.Outcome != null &&
                   (result.Outcome.Equals("NoData", StringComparison.OrdinalIgnoreCase) ||
                    result.Outcome.Equals("NoDataAfterScan", StringComparison.OrdinalIgnoreCase) ||
                    result.Outcome.StartsWith("Error:", StringComparison.OrdinalIgnoreCase));
        }

        private async Task<List<CandidateDetails>> LoadCandidatesAsync(string candidatesPath)
        {
            var document = await _candidateFileService.ReadHistoryAsync(candidatesPath);

            var primaryCandidates = document.Candidates
                .Select(x =>
                {
                    x.CandidateSource = string.IsNullOrWhiteSpace(x.CandidateSource) ? "Primary" : x.CandidateSource;
                    return x;
                });

            var sameDayCandidates = document.SameDayCandidates
                .Select(x =>
                {
                    if (string.IsNullOrWhiteSpace(x.CandidateSource) ||
                        x.CandidateSource.Equals("Primary", StringComparison.OrdinalIgnoreCase))
                        x.CandidateSource = "SameDayContinuation";
                    return x;
                });

            return sameDayCandidates
                .Concat(primaryCandidates)
                .GroupBy(BuildScanKey, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.First())
                .ToList();
        }

        private static string BuildScanKey(CandidateDetails candidate)
        {
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{candidate.Ticker}|{candidate.Scan.PresetScanCode}|{candidate.Scan.ScanTime:O}");
        }

        private static bool HasRecentSeries(CandidateDetails candidate)
        {
            return (candidate.RecentDailyBbUpperBandSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentDailyBbMidBandSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentDailyBbLowerBandSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentDailyRsiSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentDailyMacdLineSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentDailyMacdSignalSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentDailyMacdHistogramSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentWeeklyBbUpperBandSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentWeeklyBbMidBandSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentWeeklyBbLowerBandSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentWeeklyRsiSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentWeeklyMacdLineSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentWeeklyMacdSignalSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentWeeklyMacdHistogramSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentH4BbUpperBandSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentH4BbMidBandSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentH4BbLowerBandSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentH4RsiSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentH4MacdLineSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentH4MacdSignalSeries?.Count ?? 0) > 0 ||
                   (candidate.RecentH4MacdHistogramSeries?.Count ?? 0) > 0;
        }

        private static string BuildScanKey(CandidateEvaluationResult result)
        {
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{result.Ticker}|{result.PresetScanCode}|{result.ScanTime:O}");
        }

        private static string BuildScanKey(EvaluationDatasetRow result)
        {
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{result.Ticker}|{result.PresetScanCode}|{result.ScanTime:O}");
        }

        private static CandidateDetails RebuildCandidateFromDatasetRow(EvaluationDatasetRow evaluation)
        {
            return new CandidateDetails
            {
                Ticker = evaluation.Ticker,
                CandidateSource = string.IsNullOrWhiteSpace(evaluation.CandidateSource) ? "Primary" : evaluation.CandidateSource,
                RecentDailyOpenSeries = [.. evaluation.RecentDailyOpenSeries],
                RecentDailyHighSeries = [.. evaluation.RecentDailyHighSeries],
                RecentDailyLowSeries = [.. evaluation.RecentDailyLowSeries],
                RecentDailyBbUpperBandSeries = [.. evaluation.RecentDailyBbUpperBandSeries],
                RecentDailyBbMidBandSeries = [.. evaluation.RecentDailyBbMidBandSeries],
                RecentDailyBbLowerBandSeries = [.. evaluation.RecentDailyBbLowerBandSeries],
                RecentDailyRsiSeries = [.. evaluation.RecentDailyRsiSeries],
                RecentDailyMacdLineSeries = [.. evaluation.RecentDailyMacdLineSeries],
                RecentDailyMacdSignalSeries = [.. evaluation.RecentDailyMacdSignalSeries],
                RecentDailyMacdHistogramSeries = [.. evaluation.RecentDailyMacdHistogramSeries],
                RecentWeeklyBbUpperBandSeries = [.. evaluation.RecentWeeklyBbUpperBandSeries],
                RecentWeeklyBbMidBandSeries = [.. evaluation.RecentWeeklyBbMidBandSeries],
                RecentWeeklyBbLowerBandSeries = [.. evaluation.RecentWeeklyBbLowerBandSeries],
                RecentWeeklyRsiSeries = [.. evaluation.RecentWeeklyRsiSeries],
                RecentWeeklyMacdLineSeries = [.. evaluation.RecentWeeklyMacdLineSeries],
                RecentWeeklyMacdSignalSeries = [.. evaluation.RecentWeeklyMacdSignalSeries],
                RecentWeeklyMacdHistogramSeries = [.. evaluation.RecentWeeklyMacdHistogramSeries],
                RecentH4OpenSeries = [.. evaluation.RecentH4OpenSeries],
                RecentH4HighSeries = [.. evaluation.RecentH4HighSeries],
                RecentH4LowSeries = [.. evaluation.RecentH4LowSeries],
                RecentH4CloseSeries = [.. evaluation.RecentH4CloseSeries],
                RecentH4BbUpperBandSeries = [.. evaluation.RecentH4BbUpperBandSeries],
                RecentH4BbMidBandSeries = [.. evaluation.RecentH4BbMidBandSeries],
                RecentH4BbLowerBandSeries = [.. evaluation.RecentH4BbLowerBandSeries],
                RecentH4RsiSeries = [.. evaluation.RecentH4RsiSeries],
                RecentH4MacdLineSeries = [.. evaluation.RecentH4MacdLineSeries],
                RecentH4MacdSignalSeries = [.. evaluation.RecentH4MacdSignalSeries],
                RecentH4MacdHistogramSeries = [.. evaluation.RecentH4MacdHistogramSeries],
                IsFromWishlist = evaluation.IsFromWishlist,
                Scan = new ScanInfo
                {
                    PresetScanCode = evaluation.PresetScanCode,
                    ScanTime = evaluation.ScanTime
                },
                Score = new ScoreInfo
                {
                    Score = evaluation.CandidateScore ?? 0m
                },
                Context = new MarketContextInfo(),
                TradePlan = new TradePlanInfo
                {
                    EntryPrice = evaluation.EntryPrice,
                    ExitPrice = evaluation.ExitPrice,
                    StopLoss = evaluation.StopLoss,
                    StopLimitPrice = evaluation.StopLoss,
                    ProfitPercent = CalcPct(evaluation.EntryPrice, evaluation.ExitPrice),
                    LossPercent = CalcPct(evaluation.EntryPrice, evaluation.StopLoss)
                }
            };
        }

        private static bool IsAllowedOutcome(
            EvaluationDatasetRow row,
            HashSet<string> allowedOutcomes)
        {
            return !string.IsNullOrWhiteSpace(row.Outcome) &&
                   allowedOutcomes.Contains(row.Outcome);
        }

        private static bool IsWaitingForEntry(EvaluationDatasetRow row, CandidateEvaluationSettings settings,
            DateTime marketToday) => EvaluationScanPolicy.IsWaitingForEntry(row.Outcome, row.CandidateGroup,
                row.EntryPrice > 0m && row.ExitPrice > row.EntryPrice && row.StopLoss > 0m && row.StopLoss < row.EntryPrice,
                row.EntryTime.HasValue, row.ScanTime, marketToday, settings.ForwardEvaluationDays);

        private static bool IsWithinOpenEvaluationWindow(
            EvaluationDatasetRow row,
            CandidateEvaluationSettings settings,
            DateTime marketToday)
        {
            return !row.Outcome.Equals("Open", StringComparison.OrdinalIgnoreCase) ||
                   (!row.IsStaleOpen &&
                    (marketToday - row.ScanTime.Date).Days < Math.Max(1, settings.ForwardEvaluationDays));
        }

        private static bool NeedsPostScanMetricsReevaluation(EvaluationDatasetRow row)
        {
            if (row.Outcome.Equals("InsufficientFutureData", StringComparison.OrdinalIgnoreCase))
                return false;

            return row.ScanPrice <= 0m ||
                   !row.ScanMovePct.HasValue ||
                   !row.CurrentPct.HasValue ||
                   !row.MaxPct.HasValue ||
                   !row.MaxPrice.HasValue ||
                   !row.MaxTime.HasValue ||
                   !row.MinPct.HasValue ||
                   !row.MinPrice.HasValue ||
                   !row.MinTime.HasValue ||
                   !row.PostMaxDrawdownPct.HasValue ||
                   !row.MinutesFromMinToMax.HasValue ||
                   !row.BestEntryDelayBarsM15.HasValue ||
                   !row.BestEntryDelayBarsH1.HasValue ||
                   !row.MinBeforeMaxPct.HasValue ||
                   !row.BarsToMin.HasValue ||
                   !row.BarsToMax.HasValue ||
                   !row.ReachedTargetBeforeEntry.HasValue ||
                   !row.OptimalEntryDiscountPct.HasValue ||
                   !row.AdverseMoveBeforeRunPct.HasValue ||
                   !row.MaxDownBeforeMaxUp.HasValue;
        }

        private static decimal CalcPct(decimal from, decimal to)
        {
            if (from == 0m)
                return 0m;

            return (to - from) / from * 100m;
        }
    }
}
