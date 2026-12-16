using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using IbSwingTrader.Infrastructure.Serialization;

namespace IbSwingTrader.Infrastructure.Logging
{
    public class CandidateFileService(
        ICandidateCsvRowBuilder candidateCsvRowBuilder,
        IObjectPropertyReader objectPropertyReader,
        ITextLogger logger,
        IAgentPathService? paths = null,
        IGetCandidatesSettingsProvider? settings = null) : ICandidateFileService
    {
        private static readonly JsonSerializerOptions ReadOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly ICandidateCsvRowBuilder _candidateCsvRowBuilder = candidateCsvRowBuilder;
        private readonly IObjectPropertyReader _propertyReader = objectPropertyReader;
        private readonly ITextLogger _logger = logger;

        static CandidateFileService()
        {
            ReadOptions.Converters.Add(new FlexibleDateTimeConverter());
            ReadOptions.Converters.Add(new FlexibleNullableDateTimeConverter());
        }

        public async Task<CandidateFileDocument> ReadAsync(string candidatesPath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(candidatesPath);

            var csvPath = GetCsvPath(candidatesPath);
            var jsonPath = GetJsonPath(candidatesPath);
            if (File.Exists(csvPath) && new FileInfo(csvPath).Length > 0)
            {
                DeleteLegacyJsonIfPresent(csvPath, jsonPath);
                return ReadCsv(csvPath).Document;
            }

            if (!File.Exists(jsonPath))
                return new CandidateFileDocument();

            var document = await ReadLegacyJsonAsync(jsonPath);
            await WriteAsync(candidatesPath, document, []);

            return document;
        }

        public async Task<CandidateFileDocument> ReadHistoryAsync(string candidatesPath)
        {
            var current = await ReadAsync(candidatesPath);
            var archive = CandidateReportArchive.PathFor(GetCsvPath(candidatesPath));
            if (!File.Exists(archive))
                return current;

            var historical = ReadCsv(archive).Document;
            var workingRows = current.Candidates.Concat(current.SameDayCandidates).ToArray();
            var workingDates = workingRows.Where(candidate => candidate.Scan.ScanTime != DateTime.MinValue)
                .Select(candidate => candidate.Scan.ScanTime.Date).ToHashSet();
            var seen = workingRows.Select(CandidateCsvRowBuilder.BuildCandidateOperationKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // A working date contains the whole batch. A restored date can also
            // have an archive copy with more precise timestamps and price text.
            current.SameDayCandidates.AddRange(historical.SameDayCandidates.Where(AddArchived));
            current.Candidates.AddRange(historical.Candidates.Where(AddArchived));
            return current;

            bool AddArchived(CandidateDetails candidate) =>
                !workingDates.Contains(candidate.Scan.ScanTime.Date) &&
                seen.Add(CandidateCsvRowBuilder.BuildCandidateOperationKey(candidate));
        }

        public async Task WriteAsync(
            string candidatesPath,
            CandidateFileDocument document,
            IEnumerable<CandidateDetails> currentScanOutput)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(candidatesPath);
            ArgumentNullException.ThrowIfNull(document);
            ArgumentNullException.ThrowIfNull(currentScanOutput);

            var csvPath = GetCsvPath(candidatesPath);
            var folder = Path.GetDirectoryName(csvPath);
            if (!string.IsNullOrWhiteSpace(folder))
                Directory.CreateDirectory(folder);

            var currentOperationKeys = currentScanOutput
                .Select(CandidateCsvRowBuilder.BuildCandidateOperationKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            await WriteCsvAsync(candidatesPath, document, currentOperationKeys);
        }

        public async Task NormalizeAsync(string candidatesPath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(candidatesPath);

            var csvPath = GetCsvPath(candidatesPath);
            if (File.Exists(csvPath) && new FileInfo(csvPath).Length > 0)
            {
                var result = ReadCsv(csvPath);
                await WriteCsvAsync(candidatesPath, result.Document, result.CurrentOperationKeys);
                return;
            }

            var document = await ReadAsync(candidatesPath);
            await WriteAsync(candidatesPath, document, []);
        }

        private async Task WriteCsvAsync(
            string candidatesPath,
            CandidateFileDocument document,
            IReadOnlySet<string> currentOperationKeys)
        {
            var csvPath = GetCsvPath(candidatesPath);
            var folder = Path.GetDirectoryName(csvPath);
            if (!string.IsNullOrWhiteSpace(folder))
                Directory.CreateDirectory(folder);

            var table = _candidateCsvRowBuilder.Build(document.Candidates, document.SameDayCandidates, currentOperationKeys);
            await CandidateReportArchive.SaveAsync(csvPath, table,
                settings?.Get().KeepRecentScanDates ?? 30, currentOperationKeys.Count > 0, paths);

            var jsonPath = GetJsonPath(candidatesPath);
            DeleteLegacyJsonIfPresent(csvPath, jsonPath);

            _logger.Info($"Candidate CSV results saved: {csvPath}");
        }

        private CandidateCsvReadResult ReadCsv(string csvPath)
        {
            var document = new CandidateFileDocument();
            var currentOperationKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var csv = ReportCsvFile.OpenIfPresent(csvPath);
            if (csv is null)
                return new CandidateCsvReadResult(document, currentOperationKeys);

            foreach (var values in csv.ReadRows())
            {
                var row = csv.Headers.Select((header, index) => (header, value: values[index]))
                    .ToDictionary(item => item.header, item => item.value, StringComparer.OrdinalIgnoreCase);
                var candidate = BuildCandidate(row);
                var group = row.GetValueOrDefault("CandidateGroup") ?? string.Empty;
                if (group.Equals("Other", StringComparison.OrdinalIgnoreCase) && !CandidateGroups.IsOther(candidate))
                    candidate.CandidateSource = "Other";
                var isCurrentScanOutput =
                    row.TryGetValue("IsCurrentScanOutput", out var currentRaw) &&
                    bool.TryParse(currentRaw, out var current) &&
                    current;

                if (group.Equals("BellUp", StringComparison.OrdinalIgnoreCase) ||
                    group.Equals("Runaway", StringComparison.OrdinalIgnoreCase) ||
                    group.Equals("RunawayCandidates", StringComparison.OrdinalIgnoreCase) ||
                    group.Equals("TodayResearchLikeCandidates", StringComparison.OrdinalIgnoreCase))
                {
                    document.SameDayCandidates.Add(candidate);
                }
                else
                {
                    document.Candidates.Add(candidate);
                }

                if (isCurrentScanOutput)
                    currentOperationKeys.Add(CandidateCsvRowBuilder.BuildCandidateOperationKey(candidate));
            }

            return new CandidateCsvReadResult(document, currentOperationKeys);
        }

        private CandidateDetails BuildCandidate(IReadOnlyDictionary<string, string> row)
        {
            var candidate = new CandidateDetails
            {
                Ticker = row.GetValueOrDefault("Ticker") ?? string.Empty,
                Scan = new ScanInfo(),
                TradePlan = new TradePlanInfo(),
                Score = new ScoreInfo(),
                Context = new MarketContextInfo(),
                CandidateSource = row.GetValueOrDefault(nameof(CandidateDetails.CandidateSource)) ?? string.Empty
            };

            SetObjectProperties(candidate.Scan, row, string.Empty);
            if (CandidateReportArchive.ReadScanTime(row.GetValueOrDefault("ScanTime")) is { } scanTime)
                candidate.Scan.ScanTime = scanTime;
            SetObjectProperties(candidate.TradePlan, row, "TradePlan");
            SetCandidateTradePlanAliases(candidate.TradePlan, row);
            SetObjectProperties(candidate.Score, row, "Score");
            SetObjectProperties(candidate.Context, row, "Context");
            SetCandidateDirectProperties(candidate, row);

            if (HasPrefixedValue(row, "Diagnostics"))
            {
                candidate.Diagnostics = new CandidateDiagnostics();
                SetObjectProperties(candidate.Diagnostics, row, "Diagnostics");
            }

            return candidate;
        }

        private static void SetCandidateTradePlanAliases(
            TradePlanInfo tradePlan,
            IReadOnlyDictionary<string, string> row)
        {
            if (row.TryGetValue("ScanPrice", out var scanPrice))
                tradePlan.LiveReferencePrice = ParseDecimal(scanPrice, tradePlan.LiveReferencePrice);
            if (row.TryGetValue("EntryPrice", out var entryPrice))
                tradePlan.EntryPrice = ParseDecimal(entryPrice, tradePlan.EntryPrice);
            if (row.TryGetValue("ExitPrice", out var exitPrice))
                tradePlan.ExitPrice = ParseDecimal(exitPrice, tradePlan.ExitPrice);
            if (row.TryGetValue("StopLoss", out var stopLoss))
                tradePlan.StopLoss = ParseDecimal(stopLoss, tradePlan.StopLoss);
            if (row.TryGetValue("StopLimitPrice", out var stopLimitPrice))
                tradePlan.StopLimitPrice = ParseDecimal(stopLimitPrice, tradePlan.StopLimitPrice);
            if (row.TryGetValue("PlannedProfitPct", out var profit))
                tradePlan.ProfitPercent = ParseDecimal(profit, tradePlan.ProfitPercent);
            if (row.TryGetValue("PlannedLossPct", out var loss))
                tradePlan.LossPercent = ParseDecimal(loss, tradePlan.LossPercent);
            if (row.TryGetValue("ExitProfile", out var profile))
                tradePlan.ExitProfile = profile;
        }

        private static decimal ParseDecimal(string raw, decimal fallback)
        {
            return decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
                ? value
                : fallback;
        }

        private void SetCandidateDirectProperties(CandidateDetails candidate, IReadOnlyDictionary<string, string> row)
        {
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                nameof(CandidateDetails.Ticker),
                nameof(CandidateDetails.Scan),
                nameof(CandidateDetails.TradePlan),
                nameof(CandidateDetails.Score),
                nameof(CandidateDetails.Context),
                nameof(CandidateDetails.Diagnostics)
            };

            foreach (var property in _propertyReader.GetOrderedProperties(typeof(CandidateDetails)))
            {
                if (skip.Contains(property.Name) ||
                    !property.CanWrite ||
                    !row.TryGetValue(property.Name, out var raw))
                {
                    continue;
                }

                property.SetValue(candidate, ParseValue(property.PropertyType, raw));
            }
        }

        private void SetObjectProperties(object target, IReadOnlyDictionary<string, string> row, string prefix)
        {
            foreach (var property in _propertyReader.GetOrderedProperties(target.GetType()))
            {
                if (!property.CanWrite)
                    continue;

                var name = string.IsNullOrWhiteSpace(prefix)
                    ? property.Name
                    : $"{prefix}{property.Name}";

                if (!row.TryGetValue(name, out var raw))
                    continue;

                property.SetValue(target, ParseValue(property.PropertyType, raw));
            }
        }

        private static object? ParseValue(Type type, string raw)
        {
            if (type == typeof(List<decimal>))
                return ParseDecimalList(raw);

            if (string.IsNullOrWhiteSpace(raw))
            {
                if (Nullable.GetUnderlyingType(type) != null)
                    return null;

                if (type == typeof(string))
                    return string.Empty;

                return Activator.CreateInstance(type);
            }

            var targetType = Nullable.GetUnderlyingType(type) ?? type;

            if (targetType == typeof(string))
                return raw;

            if (targetType == typeof(DateTime))
                return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                    ? dt
                    : default;

            if (targetType == typeof(decimal))
                return decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var dec) ? dec : 0m;

            if (targetType == typeof(int))
                return int.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var i) ? i : 0;

