using System.Text;
using UglyToad.PdfPig;

namespace TaraQuiz.Services;

public sealed record PdfExtractResult(bool Ok, string Text, string? ErrorKey);

public static class PdfTextExtractor
{
    public const int MinReadableChars = 80;

    public static PdfExtractResult Extract(byte[] pdfBytes)
    {
        if (pdfBytes.Length == 0)
            return new(false, "", "ai.err.emptyfile");

        try
        {
            using var doc = PdfDocument.Open(pdfBytes);
            var sb = new StringBuilder();
            var pageNum = 0;

            foreach (var page in doc.GetPages())
            {
                pageNum++;
                var text = page.Text?.Trim();
                if (string.IsNullOrWhiteSpace(text)) continue;
                sb.AppendLine($"[Page {pageNum}]");
                sb.AppendLine(text);
                sb.AppendLine();
            }

            var full = sb.ToString().Trim();
            var letterCount = full.Count(char.IsLetterOrDigit);

            // Scanned PDF (images only, no selectable text)
            if (letterCount < MinReadableChars)
                return new(false, "", "ai.err.scanned");

            return new(true, full, null);
        }
        catch
        {
            return new(false, "", "ai.err.badpdf");
        }
    }
}