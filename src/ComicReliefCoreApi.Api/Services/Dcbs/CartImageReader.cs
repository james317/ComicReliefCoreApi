using System.Diagnostics;
using System.Globalization;
using System.Text;
using ComicReliefCoreApi.Api.Models.Dcbs;

namespace ComicReliefCoreApi.Api.Services.Dcbs;

/// <summary>
/// Reads a DCBS cart from a screenshot picture (PNG, JPEG or iPhone HEIC) or a picture-only
/// PDF, by OCR - see DcbsCartImageParser for the layout side. Added 12/14/2026 so the iPhone
/// Shortcut can share a screenshot straight from the screenshot editor, which hands over a
/// picture rather than the text-layer PDF.
/// </summary>
public interface ICartImageReader
{
    /// <exception cref="InvalidDataException">Not a supported picture, or OCR isn't available.</exception>
    Task<IReadOnlyList<DcbsCartPdfItem>> ReadImageAsync(byte[] image, CancellationToken ct = default);

    /// <summary>Same, for a PDF that's only a picture of the page (no text layer to read).</summary>
    Task<IReadOnlyList<DcbsCartPdfItem>> ReadPdfAsPicturesAsync(byte[] pdf, CancellationToken ct = default);
}

/// <summary>
/// Shells out to command-line tools installed in the Docker image (tesseract, netpbm,
/// heif-convert, pdftoppm). The work happens in a picture that has been made grayscale and
/// inverted to dark-on-light: DCBS prints light text on dark blue, and the inverted picture
/// read every product code on the real cart where the original missed one. It's processed in
/// overlapping horizontal strips because the server has 256MB, and Tesseract on a whole
/// full-page capture peaked at 233MB in color (99MB in grayscale, 48MB per strip). Reading
/// stops at the "Cart Total:" line, skipping DCBS's long site footer.
/// </summary>
public sealed class CartImageReader : ICartImageReader
{
    private const int StripHeight = 2400;
    private const int StripOverlap = 200;
    private const int PdfRenderWidth = 1320;
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(90);

    // One read at a time: the VM has 256MB, and a full-page HEIC decode alone takes ~90MB.
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public Task<IReadOnlyList<DcbsCartPdfItem>> ReadImageAsync(byte[] image, CancellationToken ct = default) =>
        OneAtATimeAsync(() => ReadImageCoreAsync(image, ct), ct);

    public Task<IReadOnlyList<DcbsCartPdfItem>> ReadPdfAsPicturesAsync(byte[] pdf, CancellationToken ct = default) =>
        OneAtATimeAsync(() => ReadPdfAsPicturesCoreAsync(pdf, ct), ct);

