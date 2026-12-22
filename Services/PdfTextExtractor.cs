using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace TaraQuiz.Services;

public sealed record PdfEmbeddedImage(
    string RefId,
    int PageNumber,
    int IndexOnPage,
    string MimeType,
    byte[] Bytes,
    string? Caption = null);

public sealed record PdfImageTranscription(
    string RefId,
    int PageNumber,
    int IndexOnPage,
    string? Caption,
    string Transcription,
    bool HasText = true,
    string Kind = "code");

public sealed record PdfExtractResult(
    bool Ok,
    string Text,
    string? ErrorKey,
    int TotalPages = 0,
    int ReadablePages = 0,
    int SkippedImagePages = 0,
    IReadOnlyList<PdfEmbeddedImage>? Images = null,
    string? ErrorMessage = null);

public static class PdfTextExtractor
{
    public const int MinReadableChars = 80;
    public const int MaxPdfPages = 20;
    public const int MaxExtractedImages = 35;

    private static readonly Regex CaptionRegex = new(
        @"^(?:Figure|Fig\.?|Table|Diagram|Listing|Illustration)\s*\d+[\.\:\-]?\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FigureNumRegex = new(
        @"(?:Figure|Fig\.?)\s*(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record VisualLine(double Bottom, double Top, string Text);

    private sealed record CandidateImage(
        int PageNumber,
        int IndexOnPage,
        string MimeType,
        byte[] Bytes,
        string Hash,
        double Left,
        double Bottom,
        double Top,
        string? Caption);

    public static PdfExtractResult Extract(byte[] pdfBytes)
    {
        if (pdfBytes is null || pdfBytes.Length == 0)
            return new(false, "", "ai.err.emptyfile");

        try
        {
            using var doc = PdfDocument.Open(pdfBytes);
            var totalPages = doc.NumberOfPages;
            if (totalPages <= 0)
                return new(false, "", "ai.err.emptyfile");

            if (totalPages > MaxPdfPages)
            {
                return new(
                    false,
                    "",
                    "ai.err.badpdf",
                    totalPages,
                    0,
                    0,
                    null,
                    $"This PDF has {totalPages} pages. Please upload a PDF with up to {MaxPdfPages} pages.");
            }

            var pageLines = new List<(int PageNum, List<VisualLine> Lines, int AlnumCount)>();
            var allCandidates = new List<CandidateImage>();

            foreach (var page in doc.GetPages())
            {
                var lines = ExtractVisualLines(page);
                var alnum = lines.Sum(l => l.Text.Count(char.IsLetterOrDigit));
                pageLines.Add((page.Number, lines, alnum));

                var rawImgs = page.GetImages()?.ToList();
                if (rawImgs is null || rawImgs.Count == 0) continue;

                // Decode first, then drop Word drop-shadow/mask layers overlapping a real photo
                var decoded = new List<(IPdfImage Img, string Mime, byte[] Bytes)>();
                foreach (var img in rawImgs.Where(i => !i.IsImageMask && i.BoundingBox.Width >= 55 && i.BoundingBox.Height >= 25))
                {
                    if (TryDecodeImageBytes(img, out var mime, out var bytes))
                        decoded.Add((img, mime, bytes));
                }

                static bool OverlapsStrongly(UglyToad.PdfPig.Core.PdfRectangle a, UglyToad.PdfPig.Core.PdfRectangle b)
                {
                    var x1 = Math.Max(a.Left, b.Left);
                    var x2 = Math.Min(a.Right, b.Right);
                    var y1 = Math.Max(a.Bottom, b.Bottom);
                    var y2 = Math.Min(a.Top, b.Top);
                    if (x2 <= x1 || y2 <= y1) return false;
                    var inter = (x2 - x1) * (y2 - y1);
                    var minArea = Math.Min(a.Width * a.Height, b.Width * b.Height);
                    return minArea > 0 && (inter / minArea) >= 0.65;
                }

                var realImgs = new List<(IPdfImage Img, string Mime, byte[] Bytes)>();
                foreach (var cand in decoded
                    .OrderByDescending(d => d.Mime == "image/jpeg")
                    .ThenByDescending(d => d.Bytes.Length))
                {
                    if (realImgs.Any(kept => OverlapsStrongly(kept.Img.BoundingBox, cand.Img.BoundingBox)))
                        continue; // Skip overlapping grey drop-shadow / soft-mask layer
                    realImgs.Add(cand);
                }

                var usedCaptionIndices = new HashSet<int>();
                var idx = 0;

                foreach (var (img, mime, bytes) in realImgs
                    .OrderByDescending(d => d.Img.BoundingBox.Top)
                    .ThenBy(d => d.Img.BoundingBox.Left))
                {
                    idx++;
                    var hash = Convert.ToHexString(SHA256.HashData(bytes));
                    var caption = FindBestCaptionForImage(lines, img.BoundingBox.Bottom, img.BoundingBox.Top, usedCaptionIndices);

                    allCandidates.Add(new CandidateImage(
                        page.Number,
                        idx,
                        mime,
                        bytes,
                        hash,
                        img.BoundingBox.Left,
                        img.BoundingBox.Bottom,
                        img.BoundingBox.Top,
                        caption));
                }
            }

            // Drop repeated header/footer logos (same hash on 2+ pages)
            var hashCounts = allCandidates
                .GroupBy(c => c.Hash)
                .ToDictionary(g => g.Key, g => g.Select(x => x.PageNumber).Distinct().Count());

            var filtered = allCandidates
                .Where(c => hashCounts[c.Hash] == 1)
                .ToList();

            if (filtered.Count == 0 && allCandidates.Count > 0 && pageLines.Sum(p => p.AlnumCount) < MinReadableChars)
            {
                filtered = allCandidates
                    .GroupBy(c => c.Hash)
                    .Select(g => g.First())
                    .ToList();
            }

            var keptCandidates = filtered
                .OrderBy(c => c.PageNumber)
                .ThenByDescending(c => c.Top)
                .ThenBy(c => c.Left)
                .Take(MaxExtractedImages)
                .ToList();

            var uniqueImages = new List<PdfEmbeddedImage>(keptCandidates.Count);
            var candidateToRef = new Dictionary<CandidateImage, PdfEmbeddedImage>();

            for (var i = 0; i < keptCandidates.Count; i++)
            {
                var c = keptCandidates[i];
                var refId = $"IMG_{i + 1}";
                var cap = string.IsNullOrWhiteSpace(c.Caption)
                    ? $"Figure/Diagram on Page {c.PageNumber} (#{c.IndexOnPage})"
                    : c.Caption;

                var embedded = new PdfEmbeddedImage(refId, c.PageNumber, c.IndexOnPage, c.MimeType, c.Bytes, cap);
                uniqueImages.Add(embedded);
                candidateToRef[c] = embedded;
            }

            var imagesByPage = keptCandidates
                .GroupBy(c => c.PageNumber)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(c => c.Top).ThenBy(c => c.Left).ToList());

            var sb = new StringBuilder();
            var readablePages = 0;
            var skippedImagePages = 0;
            var totalAlnum = 0;

            foreach (var (pageNum, lines, alnum) in pageLines)
            {
                imagesByPage.TryGetValue(pageNum, out var pageCands);
                var hasImg = pageCands is { Count: > 0 };

                if (alnum > 0 || hasImg)
                {
                    if (alnum > 0) totalAlnum += alnum;
                    readablePages++;
                    sb.AppendLine($"[Page {pageNum}]");
                    AppendPageWithInlineImageAnchors(sb, lines, pageCands, candidateToRef);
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

        var byRef = transcriptions
            .Where(t => !string.IsNullOrWhiteSpace(t.Transcription))
            .GroupBy(t => t.RefId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        if (byRef.Count == 0)
            return extractedText;

        var usedRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Replace each inline [ImageRef: IMG_k | ...] marker with [ImageRef: ...] + its transcribed content right in-place
        var merged = Regex.Replace(
            extractedText ?? "",
            @"\[ImageRef:\s*(IMG_\d+)\s*\|\s*([^\|\]]*)\|\s*Page\s*(\d+)\s*\]",
            m =>
            {
                var refId = m.Groups[1].Value.Trim();
                var markerLine = m.Value;
                if (!byRef.TryGetValue(refId, out var t))
                    return markerLine;

                usedRefs.Add(refId);
                return BuildAnnotatedBlock(markerLine, t);
            },
            RegexOptions.IgnoreCase);

        // Fallback: if any transcription wasn't matched inline, append by page order
        var remaining = transcriptions
            .Where(t => !string.IsNullOrWhiteSpace(t.Transcription) && !usedRefs.Contains(t.RefId))
            .OrderBy(t => t.PageNumber)
            .ThenBy(t => t.IndexOnPage)
            .ToList();

        if (remaining.Count > 0)
        {
            var sb = new StringBuilder(merged.TrimEnd());
            foreach (var item in remaining)
            {
                var cap = string.IsNullOrWhiteSpace(item.Caption)
                    ? $"Figure/Diagram on Page {item.PageNumber}"
                    : item.Caption.Trim();
                var markerLine = $"[ImageRef: {item.RefId} | {cap} | Page {item.PageNumber}]";
                sb.AppendLine();
                sb.AppendLine(BuildAnnotatedBlock(markerLine, item));
            }
            merged = sb.ToString();
        }

        return merged.Trim();
    }

    private static string BuildAnnotatedBlock(string markerLine, PdfImageTranscription t)
    {
        var cap = string.IsNullOrWhiteSpace(t.Caption)
            ? $"Figure on Page {t.PageNumber}"
            : t.Caption.Trim();

        var tag = t.HasText
            ? $"[FIGURE_TEXT {t.RefId} ({cap}) | kind={t.Kind}]"
            : $"[FIGURE_VISUAL {t.RefId} ({cap}) | kind={t.Kind}]";

        return $"{markerLine}\n{tag}\n{t.Transcription.Trim()}\n[/FIGURE]";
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

    private static List<VisualLine> ExtractVisualLines(Page page)
    {
        var words = page.GetWords()?.ToList();
        if (words is null || words.Count == 0)
        {
            var raw = (page.Text ?? "").Trim();
            if (string.IsNullOrEmpty(raw)) return new List<VisualLine>();
            return raw.Split('\n')
                .Select((line, i) => new VisualLine(1000 - i * 12, 1010 - i * 12, line.Trim()))
                .Where(l => l.Text.Length > 0)
                .ToList();
        }

        // Detect true 2-column pages (handouts, academic papers, 2-up landscape slides)
        // so LEFT column is read 100% top-to-bottom FIRST, then RIGHT column top-to-bottom!
        var pageWidth = page.Width;
        var pageHeight = page.Height;
        if (pageWidth > 100 && pageHeight > 100 && words.Count >= 40)
        {
            var bodyMinY = pageHeight * 0.09;
            var bodyMaxY = pageHeight * 0.91;
            var bodyWords = words
                .Where(w => w.BoundingBox.Bottom >= bodyMinY && w.BoundingBox.Top <= bodyMaxY)
                .ToList();

            if (bodyWords.Count >= 30 && TryFindTwoColumnSplit(bodyWords, pageWidth, out var splitX))
            {
                var headerWords = words.Where(w => w.BoundingBox.Top > bodyMaxY).ToList();
                var footerWords = words.Where(w => w.BoundingBox.Bottom < bodyMinY).ToList();
                var leftWords = bodyWords.Where(w => (w.BoundingBox.Left + w.BoundingBox.Right) * 0.5 < splitX).ToList();
                var rightWords = bodyWords.Where(w => (w.BoundingBox.Left + w.BoundingBox.Right) * 0.5 >= splitX).ToList();

                var ordered = new List<VisualLine>(64);
                if (headerWords.Count > 0) ordered.AddRange(BuildVisualRows(headerWords));
                ordered.AddRange(BuildVisualRows(leftWords));
                ordered.AddRange(BuildVisualRows(rightWords));
                if (footerWords.Count > 0) ordered.AddRange(BuildVisualRows(footerWords));
                return ordered;
            }
        }

        return BuildVisualRows(words);
    }

    private static bool TryFindTwoColumnSplit(List<Word> bodyWords, double pageWidth, out double splitX)
    {
        splitX = pageWidth * 0.5;
        var bestX = splitX;
        var minCrossings = int.MaxValue;

        for (var i = 0; i <= 24; i++)
        {
            var x = pageWidth * (0.38 + (0.24 * i / 24.0));
            var crossings = 0;
            for (var j = 0; j < bodyWords.Count; j++)
            {
                var bb = bodyWords[j].BoundingBox;
                if (bb.Left < x && bb.Right > x)
                    crossings++;
            }
            if (crossings < minCrossings)
            {
                minCrossings = crossings;
                bestX = x;
            }
        }

        if (minCrossings > Math.Max(3, (int)(bodyWords.Count * 0.015)))
            return false;

        var sorted = bodyWords
            .OrderByDescending(w => Math.Round(w.BoundingBox.Bottom, 1))
            .ThenBy(w => w.BoundingBox.Left)
            .ToList();

        var rows = new List<List<Word>>();
        var current = new List<Word> { sorted[0] };
        var currentY = sorted[0].BoundingBox.Bottom;
        for (var i = 1; i < sorted.Count; i++)
        {
            var w = sorted[i];
            if (Math.Abs(w.BoundingBox.Bottom - currentY) <= 4.2)
                current.Add(w);
            else
            {
                rows.Add(current);
                current = new List<Word> { w };
                currentY = w.BoundingBox.Bottom;
            }
        }
        rows.Add(current);

        var bothRows = 0;
        var leftProseRows = 0;
        var rightProseRows = 0;
        var crossingRows = 0;
        var validGutterRows = 0;

        foreach (var row in rows)
        {
            var left = row.Where(w => (w.BoundingBox.Left + w.BoundingBox.Right) * 0.5 < bestX).ToList();
            var right = row.Where(w => (w.BoundingBox.Left + w.BoundingBox.Right) * 0.5 >= bestX).ToList();
            if (row.Any(w => w.BoundingBox.Left < bestX && w.BoundingBox.Right > bestX))
                crossingRows++;
            if (left.Count >= 3) leftProseRows++;
            if (right.Count >= 3) rightProseRows++;
            if (left.Count > 0 && right.Count > 0)
            {
                bothRows++;
                var gap = right.Min(w => w.BoundingBox.Left) - left.Max(w => w.BoundingBox.Right);
                if (gap >= 10.0) validGutterRows++;
            }
        }

        var isTwoCol = leftProseRows >= 4
            && rightProseRows >= 4
            && bothRows >= 5
            && validGutterRows >= Math.Max(4, (int)(bothRows * 0.75))
            && crossingRows <= Math.Max(2, (int)(rows.Count * 0.12));

        if (!isTwoCol) return false;
        splitX = bestX;
        return true;
    }

    private static List<VisualLine> BuildVisualRows(List<Word> words)
    {
        if (words.Count == 0) return new List<VisualLine>();

        var sorted = words
            .OrderByDescending(w => Math.Round(w.BoundingBox.Bottom, 1))
            .ThenBy(w => w.BoundingBox.Left)
            .ToList();

        var rows = new List<List<Word>>();
        var current = new List<Word>();
        var currentY = sorted[0].BoundingBox.Bottom;

        foreach (var w in sorted)
        {
            if (Math.Abs(w.BoundingBox.Bottom - currentY) <= 4.2)
            {
                current.Add(w);
            }
            else
            {
                rows.Add(current);
                current = new List<Word> { w };
                currentY = w.BoundingBox.Bottom;
            }
        }
        if (current.Count > 0) rows.Add(current);

        var result = new List<VisualLine>(rows.Count);
        foreach (var row in rows)
        {
            var ordered = row.OrderBy(w => w.BoundingBox.Left).ToList();
            var sb = new StringBuilder();
            for (var i = 0; i < ordered.Count; i++)
            {
                if (i > 0)
                {
                    var prev = ordered[i - 1];
                    var curr = ordered[i];
                    var gap = curr.BoundingBox.Left - prev.BoundingBox.Right;
                    var colGap = Math.Max(18.0, curr.BoundingBox.Height * 1.9);
                    sb.Append(gap > colGap ? " | " : " ");
                }
                sb.Append(ordered[i].Text);
            }

            var text = sb.ToString().Trim();
            if (text.Length == 0) continue;

            var minBottom = ordered.Min(w => w.BoundingBox.Bottom);
            var maxTop = ordered.Max(w => w.BoundingBox.Top);
            result.Add(new VisualLine(minBottom, maxTop, text));
        }

        return result;
    }

    private static void AppendPageWithInlineImageAnchors(
        StringBuilder sb,
        List<VisualLine> lines,
        List<CandidateImage>? pageCands,
        Dictionary<CandidateImage, PdfEmbeddedImage> candidateToRef)
    {
        if (pageCands is null || pageCands.Count == 0)
        {
            foreach (var l in lines)
                sb.AppendLine(l.Text);
            return;
        }

        var remainingImgs = new Queue<CandidateImage>(pageCands);

        foreach (var line in lines)
        {
            // Flush images whose bottom edge sits above this text line (meaning the image comes before this line visually)
            while (remainingImgs.Count > 0 && remainingImgs.Peek().Bottom >= line.Top - 2)
            {
                var cand = remainingImgs.Dequeue();
                if (candidateToRef.TryGetValue(cand, out var emb))
                    sb.AppendLine($"[ImageRef: {emb.RefId} | {emb.Caption} | Page {emb.PageNumber}]");
            }

            sb.AppendLine(line.Text);
        }

        while (remainingImgs.Count > 0)
        {
            var cand = remainingImgs.Dequeue();
            if (candidateToRef.TryGetValue(cand, out var emb))
                sb.AppendLine($"[ImageRef: {emb.RefId} | {emb.Caption} | Page {emb.PageNumber}]");
        }
    }

    private static string? FindBestCaptionForImage(
        List<VisualLine> lines,
        double imgBottom,
        double imgTop,
        HashSet<int> usedIndices)
    {
        // Pass 1: Look strictly BELOW the image (standard academic "Figure N. Title" sits right below image)
        var bestBelowIdx = -1;
        var bestBelowDist = double.MaxValue;

        for (var i = 0; i < lines.Count; i++)
        {
            if (usedIndices.Contains(i)) continue;
            var l = lines[i];
            if (!CaptionRegex.IsMatch(l.Text)) continue;

            // Caption sits below image: l.Top <= imgBottom + 8 and within 65pt below
            if (l.Top <= imgBottom + 8 && imgBottom - l.Top <= 65)
            {
                var dist = Math.Abs(imgBottom - l.Top);
                if (dist < bestBelowDist)
                {
                    bestBelowDist = dist;
                    bestBelowIdx = i;
                }
            }
        }

        if (bestBelowIdx >= 0)
        {
            usedIndices.Add(bestBelowIdx);
            return lines[bestBelowIdx].Text;
        }

        // Pass 2: Look right ABOVE the image if caption is placed above
        var bestAboveIdx = -1;
        var bestAboveDist = double.MaxValue;
        for (var i = 0; i < lines.Count; i++)
        {
            if (usedIndices.Contains(i)) continue;
            var l = lines[i];
            if (!CaptionRegex.IsMatch(l.Text)) continue;

            if (l.Bottom >= imgTop - 8 && l.Bottom - imgTop <= 55)
            {
                var dist = Math.Abs(l.Bottom - imgTop);
                if (dist < bestAboveDist)
                {
                    bestAboveDist = dist;
                    bestAboveIdx = i;
                }
            }
        }

        if (bestAboveIdx >= 0)
        {
            usedIndices.Add(bestAboveIdx);
            return lines[bestAboveIdx].Text;
        }

        return null;
    }

    private static bool TryDecodeImageBytes(IPdfImage img, out string mimeType, out byte[] bytes)
    {
        try
        {
            // Fast path: prefer raw JPEG stream if embedded as /DCTDecode (0 re-encoding!)
            var raw = img.RawMemory.ToArray();
            if (raw.Length > 256 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF)
            {
                mimeType = "image/jpeg";
                bytes = raw;
                return true;
            }

            if (img.TryGetPng(out var pngBytes) && pngBytes.Length > 256)
            {
                Console.WriteLine($"[PDF IMG] png {img.WidthInSamples}x{img.HeightInSamples} len={pngBytes.Length} bpc={img.BitsPerComponent} cs={img.ColorSpaceDetails?.Type}");
                mimeType = "image/png";
                bytes = pngBytes;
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