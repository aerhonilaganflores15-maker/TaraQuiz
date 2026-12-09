using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaraQuiz.Data;
using Wp = DocumentFormat.OpenXml.Wordprocessing;

namespace TaraQuiz.Services;

public sealed class ReviewerExportService
{
    private const string ModelLogPrefix = "[reviewer] ";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private sealed record CachedReviewerDoc(
        string Token,
        string UserId,
        string SubjectName,
        string Title,
        string Overview,
        List<ReviewerSection> Sections,
        DateTime ExpiresUtc);

    private static readonly ConcurrentDictionary<string, CachedReviewerDoc> Cache = new();

    private readonly IServiceScopeFactory _scopes;
    private readonly AiProviderRouter _router;
    private readonly IOptionsMonitor<AiSettings> _options;

    public ReviewerExportService(
        IServiceScopeFactory scopes,
        AiProviderRouter router,
        IOptionsMonitor<AiSettings> options)
    {
        _scopes = scopes;
        _router = router;
        _options = options;
    }

    public async Task<(int UsedToday, int Limit, bool IsGuest)> GetDailyUsageAsync(string userId)
    {
        var cfg = _options.CurrentValue;
        var startUtc = GetManilaTodayStartUtc();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var isGuest = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.IsGuestAccount)
            .FirstOrDefaultAsync();

        var limit = isGuest
            ? Math.Max(1, cfg.GuestDailyReviewerExportLimit)
            : Math.Max(1, cfg.DailyReviewerExportLimit);

        var used = await db.AiUsageLogs.AsNoTracking()
            .CountAsync(x => x.UserId == userId && x.CreatedAt >= startUtc && x.Model.StartsWith(ModelLogPrefix));

