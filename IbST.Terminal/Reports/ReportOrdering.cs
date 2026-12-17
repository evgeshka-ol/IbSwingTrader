using IbST.Terminal.RunHistory;
using IbST.Terminal.Settings;
using System.Globalization;
using System.Text.Json;

namespace IbST.Terminal.Reports;

internal sealed record ReportSort(string Column, bool Descending = false, string[]? OrderedValues = null);

internal static class ReportOrdering
{
    private enum CellKind { Text, Number, Date }

    public static ReportSort[] ReadDefaults(string dataFolder, ReportKind kind)
    {
        if (kind != ReportKind.Evaluation)
            return [];

        try
        {
            var settings = CliConfiguration.FindSettings(dataFolder);
            if (settings is null)
                return [];

            using var document = JsonDocument.Parse(File.ReadAllText(settings));
            return document.RootElement.TryGetProperty("BuildEvaluationDataset", out var section) &&
                section.TryGetProperty("SortColumns", out var columns)
                ? columns.Deserialize<ReportSort[]>() ?? []
                : [];
        }
        catch (Exception ex) when (ScheduleHistory.IsReadError(ex))
        {
            return [];
        }
    }

    public static ReportRow[] Apply(ReportSnapshot report, string search, ReportSort[] sort,
        bool useEvaluationDefaults, CancellationToken cancellation)
    {
        var visible = report.Rows;
        if (search.Length != 0)
        {
            var matching = new List<ReportRow>();
            foreach (var row in report.Rows)
            {
                cancellation.ThrowIfCancellationRequested();
                if (row.Fields.Any(value => value.Contains(search, StringComparison.OrdinalIgnoreCase)))
                    matching.Add(row);
            }
            visible = matching.ToArray();
        }

        var columns = report.Columns.Select((name, index) => (name, index))
            .ToDictionary(column => column.name, column => column.index, StringComparer.OrdinalIgnoreCase);
        var comparisons = sort.Where(rule => rule.Column is not null && columns.ContainsKey(rule.Column))
            .Select(rule => BuildComparison(report, visible, columns[rule.Column], rule)).ToArray();
        if (comparisons.Length == 0)
            return visible;

        var compareOther = useEvaluationDefaults &&
            columns.TryGetValue("CandidateGroup", out var group) &&
            columns.TryGetValue("PatternVerdictReason", out var reason) &&
            columns.TryGetValue("AmplitudePct", out var amplitude) &&
            columns.TryGetValue("Ticker", out var ticker)
            ? OtherComparison(group, reason, amplitude, ticker) : null;

        var sorted = visible.ToArray();
        Array.Sort(sorted, (left, right) =>
        {
            foreach (var (rule, comparison) in comparisons)
            {
                if (compareOther is not null &&
                    rule.Column.Equals("CandidateGroup", StringComparison.OrdinalIgnoreCase))
                {
                    var other = compareOther(left, right);
                    if (other.HasValue)
                        return other.Value;
                }

                var result = comparison(left, right);
                if (result != 0)
                    return result;
            }

            return left.Position.CompareTo(right.Position);
        });
        cancellation.ThrowIfCancellationRequested();
        return sorted;
    }

    private static (ReportSort Rule, Comparison<ReportRow> Compare) BuildComparison(
        ReportSnapshot report, ReportRow[] rows, int column, ReportSort rule)
    {
        var ordered = (rule.OrderedValues ?? []).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select((value, index) => (value, index))
            .ToDictionary(item => item.value, item => item.index, StringComparer.OrdinalIgnoreCase);
        var sample = report.Rows.Select(row => row[column]).Where(HasValue).Take(32).ToArray();
        var kind = ordered.Count != 0 || rule.Column.Equals("Ticker", StringComparison.OrdinalIgnoreCase)
            ? CellKind.Text : InferKind(sample);

        if (kind == CellKind.Date)
        {
            var keys = new DateTimeOffset?[report.Rows.Length];
            foreach (var row in rows)
                keys[row.Position] = DateValue(row[column]);
            return (rule, (left, right) => Compare(keys[left.Position], keys[right.Position], rule.Descending));
        }

        if (kind == CellKind.Number)
        {
            var keys = new decimal?[report.Rows.Length];
            foreach (var row in rows)
                keys[row.Position] = NumberValue(row[column]);
            return (rule, (left, right) => Compare(keys[left.Position], keys[right.Position], rule.Descending));
        }

        return (rule, (left, right) =>
        {
            var a = left[column];
            var b = right[column];
            if (ordered.Count != 0)
            {
                var byRank = ordered.GetValueOrDefault(a, int.MaxValue)
                    .CompareTo(ordered.GetValueOrDefault(b, int.MaxValue));
                if (byRank != 0)
                    return rule.Descending ? -byRank : byRank;
            }
            return CompareText(a, b, rule.Descending);
        });
    }

    private static Func<ReportRow, ReportRow, int?> OtherComparison(int group, int reason, int amplitude, int ticker) =>
        (left, right) =>
        {
            if (!left[group].Equals("Other", StringComparison.OrdinalIgnoreCase) ||
                !right[group].Equals("Other", StringComparison.OrdinalIgnoreCase))
                return null;

            var byPattern = IsBellUp(right[reason]).CompareTo(IsBellUp(left[reason]));
            if (byPattern != 0)
                return byPattern;
            var byAmplitude = Compare(NumberValue(left[amplitude]), NumberValue(right[amplitude]), descending: true);
            return byAmplitude != 0 ? byAmplitude : CompareText(left[ticker], right[ticker], descending: false);
        };

    private static bool IsBellUp(string value)
    {
        var reason = value.TrimStart();
        if (reason.StartsWith("Reason=", StringComparison.OrdinalIgnoreCase))
            reason = reason["Reason=".Length..].TrimStart();
        return reason.StartsWith("BellUp confirmed on ", StringComparison.OrdinalIgnoreCase);
    }

    private static CellKind InferKind(string[] sample)
    {
        if (sample.Length == 0)
            return CellKind.Text;
        if (sample.All(value => NumberValue(value).HasValue))
            return CellKind.Number;
        return sample.All(value => DateValue(value).HasValue) ? CellKind.Date : CellKind.Text;
    }

    private static bool HasValue(string value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Equals("n/a", StringComparison.OrdinalIgnoreCase)
        && !value.Equals("—", StringComparison.Ordinal);

    private static int Compare<T>(T? left, T? right, bool descending) where T : struct, IComparable<T>
    {
        if (left is null)
            return right is null ? 0 : 1;
        if (right is null)
            return -1;
        return descending ? right.Value.CompareTo(left.Value) : left.Value.CompareTo(right.Value);
    }

    private static int CompareText(string left, string right, bool descending)
    {
        if (!HasValue(left))
            return HasValue(right) ? 1 : 0;
        if (!HasValue(right))
            return -1;
        return descending ? StringComparer.OrdinalIgnoreCase.Compare(right, left) :
            StringComparer.OrdinalIgnoreCase.Compare(left, right);
    }

    private static decimal? NumberValue(string value)
    {
        var number = value.Trim().TrimEnd('%').TrimEnd();
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint |
            NumberStyles.AllowExponent;
        if (decimal.TryParse(number, style, CultureInfo.InvariantCulture, out var result))
            return result;
        if (!number.Contains('.') && number.Count(character => character == ',') == 1 &&
            decimal.TryParse(number.Replace(',', '.'), style, CultureInfo.InvariantCulture, out result))
            return result;
        return null;
    }

    private static DateTimeOffset? DateValue(string value) =>
        value.Length >= 8 && (value.Contains('-') || value.Contains('/')) &&
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time : null;
}
