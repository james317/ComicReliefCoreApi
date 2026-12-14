using System.Globalization;
using System.Text.RegularExpressions;
using ComicReliefCoreApi.Api.Models.Dcbs;

namespace ComicReliefCoreApi.Api.Services.Dcbs;

/// <summary>One word Tesseract recognized: pixel box (top-down) and its 0-100 confidence.</summary>
public sealed record OcrWord(string Text, int Left, int Top, int Width, int Height, double Confidence)
{
    public double MidY => Top + Height / 2.0;
}

/// <summary>
/// Reads cart items from the OCR'd words of a DCBS cart page *screenshot* (picture, no text
/// layer) - the counterpart of DcbsCartPdfParser for when iOS hands over an image instead of
/// the PDF. Same page, same columns ("Title / Price / Quantity / Total"), but OCR differs from
/// a text layer in ways that drive this design (measured 12/14/2026 on the real December cart):
/// - Rows are split on each item's "Remove from cart" line (matched on "cart" plus "Remove" or
///   "from", since OCR sometimes garbles one word of it), not on product codes: the codes are
///   the smallest text on the page and OCR occasionally drops one. A row that still ends up
///   with two codes (a whole "Remove from cart" line lost) is split at the first code's line.
/// - Tesseract runs in sparse-text mode (--psm 11): its default page layout analysis merged a
///   title line with the price box beside it and garbled "$3.09" into "83.08".
/// - Product codes are normalized for OCR look-alikes (O/0, I/1, S/5, ...) but still only
///   trusted once the caller confirms them against the solicitation list.
/// - The quantity sits in a white input box that OCR mostly can't read, so quantity falls
///   back to Total / Price (both read at ~95% confidence).
/// Coordinates are pixels; slack scales with the image width (1320px = a 3x iPhone capture).
/// </summary>
public static class DcbsCartImageParser
{
    private const double ReferenceWidth = 1320;
    private const double MinTitleWordConfidence = 40;
    private const double MinQuantityConfidence = 60;
    private const double MinMoneyConfidence = 50;

    private static readonly Regex ProductCodeRegex = new(@"^[A-Z]{3}\d{5,7}[A-Z]?$", RegexOptions.Compiled);
    private static readonly Regex MoneyRegex = new(@"(\d{1,4})[.,](\d{2})", RegexOptions.Compiled);
    private static readonly Regex QuantityRegex = new(@"^\d{1,3}$", RegexOptions.Compiled);
    private static readonly HashSet<string> RowControlWords = new(StringComparer.Ordinal) { "Remove", "from", "cart", "Update" };

    private static readonly Dictionary<char, char> DigitLookAlikes = new()
    {
        ['O'] = '0', ['D'] = '0', ['Q'] = '0', ['I'] = '1', ['L'] = '1', ['Z'] = '2', ['S'] = '5', ['B'] = '8', ['G'] = '6', ['T'] = '7',
    };

    private static readonly Dictionary<char, char> LetterLookAlikes = new()
    {
        ['0'] = 'O', ['1'] = 'I', ['2'] = 'Z', ['5'] = 'S', ['8'] = 'B', ['6'] = 'G',
    };

