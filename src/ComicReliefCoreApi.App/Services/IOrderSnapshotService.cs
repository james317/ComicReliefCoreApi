using ComicReliefCoreApi.Api.Models.Dcbs;

namespace ComicReliefCoreApi.App.Services;

public record OrderSnapshotStatus(int OrderCount, int TotalLineCount, DateTime? LastSyncedAt);

/// <summary>
/// One ordered item, every detail on file. ProductUrl/Publisher/ThumbnailUrl (the "enriched"
/// fields) are a best-effort cross-reference against whatever's currently solicited
/// (IDcbsSolicitationStore, matched by product code) - populated whenever the title is still
/// in this month's (or a recent) crawl, null otherwise (an older item that's rotated off the
/// solicited catalog). ThumbnailUrl falls back to the one scraped directly off the order page
/// itself (DcbsOrderSnapshotLine.ThumbnailUrl) when there's no solicitation match, so a cover
/// image is almost always available regardless.
/// </summary>
public record OrderedItemSearchResult(
    string OrderId,
    DateOnly? OrderDate,
    string ProductCode,
    string Title,
    int? Quantity,
    decimal? UnitPrice,
    DcbsShipmentStatus? Status,
    string? ThumbnailUrl,
    string? ProductUrl,
    string? Publisher);

/// <summary>
/// Errors are only ever about the sync call that just ran - never persisted, since a failed
/// order just leaves its last-known lines in place. NewFirstIssues is what
/// IPullListService.DetectAndTrackNewFirstIssuesAsync found and (attempted to) track this
/// run, run automatically as part of every sync so a new series debut gets caught the moment
/// its order lands rather than waiting to be noticed by hand.
/// </summary>
public record OrderSyncResult(
    OrderSnapshotStatus Status,
    IReadOnlyDictionary<string, string> OrderErrors,
    IReadOnlyList<NewFirstIssueDetection> NewFirstIssues);

/// <summary>
/// One cart line, and whatever already-ordered lines look like the same item - empty when
/// nothing matched. ProductCode/Quantity are only known when the cart came from a PDF or
/// screenshot. Warning: set when a screenshot line couldn't be confirmed against the
/// solicitations (OCR may have misread it) - worth checking by eye.
/// </summary>
public record CartLineCheckResult(
    string PastedLine,
    IReadOnlyList<OrderedItemSearchResult> PossibleDuplicates,
    string? ProductCode = null,
    int? Quantity = null,
    string? Warning = null);

/// <summary>
/// Persists the user's DCBS order history so a candidates rescan can flag "this matches
/// your pull list and isn't in anything you've ordered" - checked against every synced
/// order, not just the latest. Real gap this closes: a variant cover of an issue already
/// ordered can get solicited again later in a different cycle; comparing against only the
/// most recent order misses that it's already covered, and the user re-orders a duplicate.
/// </summary>
public interface IOrderSnapshotService
{
    /// <summary>Fetches up to maxOrders most recent orders from /account/orders and upserts each into the stored history (existing orders are refreshed, not duplicated).</summary>
    Task<OrderSyncResult> SyncRecentAsync(int maxOrders = 24, CancellationToken ct = default);

    Task<OrderSnapshotStatus> GetStatusAsync(CancellationToken ct = default);

    /// <summary>
    /// The most recently placed order's id and "Order Date" - the reference point for the
    /// Solicitations page's "new since I built my order" view. Passed through from
    /// IDcbsClient.GetMostRecentOrderDateAsync rather than derived from the synced snapshot,
    /// since the snapshot stores line items, not order-level metadata like a placement date.
    /// </summary>
    Task<DcbsOrderDateInfo?> GetMostRecentOrderDateAsync(CancellationToken ct = default);

    /// <summary>
    /// Every synced order line whose title contains term, across every order ever synced -
    /// "did I already order something like this, and what were the details" (price, quantity,
    /// shipment status, order date). Never touches DCBS itself - purely a query against
    /// whatever the last "Sync Order History" already pulled in.
    /// </summary>
    Task<IReadOnlyList<OrderedItemSearchResult>> SearchAsync(string term, CancellationToken ct = default);

    /// <summary>
    /// Real incident this exists for: DCBS's own "Create Order from Pull List" page matched a
    /// title the user had already bought in a separate order (the sticky pull list had picked
    /// it up automatically after that purchase - see docs/BACKLOG.md's 10/10/2026 entry), and
    /// submitting the cart as a new order duplicated it rather than catching the overlap, with
    /// no way to undo it after the fact. The app can't read DCBS's live cart itself (session-
    /// routing - see docs/ORDERING-PROCESS.md), so this takes the cart's contents pasted by
    /// hand instead: one line per item, however messy (title plus whatever price/qty/cover text
    /// came along with it), and checks each against every synced order line: same series and
    /// exact issue number within the series' current volume for numbered issues, a forgiving
    /// whole-text match for TPs/HCs/magazines with no number.
    /// </summary>
    Task<IReadOnlyList<CartLineCheckResult>> CheckCartForDuplicatesAsync(
        IReadOnlyList<string> pastedLines, CancellationToken ct = default);

    /// <summary>
    /// Same check, reading the items (title, product code, quantity) off a DCBS cart page: a
    /// text-layer PDF (DcbsCartPdfParser), or a screenshot picture / picture-only PDF via OCR
    /// (ICartImageReader), whose product codes are confirmed or corrected against the
    /// solicitation list. Empty when no cart items were found.
    /// </summary>
    /// <exception cref="InvalidDataException">Not a PDF or picture that could be read.</exception>
    Task<IReadOnlyList<CartLineCheckResult>> CheckCartFileAsync(byte[] file, CancellationToken ct = default);

    /// <summary>
    /// The last cart checked (see ICheckedCartStore), checked again against current order
    /// history without re-saving it - how the Cart Check page shows a result for a PDF sent by
    /// the iPhone Shortcut, which posts the file and then just opens the page. Null if no cart
    /// has been checked yet.
    /// </summary>
    Task<SavedCartCheck?> RecheckSavedCartAsync(CancellationToken ct = default);
}

public record SavedCartCheck(DateTime CheckedAt, IReadOnlyList<CartLineCheckResult> Results);

/// <summary>DCBS bounced the stored session cookie to its login page - nothing could be synced. The fix is a fresh cookie on the DCBS Session tab.</summary>
public sealed class DcbsSessionExpiredException : Exception
{
    public DcbsSessionExpiredException()
        : base("Your DCBS session has expired, so nothing was synced. Paste a fresh cookie on the DCBS Session tab, then sync again.")
    {
    }
}
