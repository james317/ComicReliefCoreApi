using ComicReliefCoreApi.Api.Models;
using ComicReliefCoreApi.Api.Models.Dcbs;
using ComicReliefCoreApi.Api.Services;

namespace ComicReliefCoreApi.App.Services;

/// <summary>
/// "Have I already ordered this issue (any cover)?" over synced order history, keyed by series
/// name + exact issue number within the series' current run. Shared by Cart Check (duplicate
/// warnings) and the Candidates/Solicitations cards' "Ordered" line, which until 12/14/2026
/// only matched exact product codes - so a late variant of an issue ordered from an earlier
/// month's catalog (Odin #7 Cvr D in December after Cvr A in November; a relisted Vampirella
/// (2026) #5 store-exclusive bundle) read "Not ordered yet".
/// </summary>
public sealed class OrderedIssueIndex
{
    private const int MinSeriesKeyLength = 4;

    // Where the series' current volume begins in order history: the last time its issue
    // numbers dropped back to #1 or #2 (a relaunch). Confirmed live 11/15/2026: matching across
    // volumes flagged "Vampirella (2026) #10" as a duplicate of the 2025 run's #10 (and #9 the
    // month before) - the series relaunched at #1 in February 2026, so nothing ordered before
    // that can be the same book. Only a drop to a low number counts, so a late variant reorder
    // of an older issue doesn't split the run.
    private const int RelaunchMaxIssue = 2;

    private readonly Dictionary<string, List<DcbsOrderSnapshotLine>> _bySeries;

    /// <param name="lines">All synced order lines; cancelled ones and lines with no "#&lt;number&gt;" are ignored.</param>
    public OrderedIssueIndex(IEnumerable<DcbsOrderSnapshotLine> lines)
    {
        _bySeries = lines
            .Where(l => l.Status != DcbsShipmentStatus.Cancelled && IssueNumberParser.TryParseWholeIssueNumber(l.Title) is not null)
            .GroupBy(l => CartItemIdentity.SeriesKey(l.Title))
            .ToDictionary(g => g.Key, g => g.ToList());
    }

    /// <summary>
    /// Order lines for the same series and exact issue number as <paramref name="title"/>, within
    /// the series' current run. Exact on both because looser matching paired "#10" with "#1005"
    /// and "Vampirella" with "Vampirella Paradise" (confirmed live). Empty for a title with no
    /// issue number, or one that is itself a relaunch (#1/#2 of a run already past that).
    /// </summary>
    public IReadOnlyList<DcbsOrderSnapshotLine> FindSameIssue(string title)
    {
        var issue = IssueNumberParser.TryParseWholeIssueNumber(title);
        if (issue is null)
        {
            return [];
        }
        var seriesKey = CartItemIdentity.SeriesKey(title);
        if (seriesKey.Length < MinSeriesKeyLength || !_bySeries.TryGetValue(seriesKey, out var history))
        {
            return [];
        }
        if (RunStartOrderId(history, issue.Value) is not { } runStart)
        {
            return [];
        }
        return history
            .Where(l => IssueNumberParser.TryParseWholeIssueNumber(l.Title) == issue && OrderIdNumber(l) >= runStart)
            .ToList();
    }

    private static long OrderIdNumber(DcbsOrderSnapshotLine line) =>
        long.TryParse(line.OrderId, out var n) ? n : 0;

    private static bool IsRelaunch(int issue, int runMax) => issue <= RelaunchMaxIssue && issue < runMax - 1;

    private static long? RunStartOrderId(IReadOnlyList<DcbsOrderSnapshotLine> seriesHistory, int issue)
    {
        long runStart = 0;
        int? runMax = null;
        foreach (var line in seriesHistory
            .OrderBy(OrderIdNumber)
            .ThenBy(l => IssueNumberParser.TryParseWholeIssueNumber(l.Title)))
        {
            var n = IssueNumberParser.TryParseWholeIssueNumber(line.Title)!.Value;
            if (runMax is { } max && IsRelaunch(n, max))
            {
                runStart = OrderIdNumber(line);
                runMax = n;
            }
            else
            {
                runMax = Math.Max(runMax ?? n, n);
            }
        }
        return runMax is { } currentMax && IsRelaunch(issue, currentMax) ? null : runStart;
    }
}