    public static IReadOnlyList<DcbsCartPdfItem> Parse(IReadOnlyList<OcrWord> words, int imageWidth)
    {
        var slack = 30 * imageWidth / ReferenceWidth;

        // Header row: "Title" with "Price" and "Quantity" (or "Qty") on the same line.
        OcrWord? titleHeader = null, priceHeader = null, quantityHeader = null, totalHeader = null;
        foreach (var candidate in words.Where(w => w.Text == "Title").OrderBy(w => w.Top))
        {
            var line = words.Where(w => SameLine(w, candidate)).ToList();
            priceHeader = line.FirstOrDefault(w => w.Text == "Price");
            quantityHeader = line.FirstOrDefault(w => w.Text is "Quantity" or "Qty");
            if (priceHeader is not null && quantityHeader is not null)
            {
                titleHeader = candidate;
                totalHeader = line.FirstOrDefault(w => w.Text == "Total");
                break;
            }
        }
        double titleX, priceX, quantityX, headerBottom;
        double? totalX;
        if (titleHeader is not null && priceHeader is not null && quantityHeader is not null)
        {
            titleX = titleHeader.Left;
            priceX = priceHeader.Left;
            quantityX = quantityHeader.Left;
            totalX = totalHeader?.Left;
            headerBottom = titleHeader.Top + titleHeader.Height;
        }
        else if (InferColumns(words, slack) is { } inferred)
        {
            // A screenshot scrolled past the header: place the columns from the rows themselves.
            (titleX, priceX, quantityX, totalX) = inferred;
            headerBottom = double.MinValue;
        }
        else
        {
            return [];
        }

        // Everything between the header and the "Cart Total:" line is the cart.
        var body = words.Where(w => w.Top > headerBottom).ToList();
        var cartEnd = body.Where(w => w.Text.StartsWith("Total:", StringComparison.Ordinal))
            .Select(w => (double)w.Top).DefaultIfEmpty(double.MaxValue).Min();
        body = body.Where(w => w.Top < cartEnd).ToList();

        var rowEnds = new List<double>();
        foreach (var cart in body
            .Where(w => w.Text == "cart" && w.Left < priceX
                && body.Any(c => c.Text is "Remove" or "from" && c.Left < w.Left && SameLine(c, w)))
            .OrderBy(w => w.Top))
        {
            var lineBottom = body.Where(c => SameLine(c, cart) && c.Left < priceX).Max(c => c.Top + c.Height);
            if (rowEnds.Count == 0 || cart.Top > rowEnds[^1])
            {
                rowEnds.Add(lineBottom);
            }
        }
        rowEnds = SplitRowsWithTwoCodes(body, rowEnds, headerBottom, priceX - slack);

        var items = new List<DcbsCartPdfItem>();
        double rowTop = headerBottom;
        foreach (var rowBottom in rowEnds)
        {
            var row = body.Where(w => w.MidY > rowTop && w.MidY <= rowBottom).ToList();
            rowTop = rowBottom;

            // Left of the "Title" header is the cover thumbnail, which OCR reads as stray symbols.
            var titleColumn = row.Where(w => w.Left >= titleX - slack && w.Left < priceX - slack).ToList();
            OcrWord? codeWord = null;
            string? code = null;
            foreach (var w in titleColumn)
            {
                if (NormalizeProductCode(w.Text) is { } normalized)
                {
                    codeWord = w;
                    code = normalized;
                    break;
                }
            }

            var title = JoinLines(titleColumn
                .Where(w => w != codeWord
                    && !RowControlWords.Contains(w.Text)
                    && w.Confidence >= MinTitleWordConfidence
                    && (codeWord is null || w.MidY < codeWord.Top)));

            var unitPrice = row
                .Where(w => w.Left >= priceX - slack && w.Left < quantityX - slack && w.Confidence >= MinMoneyConfidence)
                .Select(w => ParseMoney(w.Text)).FirstOrDefault(p => p is not null);
            var total = totalX is { } tx
                ? row.Where(w => w.Left >= tx - slack && w.Confidence >= MinMoneyConfidence).Select(w => ParseMoney(w.Text)).FirstOrDefault(p => p is not null)
                : null;

            int? quantity = row
                .Where(w => w.Left >= quantityX - slack
                    && (totalX is not { } tx2 || w.Left < tx2 - slack)
                    && w.Confidence >= MinQuantityConfidence
                    && QuantityRegex.IsMatch(w.Text))
                .Select(w => (int?)int.Parse(w.Text, CultureInfo.InvariantCulture))
                .FirstOrDefault();
            if (quantity is null && unitPrice is > 0 && total is not null)
            {
                quantity = (int)Math.Round(total.Value / unitPrice.Value, MidpointRounding.AwayFromZero);
            }

            if (title.Length == 0 && code is null)
            {
                continue;
            }
            items.Add(new DcbsCartPdfItem(title, code, quantity, unitPrice));
        }
        return items;
    }