            if (targetType == typeof(bool))
                return bool.TryParse(raw, out var b) && b;

            if (targetType.IsEnum)
                return Enum.Parse(targetType, raw, ignoreCase: true);

            return Convert.ChangeType(raw, targetType, CultureInfo.InvariantCulture);
        }

        private static List<decimal> ParseDecimalList(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return [];

            var trimmed = raw.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                trimmed = trimmed[1..^1];

            if (string.IsNullOrWhiteSpace(trimmed))
                return [];

            return
            [
                .. trimmed
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(x => decimal.TryParse(x, NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
                        ? value
                        : 0m)
            ];
        }

        private async Task<CandidateFileDocument> ReadLegacyJsonAsync(string jsonPath)
        {
            var json = await File.ReadAllTextAsync(jsonPath);
            if (string.IsNullOrWhiteSpace(json))
                return new CandidateFileDocument();

            var firstNonWhitespace = json.FirstOrDefault(x => !char.IsWhiteSpace(x));
            if (firstNonWhitespace == '[')
            {
                return new CandidateFileDocument
                {
                    Candidates = JsonSerializer.Deserialize<List<CandidateDetails>>(json, ReadOptions) ?? []
                };
            }

            var root = JsonNode.Parse(json) as JsonObject;
            if (root == null)
                return new CandidateFileDocument();

            return new CandidateFileDocument
            {
                Candidates =
                    root["ReversalData"]?.Deserialize<List<CandidateDetails>>(ReadOptions) ??
                    root["ReversalCandidatesData"]?.Deserialize<List<CandidateDetails>>(ReadOptions) ??
                    root["Candidates"]?.Deserialize<List<CandidateDetails>>(ReadOptions) ??
                    [],
                SameDayCandidates =
                    root["RunawayData"]?.Deserialize<List<CandidateDetails>>(ReadOptions) ??
                    root["RunawayCandidatesData"]?.Deserialize<List<CandidateDetails>>(ReadOptions) ??
                    root["TodayResearchLikeCandidatesData"]?.Deserialize<List<CandidateDetails>>(ReadOptions) ??
                    root["SameDayCandidates"]?.Deserialize<List<CandidateDetails>>(ReadOptions) ??
                    []
            };
        }

        private static bool HasPrefixedValue(IReadOnlyDictionary<string, string> row, string prefix)
        {
            return row.Any(x =>
                x.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(x.Value));
        }

        private static string GetCsvPath(string candidatesPath)
        {
            return Path.GetExtension(candidatesPath).Equals(".csv", StringComparison.OrdinalIgnoreCase)
                ? candidatesPath
                : Path.ChangeExtension(candidatesPath, ".csv");
        }

        private static string GetJsonPath(string candidatesPath)
        {
            return Path.GetExtension(candidatesPath).Equals(".json", StringComparison.OrdinalIgnoreCase)
                ? candidatesPath
                : Path.ChangeExtension(candidatesPath, ".json");
        }

        private void DeleteLegacyJsonIfPresent(string csvPath, string jsonPath)
        {
            if (string.Equals(csvPath, jsonPath, StringComparison.OrdinalIgnoreCase) || !File.Exists(jsonPath))
                return;

            File.Delete(jsonPath);
            _logger.Info($"Legacy candidate JSON migrated and deleted: {jsonPath}");
        }

        private sealed record CandidateCsvReadResult(
            CandidateFileDocument Document,
            IReadOnlySet<string> CurrentOperationKeys);
    }
}
