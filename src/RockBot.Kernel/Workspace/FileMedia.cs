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

    /// <summary>The image's width and height from its header, when they are easy to read.</summary>
    public static (int Width, int Height)? Dimensions(string kind, ReadOnlySpan<byte> head) => kind switch
    {
        "png" when head.Length >= 24 => (Be32(head, 16), Be32(head, 20)),
        "gif" when head.Length >= 10 => (Le16(head, 6), Le16(head, 8)),
        "webp" => WebpDimensions(head),
        _ => null,
    };

    /// <summary>
    /// What the file costs in the token estimate: an image is worth its pixels over 750 (capped),
    /// a PDF its pages.
    /// </summary>
    public static int Estimate(string mediaType, ReadOnlySpan<byte> bytes) =>
        mediaType == PdfMediaType ? Math.Max(1, PageCount(bytes)) * PageTokens
            : Dimensions(MediaTypeToKind(mediaType), bytes) is { } size
                ? Math.Min(DefaultImageTokens, size.Width * size.Height / 750)
                : DefaultImageTokens;

    /// <summary>The pages a PDF holds, by counting its page objects; at least one.</summary>
    public static int PageCount(ReadOnlySpan<byte> bytes)
    {
        var pages = 0;
        for (var i = 0; i + 10 <= bytes.Length; i++)
        {
            if (!Matches(bytes, i, "/Type"))
                continue;
            var end = i + 5;
            while (end < bytes.Length && bytes[end] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                end++;
            if (!Matches(bytes, end, "/Page"))
                continue;
            // '/Pages' is the tree of them, not one.
            if (end + 5 >= bytes.Length || !char.IsAsciiLetter((char)bytes[end + 5]))
                pages++;
        }
        return Math.Max(pages, 1);
    }

    /// <summary>How big a file is, for the model: <c>84 KB</c>.</summary>
    public static string Size(long bytes) => (bytes / 1024.0).ToString("N0", CultureInfo.InvariantCulture) + " KB";

    /// <summary>Why nothing was attached: the file is over the cap, so say what it is and how to make one that fits.</summary>
    public static string TooLarge(string path, string kind, long size, int cap) =>
        $"{path} is a {(kind == "pdf" ? "PDF" : $"{Label(kind)} image")} of {Size(size)}, over the {cap / (1024 * 1024)} MB limit " +
        $"for sending one to you. {(kind == "pdf" ? "pypdf can split it into smaller files" : "Pillow can make a smaller copy")} " +
        "in the shell, and read that instead, or work with the file another way.";

    /// <summary>Why nothing was attached: an image too wide or tall, or a PDF with too many pages, for the model to take.</summary>
    public static string TooBig(string path, string kind, string what) =>
        kind == "pdf"
            ? $"{path} is a PDF of {what}, over the {MaxPdfPages}-page limit for sending one to you. " +
              "pypdf can split it into smaller files in the shell, and read those instead."
            : $"{path} is a {Label(kind)} image of {what} pixels, over the {MaxImageSide}-pixel limit on a side for sending one to you. " +
              "Pillow can make a smaller copy in the shell, and read that instead.";

    /// <summary>Why nothing was attached: the session's model cannot be shown this kind of file.</summary>
    public static string CannotSee(string path, string kind, long size, int? pages, string alias) =>
        kind == "pdf"
            ? $"This is a PDF ({Size(size)}, {pages?.ToString("N0", CultureInfo.InvariantCulture) ?? "unknown number of"} pages). " +
              $"The current model ({alias}) can't read PDFs. Switch to a model that can, or work with it another way " +
              "(pdftotext in the shell takes its text out)."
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
