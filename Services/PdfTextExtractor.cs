using System.Security.Cryptography;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace TaraQuiz.Services;

public sealed record PdfEmbeddedImage(
    int PageNumber,
    int IndexOnPage,
    string MimeType,
    byte[] Bytes);

public sealed record PdfImageTranscription(
    int PageNumber,
    int IndexOnPage,
    string Caption,
    string Transcription);

public sealed record PdfExtractResult(
    bool Ok,
    string Text,
    string? ErrorKey,
    int TotalPages = 0,
    int ReadablePages = 0,
    int SkippedImagePages = 0,
    IReadOnlyList<PdfEmbeddedImage>? Images = null);

public static class PdfTextExtractor
{
    public const int MinReadableChars = 80;
    public const int MaxExtractedImages = 18;

    private sealed record CandidateImage(
        int PageNumber,
        int IndexOnPage,
        string MimeType,
        byte[] Bytes,
        string Hash);

    public static PdfExtractResult Extract(byte[] pdfBytes)
    {
        if (pdfBytes.Length == 0)
            return new(false, "", "ai.err.emptyfile");

        try
        {
            using var doc = PdfDocument.Open(pdfBytes);
            var totalPages = 0;
            var pageTexts = new List<(int PageNum, string Text, int AlnumCount)>();
            var candidates = new List<CandidateImage>();
            var hashCounts = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var page in doc.GetPages())
            {
                totalPages++;
                var layoutText = ExtractLayoutText(page);
                var alnum = layoutText.Count(char.IsLetterOrDigit);
                var readable = alnum >= 25 && !LooksGarbledText(layoutText);
                pageTexts.Add((totalPages, readable ? layoutText : "", readable ? alnum : 0));

                var imgIdx = 0;
                foreach (var img in page.GetImages())
                {
                    // Skip tiny decorative icons (email/bullet icons, tiny badges)
                    if (img.WidthInSamples < 85 || img.HeightInSamples < 45)
                        continue;

                    if (!TryDecodeImageBytes(img, out var mime, out var bytes))
                        continue;

                    imgIdx++;
                    var hash = Convert.ToHexString(SHA256.HashData(bytes));
                    hashCounts[hash] = hashCounts.GetValueOrDefault(hash) + 1;
                    candidates.Add(new CandidateImage(totalPages, imgIdx, mime, bytes, hash));
                }
            }

            // Drop logos/headers repeated verbatim across 2+ pages (e.g. school logo on every page)
            var uniqueImages = candidates
                .Where(c => totalPages < 2 || hashCounts.GetValueOrDefault(c.Hash) == 1)
                .Take(MaxExtractedImages)
                .Select(c => new PdfEmbeddedImage(c.PageNumber, c.IndexOnPage, c.MimeType, c.Bytes))
                .ToList();

            // If all images were repeated? Keep 1 copy only if no selectable text exists
            var imagesByPage = uniqueImages
                .GroupBy(i => i.PageNumber)
                .ToDictionary(g => g.Key, g => g.Count());

            var sb = new StringBuilder();
            var readablePages = 0;
            var skippedImagePages = 0;
            var totalAlnum = 0;

            foreach (var (pageNum, text, alnum) in pageTexts)
            {
                var hasImg = imagesByPage.ContainsKey(pageNum);
                if (alnum > 0)
                {
                    readablePages++;
                    totalAlnum += alnum;
                    sb.AppendLine($"[Page {pageNum}]");
                    sb.AppendLine(text);
                    sb.AppendLine();
                }
                else if (hasImg)
                {
                    readablePages++;
                    sb.AppendLine($"[Page {pageNum}]");
                    sb.AppendLine();
                }
                else
                {
                    skippedImagePages++;
                }
            }

            var full = sb.ToString().Trim();

            if (totalAlnum < MinReadableChars && uniqueImages.Count == 0)
                return new(false, "", "ai.err.scanned", totalPages, readablePages, skippedImagePages, uniqueImages);

            return new(true, full, null, totalPages, readablePages, skippedImagePages, uniqueImages);
        }
        catch
        {
            return new(false, "", "ai.err.badpdf");
        }
    }

    public static string MergeVisionTranscriptions(
        string extractedText,
        IReadOnlyList<PdfImageTranscription> transcriptions)
    {
        if (transcriptions.Count == 0)
            return extractedText;

        var byPage = transcriptions
            .Where(t => !string.IsNullOrWhiteSpace(t.Transcription))
            .GroupBy(t => t.PageNumber)
            .OrderBy(g => g.Key)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.IndexOnPage).ToList());

        if (byPage.Count == 0)
            return extractedText;

        if (string.IsNullOrWhiteSpace(extractedText))
        {
            var sbAll = new StringBuilder();
            foreach (var kv in byPage)
            {
                sbAll.AppendLine($"[Page {kv.Key}]");
                foreach (var item in kv.Value)
                {
                    var label = string.IsNullOrWhiteSpace(item.Caption)
                        ? $"Figure/Image {item.IndexOnPage}"
                        : item.Caption.Trim();
                    sbAll.AppendLine($"[{label}]");
                    sbAll.AppendLine(item.Transcription.Trim());
                    sbAll.AppendLine();
                }
            }
            return sbAll.ToString().Trim();
        }

        var result = new StringBuilder(extractedText.Length + 2048);
        var normalized = extractedText.Replace("\r\n", "\n");
        var lines = normalized.Split('\n');
        var injectedPages = new HashSet<int>();
        int? currentPage = null;

        void FlushPageImages(int pageNum)
        {
            if (!injectedPages.Add(pageNum) || !byPage.TryGetValue(pageNum, out var imgs))
                return;

            result.AppendLine();
            foreach (var item in imgs)
            {
                var label = string.IsNullOrWhiteSpace(item.Caption)
                    ? $"Figure/Image {item.IndexOnPage}"
                    : item.Caption.Trim();
                result.AppendLine($"[Extracted {label} — Page {pageNum}]");
                result.AppendLine(item.Transcription.Trim());
                result.AppendLine();
            }
        }

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("[Page ", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
            {
                if (currentPage is int prevPage)
                    FlushPageImages(prevPage);

                if (int.TryParse(trimmed[6..^1].Trim(), out var parsedPage))
                    currentPage = parsedPage;
                else
                    currentPage = null;
            }
            result.AppendLine(line);
        }

        if (currentPage is int lastPage)
            FlushPageImages(lastPage);

        // Append any remaining pages that had no [Page X] header
        foreach (var kv in byPage)
        {
            if (injectedPages.Contains(kv.Key)) continue;
            result.AppendLine();
            result.AppendLine($"[Page {kv.Key}]");
            foreach (var item in kv.Value)
            {
                var label = string.IsNullOrWhiteSpace(item.Caption)
                    ? $"Figure/Image {item.IndexOnPage}"
                    : item.Caption.Trim();
                result.AppendLine($"[Extracted {label} — Page {kv.Key}]");
                result.AppendLine(item.Transcription.Trim());
                result.AppendLine();
            }
        }

        return result.ToString().Trim();
    }

    public static bool LooksGarbledText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        var nonWs = 0;
        var validLetters = 0;
        var weird = 0;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            nonWs++;
            if (char.IsLetterOrDigit(ch) || ch is '.' or ',' or ';' or ':' or '?' or '!' or '-' or '/' or '(' or ')' or '[' or ']' or '{' or '}' or '\'' or '"' or '+' or '=' or '<' or '>' or '*' or '_' or '&' or '%' or '#' or '@' or '\\' or '|')
                validLetters++;
            else if (ch == '\uFFFD' || char.IsControl(ch))
                weird++;
        }

        if (nonWs < 40) return false;
        if (weird > nonWs * 0.08) return true;
        return validLetters < nonWs * 0.45;
    }

    private static string ExtractLayoutText(Page page)
    {
        var words = page.GetWords()?.ToList();
        if (words is null || words.Count == 0)
            return page.Text?.Trim() ?? "";

        // Group words top-to-bottom (PDF Y grows upward), then left-to-right per visual row
        var sorted = words
            .OrderByDescending(w => Math.Round(w.BoundingBox.Bottom, 1))
            .ThenBy(w => w.BoundingBox.Left)
            .ToList();

        var lines = new List<List<Word>>();
        var currentLine = new List<Word>();
        var currentY = sorted[0].BoundingBox.Bottom;

        foreach (var w in sorted)
        {
            if (Math.Abs(w.BoundingBox.Bottom - currentY) <= 4.2)
            {
                currentLine.Add(w);
            }
            else
            {
                lines.Add(currentLine);
                currentLine = new List<Word> { w };
                currentY = w.BoundingBox.Bottom;
            }
        }
        if (currentLine.Count > 0)
            lines.Add(currentLine);

        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            var ordered = line.OrderBy(w => w.BoundingBox.Left).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                if (i > 0)
                {
                    var prev = ordered[i - 1];
                    var curr = ordered[i];
                    var gap = curr.BoundingBox.Left - prev.BoundingBox.Right;
                    var colGap = Math.Max(18.0, curr.BoundingBox.Height * 1.9);
                    sb.Append(gap > colGap ? "  |  " : " ");
                }
                sb.Append(ordered[i].Text);
            }
            sb.AppendLine();
        }

        return sb.ToString().Trim();
    }

    private static bool TryDecodeImageBytes(IPdfImage img, out string mimeType, out byte[] bytes)
    {
        try
        {
            if (img.TryGetPng(out var pngBytes) && pngBytes.Length > 256)
            {
                mimeType = "image/png";
                bytes = pngBytes;
                return true;
            }

            var raw = img.RawMemory.ToArray();
            if (raw.Length > 256 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF)
            {
                mimeType = "image/jpeg";
                bytes = raw;
                return true;
            }
        }
        catch
        {
            // Ignore malformed embedded image
        }

        mimeType = "";
        bytes = Array.Empty<byte>();
        return false;
    }
}