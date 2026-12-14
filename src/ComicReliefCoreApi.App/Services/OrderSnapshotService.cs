using System.Collections.Concurrent;
using ComicReliefCoreApi.Api.Models;
using ComicReliefCoreApi.Api.Models.Dcbs;
using ComicReliefCoreApi.Api.Services;
using ComicReliefCoreApi.Api.Services.Dcbs;
using Microsoft.Extensions.Logging;

namespace ComicReliefCoreApi.App.Services;

public class OrderSnapshotService : IOrderSnapshotService
{
    // Same reasoning as SolicitationService.MaxConcurrentCrawls - polite to DCBS, still
    // much faster than sequential for the ~20 order pages this account currently has.
    private const int MaxConcurrentOrderFetches = 4;

    private readonly IDcbsClient _dcbs;
    private readonly IDcbsOrderSnapshotStore _store;
    private readonly IDcbsSolicitationStore _solicitationStore;
    private readonly IPullListService _pullList;
    private readonly ICheckedCartStore _checkedCart;
    private readonly ICartImageReader _imageReader;
    private readonly ILogger<OrderSnapshotService> _logger;

    public OrderSnapshotService(
        IDcbsClient dcbs, IDcbsOrderSnapshotStore store, IDcbsSolicitationStore solicitationStore,
        IPullListService pullList, ICheckedCartStore checkedCart, ICartImageReader imageReader,
        ILogger<OrderSnapshotService> logger)
    {
        _imageReader = imageReader;
        _dcbs = dcbs;
        _store = store;
        _solicitationStore = solicitationStore;
        _pullList = pullList;
        _checkedCart = checkedCart;
        _logger = logger;
    }

    public async Task<OrderSyncResult> SyncRecentAsync(int maxOrders = 24, CancellationToken ct = default)
    {
        var orderIds = await _dcbs.GetRecentOrderIdsAsync(maxOrders, ct);
        if (orderIds.Count == 0 && !await _dcbs.IsSessionValidAsync(ct))
        {
            // An expired cookie gets DCBS's login page instead of /account/orders - zero order
            // ids, nothing fetched. Without this the sync "succeeded" and reported the stored
            // order count as if it were fresh (11/21/2026).
            throw new DcbsSessionExpiredException();
        }
        var orderDates = await _dcbs.GetOrderDatesAsync(ct);
        var errors = new ConcurrentDictionary<string, string>();
        var fetched = new ConcurrentDictionary<string, IReadOnlyList<DcbsOrderLine>>();
        var syncedAt = DateTime.UtcNow;

        // Fetching concurrently is safe (no shared mutable state); persisting is not - see
        // SolicitationService.RefreshAsync for why writes to the Scoped DbContext have to
        // happen sequentially, one order at a time, after all fetches complete.
        using var throttle = new SemaphoreSlim(MaxConcurrentOrderFetches);
        var tasks = orderIds.Select(async orderId =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                fetched[orderId] = await _dcbs.GetOrderLinesAsync(orderId, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch order {OrderId} - leaving its last known lines in place", orderId);
                errors[orderId] = ex.Message;
            }
            finally
            {
                throttle.Release();
            }
        });
        await Task.WhenAll(tasks);

        foreach (var (orderId, lines) in fetched)
        {
            DateOnly? orderDate = orderDates.TryGetValue(orderId, out var d) ? d : null;
            await _store.UpsertOrderAsync(orderId, lines, orderDate, syncedAt, ct);
        }

        var newFirstIssues = await _pullList.DetectAndTrackNewFirstIssuesAsync(ct);

