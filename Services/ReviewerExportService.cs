using System.Collections.Concurrent;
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
    public const int GuestMaxSavedReviewers = 3;
    private const int MinNotesChars = 80;
    private const int MaxCharsPerCall = 12_000;
    private const int MaxTotalNotesChars = 24_000;

    private static readonly string[] Palette =
        { "#0f766e", "#f97316", "#2563eb", "#9333ea", "#dc2626", "#ca8a04", "#0891b2", "#16a34a" };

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
    private readonly IOptionsMonitor<AiSettings> _aiOptions;

    public ReviewerExportService(
        IServiceScopeFactory scopes,
        AiProviderRouter router,
        IOptionsMonitor<AiSettings> aiOptions)
    {
        _scopes = scopes;
        _router = router;
        _aiOptions = aiOptions;
    }

    // -----------------------------------------------------------------------
    // Quotas (Daily AI Generation Limit + Guest Saved Reviewer Cap)
    // -----------------------------------------------------------------------
    public async Task<(int Used, int Limit, bool IsGuest)> GetDailyUsageAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var isGuest = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.IsGuestAccount)
            .FirstOrDefaultAsync();

        var cfg = _aiOptions.CurrentValue;
        var limit = isGuest
            ? Math.Max(1, cfg.GuestDailyReviewerExportLimit)
            : Math.Max(1, cfg.DailyReviewerExportLimit);

        var startUtc = GetManilaTodayStartUtc();
        var used = await db.AiUsageLogs.AsNoTracking()
            .CountAsync(l => l.UserId == userId
                          && l.CreatedAt >= startUtc
                          && l.Model.StartsWith("[reviewer] "));

        return (used, limit, isGuest);
    }

    public async Task<(int Count, int? Limit)> GetReviewerQuotaAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var isGuest = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.IsGuestAccount)
            .FirstOrDefaultAsync();

        var count = await db.StudyReviewers.AsNoTracking()
            .CountAsync(r => r.UserId == userId);

        return (count, isGuest ? GuestMaxSavedReviewers : null);
    }

    // -----------------------------------------------------------------------
    // Saved Reviewer CRUD (Zero AI Calls)
    // -----------------------------------------------------------------------
    public async Task<List<SavedReviewerSummary>> GetAllAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var rows = await db.StudyReviewers.AsNoTracking()
            .Where(r => r.UserId == userId)
            .OrderByDescending(r => r.UpdatedAt)
            .ThenByDescending(r => r.Id)
            .Select(r => new
            {
                r.Id,
                r.Title,
                r.SubjectName,
                r.SubjectColor,
                r.SourceType,
                r.Language,
                r.DetailLevel,
                r.SectionsJson,
                r.CreatedAt,
                r.UpdatedAt
            })
            .ToListAsync();

        return rows.Select(r => new SavedReviewerSummary(
            r.Id,
            r.Title,
            r.SubjectName,
            string.IsNullOrWhiteSpace(r.SubjectColor) ? "#0f766e" : r.SubjectColor,
            r.SourceType,
            r.Language,
            r.DetailLevel,
            ParseSections(r.SectionsJson).Count,
            r.CreatedAt,
            r.UpdatedAt)).ToList();
    }

    public async Task<SavedReviewerDetail?> GetByIdAsync(string userId, int reviewerId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var row = await db.StudyReviewers.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == reviewerId && r.UserId == userId);

        return row is null ? null : ToDetail(row);
    }

    public async Task<bool> UpdateMetaAsync(string userId, int reviewerId, string title, string subjectName)
    {
        var cleanTitle = (title ?? "").Trim();
        var cleanSubject = (subjectName ?? "").Trim();
        if (cleanTitle.Length == 0 || cleanSubject.Length == 0)
            return false;

        if (ContentSafetyFilter.CheckInput(cleanTitle) != SafetyOutcome.Safe ||
            ContentSafetyFilter.CheckInput(cleanSubject) != SafetyOutcome.Safe)
            return false;

        if (cleanTitle.Length > 180) cleanTitle = cleanTitle[..180];
        if (cleanSubject.Length > 120) cleanSubject = cleanSubject[..120];

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var row = await db.StudyReviewers
            .FirstOrDefaultAsync(r => r.Id == reviewerId && r.UserId == userId);

        if (row is null) return false;

        row.Title = cleanTitle;
        row.SubjectName = cleanSubject;
        row.SubjectColor = await ResolveSubjectColorAsync(db, userId, cleanSubject);
        row.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync();
        return true;
    }

    public async Task<bool> DeleteAsync(string userId, int reviewerId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var row = await db.StudyReviewers
            .FirstOrDefaultAsync(r => r.Id == reviewerId && r.UserId == userId);

        if (row is null) return false;

        db.StudyReviewers.Remove(row);
        await db.SaveChangesAsync();
        return true;
    }

    // -----------------------------------------------------------------------
    // 1) Generate & Save Reviewer from Existing Subject Quizzes (1 AI Call)
    // -----------------------------------------------------------------------
    public async Task<ReviewerGenerateResult> GenerateFromSubjectAsync(
        string userId,
        string? subjectKey,
        string? customTitle,
        string lang,
        string detailLevel,
        CancellationToken ct = default)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(customTitle) &&
            ContentSafetyFilter.CheckInput(customTitle) != SafetyOutcome.Safe)
        {
            return new(false, null, null, 0, 1,
                isPh ? "Hindi pinapayagan ang ganyang pamagat." : "Please use an appropriate reviewer title.");
        }

        var (used, limit, isGuest) = await GetDailyUsageAsync(userId);
        if (used >= limit)
        {
            var msg = isGuest
                ? (isPh
                    ? $"Naabot mo na ang Guest limit ({limit} reviewer bawat araw). Mag-sign up nang libre para sa mas mataas na limit!"
                    : $"You reached the Guest daily limit ({limit} reviewers/day). Sign up free for a higher daily limit!")
                : (isPh
                    ? $"Naabot mo na ang limit ({limit} AI reviewer bawat araw). Bumalik bukas!"
                    : $"You reached your daily limit ({limit} AI reviewers/day). Try again tomorrow!");
            return new(false, null, null, used, limit, msg);
        }

        var (savedCount, savedLimit) = await GetReviewerQuotaAsync(userId);
        if (savedLimit is int gl && savedCount >= gl)
        {
            return new(false, null, null, used, limit,
                isPh
                    ? $"Hanggang {gl} saved reviewers lang ang puwede sa Guest account. Mag-bura ng luma o mag-sign up nang libre!"
                    : $"Guest accounts can save up to {gl} reviewers. Delete one or sign up free for unlimited storage!");
        }

        var targetSubject = (subjectKey ?? "").Trim();
        List<global::TaraQuiz.Models.QuestionSet> sets;
        string subjectColor = "#0f766e";

        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var query = db.QuestionSets
                .AsNoTracking()
                .Include(qs => qs.Topic)!.ThenInclude(t => t!.Subject)
                .Include(qs => qs.Questions).ThenInclude(q => q.Choices)
                .Where(qs => qs.CreatedByUserId == userId);

            if (targetSubject.Length == 0)
            {
                query = query.Where(qs => qs.Topic == null || qs.Topic.Subject == null);
            }
            else
            {
                var lower = targetSubject.ToLower();
                query = query.Where(qs => qs.Topic != null && qs.Topic.Subject != null
                                       && qs.Topic.Subject.Name.ToLower() == lower);
            }

            sets = await query.OrderBy(qs => qs.Topic!.Name).ThenBy(qs => qs.Id).ToListAsync(ct);

            var dbColor = sets.Select(s => s.Topic?.Subject?.Color)
                              .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
            if (!string.IsNullOrWhiteSpace(dbColor))
                subjectColor = dbColor!;
        }

        if (sets.Count == 0 || sets.Sum(s => s.Questions.Count) == 0)
        {
            return new(false, null, null, used, limit,
                isPh ? "Walang laman na quizzes ang subject na ito." : "This subject does not have any quiz items yet.");
        }

        var displaySubject = targetSubject.Length == 0
            ? (isPh ? "Walang Subject" : "Uncategorized")
            : targetSubject;

        var material = BuildSubjectMaterial(displaySubject, sets);
        var (ok, title, overview, sections, err) = await CallReviewerAiAsync(
            userId, material, displaySubject, isSubjectSource: true, lang, detailLevel, "[reviewer] ", ct);

        if (!ok || sections.Count == 0)
        {
            return new(false, null, null, used, limit,
                err ?? (isPh ? "Hindi ma-generate ang reviewer ngayon. Pakisubukan ulit." : "Could not generate the reviewer right now. Please try again."));
        }

        var finalTitle = !string.IsNullOrWhiteSpace(customTitle)
            ? customTitle.Trim()
            : title;
        if (finalTitle.Length > 180) finalTitle = finalTitle[..180];

        SavedReviewerDetail saved;
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (subjectColor == "#0f766e")
                subjectColor = await ResolveSubjectColorAsync(db, userId, displaySubject);

            var entity = new global::TaraQuiz.Models.StudyReviewer
            {
                UserId = userId,
                Title = finalTitle,
                SubjectName = displaySubject.Length > 120 ? displaySubject[..120] : displaySubject,
                SubjectColor = subjectColor,
                SourceType = "Subject",
                Language = isPh ? "ph" : "en",
                DetailLevel = string.Equals(detailLevel, "detailed", StringComparison.OrdinalIgnoreCase) ? "detailed" : "concise",
                Overview = overview,
                SectionsJson = JsonSerializer.Serialize(sections),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            db.StudyReviewers.Add(entity);
            await db.SaveChangesAsync(ct);
            saved = ToDetail(entity);
        }

        var (newUsed, newLimit, _) = await GetDailyUsageAsync(userId);
        return new(true, saved.Id, saved, newUsed, newLimit, null);
    }

    // -----------------------------------------------------------------------
    // 2) Generate & Save Reviewer from PDF or Pasted Notes (Max 1-2 AI Calls)
    // -----------------------------------------------------------------------
    public async Task<ReviewerGenerateResult> GenerateFromNotesAsync(
        string userId,
        string sourceType,
        string? customTitle,
        string? subjectInput,
        string rawText,
        string lang,
        string detailLevel,
        CancellationToken ct = default)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var cleanText = NormalizeNotes(rawText);

        if (cleanText.Count(char.IsLetterOrDigit) < MinNotesChars)
        {
            return new(false, null, null, 0, 1,
                isPh
                    ? "Masyadong maikli ang notes o PDF text. Maglagay ng mas kumpletong aralin (kahit 2-3 pangungusap)."
                    : "The notes or PDF text are too short. Please provide more study material (at least a few sentences).");
        }

        var safety = ContentSafetyFilter.CheckInput(cleanText);
        if (safety == SafetyOutcome.SupportiveAdultHelp)
            return new(false, null, null, 0, 1, Strings.Get("chat.safety.support", isPh ? "ph" : "en"));

        if (safety == SafetyOutcome.Blocked ||
            (!string.IsNullOrWhiteSpace(customTitle) && ContentSafetyFilter.CheckInput(customTitle) != SafetyOutcome.Safe) ||
            (!string.IsNullOrWhiteSpace(subjectInput) && ContentSafetyFilter.CheckInput(subjectInput) != SafetyOutcome.Safe))
        {
            return new(false, null, null, 0, 1,
                isPh
                    ? "May hindi angkop na salita o utos sa inilagay na text."
                    : "Please remove inappropriate words or unsafe instructions from your notes.");
        }

        var (used, limit, isGuest) = await GetDailyUsageAsync(userId);
        if (used >= limit)
        {
            var msg = isGuest
                ? (isPh
                    ? $"Naabot mo na ang Guest limit ({limit} reviewer bawat araw). Mag-sign up nang libre para sa mas mataas na limit!"
                    : $"You reached the Guest daily limit ({limit} reviewers/day). Sign up free for a higher daily limit!")
                : (isPh
                    ? $"Naabot mo na ang limit ({limit} AI reviewer bawat araw). Bumalik bukas!"
                    : $"You reached your daily limit ({limit} AI reviewers/day). Try again tomorrow!");
            return new(false, null, null, used, limit, msg);
        }

        var (savedCount, savedLimit) = await GetReviewerQuotaAsync(userId);
        if (savedLimit is int gl && savedCount >= gl)
        {
            return new(false, null, null, used, limit,
                isPh
                    ? $"Hanggang {gl} saved reviewers lang ang puwede sa Guest account. Mag-bura ng luma o mag-sign up nang libre!"
                    : $"Guest accounts can save up to {gl} reviewers. Delete one or sign up free for unlimited storage!");
        }

        var cleanSubject = (subjectInput ?? "").Trim();
        if (cleanSubject.Length == 0)
            cleanSubject = isPh ? "Pangkalahatang Aralin" : "General Study";
        if (cleanSubject.Length > 120) cleanSubject = cleanSubject[..120];

        var chunks = SplitIntoMaxTwoChunks(cleanText);
        var allSections = new List<ReviewerSection>();
        var finalTitle = "";
        var finalOverview = "";

        for (var i = 0; i < chunks.Count; i++)
        {
            var prefix = i == 0 ? "[reviewer] " : "[reviewer-chunk] ";
            var chunkLabel = chunks.Count > 1
                ? $"{cleanSubject} (Part {i + 1} of {chunks.Count})"
                : cleanSubject;

            var (ok, t, ov, secs, err) = await CallReviewerAiAsync(
                userId, chunks[i], chunkLabel, isSubjectSource: false, lang, detailLevel, prefix, ct);

            if (!ok)
            {
                if (i == 0)
                {
                    return new(false, null, null, used, limit,
                        err ?? (isPh ? "Hindi ma-generate ang reviewer ngayon. Pakisubukan ulit." : "Could not generate the reviewer right now. Please try again."));
                }
                break; // Keep Part 1 if Part 2 failed cleanly
            }

            if (i == 0)
            {
                finalTitle = t;
                finalOverview = ov;
            }
            allSections.AddRange(secs);
        }

        if (allSections.Count == 0)
        {
            return new(false, null, null, used, limit,
                isPh ? "Walang nabuong sections mula sa notes. Pakisubukan ulit." : "Could not organize sections from those notes. Please try again.");
        }

        if (!string.IsNullOrWhiteSpace(customTitle))
            finalTitle = customTitle.Trim();
        if (string.IsNullOrWhiteSpace(finalTitle))
            finalTitle = $"{cleanSubject} — {(isPh ? "Study Reviewer" : "Study Reviewer")}";
        if (finalTitle.Length > 180) finalTitle = finalTitle[..180];

        var normalizedSource = string.Equals(sourceType, "Pdf", StringComparison.OrdinalIgnoreCase)
            ? "Pdf"
            : "Paste";

        SavedReviewerDetail saved;
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var color = await ResolveSubjectColorAsync(db, userId, cleanSubject);

            var entity = new global::TaraQuiz.Models.StudyReviewer
            {
                UserId = userId,
                Title = finalTitle,
                SubjectName = cleanSubject,
                SubjectColor = color,
                SourceType = normalizedSource,
                Language = isPh ? "ph" : "en",
                DetailLevel = string.Equals(detailLevel, "detailed", StringComparison.OrdinalIgnoreCase) ? "detailed" : "concise",
                Overview = finalOverview,
                SectionsJson = JsonSerializer.Serialize(allSections),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            db.StudyReviewers.Add(entity);
            await db.SaveChangesAsync(ct);
            saved = ToDetail(entity);
        }

        var (newUsed, newLimit, _) = await GetDailyUsageAsync(userId);
        return new(true, saved.Id, saved, newUsed, newLimit, null);
    }

    // -----------------------------------------------------------------------
    // Permanent File Export from Saved DB Reviewer (ZERO AI Calls)
    // -----------------------------------------------------------------------
    public async Task<(byte[] Bytes, string ContentType, string FileName)?> BuildSavedDownloadFileAsync(
        string userId, int reviewerId, string format)
    {
        var saved = await GetByIdAsync(userId, reviewerId);
        if (saved is null) return null;

        var doc = new CachedReviewerDoc(
            "",
            userId,
            saved.SubjectName,
            saved.Title,
            saved.Overview,
            saved.Sections,
            DateTime.UtcNow);

        var safeSlug = SanitizeSlug(!string.IsNullOrWhiteSpace(saved.Title) ? saved.Title : saved.SubjectName);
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
    // Legacy Temporary Wrapper (kept during Batch 8C transition; cleaned in 8C-B)
    // -----------------------------------------------------------------------
    public async Task<ReviewerExportResult> GenerateForSubjectAsync(
        string userId,
        string? subjectKey,
        string lang,
        string detailLevel,
        CancellationToken ct = default)
    {
        var res = await GenerateFromSubjectAsync(userId, subjectKey, null, lang, detailLevel, ct);
        if (!res.Ok || res.Reviewer is null)
        {
            return new(false, null, subjectKey ?? "", "", "", new(), res.UsedToday, res.DailyLimit, res.Error);
        }

        PruneExpired();
        var token = Guid.NewGuid().ToString("N");
        Cache[token] = new CachedReviewerDoc(
            token, userId, res.Reviewer.SubjectName, res.Reviewer.Title,
            res.Reviewer.Overview, res.Reviewer.Sections, DateTime.UtcNow.AddHours(2));

        return new(true, token, res.Reviewer.SubjectName, res.Reviewer.Title,
            res.Reviewer.Overview, res.Reviewer.Sections, res.UsedToday, res.DailyLimit, null);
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
    // AI Prompt & Parsing
    // -----------------------------------------------------------------------
    private async Task<(bool Ok, string Title, string Overview, List<ReviewerSection> Sections, string? Error)> CallReviewerAiAsync(
        string userId,
        string sourceMaterial,
        string subjectLabel,
        bool isSubjectSource,
        string lang,
        string detailLevel,
        string logPrefix,
        CancellationToken ct)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var isDetailed = string.Equals(detailLevel, "detailed", StringComparison.OrdinalIgnoreCase);

        var langRule = isPh
            ? "Write clearly in natural, student-friendly Filipino / Taglish (keep technical terms in English when standard)."
            : "Write in clear, crisp, student-friendly English.";

        var depthRule = isDetailed
            ? "Include thorough explanations, short examples, relationships between concepts, and practical distinctions so a student can deeply master the lesson."
            : "Keep bullet points punchy, concise, and easy to scan quickly before a quiz or exam.";

        var sysPrompt = $$"""
            You are TaraOwl, an expert academic study-guide organizer.
            Transform the user's {{(isSubjectSource ? "subject quiz bank" : "uploaded study notes or handout")}} into a clean, well-structured STUDY REVIEWER HANDOUT.
            CRITICAL RULES:
            - DO NOT output quiz questions, Q&A tests, multiple choices, or blanks.
            - Convert everything into declarative study notes, key concepts, definitions, summaries, and memorable takeaways.
            - Preserve ALL important facts, formulas, dates, definitions, and details from the source material without inventing fake facts.
            - {{langRule}}
            - {{depthRule}}
            Return STRICT JSON only:
            {
              "title": "Clean Reviewer Title",
              "overview": "2-3 sentence friendly overview of what this reviewer covers.",
              "sections": [
                {
                  "topic": "Topic or Chapter Heading",
                  "summary": "1-2 sentence big-picture summary of this topic.",
                  "keyPoints": [
                    { "term": "Concept or Term", "detail": "Clear student-friendly explanation" }
                  ],
                  "takeaways": [
                    "Must-remember tip, comparison, or exam rule"
                  ]
                }
              ]
            }
            """;

        var userPrompt = $"Subject / Label: {subjectLabel}\n\nSOURCE MATERIAL:\n{sourceMaterial}";
        var ai = await _router.CompleteChatJsonAsync(userId, sysPrompt, Array.Empty<ChatTurn>(), userPrompt, logPrefix, ct);

        if (!ai.Ok)
            return (false, "", "", new(), isPh
                ? "Hindi ma-contact ang AI ngayon. Pakisubukan ulit mamaya."
                : $"Could not generate reviewer right now ({ai.Error}).");

        var parsed = ParseAiReviewer(ai.Json);
        if (parsed is null || parsed.Sections.Count == 0)
            return (false, "", "", new(), isPh
                ? "Hindi maayos ang format ng nabuong reviewer. Pakisubukan ulit."
                : "The generated reviewer format was incomplete. Please try again.");

        var cleanTitle = string.IsNullOrWhiteSpace(parsed.Title)
            ? $"{subjectLabel} — Study Reviewer"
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

        return (true, cleanTitle, cleanOverview, cleanSections, null);
    }

    private static string BuildSubjectMaterial(string subject, List<global::TaraQuiz.Models.QuestionSet> sets)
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
                        sb.Append($" | Context: {q.SourcePassage.Trim()}");
                    sb.AppendLine();
                }
            }
            sb.AppendLine();
        }

        var full = sb.ToString();
        return full.Length > 18000 ? full[..18000] : full;
    }

    private static string NormalizeNotes(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        return normalized.Length > MaxTotalNotesChars
            ? normalized[..MaxTotalNotesChars]
            : normalized;
    }

    private static List<string> SplitIntoMaxTwoChunks(string text)
    {
        if (text.Length <= MaxCharsPerCall)
            return new() { text };

        var splitAt = text.LastIndexOf('\n', MaxCharsPerCall);
        if (splitAt < MaxCharsPerCall / 2)
            splitAt = text.LastIndexOf(". ", MaxCharsPerCall, StringComparison.Ordinal);
        if (splitAt < MaxCharsPerCall / 2)
            splitAt = MaxCharsPerCall;

        var first = text[..splitAt].Trim();
        var second = text[splitAt..].Trim();
        if (second.Length > MaxCharsPerCall)
            second = second[..MaxCharsPerCall].Trim();

        return second.Length >= MinNotesChars
            ? new() { first, second }
            : new() { first };
    }

    private static async Task<string> ResolveSubjectColorAsync(
        ApplicationDbContext db, string userId, string subjectName)
    {
        var lower = subjectName.Trim().ToLower();

        var existingQuizColor = await db.Subjects.AsNoTracking()
            .Where(s => s.Name.ToLower() == lower
                     && s.Topics.Any(t => t.QuestionSets.Any(q => q.CreatedByUserId == userId))
                     && s.Color != null && s.Color != "")
            .Select(s => s.Color)
            .FirstOrDefaultAsync();
        if (!string.IsNullOrWhiteSpace(existingQuizColor))
            return existingQuizColor!;

        var existingRevColor = await db.StudyReviewers.AsNoTracking()
            .Where(r => r.UserId == userId && r.SubjectName.ToLower() == lower && r.SubjectColor != "")
            .Select(r => r.SubjectColor)
            .FirstOrDefaultAsync();
        if (!string.IsNullOrWhiteSpace(existingRevColor))
            return existingRevColor!;

        var distinctCount = await db.StudyReviewers.AsNoTracking()
            .Where(r => r.UserId == userId)
            .Select(r => r.SubjectName.ToLower())
            .Distinct()
            .CountAsync();

        return Palette[distinctCount % Palette.Length];
    }

    private static SavedReviewerDetail ToDetail(global::TaraQuiz.Models.StudyReviewer r) => new(
        r.Id,
        r.Title,
        r.SubjectName,
        string.IsNullOrWhiteSpace(r.SubjectColor) ? "#0f766e" : r.SubjectColor,
        r.SourceType,
        r.Language,
        r.DetailLevel,
        r.Overview,
        ParseSections(r.SectionsJson),
        r.CreatedAt,
        r.UpdatedAt);

    private static List<ReviewerSection> ParseSections(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            return JsonSerializer.Deserialize<List<ReviewerSection>>(json, JsonOpts) ?? new();
        }
        catch
        {
            return new();
        }
    }

    private static AiReviewerJson? ParseAiReviewer(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AiReviewerJson>(json, JsonOpts);
        }
        catch
        {
            var start = json.IndexOf('{');
            var end = json.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                try
                {
                    return JsonSerializer.Deserialize<AiReviewerJson>(json[start..(end + 1)], JsonOpts);
                }
                catch { }
            }
            return null;
        }
    }

    // -----------------------------------------------------------------------
    // Word (.docx) Generator using DocumentFormat.OpenXml
    // -----------------------------------------------------------------------
    private static byte[] BuildDocx(CachedReviewerDoc doc)
    {
        using var ms = new MemoryStream();
        using (var wordDoc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            var mainPart = wordDoc.AddMainDocumentPart();
            mainPart.Document = new Wp.Document();
            var body = mainPart.Document.AppendChild(new Wp.Body());

            AddDocxPara(body, "TARAQUIZ STUDY REVIEWER", "0F766E", 20, bold: true, spaceAfter: 60);
            AddDocxPara(body, doc.Title, "102A2A", 36, bold: true, spaceAfter: 80);
            AddDocxPara(body, $"Subject: {doc.SubjectName}", "475569", 22, bold: true, spaceAfter: 160);

            if (!string.IsNullOrWhiteSpace(doc.Overview))
                AddDocxPara(body, doc.Overview, "334155", 22, bold: false, spaceAfter: 240);

            foreach (var sec in doc.Sections)
            {
                AddDocxPara(body, sec.Topic, "0F766E", 28, bold: true, spaceAfter: 80, spaceBefore: 180);

                if (!string.IsNullOrWhiteSpace(sec.Summary))
                    AddDocxPara(body, sec.Summary, "334155", 22, bold: false, spaceAfter: 120);

                foreach (var kp in sec.KeyPoints)
                {
                    var line = string.IsNullOrWhiteSpace(kp.Term)
                        ? $"• {kp.Detail}"
                        : $"• {kp.Term}: {kp.Detail}";
                    AddDocxBullet(body, kp.Term, kp.Detail);
                    _ = line;
                }

                if (sec.Takeaways.Count > 0)
                {
                    AddDocxPara(body, "Key Takeaways", "EA580C", 22, bold: true, spaceAfter: 60, spaceBefore: 100);
                    foreach (var tip in sec.Takeaways)
                        AddDocxPara(body, $"★  {tip}", "1E293B", 21, bold: false, spaceAfter: 60, leftIndent: 360);
                }
            }

            mainPart.Document.Save();
        }
        return ms.ToArray();
    }

    private static void AddDocxPara(
        Wp.Body body, string text, string hexColor, int halfPts, bool bold,
        int spaceAfter = 100, int spaceBefore = 0, int leftIndent = 0)
    {
        var p = new Wp.Paragraph();
        var pPr = new Wp.ParagraphProperties(
            new Wp.SpacingBetweenLines { After = spaceAfter.ToString(), Before = spaceBefore.ToString() });
        if (leftIndent > 0)
            pPr.Append(new Wp.Indentation { Left = leftIndent.ToString() });
        p.Append(pPr);

        var rPr = new Wp.RunProperties(
            new Wp.Color { Val = hexColor },
            new Wp.FontSize { Val = halfPts.ToString() });
        if (bold) rPr.Append(new Wp.Bold());

        p.Append(new Wp.Run(rPr, new Wp.Text(text) { Space = SpaceProcessingModeValues.Preserve }));
        body.Append(p);
    }

    private static void AddDocxBullet(Wp.Body body, string term, string detail)
    {
        var p = new Wp.Paragraph(new Wp.ParagraphProperties(
            new Wp.SpacingBetweenLines { After = "70" },
            new Wp.Indentation { Left = "320" }));

        if (!string.IsNullOrWhiteSpace(term))
        {
            p.Append(new Wp.Run(
                new Wp.RunProperties(new Wp.Bold(), new Wp.Color { Val = "102A2A" }, new Wp.FontSize { Val = "21" }),
                new Wp.Text($"• {term}: ") { Space = SpaceProcessingModeValues.Preserve }));
        }
        else
        {
            p.Append(new Wp.Run(
                new Wp.RunProperties(new Wp.Color { Val = "102A2A" }, new Wp.FontSize { Val = "21" }),
                new Wp.Text("• ") { Space = SpaceProcessingModeValues.Preserve }));
        }

        p.Append(new Wp.Run(
            new Wp.RunProperties(new Wp.Color { Val = "334155" }, new Wp.FontSize { Val = "21" }),
            new Wp.Text(detail) { Space = SpaceProcessingModeValues.Preserve }));

        body.Append(p);
    }

    // -----------------------------------------------------------------------
    // Clean Multi-Page PDF 1.4 Generator (Zero External Dependencies)
    // -----------------------------------------------------------------------
    private static byte[] BuildPdf(CachedReviewerDoc doc)
    {
        const int pageW = 595;
        const int pageH = 842;
        const int marginX = 50;
        const int topY = 785;
        const int bottomY = 55;

        var lines = new List<(string Text, bool Bold, int Size, int GapAfter, int Indent)>();
        lines.Add(("TARAQUIZ STUDY REVIEWER", true, 10, 6, 0));
        foreach (var w in Wrap(doc.Title, 52))
            lines.Add((w, true, 17, 5, 0));
        lines.Add(($"Subject: {doc.SubjectName}", true, 11, 10, 0));

        if (!string.IsNullOrWhiteSpace(doc.Overview))
        {
            foreach (var w in Wrap(doc.Overview, 82))
                lines.Add((w, false, 10, 4, 0));
            lines.Add(("", false, 10, 6, 0));
        }

        foreach (var sec in doc.Sections)
        {
            lines.Add(("", false, 8, 6, 0));
            foreach (var w in Wrap(sec.Topic, 66))
                lines.Add((w, true, 13, 5, 0));

            if (!string.IsNullOrWhiteSpace(sec.Summary))
            {
                foreach (var w in Wrap(sec.Summary, 82))
                    lines.Add((w, false, 10, 4, 0));
            }

            foreach (var kp in sec.KeyPoints)
            {
                var full = string.IsNullOrWhiteSpace(kp.Term)
                    ? $"- {kp.Detail}"
                    : $"- {kp.Term}: {kp.Detail}";
                foreach (var w in Wrap(full, 78))
                    lines.Add((w, false, 10, 3, 12));
            }

            if (sec.Takeaways.Count > 0)
            {
                lines.Add(("Key Takeaways:", true, 10, 4, 8));
                foreach (var tip in sec.Takeaways)
                {
                    foreach (var w in Wrap($"* {tip}", 76))
                        lines.Add((w, false, 10, 3, 16));
                }
            }
        }

        var pages = new List<string>();
        var cur = new StringBuilder();
        var y = topY;

        foreach (var line in lines)
        {
            var step = line.Size + line.GapAfter;
            if (y - step < bottomY)
            {
                pages.Add(cur.ToString());
                cur.Clear();
                y = topY;
            }

            if (!string.IsNullOrWhiteSpace(line.Text))
            {
                var font = line.Bold ? "F2" : "F1";
                var x = marginX + line.Indent;
                var safe = PdfEscape(ToPdfSafeText(line.Text));
                cur.Append($"BT /{font} {line.Size} Tf {x} {y} Td ({safe}) Tj ET\n");
            }
            y -= step;
        }
        if (cur.Length > 0 || pages.Count == 0)
            pages.Add(cur.ToString());

        using var ms = new MemoryStream();
        void WriteRaw(string s)
        {
            var b = Encoding.Latin1.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }

        WriteRaw("%PDF-1.4\n");
        var offsets = new List<long> { 0 };

        int AddObj(string body)
        {
            offsets.Add(ms.Position);
            var id = offsets.Count - 1;
            WriteRaw($"{id} 0 obj\n{body}\nendobj\n");
            return id;
        }

        var catalogId = 1;
        var pagesId = 2;
        var fontRegId = 3;
        var fontBoldId = 4;
        offsets.Add(0); offsets.Add(0); offsets.Add(0); offsets.Add(0);

        var pageIds = new List<int>();
        for (var i = 0; i < pages.Count; i++)
        {
            var streamText = pages[i];
            var len = Encoding.Latin1.GetByteCount(streamText);
            var contentId = AddObj($"<< /Length {len} >>\nstream\n{streamText}endstream");
            var pageId = AddObj(
                $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 {pageW} {pageH}] " +
                $"/Resources << /Font << /F1 {fontRegId} 0 R /F2 {fontBoldId} 0 R >> >> " +
                $"/Contents {contentId} 0 R >>");
            pageIds.Add(pageId);
        }

        void PatchObj(int id, string body)
        {
            offsets[id] = ms.Position;
            WriteRaw($"{id} 0 obj\n{body}\nendobj\n");
        }

        PatchObj(catalogId, $"<< /Type /Catalog /Pages {pagesId} 0 R >>");
        var kids = string.Join(" ", pageIds.Select(id => $"{id} 0 R"));
        PatchObj(pagesId, $"<< /Type /Pages /Kids [{kids}] /Count {pageIds.Count} >>");
        PatchObj(fontRegId, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        PatchObj(fontBoldId, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");

        var xrefStart = ms.Position;
        WriteRaw($"xref\n0 {offsets.Count}\n");
        WriteRaw("0000000000 65535 f \n");
        for (var i = 1; i < offsets.Count; i++)
            WriteRaw($"{offsets[i]:D10} 00000 n \n");
        WriteRaw($"trailer\n<< /Size {offsets.Count} /Root {catalogId} 0 R >>\nstartxref\n{xrefStart}\n%%EOF");

        return ms.ToArray();
    }

    private static List<string> Wrap(string text, int maxChars)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var line = new StringBuilder();
        foreach (var word in words)
        {
            if (line.Length + word.Length + 1 > maxChars && line.Length > 0)
            {
                result.Add(line.ToString());
                line.Clear();
            }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0) result.Add(line.ToString());
        return result;
    }

    private static string ToPdfSafeText(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var raw in s)
        {
            var ch = raw switch
            {
                '\u2018' or '\u2019' => '\'',
                '\u201C' or '\u201D' => '"',
                '\u2013' or '\u2014' => '-',
                '\u2022' => '-',
                '\u2192' => '>',
                _ => raw
            };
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