    private static async Task<IReadOnlyList<DcbsCartPdfItem>> OneAtATimeAsync(
        Func<Task<IReadOnlyList<DcbsCartPdfItem>>> read, CancellationToken ct)
    {
        await OneAtATime.WaitAsync(ct);
        try
        {
            return await read();
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    private static async Task<IReadOnlyList<DcbsCartPdfItem>> ReadImageCoreAsync(byte[] image, CancellationToken ct)
    {
        var kind = DetectPictureKind(image)
            ?? throw new InvalidDataException("That file isn't a PDF or a screenshot picture (PNG, JPEG or HEIC).");

        var dir = CreateWorkDir();
        try
        {
            var input = Path.Combine(dir, "in." + kind);
            await File.WriteAllBytesAsync(input, image, ct);
            if (kind == "heic")
            {
                // To JPEG, not PNG: heif-convert peaked at 90MB vs 139MB on a full-page capture,
                // and jpegtopnm streams where pngtopnm holds the whole picture (52MB).
                await RunAsync("heif-convert", ["-q", "92", "in.heic", "in.jpg"], dir, ct);
                kind = "jpg";
            }

            var decoder = kind == "png" ? "pngtopnm" : "jpegtopnm";
            await RunAsync("/bin/sh", ["-c", $"{decoder} in.{kind} | ppmtopgm | pnminvert | pamdepth 255 > page.pgm"], dir, ct);
            var (words, width) = await OcrPgmAsync(Path.Combine(dir, "page.pgm"), 0, dir, ct);
            return DcbsCartImageParser.Parse(words, width);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static async Task<IReadOnlyList<DcbsCartPdfItem>> ReadPdfAsPicturesCoreAsync(byte[] pdf, CancellationToken ct)
    {
        var dir = CreateWorkDir();
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(dir, "in.pdf"), pdf, ct);
            await RunAsync("pdftoppm", ["-gray", "-scale-to-x", PdfRenderWidth.ToString(CultureInfo.InvariantCulture), "-scale-to-y", "-1", "in.pdf", "page"], dir, ct);

            // Pages stacked top to bottom, so an item can be followed across a page break.
            var words = new List<OcrWord>();
            var offset = 0;
            var width = PdfRenderWidth;
            foreach (var page in Directory.GetFiles(dir, "page*.pgm").OrderBy(p => p.Length).ThenBy(p => p, StringComparer.Ordinal))
            {
                await RunAsync("/bin/sh", ["-c", $"pnminvert '{Path.GetFileName(page)}' > inverted.pgm"], dir, ct);
                var (pageWords, pageWidth, pageHeight) = await OcrPgmWithHeightAsync(Path.Combine(dir, "inverted.pgm"), offset, dir, ct);
                words.AddRange(pageWords);
                width = pageWidth;
                offset += pageHeight;
            }
            return DcbsCartImageParser.Parse(words, width);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static async Task<(List<OcrWord> Words, int Width)> OcrPgmAsync(string pgmPath, int topOffset, string dir, CancellationToken ct)
    {
        var (words, width, _) = await OcrPgmWithHeightAsync(pgmPath, topOffset, dir, ct);
        return (words, width);
    }

    // OCRs a binary 8-bit PGM strip by strip. Each word is kept by the strip that "owns" its
    // vertical middle (the overlap split down the middle), so nothing is counted twice and no
    // kept word was cut by a strip edge.
    private static async Task<(List<OcrWord> Words, int Width, int Height)> OcrPgmWithHeightAsync(
        string pgmPath, int topOffset, string dir, CancellationToken ct)
    {
        await using var pgm = File.OpenRead(pgmPath);
        var (width, height, dataStart) = ReadPgmHeader(pgm);

        var words = new List<OcrWord>();
        var stripPath = Path.Combine(dir, "strip.pgm");
        var row = new byte[width];
        for (var start = 0; start < height; start += StripHeight - StripOverlap)
        {
            var rows = Math.Min(StripHeight, height - start);
            await using (var strip = File.Create(stripPath))
            {
                var header = Encoding.ASCII.GetBytes($"P5\n{width} {rows}\n255\n");
                await strip.WriteAsync(header, ct);
                pgm.Position = dataStart + (long)start * width;
                for (var r = 0; r < rows; r++)
                {
                    await pgm.ReadExactlyAsync(row, ct);
                    await strip.WriteAsync(row, ct);
                }
            }

            var tsv = await RunAsync("tesseract", ["strip.pgm", "stdout", "-l", "eng", "--psm", "11", "tsv"], dir, ct);
            var isLast = start + rows >= height;
            var ownedFrom = start == 0 ? 0 : start + StripOverlap / 2.0;
            var ownedTo = isLast ? double.MaxValue : start + StripHeight - StripOverlap / 2.0;
            var stripWords = ParseTsv(tsv, start)
                .Where(w => w.MidY >= ownedFrom && w.MidY < ownedTo)
                .ToList();
            words.AddRange(stripWords.Select(w => w with { Top = w.Top + topOffset }));

            if (isLast || ReachedCartTotal(words))
            {
                break;
            }
        }
        return (words, width, height);
    }

    // The "Cart Total:" line ends the cart; everything below is the site's footer navigation.
    private static bool ReachedCartTotal(List<OcrWord> words) =>
        words.Any(w => w.Text == "Title") && words.Any(w => w.Text.StartsWith("Total:", StringComparison.Ordinal));

    private static IEnumerable<OcrWord> ParseTsv(string tsv, int topOffset)
    {
        // level page block par line word left top width height conf text
        foreach (var line in tsv.Split('\n').Skip(1))
        {
            var f = line.TrimEnd('\r').Split('\t');
            if (f.Length < 12 || f[0] != "5" || string.IsNullOrWhiteSpace(f[11]))
            {
                continue;
            }
            yield return new OcrWord(
                f[11].Trim(),
                int.Parse(f[6], CultureInfo.InvariantCulture),
                int.Parse(f[7], CultureInfo.InvariantCulture) + topOffset,
                int.Parse(f[8], CultureInfo.InvariantCulture),
                int.Parse(f[9], CultureInfo.InvariantCulture),
                double.Parse(f[10], CultureInfo.InvariantCulture));
        }
    }

    private static (int Width, int Height, long DataStart) ReadPgmHeader(Stream s)
    {
        // "P5" then width, height, maxval as whitespace-separated ASCII (with optional # comments), then one whitespace byte.
        var fields = new List<string>();
        var current = new StringBuilder();
        while (fields.Count < 4)
        {
            var b = s.ReadByte();
            if (b < 0)
            {
                throw new InvalidDataException("That picture couldn't be read.");
            }
            if (b == '#')
            {
                while (b is not ('\n' or -1)) b = s.ReadByte();
                continue;
            }
            if (char.IsWhiteSpace((char)b))
            {
                if (current.Length > 0)
                {
                    fields.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append((char)b);
        }
        if (fields[0] != "P5" || fields[3] != "255")
        {
            throw new InvalidDataException("That picture couldn't be read.");
        }
        return (int.Parse(fields[1], CultureInfo.InvariantCulture), int.Parse(fields[2], CultureInfo.InvariantCulture), s.Position);
    }

    /// <summary>"png", "jpg" or "heic" from the file's leading bytes - null for anything else.</summary>
    public static string? DetectPictureKind(byte[] data)
    {
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 'P' && data[2] == 'N' && data[3] == 'G')
        {
            return "png";
        }
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return "jpg";
        }
        if (data.Length >= 12 && Encoding.ASCII.GetString(data, 4, 4) == "ftyp"
            && Encoding.ASCII.GetString(data, 8, 4) is "heic" or "heix" or "hevc" or "hevx" or "mif1" or "msf1" or "heim" or "heis")
        {
            return "heic";
        }
        return null;
    }

    private static async Task<string> RunAsync(string tool, IReadOnlyList<string> args, string workDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(tool)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidDataException($"Couldn't start {tool}.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidDataException($"Reading screenshots isn't available on this server ({tool} isn't installed).");
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ToolTimeout);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                if (ct.IsCancellationRequested) throw;
                throw new InvalidDataException("Reading the screenshot took too long.");
            }
            if (process.ExitCode != 0)
            {
                var error = (await stderr).Trim();
                if (error.Length == 0)
                {
                    error = (await stdout).Trim(); // some tools (older heif-convert) report on stdout
                }
                error = $"exit {process.ExitCode}{(error.Length > 0 ? ", " : "")}{(error.Length > 200 ? error[..200] : error)}";
                throw new InvalidDataException($"That picture couldn't be read ({Path.GetFileName(tool)}: {error}).");
            }
            return await stdout;
        }
    }

    private static string CreateWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cart-ocr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* temp dir - best effort */ }
    }
}
