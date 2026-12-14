using ComicReliefCoreApi.App.Services;
using ComicReliefCoreApi.Services;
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
    private readonly CartUploadLog _uploads;

    public OrdersController(IOrderSnapshotService orders, CartUploadLog uploads)
    {
        _orders = orders;
        _uploads = uploads;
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

    public sealed record CheckedCartResponse(
        DateTime? CheckedAt, IReadOnlyList<CartLineCheckResult> Results, CartUploadAttempt? LastUpload);

    /// <summary>
    /// The last checked cart, checked again (see IOrderSnapshotService.RecheckSavedCartAsync),
    /// plus the most recent PDF upload attempt so the page can say when one failed. CheckedAt is
    /// null and Results empty when no cart has been checked yet.
    /// </summary>
    [HttpGet("checked-cart")]
    public async Task<ActionResult<CheckedCartResponse>> CheckedCart(CancellationToken cancellationToken)
    {
        var check = await _orders.RecheckSavedCartAsync(cancellationToken);
        return Ok(new CheckedCartResponse(
            check?.CheckedAt, check?.Results ?? Array.Empty<CartLineCheckResult>(), _uploads.Last));
    }

    /// <summary>
    /// Same check from a DCBS cart page instead of pasted text: a Safari full-page PDF, or a
    /// screenshot picture (PNG/JPEG/HEIC, read by OCR - see IOrderSnapshotService.CheckCartFileAsync;
    /// the route keeps its "-pdf" name since the iPhone Shortcut posts to it). Takes the file either as a multipart form field named "file" (the
    /// Cart Check page) or as the raw request body (the iPhone Shortcut's "Request Body: File"
    /// setting, 12/14/2026) - read by hand rather than via an IFormFile parameter, which would
    /// make [ApiController] reject a non-form body with 415.
    /// </summary>
    [HttpPost("check-cart-pdf")]
    [RequestSizeLimit(50_000_000)]
    public async Task<ActionResult<IReadOnlyList<CartLineCheckResult>>> CheckCartPdf(CancellationToken cancellationToken)
    {
        var pdf = new MemoryStream();
        string? contentType = Request.ContentType;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(cancellationToken);
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is not null)
            {
                contentType = file.ContentType;
                await file.CopyToAsync(pdf, cancellationToken);
            }
        }
        else
        {
            await Request.Body.CopyToAsync(pdf, cancellationToken);
        }

        ActionResult<IReadOnlyList<CartLineCheckResult>> Fail(string error)
        {
            _uploads.Record(new CartUploadAttempt(DateTime.UtcNow, contentType, pdf.Length, false, error));
            return BadRequest(error);
        }

        if (pdf.Length == 0)
        {
            return Fail("File is required.");
        }
        try
        {
            var results = await _orders.CheckCartFileAsync(pdf.ToArray(), cancellationToken);
            if (results.Count == 0)
            {
                return Fail("No cart items found - is it a DCBS cart page (full-page PDF or screenshot)?");
            }
            _uploads.Record(new CartUploadAttempt(DateTime.UtcNow, contentType, pdf.Length, true, null));
            return Ok(results);
        }
        catch (InvalidDataException ex)
        {
            return Fail(ex.Message);
        }
    }
}

public sealed record CheckCartRequest(string CartText);