        return (used, limit, isGuest);
    }

    public async Task<ReviewerExportResult> GenerateForSubjectAsync(
        string userId,
        string? subjectNameFilter,
        string language,
        string detailLevel,
        CancellationToken ct = default)
    {
        PruneExpired();

        var (used, limit, _) = await GetDailyUsageAsync(userId);
        if (used >= limit)
        {
            return new(false, null, subjectNameFilter ?? "", "", "", new(), used, limit,
                language == "ph"
                    ? $"Naabot mo na ang daily AI reviewer export limit ({used}/{limit}). Subukan ulit bukas!"
                    : $"You reached today's AI reviewer export limit ({used}/{limit}). Try again tomorrow!");
        }

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var targetSubj = (subjectNameFilter ?? string.Empty).Trim();

        var sets = await db.QuestionSets
            .AsNoTracking()
            .Include(s => s.Topic)
                .ThenInclude(t => t!.Subject)
            .Include(s => s.Questions)
                .ThenInclude(q => q.Choices)
            .Where(s => s.CreatedByUserId == userId &&
                        (targetSubj == ""
                            ? (s.Topic == null || s.Topic.Subject == null || s.Topic.Subject.Name == "")
                            : (s.Topic != null && s.Topic.Subject != null && s.Topic.Subject.Name == targetSubj)))
            .OrderBy(s => s.Topic != null ? s.Topic.Name : "")
            .ThenBy(s => s.Id)
            .ToListAsync(ct);

        if (sets.Count == 0 || sets.All(s => s.Questions.Count == 0))
        {
            return new(false, null, targetSubj, "", "", new(), used, limit,
                language == "ph"
                    ? "Walang laman na questions ang subject na ito para gawing reviewer."
                    : "This subject doesn't have any study material yet.");
        }

        var displaySubject = string.IsNullOrWhiteSpace(targetSubj)
            ? (language == "ph" ? "General Review" : "General Study Notes")
            : targetSubj;

        var rawMaterial = BuildSourceMaterial(displaySubject, sets);
        var langLabel = language == "ph" ? "Filipino / Taglish (clear and student-friendly)" : "English";
        var depthHint = detailLevel == "detailed"
            ? "Include thorough explanations, cause-and-effect links, examples, and 5-8 keyPoints per topic."
            : "Keep explanations crisp and scannable, with 3-5 high-yield keyPoints per topic.";

        var sysPrompt = $$"""
            You are TaraOwl, creating a clean, student-friendly STUDY REVIEWER HANDOUT for "{{displaySubject}}".
            IMPORTANT RULES:
            1. Turn the provided quiz items, answers, explanations, and source passages into PURE STUDY NOTES / HANDOUTS — NEVER output quiz questions, choices, blanks, or Q&A prompts!
            2. Reorganize concepts in logical study order grouped by topic, removing duplicates and clarifying definitions.
            3. Language: {{langLabel}}.
            4. {{depthHint}}
            5. Keep every fact strictly grounded in the provided study material.

            Return STRICT JSON only:
            {
              "title": "{{displaySubject}} — Study Reviewer",
              "overview": "2-3 sentence student-friendly overview of the whole subject.",
              "sections": [
                {
                  "topic": "Topic Heading",
                  "summary": "Clear, easy-to-read paragraph explaining the core idea of this topic.",
                  "keyPoints": [
                    { "term": "Key Term or Concept", "detail": "Concise, accurate explanation to remember." }
                  ],
                  "takeaways": ["Short 1-line memory takeaway"]
                }
              ]
            }
            """;

        var res = await _router.CompleteChatJsonAsync(
            userId, sysPrompt, Array.Empty<ChatTurn>(), rawMaterial, ModelLogPrefix, ct);

        if (!res.Ok)
        {
            return new(false, null, displaySubject, "", "", new(), used, limit,
                res.Error ?? "Could not generate reviewer right now. Please try again.");
        }

        AiReviewerJson? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<AiReviewerJson>(res.Json, JsonOpts);
        }
        catch
        {
            return new(false, null, displaySubject, "", "", new(), used, limit,
                "Could not parse AI reviewer output. Please try again.");
        }

        if (parsed is null || parsed.Sections.Count == 0)
        {
            return new(false, null, displaySubject, "", "", new(), used, limit,
                "AI returned an empty reviewer. Please try again.");
        }

        var cleanTitle = string.IsNullOrWhiteSpace(parsed.Title)
            ? $"{displaySubject} — Study Reviewer"
            : parsed.Title.Trim();

        var cleanOverview = (parsed.Overview ?? "").Trim();
        var cleanSections = parsed.Sections
            .Where(s => !string.IsNullOrWhiteSpace(s.Topic))
            .Select(s => new ReviewerSection(
                s.Topic.Trim(),
                (s.Summary ?? "").Trim(),
                s.KeyPoints
                    .Where(k => !string.IsNullOrWhiteSpace(k.Term) || !string.IsNullOrWhiteSpace(k.Detail))
                    .Select(k => new ReviewerKeyPoint(k.Term.Trim(), k.Detail.Trim()))
                    .ToList(),
                s.Takeaways
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Select(t => t.Trim())
                    .ToList()))
            .ToList();

        var token = Guid.NewGuid().ToString("N");
        Cache[token] = new CachedReviewerDoc(
            token, userId, displaySubject, cleanTitle, cleanOverview, cleanSections,
            DateTime.UtcNow.AddHours(2));

        var (newUsed, newLimit, _) = await GetDailyUsageAsync(userId);

        return new(true, token, displaySubject, cleanTitle, cleanOverview, cleanSections,
            newUsed, newLimit, null);
    }

    public (byte[] Bytes, string ContentType, string FileName)? BuildDownloadFile(
        string userId, string token, string format)
    {
        PruneExpired();

        if (string.IsNullOrWhiteSpace(token) || !Cache.TryGetValue(token, out var doc))
            return null;

        if (!string.Equals(doc.UserId, userId, StringComparison.Ordinal))
            return null;

        var safeSlug = SanitizeSlug(doc.SubjectName);
        if (string.Equals(format, "docx", StringComparison.OrdinalIgnoreCase))
        {
            var bytes = BuildDocx(doc);
            return (bytes,
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                $"{safeSlug}_Reviewer.docx");
        }

        var pdfBytes = BuildPdf(doc);
        return (pdfBytes, "application/pdf", $"{safeSlug}_Reviewer.pdf");
    }

    // -----------------------------------------------------------------------
    // Source material builder (aggregates all quizzes in a subject)
    // -----------------------------------------------------------------------

    private static string BuildSourceMaterial(string subject, List<global::TaraQuiz.Models.QuestionSet> sets)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"SUBJECT: {subject}");
        sb.AppendLine();

        foreach (var topicGroup in sets.GroupBy(s => s.Topic?.Name ?? "General"))
        {
            sb.AppendLine($"=== TOPIC: {topicGroup.Key} ===");
            foreach (var set in topicGroup)
            {
                sb.AppendLine($"[Quiz: {set.Title}]");
                foreach (var q in set.Questions.OrderBy(x => x.Id))
                {
                    var correct = string.Join("; ",
                        q.Choices.Where(c => c.IsCorrect).Select(c => c.Text.Trim()));
                    if (string.IsNullOrWhiteSpace(correct))
                        correct = q.Choices.FirstOrDefault()?.Text?.Trim() ?? "";

                    sb.Append($"- Concept: {q.Text.Trim()} => Fact/Answer: {correct}");
                    if (!string.IsNullOrWhiteSpace(q.Explanation))
                        sb.Append($" | Note: {q.Explanation.Trim()}");
                    if (!string.IsNullOrWhiteSpace(q.SourcePassage) &&
                        !q.SourcePassage.StartsWith("[", StringComparison.Ordinal))
                        sb.Append($" | Source: {q.SourcePassage.Trim()}");
                    sb.AppendLine();

                    if (sb.Length >= 18000) break;
                }
                if (sb.Length >= 18000) break;
            }
            sb.AppendLine();
            if (sb.Length >= 18000) break;
        }

        return sb.ToString();
    }

    // -----------------------------------------------------------------------
    // Word (.docx) generator using DocumentFormat.OpenXml
    // -----------------------------------------------------------------------

    private static byte[] BuildDocx(CachedReviewerDoc doc)
    {
        using var ms = new MemoryStream();
        using (var wordDoc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            var mainPart = wordDoc.AddMainDocumentPart();
            mainPart.Document = new Wp.Document();
            var body = mainPart.Document.AppendChild(new Wp.Body());

            // Page margins
            body.AppendChild(new Wp.SectionProperties(
                new Wp.PageMargin { Top = 1080, Bottom = 1080, Left = 1080, Right = 1080 }));

            // Title
            body.AppendChild(MakeParagraph(doc.Title, 36, bold: true, colorHex: "0F766E", spaceAfter: 80));
            var stamp = DateTime.UtcNow.AddHours(8).ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);
            body.AppendChild(MakeParagraph(
                $"TaraQuiz AI Study Reviewer  ·  {doc.Sections.Count} topics  ·  {stamp}",
                18, bold: false, colorHex: "64748B", spaceAfter: 200));

            if (!string.IsNullOrWhiteSpace(doc.Overview))
            {
                body.AppendChild(MakeParagraph(doc.Overview, 22, bold: false, colorHex: "1E293B", spaceAfter: 240));
            }

            for (var i = 0; i < doc.Sections.Count; i++)
            {
                var sec = doc.Sections[i];
                body.AppendChild(MakeParagraph(
                    $"{i + 1}. {sec.Topic}", 28, bold: true, colorHex: "0F766E", spaceBefore: 160, spaceAfter: 100));

                if (!string.IsNullOrWhiteSpace(sec.Summary))
                {
                    body.AppendChild(MakeParagraph(sec.Summary, 21, bold: false, colorHex: "334155", spaceAfter: 120));
                }

                foreach (var kp in sec.KeyPoints)
                {
                    var p = new Wp.Paragraph(
                        new Wp.ParagraphProperties(
                            new Wp.Indentation { Left = "360" },
                            new Wp.SpacingBetweenLines { After = "80", Line = "276", LineRule = Wp.LineSpacingRuleValues.Auto }));

                    p.AppendChild(MakeRun("•  ", 21, bold: true, colorHex: "F97316"));
                    if (!string.IsNullOrWhiteSpace(kp.Term))
                    {
                        p.AppendChild(MakeRun(kp.Term + (string.IsNullOrWhiteSpace(kp.Detail) ? "" : ": "),
                            21, bold: true, colorHex: "102A2A"));
                    }
                    if (!string.IsNullOrWhiteSpace(kp.Detail))
                    {
                        p.AppendChild(MakeRun(kp.Detail, 21, bold: false, colorHex: "1E293B"));
                    }
                    body.AppendChild(p);
                }

                if (sec.Takeaways.Count > 0)
                {
                    body.AppendChild(MakeParagraph(
                        "Quick Takeaways", 20, bold: true, colorHex: "C2410C", spaceBefore: 80, spaceAfter: 60));

                    foreach (var t in sec.Takeaways)
                    {
                        var tp = new Wp.Paragraph(
                            new Wp.ParagraphProperties(
                                new Wp.Indentation { Left = "360" },
                                new Wp.SpacingBetweenLines { After = "60", Line = "260", LineRule = Wp.LineSpacingRuleValues.Auto }));
                        tp.AppendChild(MakeRun("✓  ", 20, bold: true, colorHex: "0F766E"));
                        tp.AppendChild(MakeRun(t, 20, bold: false, colorHex: "334155"));
                        body.AppendChild(tp);
                    }
                }
            }

            mainPart.Document.Save();
        }
        return ms.ToArray();
    }

    private static Wp.Paragraph MakeParagraph(
        string text, int halfPtSize, bool bold, string colorHex, int spaceBefore = 0, int spaceAfter = 100)
    {
        var p = new Wp.Paragraph(
            new Wp.ParagraphProperties(
                new Wp.SpacingBetweenLines
                {
                    Before = spaceBefore.ToString(CultureInfo.InvariantCulture),
                    After = spaceAfter.ToString(CultureInfo.InvariantCulture),
                    Line = "276",
                    LineRule = Wp.LineSpacingRuleValues.Auto
                }));
        p.AppendChild(MakeRun(text, halfPtSize, bold, colorHex));
        return p;
    }

    private static Wp.Run MakeRun(string text, int halfPtSize, bool bold, string colorHex)
    {
        var rPr = new Wp.RunProperties(
            new Wp.RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" },
            new Wp.Color { Val = colorHex },
            new Wp.FontSize { Val = halfPtSize.ToString(CultureInfo.InvariantCulture) });
        if (bold) rPr.AppendChild(new Wp.Bold());

        return new Wp.Run(rPr, new Wp.Text(text) { Space = SpaceProcessingModeValues.Preserve });
    }

    // -----------------------------------------------------------------------
    // Pure C# Multi-Page A4 PDF 1.4 Writer (zero external dependency)
    // -----------------------------------------------------------------------

    private static byte[] BuildPdf(CachedReviewerDoc doc)
    {
        const double pageW = 595.0;
        const double pageH = 842.0;
        const double margin = 50.0;
        const double usableW = pageW - (margin * 2);

        var pages = new List<StringBuilder>();
        var cur = new StringBuilder();
        double y = pageH - margin;

        void StartNewPage()
        {
            if (cur.Length > 0) pages.Add(cur);
            cur = new StringBuilder();
            y = pageH - margin;
        }

        void EnsureSpace(double needed)
        {
            if (y - needed < margin + 28)
                StartNewPage();
        }

        void DrawTextLine(string text, double x, double baselineY, bool bold, double size, double r, double g, double b)
        {
            var font = bold ? "F2" : "F1";
            var safe = PdfEscape(text);
            cur.AppendFormat(CultureInfo.InvariantCulture,
                "BT /{0} {1:0.##} Tf {2:0.###} {3:0.###} {4:0.###} rg {5:0.##} {6:0.##} Td ({7}) Tj ET\n",
                font, size, r, g, b, x, baselineY, safe);
        }

        void DrawWrapped(string text, double indent, bool bold, double size, double lineH, double r, double g, double b)
        {
            var lines = WrapText(text, usableW - indent, size, bold);
            foreach (var line in lines)
            {
                EnsureSpace(lineH);
                DrawTextLine(line, margin + indent, y, bold, size, r, g, b);
                y -= lineH;
            }
        }

        // Top accent bar on page 1
        cur.AppendFormat(CultureInfo.InvariantCulture,
            "0.059 0.463 0.431 rg {0:0.##} {1:0.##} {2:0.##} 5 re f\n",
            margin, y + 8, usableW);
        y -= 14;

        DrawWrapped(doc.Title, 0, bold: true, size: 19, lineH: 24, r: 0.059, g: 0.463, b: 0.431);
        y -= 2;

        var stamp = DateTime.UtcNow.AddHours(8).ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);
        DrawWrapped($"TaraQuiz AI Study Reviewer  |  {doc.Sections.Count} topics  |  {stamp}",
            0, bold: false, size: 9.5, lineH: 14, r: 0.39, g: 0.45, b: 0.55);
        y -= 10;

        if (!string.IsNullOrWhiteSpace(doc.Overview))
        {
            DrawWrapped(doc.Overview, 0, bold: false, size: 10.5, lineH: 15, r: 0.12, g: 0.16, b: 0.23);
            y -= 10;
        }

        for (var i = 0; i < doc.Sections.Count; i++)
        {
            var sec = doc.Sections[i];
            EnsureSpace(52);

            y -= 6;
            cur.AppendFormat(CultureInfo.InvariantCulture,
                "0.863 0.922 0.906 rg {0:0.##} {1:0.##} {2:0.##} 1 re f\n",
                margin, y + 14, usableW);

            DrawWrapped($"{i + 1}. {sec.Topic}", 0, bold: true, size: 13.5, lineH: 19, r: 0.059, g: 0.463, b: 0.431);
            y -= 4;

            if (!string.IsNullOrWhiteSpace(sec.Summary))
            {
                DrawWrapped(sec.Summary, 0, bold: false, size: 10.2, lineH: 15, r: 0.20, g: 0.25, b: 0.33);
                y -= 5;
            }

            foreach (var kp in sec.KeyPoints)
            {
                var line = string.IsNullOrWhiteSpace(kp.Term)
                    ? $"- {kp.Detail}"
                    : (string.IsNullOrWhiteSpace(kp.Detail) ? $"- {kp.Term}" : $"- {kp.Term}: {kp.Detail}");
                DrawWrapped(line, 12, bold: false, size: 10.0, lineH: 14.5, r: 0.08, g: 0.14, b: 0.14);
                y -= 2;
            }

            if (sec.Takeaways.Count > 0)
            {
                y -= 3;
                EnsureSpace(26);
                DrawWrapped("Quick Takeaways:", 6, bold: true, size: 9.8, lineH: 14, r: 0.76, g: 0.25, b: 0.05);
                foreach (var t in sec.Takeaways)
                {
                    DrawWrapped("* " + t, 14, bold: false, size: 9.8, lineH: 14, r: 0.20, g: 0.25, b: 0.33);
                }
            }

            y -= 6;
        }

        if (cur.Length > 0) pages.Add(cur);
        if (pages.Count == 0) pages.Add(new StringBuilder());

        // Add footer page numbers
        for (var pIdx = 0; pIdx < pages.Count; pIdx++)
        {
            var footer = $"TaraQuiz AI Study Reviewer  -  Page {pIdx + 1} of {pages.Count}";
            var safeFooter = PdfEscape(footer);
            pages[pIdx].AppendFormat(CultureInfo.InvariantCulture,
                "BT /F1 8.5 Tf 0.45 0.50 0.58 rg {0:0.##} 28 Td ({1}) Tj ET\n",
                margin, safeFooter);
        }

        // Assemble PDF binary structure
        using var outStream = new MemoryStream();
        void WriteAscii(string s)
        {
            var b = Encoding.ASCII.GetBytes(s);
            outStream.Write(b, 0, b.Length);
        }

        WriteAscii("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");

        // Object numbering:
        // 1: Catalog, 2: Pages, 3: F1 Helvetica, 4: F2 Helvetica-Bold
        // Then pairs per page: (5 + 2*i) = Page, (6 + 2*i) = Content stream
        var objCount = 4 + (pages.Count * 2);
        var offsets = new long[objCount + 1];

        void BeginObj(int id)
        {
            offsets[id] = outStream.Position;
            WriteAscii($"{id} 0 obj\n");
        }

        BeginObj(1);
        WriteAscii("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

        var kidsList = new StringBuilder();
        for (var i = 0; i < pages.Count; i++)
            kidsList.Append($"{5 + (i * 2)} 0 R ");

        BeginObj(2);
        WriteAscii($"<< /Type /Pages /Count {pages.Count} /Kids [ {kidsList}] >>\nendobj\n");

        BeginObj(3);
        WriteAscii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\nendobj\n");

        BeginObj(4);
        WriteAscii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>\nendobj\n");

        for (var i = 0; i < pages.Count; i++)
        {
            var pageObjId = 5 + (i * 2);
            var contentObjId = 6 + (i * 2);
            var streamBytes = Encoding.Latin1.GetBytes(pages[i].ToString());

            BeginObj(pageObjId);
            WriteAscii(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents {contentObjId} 0 R >>\nendobj\n");

            BeginObj(contentObjId);
            WriteAscii($"<< /Length {streamBytes.Length} >>\nstream\n");
            outStream.Write(streamBytes, 0, streamBytes.Length);
            WriteAscii("\nendstream\nendobj\n");
        }

        var xrefPos = outStream.Position;
        WriteAscii($"xref\n0 {objCount + 1}\n");
        WriteAscii("0000000000 65535 f \n");
        for (var id = 1; id <= objCount; id++)
            WriteAscii($"{offsets[id]:D10} 00000 n \n");

        WriteAscii($"trailer\n<< /Size {objCount + 1} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF");
        return outStream.ToArray();
    }

    private static List<string> WrapText(string text, double maxWidthPt, double fontSize, bool bold)
    {
        var clean = ToPdfSafeText(text);
        if (clean.Length == 0) return new();

        var approxCharWidth = fontSize * (bold ? 0.56 : 0.51);
        var maxChars = Math.Max(18, (int)Math.Floor(maxWidthPt / approxCharWidth));

        var result = new List<string>();
        foreach (var rawPara in clean.Split('\n'))
        {
            var para = rawPara.Trim();
            if (para.Length == 0) continue;

            var words = para.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var line = new StringBuilder();
            foreach (var w in words)
            {
                if (line.Length == 0)
                {
                    if (w.Length <= maxChars)
                    {
                        line.Append(w);
                    }
                    else
                    {
                        var idx = 0;
                        while (idx < w.Length)
                        {
                            var take = Math.Min(maxChars, w.Length - idx);
                            result.Add(w.Substring(idx, take));
                            idx += take;
                        }
                    }
                }
                else if (line.Length + 1 + w.Length <= maxChars)
                {
                    line.Append(' ').Append(w);
                }
                else
                {
                    result.Add(line.ToString());
                    line.Clear();
                    line.Append(w.Length > maxChars ? w[..maxChars] : w);
                }
            }
            if (line.Length > 0) result.Add(line.ToString());
        }
        return result;
    }

    private static string ToPdfSafeText(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var normalized = input
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Replace('\t', ' ')
            .Replace('•', '-')
            .Replace('✓', '*')
            .Replace('→', '-')
            .Replace('—', '-')
            .Replace('–', '-')
            .Replace('“', '"')
            .Replace('”', '"')
            .Replace('‘', '\'')
            .Replace('’', '\'');

        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (ch == '\n' || (ch >= 32 && ch <= 126) || (ch >= 160 && ch <= 255))
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string PdfEscape(string s) =>
        s.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");

    private static string SanitizeSlug(string name)
    {
        var chars = name.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_').ToArray();
        var s = new string(chars).Trim().Replace(' ', '_');
        return string.IsNullOrWhiteSpace(s) ? "TaraQuiz" : (s.Length > 40 ? s[..40] : s);
    }

    private static DateTime GetManilaTodayStartUtc()
    {
        var manilaToday = DateTime.UtcNow.AddHours(8).Date;
        return manilaToday.AddHours(-8);
    }

    private static void PruneExpired()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in Cache)
        {
            if (kv.Value.ExpiresUtc <= now)
                Cache.TryRemove(kv.Key, out _);
        }
    }

    private sealed class AiReviewerJson
    {
        public string? Title { get; set; }
        public string? Overview { get; set; }
        public List<AiSectionJson> Sections { get; set; } = new();
    }

    private sealed class AiSectionJson
    {
        public string Topic { get; set; } = "";
        public string? Summary { get; set; }
        public List<AiKeyPointJson> KeyPoints { get; set; } = new();
        public List<string> Takeaways { get; set; } = new();
    }

    private sealed class AiKeyPointJson
    {
        public string Term { get; set; } = "";
        public string Detail { get; set; } = "";
    }
}