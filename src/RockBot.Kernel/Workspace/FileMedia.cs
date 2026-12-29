using System.Globalization;

namespace RockBot.Kernel.Workspace;

/// <summary>
/// The images and PDFs a workspace file holds, and what the model gets for one. The first bytes say
/// what a file is, so nothing is loaded whole to find out; a file too big to send says what it is,
/// how big, and how to make a copy that fits.
/// </summary>
public static class FileMedia
{
    /// <summary>Largest image sent to the model, in bytes.</summary>
    public const int MaxImageBytes = 5 * 1024 * 1024;

    /// <summary>Largest PDF sent to the model, in bytes.</summary>
    public const int MaxPdfBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Longest side of an image the Claude API takes, in pixels. One over it is refused, and since
    /// the result stays in the history every later call in the session would be refused too.
    /// </summary>
    public const int MaxImageSide = 8_000;

    /// <summary>Most pages of a PDF the Claude API takes, for the same reason.</summary>
    public const int MaxPdfPages = 100;

    /// <summary>The media type of a PDF.</summary>
    public const string PdfMediaType = "application/pdf";

    /// <summary>Bytes read to tell the kinds apart.</summary>
    public const int HeadBytes = 32;

    /// <summary>The token estimate of an image whose size is not known.</summary>
    private const int DefaultImageTokens = 1_600;

    /// <summary>The tokens a page of a PDF is worth.</summary>
    private const int PageTokens = 2_000;

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// What the head of a file says it is: <c>png</c>, <c>jpeg</c>, <c>gif</c>, <c>webp</c>,
    /// <c>pdf</c>, or null for anything else (an SVG is text, whatever it is named).
    /// </summary>
    public static string? Kind(ReadOnlySpan<byte> head) => head.Length switch
    {
        _ when head.Length >= 8 && head[..8].SequenceEqual(Png) => "png",
        _ when head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF => "jpeg",
        _ when head.Length >= 6 && (Text(head, 0, 6) is "GIF87a" or "GIF89a") => "gif",
        _ when head.Length >= 12 && Text(head, 0, 4) == "RIFF" && Text(head, 8, 4) == "WEBP" => "webp",
        _ when head.Length >= 5 && Text(head, 0, 5) == "%PDF-" => "pdf",
        _ => null,
    };

    /// <summary>The media type to send for a kind.</summary>
    public static string MediaType(string kind) => kind == "pdf" ? PdfMediaType : $"image/{kind}";

