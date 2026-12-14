namespace ComicReliefCoreApi.Services;

/// <summary>One attempt to upload a cart PDF to check-cart-pdf - what arrived and how it went.</summary>
public sealed record CartUploadAttempt(DateTime At, string? ContentType, long Bytes, bool Succeeded, string? Error);

/// <summary>
/// The most recent cart PDF upload, kept in memory (a restart forgets it, which is fine). The
/// iPhone Shortcut posts the PDF and then just opens Cart Check, so without this a failed
/// upload was invisible - the page showed the previous cart as if nothing happened
/// (12/14/2026, the first real Shortcut run).
/// </summary>
public sealed class CartUploadLog
{
    private CartUploadAttempt? _last;

    public CartUploadAttempt? Last => Volatile.Read(ref _last);

    public void Record(CartUploadAttempt attempt) => Volatile.Write(ref _last, attempt);
}
