using ComicReliefCoreApi.App.Services;
using Microsoft.AspNetCore.Mvc;

namespace ComicReliefCoreApi.Controllers;

/// <summary>
/// Syncs the user's DCBS order history so candidates can flag "matches your pull list,
/// not in anything you've ordered" - checked against every synced order, not just the
/// most recent one. See IOrderSnapshotService for why that distinction is real: a
/// different cover of an already-ordered issue can get resolicited later, and comparing
/// against only the latest order misses that it's already covered.
/// </summary>
[ApiController]
[Route("api/orders")]
public sealed class OrdersController : ControllerBase
{
    private readonly IOrderSnapshotService _orders;

    public OrdersController(IOrderSnapshotService orders)
    {
        _orders = orders;
    }

    /// <summary>Fetches up to maxOrders most recent orders from DCBS and upserts each into the stored history (default 24 - comfortably covers this account's entire ~20-order lifetime).</summary>
    [HttpPost("sync-recent")]
    public async Task<ActionResult<OrderSyncResult>> SyncRecent([FromQuery] int? maxOrders, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _orders.SyncRecentAsync(maxOrders ?? 24, cancellationToken));
        }
        catch (DcbsSessionExpiredException ex)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpGet("status")]
    public async Task<ActionResult<OrderSnapshotStatus>> Status(CancellationToken cancellationToken)
    {
        return Ok(await _orders.GetStatusAsync(cancellationToken));
    }

    /// <summary>The most recently placed order's id/date, for the Solicitations page's "new since I built my order" view. Null if no orders exist.</summary>
    [HttpGet("most-recent-date")]
    public async Task<ActionResult> MostRecentDate(CancellationToken cancellationToken)
    {
        return Ok(await _orders.GetMostRecentOrderDateAsync(cancellationToken));
    }

    /// <summary>Full-detail search across every synced order's line items - see IOrderSnapshotService.SearchAsync. Never touches DCBS itself.</summary>
    [HttpGet("search")]
    public async Task<ActionResult<IReadOnlyList<OrderedItemSearchResult>>> Search(
        [FromQuery] string term, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(term))
        {
            return BadRequest("term is required.");
        }

        return Ok(await _orders.SearchAsync(term, cancellationToken));
    }

    /// <summary>
    /// One line per item, pasted straight from whatever's about to go in the DCBS cart -
    /// see IOrderSnapshotService.CheckCartForDuplicatesAsync for why this exists and why
    /// it can't just read the live cart itself. Never touches DCBS - purely a check against
    /// already-synced order history.
    /// </summary>
    [HttpPost("check-cart")]
    public async Task<ActionResult<IReadOnlyList<CartLineCheckResult>>> CheckCart(
        [FromBody] CheckCartRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.CartText))
        {
            return BadRequest("cartText is required.");
        }

        var lines = request.CartText.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return Ok(await _orders.CheckCartForDuplicatesAsync(lines, cancellationToken));
    }

    /// <summary>The last checked cart, checked again - see IOrderSnapshotService.RecheckSavedCartAsync. 404 when no cart has been checked.</summary>
    [HttpGet("checked-cart")]
    public async Task<ActionResult<SavedCartCheck>> CheckedCart(CancellationToken cancellationToken)
    {
        var check = await _orders.RecheckSavedCartAsync(cancellationToken);
        return check is null ? NotFound() : Ok(check);
    }

    /// <summary>Same check from a printed DCBS cart page (a Safari full-page PDF) instead of pasted text - see DcbsCartPdfParser.</summary>
    [HttpPost("check-cart-pdf")]
    [RequestSizeLimit(50_000_000)]
    public async Task<ActionResult<IReadOnlyList<CartLineCheckResult>>> CheckCartPdf(
        IFormFile? file, CancellationToken cancellationToken)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest("File is required.");
        }

        try
        {
            await using var stream = file.OpenReadStream();
            var results = await _orders.CheckCartPdfAsync(stream, cancellationToken);
            return results.Count == 0
                ? BadRequest("No cart items found in that PDF - is it a printed DCBS cart page?")
                : Ok(results);
        }
        catch (InvalidDataException ex)
        {
            return BadRequest(ex.Message);
        }
    }
}

public sealed record CheckCartRequest(string CartText);
