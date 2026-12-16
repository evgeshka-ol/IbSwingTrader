using IbSwingTrader.Abstractions.Logging;
using IbSwingTrader.Abstractions.Settings;
using IbSwingTrader.Domain.Candidates;
using IbSwingTrader.Domain.Settings;
using IbSwingTrader.Infrastructure.Logging;

var time = new DateTime(2026, 9, 21, 5, 3, 21).AddTicks(3188049);
var candidate = new CandidateDetails
{
    Ticker = "MSTR", CandidateSource = "SameDayContinuation",
    Scan = new ScanInfo { BollingerModel = "indicator-model-check", ScanTime = time.AddSeconds(-15), PublishedAt = time,
        FirstSeenAt = time.AddMinutes(-44), RunStartedAt = time.AddMinutes(-63) },
    TradePlan = new TradePlanInfo
    {
        LiveReferencePrice = 163.02m, EntryPrice = 163.02m, ExitPrice = 175.60m,
        ReferencePriceTime = time.AddSeconds(-3), ReferencePriceObservedAt = time.AddSeconds(-1),
        ReferencePriceSource = "M5PartialClose", PublicationRefreshStatus = "Refreshed",
        InitialEntryPrice = 162.49m, InitialReferencePrice = 162.49m,
        M5CurrentOpen = 162.95m, M5CurrentClose = 163.0197m,
        M5PreviousOpen = 162.72m, M5PreviousClose = 162.95m, M5ProjectedEntryPrice = 163.18m
    },
    Score = new(), Context = new()
};
var fmt = new NumberTextFormatter();
var properties = new ObjectPropertyReader();
var builder = new CandidateCsvRowBuilder(fmt, new ArrayCellFormatter(fmt), properties);
var service = new CandidateFileService(builder, properties, new SilentLogger());
var directory = Directory.CreateTempSubdirectory("execution-csv-checks-");
try
{
    var path = Path.Combine(directory.FullName, "candidates.csv");
    await service.WriteAsync(path, new CandidateFileDocument { SameDayCandidates = [candidate] }, [candidate]);
    var loaded = (await service.ReadAsync(path)).SameDayCandidates.Single();
    Check(loaded.Scan.BollingerModel == "indicator-model-check", "Indicator model survives CSV");
    Check(loaded.Scan.PublishedAt == time, "Publication timestamp precision survives CSV");
    Check(loaded.Scan.FirstSeenAt == candidate.Scan.FirstSeenAt, "First detection survives CSV");
    Check(loaded.TradePlan.ReferencePriceTime == candidate.TradePlan.ReferencePriceTime, "Price cutoff survives CSV");
    Check(loaded.TradePlan.M5CurrentClose == 163.0197m, "Partial price precision survives CSV");
    Check(loaded.TradePlan.M5ProjectedEntryPrice == 163.18m && loaded.TradePlan.EntryPrice == 163.02m,
        "Shadow forecast and executable entry stay separate");
    Check(loaded.TradePlan.InitialEntryPrice == 162.49m, "Original plan remains available for comparison");

    await File.WriteAllTextAsync(path,
        "Ticker,ScanTime,CandidateGroup,CandidateSource,ScanPrice,EntryPrice\n" +
        "OLD,2026-09-18 05:03:06,Runaway,SameDayContinuation,100,99\n");
    var legacy = (await service.ReadAsync(path)).SameDayCandidates.Single();
    Check(string.IsNullOrEmpty(legacy.Scan.BollingerModel), "Legacy rows do not acquire invented EMA metadata");
    Check(legacy.Scan.PublishedAt == null && legacy.TradePlan.ReferencePriceTime == null,
        "Legacy rows do not acquire invented timestamps");
    Check(legacy.TradePlan.LiveReferencePrice == 100m && legacy.TradePlan.EntryPrice == 99m,
        "Legacy scalar aliases remain readable");

    await File.WriteAllTextAsync(path, """
        Ticker,ScanTime,PresetScanCode,CandidateGroup,CandidateSource,EntryPrice,ExitPrice,StopLoss,LegacyEvidence
        EARLY,2026-12-10T09:30:01.1234567,SCAN,BellUp,BellUp,10.0055,11.50,9.50,"contains ; ""quotes"" and
        a wrapped line"
        PRE,2026-12-11T04:15:00,SCAN,BellUp,BellUp,11,12,10,new evidence
        POST,2026-12-12T00:15:00Z,SCAN,BellUp,BellUp,11,13,10,exchange evening
        """);
    var settings = new CandidateSettings();
    var retained = new CandidateFileService(builder, properties, new SilentLogger(), settings: settings);
    var original = await retained.ReadAsync(path);
    await retained.WriteAsync(path, original, []);
    var archivePath = Path.Combine(directory.FullName, "candidates-archive.csv");
    var archive = await File.ReadAllTextAsync(archivePath);
    Check((await retained.ReadAsync(path)).SameDayCandidates.Select(row => row.Ticker)
        .ToHashSet().SetEquals(["PRE", "POST"]), "Premarket and offset-based evening share one exchange date");
    Check(archive.Contains("LegacyEvidence") && archive.Contains("a wrapped line") &&
        archive.Contains("09:30:01.1234567") && archive.Contains("10.0055"),
        "Candidate archive preserves original precision, unknown headers and quoted multiline fields");

    using (File.Open(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
    using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        await retained.WriteAsync(path, original, []);
    Check(archive == await File.ReadAllTextAsync(archivePath) &&
        (await retained.ReadHistoryAsync(path)).SameDayCandidates.Count == 3,
        "A retry with open readers preserves the archived snapshot and exposes it once");

    settings.Get().KeepRecentScanDates = 2;
    var recent = await retained.ReadAsync(path);
    await retained.WriteAsync(path, recent, [recent.SameDayCandidates[0]]);
    Check((await retained.ReadAsync(path)).SameDayCandidates.Count == 3 &&
        (await retained.ReadHistoryAsync(path)).SameDayCandidates.Count == 3,
        "Expanding the working window restores dates without duplicating history");
    await retained.WriteAsync(path, await retained.ReadAsync(path), []);
    Check((await retained.ReadHistoryAsync(path)).SameDayCandidates.Count == 3,
        "A rewritten restored date still takes precedence over its precise archival copy");
    settings.Get().KeepRecentScanDates = 1;
    await retained.WriteAsync(path, await retained.ReadAsync(path), []);
    Check(archive == await File.ReadAllTextAsync(archivePath),
        "Trimming a rewritten restored date keeps the single precise archival copy");
}
finally
{
    directory.Delete(recursive: true);
}
Console.WriteLine("Execution CSV checks passed.");

static void Check(bool passed, string message)
{
    if (!passed) throw new InvalidOperationException(message);
}

sealed class CandidateSettings : IGetCandidatesSettingsProvider
{
    private readonly GetCandidatesSettings _settings = new() { KeepRecentScanDates = 1 };
    public GetCandidatesSettings Get() => _settings;
}

sealed class SilentLogger : ITextLogger
{
    public void EmptyLine() { }
    public void Info(string message) { }
    public void Debug(string message) { }
    public void Error(string message) { }
    public void InfoBlock(string title, string block) { }
    public void ErrorBlock(string title, string block) { }
    public void Warning(string message) { }
}