    /// <summary>The file extension for a media type, with its dot; null for one not known here.</summary>
    public static string? Extension(string? mediaType) => mediaType?.Split(';')[0].Trim().ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "image/svg+xml" => ".svg",
        PdfMediaType => ".pdf",
        "audio/wav" or "audio/x-wav" => ".wav",
        "audio/mpeg" => ".mp3",
        "video/mp4" => ".mp4",
        "application/json" => ".json",
        "text/plain" => ".txt",
        "text/markdown" => ".md",
        "text/csv" => ".csv",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => ".docx",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => ".xlsx",
        "application/vnd.openxmlformats-officedocument.presentationml.presentation" => ".pptx",
        _ => null,
    };

    /// <summary>The kind's name in a sentence: <c>WebP</c>, <c>PDF</c>.</summary>
    public static string Label(string kind) => kind switch
    {
        "pdf" => "PDF",
        "jpeg" => "JPEG",
        "webp" => "WebP",
        _ => kind.ToUpperInvariant(),
    };

    /// <summary>True when <paramref name="path"/> names an image or a PDF the model could look at.</summary>
    public static bool IsImageOrPdf(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".pdf";

    /// <summary>Whether the model can be shown this kind of file; anything else is text, which all can.</summary>
    public static bool CanTake(ModelEntry? model, string mediaType) => mediaType switch
    {
        PdfMediaType => model?.Inputs.HasFlag(ModelInputs.Pdfs) == true,
        _ when mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) => model?.Inputs.HasFlag(ModelInputs.Images) == true,
        _ => true,
    };

    /// <summary>
    /// The image's width and height from its header, when they are easy to read. A JPEG keeps its
    /// size in a segment further in, so its whole bytes are walked to the first SOF marker.
    /// </summary>
    public static (int Width, int Height)? Dimensions(string kind, ReadOnlySpan<byte> bytes) => kind switch
    {
        "png" when bytes.Length >= 24 => (Be32(bytes, 16), Be32(bytes, 20)),
        "gif" when bytes.Length >= 10 => (Le16(bytes, 6), Le16(bytes, 8)),
        "webp" => WebpDimensions(bytes),
        "jpeg" => JpegDimensions(bytes),
        _ => null,
    };

    /// <summary>
    /// What the file costs in the token estimate: an image is worth its pixels over 750 (capped),
    /// a PDF its pages. <paramref name="pages"/> is the page count when one is known beyond what
    /// the bytes say, so the estimate matches what the attached line reports.
    /// </summary>
    public static int Estimate(string mediaType, ReadOnlySpan<byte> bytes, int? pages = null) =>
        mediaType == PdfMediaType ? Math.Max(1, pages ?? PageCount(bytes)) * PageTokens
            : Dimensions(MediaTypeToKind(mediaType), bytes) is { } size
                ? Math.Min(DefaultImageTokens, size.Width * size.Height / 750)
                : DefaultImageTokens;

    /// <summary>
    /// The pages a PDF holds: the page objects in the clear, or the <c>/Count</c> of their tree —
    /// a PDF 1.5 and later can keep the pages in object streams, where the scan sees none — the
    /// larger of the two; at least one.
    /// </summary>
    public static int PageCount(ReadOnlySpan<byte> bytes)
    {
        var scanned = 0;
        var tree = 0;
        for (var i = 0; i + 10 <= bytes.Length; i++)
        {
            if (!Matches(bytes, i, "/Type"))
                continue;
            var end = i + 5;
            while (end < bytes.Length && bytes[end] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                end++;
            if (!Matches(bytes, end, "/Page"))
                continue;
            if (end + 5 < bytes.Length && char.IsAsciiLetter((char)bytes[end + 5]))
            {
                // '/Pages' is the tree of them, not one: its /Count is the page count even when
                // the pages themselves are compressed away.
                tree = Math.Max(tree, CountNear(bytes, end + 6, "/Count"));
                continue;
            }
            scanned++;
        }
        return Math.Max(Math.Max(scanned, tree), 1);
    }

    /// <summary>The number after <paramref name="key"/> near <paramref name="from"/>, or 0 when there is none.</summary>
    private static int CountNear(ReadOnlySpan<byte> bytes, int from, string key)
    {
        var start = Math.Max(0, from - 512);
        var stop = Math.Min(bytes.Length, from + 2048);
        for (var i = start; i + key.Length <= stop; i++)
        {
            if (!Matches(bytes, i, key))
                continue;
            var j = i + key.Length;
            while (j < stop && bytes[j] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                j++;
            var value = 0;
            var digits = j;
            while (j < stop && (byte)(bytes[j] - '0') <= 9)
                value = value * 10 + bytes[j++] - '0';
            if (j > digits)
                return value;
        }
        return 0;
    }

    /// <summary>
    /// A JPEG's width and height from its first SOF marker (FFC0 to FFCF, minus FFC4, FFC8 and
    /// FFCC), walking the segments from the start; null when the file is malformed or holds none.
    /// </summary>
    private static (int Width, int Height)? JpegDimensions(ReadOnlySpan<byte> bytes)
    {
        var i = bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xD8 ? 2 : 0;
        while (i + 2 <= bytes.Length)
        {
            if (bytes[i] != 0xFF)
                return null;
            var marker = bytes[i + 1];
            i += 2;
            // Markers with no segment: TEM, the RST restarts, SOI and EOI.
            if (marker is 0x01 or 0xD8 or 0xD9 or >= 0xD0 and <= 0xD7)
                continue;
            if (i + 2 > bytes.Length)
                return null;
            var length = (bytes[i] << 8) | bytes[i + 1];
            if (length < 2 || i + length > bytes.Length)
                return null;
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                // SOFn: precision, then height and width, each two bytes big-endian.
                if (length < 7 || i + 7 > bytes.Length)
                    return null;
                return ((bytes[i + 5] << 8) | bytes[i + 6], (bytes[i + 3] << 8) | bytes[i + 4]);
            }
            i += length;
        }
        return null;
    }

    /// <summary>How big a file is, for the model: <c>84 KB</c>.</summary>
    public static string Size(long bytes) => (bytes / 1024.0).ToString("N0", CultureInfo.InvariantCulture) + " KB";

    /// <summary>Why nothing was attached: the file is over the cap, so say what it is and how to make one that fits.</summary>
    public static string TooLarge(string path, string kind, long size, int cap) =>
        $"{path} is a {(kind == "pdf" ? "PDF" : $"{Label(kind)} image")} of {Size(size)}, over the {cap / (1024 * 1024)} MB limit " +
        $"for sending one to you. {(kind == "pdf" ? "Read part of it with pages, such as 1-10" : "Pillow can make a smaller copy in the shell, and read that instead")}, " +
        "or work with the file another way.";

    /// <summary>Why nothing was attached: an image too wide or tall for the model to take.</summary>
    public static string TooBig(string path, string kind, string what) =>
        $"{path} is a {Label(kind)} image of {what} pixels, over the {MaxImageSide}-pixel limit on a side for sending one to you. " +
        "Pillow can make a smaller copy in the shell, and read that instead.";

    /// <summary>
    /// The most pages of a PDF sent to this model at once: as many as fit in the share of its context
    /// a compaction keeps. More would be dropped by the next compaction, and sent with every call until then.
    /// </summary>
    public static int MostPages(ModelEntry model) =>
        Math.Clamp((int)(model.ContextWindowTokens * Compactor.KeepFraction / PageTokens), 1, MaxPdfPages);

    /// <summary>
    /// Why nothing was attached: the PDF, or the part of it asked for (<paramref name="of"/> is then
    /// the whole count), is more pages than this model should be sent at once.
    /// </summary>
    public static string TooManyPages(string path, int pages, int most, int? of = null) =>
        (of is null ? $"{path} is a PDF of {pages:N0} pages" : $"That is {pages:N0} of the {of:N0} pages of {path}") +
        $", and you can look at {most} at a time. Read part of it with pages, such as 1-{most}. " +
        "In the shell, pypdf finds the pages with the words you want, and pypdfium2 can draw small pictures of many " +
        "pages on one sheet, to find a chart or figure that the text doesn't show.";

    /// <summary>
    /// The page numbers that <paramref name="text"/> names (<c>12-20</c>, <c>3,7-9</c>), in order and once
    /// each. A range may run past the last page; one that starts there is refused, with the count.
    /// </summary>
    public static IReadOnlyList<int> Pages(string text, int count)
    {
        var pages = new SortedSet<int>();
        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var ends = part.Split('-', StringSplitOptions.TrimEntries);
            if (ends.Length > 2 || !Number(ends[0], out var first) || !Number(ends[^1], out var last) || first < 1 || last < first)
                throw new SandboxException($"'{part}' is not a page or a range of pages; use numbers such as 12-20 or 3,7-9.");
            if (first > count)
                throw new SandboxException($"There is no page {first}: the PDF has {count:N0} pages.");
            for (var page = first; page <= Math.Min(last, count); page++)
                pages.Add(page);
        }
        return pages.Count > 0 ? [.. pages] : throw new SandboxException("No pages were named; use numbers such as 12-20 or 3,7-9.");

        static bool Number(string text, out int value) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Sorted page numbers as text, runs shortened: <c>3,7-9</c>.</summary>
    public static string Ranges(IReadOnlyList<int> pages)
    {
        var runs = new List<string>();
        for (var i = 0; i < pages.Count; i++)
        {
            var first = pages[i];
            while (i + 1 < pages.Count && pages[i + 1] == pages[i] + 1)
                i++;
            runs.Add(first == pages[i] ? $"{first}" : $"{first}-{pages[i]}");
        }
        return string.Join(',', runs);
    }

    /// <summary>Why nothing was attached: the session's model cannot be shown this kind of file.</summary>
    public static string CannotSee(string path, string kind, long size, int? pages, string alias) =>
        kind == "pdf"
            ? $"This is a PDF ({Size(size)}, {pages?.ToString("N0", CultureInfo.InvariantCulture) ?? "unknown number of"} pages). " +
              $"The current model ({alias}) can't read PDFs. Switch to a model that can, or work with it another way " +
              "(pypdf in the shell takes its text out)."
            : $"This is a {Label(kind)} image ({Size(size)}). The current model ({alias}) can't see images. " +
              "Switch to a model that can, or work with it another way.";

    private static (int Width, int Height)? WebpDimensions(ReadOnlySpan<byte> head)
    {
        if (head.Length < 30)
            return null;
        var format = Text(head, 12, 4);
        return format switch
        {
            "VP8X" => (Le24(head, 24) + 1, Le24(head, 27) + 1),
            "VP8L" when head[16] == 0x2F => (((head[17] | head[18] << 8) & 0x3FFF) + 1, ((head[19] | head[20] << 8) & 0x3FFF) + 1),
            "VP8 " when Matches(head, 23, "\x9d\x01\x2a") => (Le16(head, 26) & 0x3FFF, Le16(head, 28) & 0x3FFF),
            _ => null,
        };
    }

    private static string MediaTypeToKind(string mediaType) =>
        mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? mediaType["image/".Length..] : "pdf";

    private static bool Matches(ReadOnlySpan<byte> bytes, int start, string text)
    {
        if (start < 0 || start + text.Length > bytes.Length)
            return false;
        for (var i = 0; i < text.Length; i++)
            if (bytes[start + i] != (byte)text[i])
                return false;
        return true;
    }

    private static string Text(ReadOnlySpan<byte> bytes, int start, int length) =>
        System.Text.Encoding.ASCII.GetString(bytes[start..(start + length)]);

    private static int Be32(ReadOnlySpan<byte> bytes, int start) => (bytes[start] << 24) | (bytes[start + 1] << 16) | (bytes[start + 2] << 8) | bytes[start + 3];

    private static int Le16(ReadOnlySpan<byte> bytes, int start) => bytes[start] | bytes[start + 1] << 8;

    private static int Le24(ReadOnlySpan<byte> bytes, int start) => bytes[start] | bytes[start + 1] << 8 | bytes[start + 2] << 16;
}
