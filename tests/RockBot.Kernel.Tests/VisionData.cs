using Microsoft.Extensions.AI;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel.Tests;

/// <summary>Small files of each kind: enough of a header to be told apart and to measure.</summary>
internal static class VisionData
{
    internal static byte[] Png(int width = 1200, int height = 800, int fill = 1024) =>
        Bytes(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, Be32(0x0D), "IHDR", Be32(width), Be32(height), Fill(fill));

    internal static byte[] Gif(int width = 320, int height = 200, int fill = 1024) =>
        Bytes("GIF89a", Le16(width), Le16(height), Fill(fill));

    /// <summary>A JPEG: SOI, an APP0, then a SOF0 carrying the size, as a real one has.</summary>
    internal static byte[] Jpeg(int width = 1200, int height = 800, int fill = 1024) =>
        Bytes(0xFF, 0xD8,
              0xFF, 0xE0, 0x00, 0x10, "JFIF\0", 0x01, 0x01, 0x01, 0x00, 0x48, 0x00, 0x48, 0x00, 0x00,
              0xFF, 0xC0, 0x00, 0x11, 0x08, Be16(height), Be16(width), 0x03,
              0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
              0xFF, 0xD9,
              Fill(fill));

    internal static byte[] Webp(int width = 640, int height = 480, int fill = 1024) =>
        Bytes("RIFF", Be32(0), "WEBP", "VP8X", Be32(10), Be32(0), Le24(width - 1), Le24(height - 1), Fill(fill));

    /// <summary>A PDF with <paramref name="pages"/> page objects, and the tree of pages that holds them.</summary>
    internal static byte[] Pdf(int pages = 1, int fill = 1024)
    {
        var text = $"%PDF-1.7\n1 0 obj\n<< /Type /Pages /Kids [] /Count {pages} >>\nendobj\n";
        for (var n = 1; n <= pages; n++)
            text += $"{n} 0 obj\n<< /Type /Page /Parent 1 0 R >>\nendobj\n";
        return Bytes(System.Text.Encoding.ASCII.GetBytes(text), Fill(fill));
    }

    /// <summary>
    /// A PDF 1.5 and later holds its pages in an object stream: no <c>/Type /Page</c> is in the
    /// clear for a byte scan to count, only the tree's <c>/Count</c>.
    /// </summary>
    internal static byte[] PdfObjectStreams(int pages = 1, int fill = 1024) =>
        Bytes($"%PDF-1.5\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n" +
              $"2 0 obj\n<< /Type /Pages /Kids [] /Count {pages} >>\nendobj\n", Fill(fill));

    /// <summary>The ids a tool result's attachments are stored under, as the loop stores them.</summary>
    internal static FunctionResultContent WithIds(FunctionResultContent result, IReadOnlyList<long> ids)
    {
        result.AdditionalProperties = new() { [ToolResult.AttachmentsKey] = ids };
        return result;
    }

    private static byte[] Fill(int count) => new byte[count];

    private static byte[] Bytes(params object[] parts)
    {
        var bytes = new List<byte>();
        foreach (var part in parts)
            switch (part)
            {
                case string text:
                    bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(text));
                    break;
                case byte[] many:
                    bytes.AddRange(many);
                    break;
                case byte value:
                    bytes.Add(value);
                    break;
                case int[] many:
                    bytes.AddRange(many.Select(b => (byte)b));
                    break;
                case int value:
                    bytes.Add((byte)(value & 0xFF));
                    break;
            }
        return [.. bytes];
    }

    private static int[] Be32(int value) => [value >> 24, (value >> 16) & 0xFF, (value >> 8) & 0xFF, value & 0xFF];

    private static int[] Be16(int value) => [value >> 8, value & 0xFF];

    private static int[] Le16(int value) => [value & 0xFF, value >> 8];

    private static int[] Le24(int value) => [value & 0xFF, (value >> 8) & 0xFF, (value >> 16) & 0xFF];
}
