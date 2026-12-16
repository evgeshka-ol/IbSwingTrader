using System.Globalization;
using IbSwingTrader.Common.Time;

namespace IbSwingTrader.Infrastructure.Logging;

internal static class CandidateReportArchive
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static string PathFor(string candidatesPath) => Path.Combine(
        Path.GetDirectoryName(candidatesPath) ?? string.Empty,
        Path.GetFileNameWithoutExtension(candidatesPath) + "-archive.csv");

    public static async Task SaveAsync(string path, CandidateCsvTable table, int keepDates,
        bool publishingScan, IAgentPathService? paths)
    {
        if (keepDates < 0)
            throw new InvalidOperationException("KeepRecentScanDates must be zero or positive.");

        await using var writeLock = await AcquireWriteLockAsync(path + ".write.lock");
        var archive = PathFor(path);
        var rows = table.Rows.Select(row => new CandidateRow(row, ReadDate(row.GetValueOrDefault("ScanTime")))).ToList();
        var dates = rows.Select(row => row.Date).OfType<DateOnly>().Distinct().OrderDescending().ToArray();
        var restored = publishingScan && keepDates > dates.Length
            ? Restore(archive, dates, keepDates - dates.Length)
            : [];
        var retainedDates = dates.Take(keepDates).ToHashSet();
        var overflow = keepDates == 0 ? [] : rows.Where(row => row.Date is { } date && !retainedDates.Contains(date)).ToArray();
        var workingHeaders = table.Headers.ToArray();

        using (var old = ReportCsvFile.OpenIfPresent(path))
        {
            if (old is not null)
                workingHeaders = [.. workingHeaders.Union(old.Headers, Names)];
        }
        foreach (var row in restored)
            workingHeaders = [.. workingHeaders.Union(row.Values.Keys, Names)];

        // Persist the tail first. On retry the operation key makes repeated moves idempotent.
        if (overflow.Length > 0)
        {
            await AppendArchiveAsync(archive, path, table.Headers, overflow);
            var moved = overflow.ToHashSet();
            rows.RemoveAll(moved.Contains);
        }

        var extra = ReadWorkingExtras(path, workingHeaders.Except(table.Headers, Names).ToArray());
        var orderedHeaders = ReportColumns.Apply(workingHeaders, name => name, paths, "Scan").ToArray();
        await ReportCsvFile.ReplaceAsync(path, async writer =>
        {
            if (orderedHeaders.Length > 0)
                await ReportCsvFile.WriteRowAsync(writer, orderedHeaders);

            foreach (var row in rows.Concat(restored).OrderByDescending(row => row.Date))
            {
                extra.TryGetValue(Key(row.Values.GetValueOrDefault, exported: true), out var oldFields);
                await ReportCsvFile.WriteRowAsync(writer, orderedHeaders.Select(name =>
                    row.Values.TryGetValue(name, out var value) ? value : oldFields?.GetValueOrDefault(name) ?? ""));
            }
        });
    }

    private static async Task<FileStream> AcquireWriteLockAsync(string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(200);
            }
        }
    }

    private static async Task AppendArchiveAsync(string archive, string working, IEnumerable<string> currentHeaders,
        CandidateRow[] overflow)
    {
        // Match the projected CSV's precision, but store the unrounded original row when it exists.
        var candidates = overflow.GroupBy(row => Key(row.Values.GetValueOrDefault, exported: true), Names)
            .ToDictionary(group => group.Key, group => group.Last().Values, Names);
        var pending = new HashSet<string>(candidates.Keys, Names);
        await ReportCsvFile.ReplaceAsync(archive, async writer =>
        {
            using var oldArchive = ReportCsvFile.OpenIfPresent(archive);
            using var oldWorking = ReportCsvFile.OpenIfPresent(working);
            var columns = (oldArchive?.Headers ?? oldWorking?.Headers ?? [])
                .Union(oldWorking?.Headers ?? [], Names).Union(currentHeaders, Names).ToArray();

            await ReportCsvFile.WriteRowAsync(writer, columns);
            var written = new HashSet<string>(Names);
            var previouslyArchived = new HashSet<string>(Names);
            if (oldArchive is not null)
            {
                var positions = columns.Select(oldArchive.Position).ToArray();
                foreach (var row in oldArchive.ReadRows())
                {
                    var key = Key(name => oldArchive.Get(row, name));
                    if (written.Add(key))
                        await ReportCsvFile.WriteRowAsync(writer, positions.Select(i => i >= 0 ? row[i] : ""));
                    var exportedKey = Key(name => oldArchive.Get(row, name), exported: true);
                    previouslyArchived.Add(exportedKey);
                    pending.Remove(exportedKey);
                }
            }

            if (oldWorking is not null)
            {
                var positions = columns.Select(oldWorking.Position).ToArray();
                foreach (var row in oldWorking.ReadRows())
                {
                    var exportedKey = Key(name => oldWorking.Get(row, name), exported: true);
                    if (!previouslyArchived.Contains(exportedKey) && candidates.TryGetValue(exportedKey, out var rebuilt) &&
                        written.Add(Key(name => oldWorking.Get(row, name))))
                    {
                        await ReportCsvFile.WriteRowAsync(writer, columns.Select((name, i) =>
                            positions[i] >= 0 ? row[positions[i]] : rebuilt.GetValueOrDefault(name) ?? ""));
                        pending.Remove(exportedKey);
                    }
                }
            }

            foreach (var key in pending)
                await ReportCsvFile.WriteRowAsync(writer, columns.Select(name => candidates[key].GetValueOrDefault(name) ?? ""));
        });
    }

    private static Dictionary<string, Dictionary<string, string>> ReadWorkingExtras(string path, string[] extraHeaders)
    {
        var extras = new Dictionary<string, Dictionary<string, string>>(Names);
        if (extraHeaders.Length == 0)
            return extras;

        using var working = ReportCsvFile.OpenIfPresent(path);
        if (working is null)
            return extras;
        var available = extraHeaders.Where(name => working.Position(name) >= 0).ToArray();
        if (available.Length == 0)
            return extras;

        foreach (var row in working.ReadRows())
        {
            var fields = available.Where(name => working.Get(row, name).Length != 0)
                .ToDictionary(name => name, name => working.Get(row, name), Names);
            if (fields.Count > 0)
                extras[Key(name => working.Get(row, name), exported: true)] = fields;
        }
        return extras;
    }

    private static CandidateRow[] Restore(string path, DateOnly[] current, int count)
    {
        using var archive = ReportCsvFile.OpenIfPresent(path);
        if (archive is null)
            return [];

        var workingDays = current.ToHashSet();
        var latest = new SortedDictionary<DateOnly, List<CandidateRow>>();
        foreach (var row in archive.ReadRows())
        {
            if (ReadDate(archive.Get(row, "ScanTime")) is not { } date || workingDays.Contains(date))
                continue;
            if (!latest.TryGetValue(date, out var day))
            {
                if (latest.Count == count)
                {
                    var oldest = latest.First().Key;
                    if (date < oldest)
                        continue;
                    latest.Remove(oldest);
                }
                latest[date] = day = [];
            }

            var values = archive.Headers.Select((name, index) => (name, index))
                .ToDictionary(item => item.name, item => row[item.index], Names);
            if (values.ContainsKey("IsCurrentScanOutput"))
                values["IsCurrentScanOutput"] = "false";
            day.Add(new CandidateRow(values, date));
        }

        return [.. latest.Values.SelectMany(day => day).DistinctBy(row => Key(row.Values.GetValueOrDefault), Names)];
    }

    internal static DateOnly? ReadDate(string? value) =>
        ReadScanTime(value) is { } time && time != DateTime.MinValue ? DateOnly.FromDateTime(time) : null;

    internal static DateTime? ReadScanTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (value.EndsWith('Z') || value.AsSpan(Math.Min(10, value.Length)).IndexOfAny('+', '-') >= 0)
            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var offset)
                ? MarketTime.FromUtc(offset.UtcDateTime) : null;
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var local)
            ? local : null;
    }

    private static string Key(Func<string, string?> field, bool exported = false)
    {
        var scan = field("ScanTime");
        var time = ReadScanTime(scan);
        var format = exported ? "yyyy-MM-dd HH:mm:ss" : "O";
        return string.Create(CultureInfo.InvariantCulture,
            $"{field("Ticker")}|{field("PresetScanCode")}|{time?.ToString(format, CultureInfo.InvariantCulture) ?? scan}|{Price("EntryPrice")}|{Price("ExitPrice")}|{Price("StopLoss")}");

        string Price(string name)
        {
            var raw = field(name);
            if (string.IsNullOrWhiteSpace(raw))
                raw = field("TradePlan" + name);
            if (!decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var price))
                return "0";
            if (exported)
                price = Math.Round(price, 2, MidpointRounding.AwayFromZero);
            return price.ToString("G29", CultureInfo.InvariantCulture);
        }
    }

    private sealed record CandidateRow(IReadOnlyDictionary<string, string> Values, DateOnly? Date);
}