        var status = await GetStatusAsync(ct);
        return new OrderSyncResult(status, errors.ToDictionary(kv => kv.Key, kv => kv.Value), newFirstIssues);
    }

    public async Task<OrderSnapshotStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var (orderCount, totalLineCount, lastSyncedAt) = await _store.GetStatusAsync(ct);
        return new OrderSnapshotStatus(orderCount, totalLineCount, lastSyncedAt);
    }

    public async Task<DcbsOrderDateInfo?> GetMostRecentOrderDateAsync(CancellationToken ct = default)
    {
        try
        {
            var live = await _dcbs.GetMostRecentOrderDateAsync(ct);
            if (live is not null)
            {
                return live;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Live most-recent-order lookup failed - falling back to synced orders");
        }

        // DCBS unreachable or the session expired (its login page has no order rows): use the
        // newest order already synced rather than claiming no order exists at all.
        var latest = (await _store.GetAllFullLinesAsync(ct))
            .Where(l => l.OrderDate is not null)
            .OrderByDescending(l => l.OrderDate)
            .ThenByDescending(l => l.OrderId, StringComparer.Ordinal)
            .FirstOrDefault();
        return latest is null ? null : new DcbsOrderDateInfo(latest.OrderId, latest.OrderDate!.Value);
    }

    public async Task<IReadOnlyList<OrderedItemSearchResult>> SearchAsync(string term, CancellationToken ct = default)
    {
        var lines = await _store.SearchLinesAsync(term, ct);
        var solicited = await _solicitationStore.GetAllAsync(ct);
        // Last-write-wins on a duplicate product code (a relisted item can appear more than
        // once across categories) - fine here, any one match is equally good for a details
        // lookup, unlike SolicitationService's own matching which cares about every listing.
        var byProductCode = solicited.ToDictionary(
            s => s.Item.ProductCode.ToUpperInvariant(), s => s, StringComparer.Ordinal);

        return lines.Select(l =>
        {
            byProductCode.TryGetValue(l.ProductCode.ToUpperInvariant(), out var match);
            return new OrderedItemSearchResult(
                l.OrderId,
                l.OrderDate,
                l.ProductCode,
                l.Title,
                l.Quantity,
                l.UnitPrice,
                l.Status,
                match.Item?.ThumbnailUrl ?? l.ThumbnailUrl,
                match.Item?.ProductUrl,
                match.Publisher);
        }).ToList();
    }

    // Below this length a normalized fragment ("1", "Qty", a lone cover letter) is a substring
    // of nearly every title on file - matching it would flood every pasted line with bogus
    // duplicates instead of the real ones. Real series/issue titles normalize to well past
    // this; nothing legitimate gets excluded by it.
    private const int MinNormalizedLengthToMatch = 4;

    private static long OrderIdNumber(DcbsOrderSnapshotLine line) =>
        long.TryParse(line.OrderId, out var n) ? n : 0;

    // Where the series' current volume begins in order history: the last time its issue
    // numbers dropped back to #1 or #2 (a relaunch). Confirmed live 11/15/2026: matching across
    // volumes flagged "Vampirella (2026) #10" as a duplicate of the 2025 run's #10 (and #9 the
    // month before) - the series relaunched at #1 in February 2026, so nothing ordered before
    // that can be the same book. Only a drop to a low number counts, so a late variant reorder
    // of an older issue doesn't split the run. Returns null when the pasted issue is itself a
    // relaunch (#1/#2 against a run already past that), where nothing on file can match it.
    private const int RelaunchMaxIssue = 2;

    private static bool IsRelaunch(int issue, int runMax) => issue <= RelaunchMaxIssue && issue < runMax - 1;

    private static long? RunStartOrderId(IReadOnlyList<DcbsOrderSnapshotLine> seriesHistory, int pastedIssue)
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
        return runMax is { } currentMax && IsRelaunch(pastedIssue, currentMax) ? null : runStart;
    }

    // Lines with a "#<number>" match on series name plus exact issue number, within the series'
    // current run. An exact issue number is required because Normalize() would otherwise make
    // "#10" a character prefix of "#1005" (confirmed live 10/18/2026), and an exact series name
    // because a looser prefix match let "Superman" pair with "Batman Superman Worlds Finest" and
    // "Vampirella" with "Vampirella Paradise". Cancelled lines never count - you don't have them.
    private static IEnumerable<DcbsOrderSnapshotLine> FindAlreadyOrdered(string pastedLine, IReadOnlyList<DcbsOrderSnapshotLine> allLines)
    {
        var live = allLines.Where(l => l.Status != DcbsShipmentStatus.Cancelled).ToList();
        var pastedIssue = IssueNumberParser.TryParseWholeIssueNumber(pastedLine);
        if (pastedIssue is null)
        {
            // A TP/HC/omnibus/magazine with no "#<number>" - whole-text match, same idiom
            // PullListService.FindKnownOrRecentPurchaseAsync uses for "is this the same item".
            var normalizedPasted = TitleNormalizer.Normalize(pastedLine);
            if (normalizedPasted.Length < MinNormalizedLengthToMatch)
            {
                return [];
            }
            return live.Where(l =>
            {
                var normalizedOrdered = TitleNormalizer.Normalize(l.Title);
                return normalizedOrdered.Length >= MinNormalizedLengthToMatch
                    && (normalizedPasted.Contains(normalizedOrdered, StringComparison.Ordinal)
                        || normalizedOrdered.Contains(normalizedPasted, StringComparison.Ordinal));
            });
        }

        var seriesKey = CartItemIdentity.SeriesKey(pastedLine);
        if (seriesKey.Length < MinNormalizedLengthToMatch)
        {
            return [];
        }
        var seriesHistory = live
            .Where(l => IssueNumberParser.TryParseWholeIssueNumber(l.Title) is not null && CartItemIdentity.SeriesKey(l.Title) == seriesKey)
            .ToList();
        if (RunStartOrderId(seriesHistory, pastedIssue.Value) is not { } runStart)
        {
            return [];
        }
        return seriesHistory.Where(l =>
            IssueNumberParser.TryParseWholeIssueNumber(l.Title) == pastedIssue && OrderIdNumber(l) >= runStart);
    }

    public Task<IReadOnlyList<CartLineCheckResult>> CheckCartForDuplicatesAsync(
        IReadOnlyList<string> pastedLines, CancellationToken ct = default) =>
        CheckCartLinesAsync(pastedLines.Select(l => (l, (string?)null, (int?)null, (string?)null)).ToList(), ct);

    public async Task<IReadOnlyList<CartLineCheckResult>> CheckCartFileAsync(byte[] file, CancellationToken ct = default)
    {
        IReadOnlyList<(string, string?, int?, string?)> lines;
        if (file.Length >= 4 && file[0] == '%' && file[1] == 'P' && file[2] == 'D' && file[3] == 'F')
        {
            var items = DcbsCartPdfParser.Parse(new MemoryStream(file));
            lines = items.Count > 0
                ? items.Select(i => (i.Title, i.ProductCode, i.Quantity, (string?)null)).ToList()
                // No text layer to read (e.g. a screenshot saved into a PDF as a picture): OCR it.
                : await ConfirmScannedItemsAsync(await _imageReader.ReadPdfAsPicturesAsync(file, ct), ct);
        }
        else
        {
            lines = await ConfirmScannedItemsAsync(await _imageReader.ReadImageAsync(file, ct), ct);
        }
        return await CheckCartLinesAsync(lines, ct);
    }

    // OCR'd cart lines, each matched to the solicited item it really is: exact product code;
    // else the nearest solicited code within two misread characters (unique best only); else
    // a solicited title that normalizes the same. A match swaps in the solicitation's own
    // title and code (no OCR typos downstream). No match keeps what OCR read, with a warning.
    private async Task<IReadOnlyList<(string, string?, int?, string?)>> ConfirmScannedItemsAsync(
        IReadOnlyList<DcbsCartPdfItem> items, CancellationToken ct)
    {
        var solicited = (await _solicitationStore.GetAllAsync(ct))
            .Select(s => (Code: s.Item.ProductCode.ToUpperInvariant(), s.Item.Title))
            .DistinctBy(s => s.Code)
            .ToList();
        var byCode = solicited.ToDictionary(s => s.Code, s => s.Title, StringComparer.Ordinal);

        var lines = new List<(string, string?, int?, string?)>();
        foreach (var item in items)
        {
            (string Code, string Title)? match = null;
            if (item.ProductCode is { } code)
            {
                if (byCode.TryGetValue(code, out var exactTitle))
                {
                    match = (code, exactTitle);
                }
                else
                {
                    var nearest = solicited
                        .Where(s => Math.Abs(s.Code.Length - code.Length) <= 1)
                        .Select(s => (s.Code, s.Title, Distance: EditDistance(s.Code, code)))
                        .Where(s => s.Distance <= 2)
                        .OrderBy(s => s.Distance)
                        .ToList();
                    if (nearest.Count > 0 && (nearest.Count == 1 || nearest[1].Distance > nearest[0].Distance))
                    {
                        match = (nearest[0].Code, nearest[0].Title);
                    }
                }
            }
            if (match is null && item.Title.Length > 0)
            {
                var normalized = TitleNormalizer.Normalize(item.Title);
                var byTitle = solicited.Where(s => TitleNormalizer.Normalize(s.Title) == normalized).ToList();
                if (byTitle.Count == 1)
                {
                    match = (byTitle[0].Code, byTitle[0].Title);
                }
            }

            // The quantity box rarely OCRs, so quantity comes from Total / Price; when neither
            // reads, assume the usual 1 copy but say so rather than guess silently.
            var quantity = item.Quantity ?? 1;
            var quantityNote = item.Quantity is null ? "Quantity couldn't be read from the screenshot - assumed 1." : null;

            lines.Add(match is { } m
                ? (m.Title, m.Code, quantity, quantityNote)
                : (item.Title.Length > 0 ? item.Title : item.ProductCode!, item.ProductCode, quantity,
                    "Read from the screenshot but not matched to anything DCBS is soliciting - it may have been misread; check it against your cart."
                    + (quantityNote is null ? "" : " " + quantityNote)));
        }
        return lines;
    }

    private static int EditDistance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }
            previous = current;
        }
        return previous[b.Length];
    }

    public async Task<SavedCartCheck?> RecheckSavedCartAsync(CancellationToken ct = default)
    {
        var saved = await _checkedCart.GetAsync(ct);
        if (saved.Count == 0)
        {
            return null;
        }
        var results = await CheckCartLinesAsync(
            saved.Select(l => (l.Title, l.ProductCode, l.Quantity, l.Warning)).ToList(), ct, saveAsCheckedCart: false);
        return new SavedCartCheck(saved[0].CheckedAt, results);
    }

    private async Task<IReadOnlyList<CartLineCheckResult>> CheckCartLinesAsync(
        IReadOnlyList<(string Line, string? ProductCode, int? Quantity, string? Warning)> cartLines, CancellationToken ct,
        bool saveAsCheckedCart = true)
    {
        var allLines = await _store.GetAllFullLinesAsync(ct);
        var solicited = await _solicitationStore.GetAllAsync(ct);
        var byProductCode = solicited.ToDictionary(
            s => s.Item.ProductCode.ToUpperInvariant(), s => s, StringComparer.Ordinal);

        var results = new List<CartLineCheckResult>();
        foreach (var (rawLine, productCode, quantity, warning) in cartLines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var matches = FindAlreadyOrdered(line, allLines)
                .Select(l =>
                {
                    byProductCode.TryGetValue(l.ProductCode.ToUpperInvariant(), out var match);
                    return new OrderedItemSearchResult(
                        l.OrderId, l.OrderDate, l.ProductCode, l.Title, l.Quantity, l.UnitPrice, l.Status,
                        match.Item?.ThumbnailUrl ?? l.ThumbnailUrl, match.Item?.ProductUrl, match.Publisher);
                })
                .OrderByDescending(m => m.OrderDate)
                .ToList();

            results.Add(new CartLineCheckResult(rawLine, matches, productCode, quantity, warning));
        }

        // Kept as "the last cart checked" so the Candidates tab can mark what's in it - but not
        // when nothing was read (an unrecognized PDF), which would wipe a real saved cart.
        if (saveAsCheckedCart && results.Count > 0)
        {
            var checkedAt = DateTime.UtcNow;
            await _checkedCart.ReplaceAsync(results
                .Select(r => new CheckedCartLine { Title = r.PastedLine.Trim(), ProductCode = r.ProductCode, Quantity = r.Quantity, Warning = r.Warning, CheckedAt = checkedAt })
                .ToList(), ct);
        }

        return results;
    }
}