    // Without the header row: the title column starts at the "Remove from cart" links, and the
    // dollar amounts right of them form two columns, Price then Total, with Quantity between.
    private static (double Title, double Price, double Quantity, double? Total)? InferColumns(IReadOnlyList<OcrWord> words, double slack)
    {
        var removes = words.Where(w => w.Text == "Remove" && words.Any(c => c.Text == "cart" && c.Left > w.Left && SameLine(c, w))).ToList();
        if (removes.Count == 0)
        {
            return null;
        }
        var titleX = removes.Min(w => w.Left);
        var money = words
            .Where(w => w.Left > titleX + 10 * slack && w.Confidence >= MinMoneyConfidence && w.Text.Contains('$') && ParseMoney(w.Text) is not null)
            .Select(w => (double)w.Left)
            .Order()
            .ToList();
        if (money.Count == 0)
        {
            return null;
        }
        var priceX = money[0];
        var totalCandidates = money.Where(x => x > priceX + 6 * slack).ToList();
        if (totalCandidates.Count == 0)
        {
            return (titleX, priceX, priceX + 4 * slack, null);
        }
        var totalX = totalCandidates[0];
        return (titleX, priceX, (priceX + totalX) / 2 - 2 * slack, totalX);
    }

    // If a whole "Remove from cart" line was lost, the row above it swallows the next item and
    // holds two product codes; end that row just below its first code's line instead.
    private static List<double> SplitRowsWithTwoCodes(List<OcrWord> body, List<double> rowEnds, double top, double titleRight)
    {
        var result = new List<double>();
        var rowTop = top;
        foreach (var rowBottom in rowEnds)
        {
            var codes = body
                .Where(w => w.MidY > rowTop && w.MidY <= rowBottom && w.Left < titleRight && NormalizeProductCode(w.Text) is not null)
                .OrderBy(w => w.Top)
                .ToList();
            for (var i = 0; i < codes.Count - 1; i++)
            {
                if (codes[i + 1].Top > codes[i].Top + codes[i].Height)
                {
                    result.Add(codes[i].Top + codes[i].Height);
                }
            }
            result.Add(rowBottom);
            rowTop = rowBottom;
        }
        return result;
    }

    /// <summary>A DCBS product code (e.g. DEC2670162) from an OCR'd word, with look-alike characters fixed - null if the word isn't code-shaped.</summary>
    public static string? NormalizeProductCode(string text)
    {
        var s = Regex.Replace(text.ToUpperInvariant(), "[^A-Z0-9]", "");
        if (s.Length is < 8 or > 11)
        {
            return null;
        }
        var rest = s[3..];
        if (rest.Count(char.IsDigit) < 4)
        {
            return null; // an ordinary word, not a code with a misread digit or two
        }

        var prefix = new string(s[..3].Select(c => LetterLookAlikes.GetValueOrDefault(c, c)).ToArray());
        var suffix = "";
        if (rest.Length >= 6 && char.IsLetter(rest[^1]) && !DigitLookAlikes.ContainsKey(rest[^1]))
        {
            suffix = rest[^1].ToString();
            rest = rest[..^1];
        }
        var digits = new string(rest.Select(c => DigitLookAlikes.GetValueOrDefault(c, c)).ToArray());
        var code = prefix + digits + suffix;
        return ProductCodeRegex.IsMatch(code) ? code : null;
    }

    private static decimal? ParseMoney(string text)
    {
        var match = MoneyRegex.Match(text);
        return match.Success
            ? decimal.Parse($"{match.Groups[1].Value}.{match.Groups[2].Value}", CultureInfo.InvariantCulture)
            : null;
    }

    private static bool SameLine(OcrWord a, OcrWord b) => Math.Abs(a.MidY - b.MidY) < Math.Max(a.Height, b.Height) * 0.6;

    // Title words in reading order: top-to-bottom lines, left-to-right within a line.
    private static string JoinLines(IEnumerable<OcrWord> words)
    {
        var lines = new List<List<OcrWord>>();
        foreach (var w in words.OrderBy(w => w.Top))
        {
            if (lines.Count > 0 && SameLine(lines[^1][0], w))
            {
                lines[^1].Add(w);
            }
            else
            {
                lines.Add([w]);
            }
        }
        return string.Join(' ', lines.SelectMany(l => l.OrderBy(w => w.Left)).Select(w => w.Text));
    }
}
