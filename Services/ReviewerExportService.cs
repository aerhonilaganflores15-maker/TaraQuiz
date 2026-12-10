using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaraQuiz.Data;

namespace TaraQuiz.Services;

public sealed class ReviewerExportService
{
    public const int GuestMaxSavedReviewers = 3;
    private const int MaxCharsPerCall = 4500;
    private const int MaxChunksPerReviewer = 8;
    private const int MinNotesChars = 80;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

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

    // -----------------------------------------------------------------------
    // Synced Daily AI Call Quota & Guest Storage Cap
    // -----------------------------------------------------------------------

    public Task<(int UsedToday, int Limit, bool IsGuest)> GetDailyUsageAsync(string userId)
        => _router.GetDailyAiCallQuotaAsync(userId);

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
    // Saved Reviewers CRUD (Zero AI Calls)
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

    public async Task<(bool Ok, string? Error)> UpdateMetaAsync(
        string userId,
        int reviewerId,
        string newTitle,
        string newSubjectName,
        string lang = "en")
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var cleanTitle = (newTitle ?? "").Trim();
        var cleanSubject = (newSubjectName ?? "").Trim();

        if (cleanTitle.Length < 2)
            return (false, isPh ? "Maglagay ng mas mahabang pamagat (min 2 letters)." : "Please enter a title (at least 2 characters).");

        if (ContentSafetyFilter.CheckInput(cleanTitle) != SafetyOutcome.Safe ||
            (!string.IsNullOrEmpty(cleanSubject) && ContentSafetyFilter.CheckInput(cleanSubject) != SafetyOutcome.Safe))
        {
            return (false, isPh ? "May hindi angkop na salita sa pamagat o subject." : "Please use an appropriate title and subject.");
        }

        if (cleanTitle.Length > 180) cleanTitle = cleanTitle[..180];
        if (string.IsNullOrEmpty(cleanSubject))
            cleanSubject = isPh ? "Pangkalahatang Aralin" : "General Study";
        if (cleanSubject.Length > 120) cleanSubject = cleanSubject[..120];

        var onlineNow = await _router.GetOnlineUtcNowAsync();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var row = await db.StudyReviewers
            .FirstOrDefaultAsync(r => r.Id == reviewerId && r.UserId == userId);
        if (row is null)
            return (false, isPh ? "Hindi nahanap ang reviewer." : "Reviewer not found.");

        row.Title = cleanTitle;
        row.SubjectName = cleanSubject;
        row.SubjectColor = await ResolveSubjectColorAsync(db, userId, cleanSubject);
        row.UpdatedAt = onlineNow;

        await db.SaveChangesAsync();
        return (true, null);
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
    // 1) Generate & Save Zero-Loss Reviewer from Existing Subject Quizzes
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

        var (used, limit, isGuest) = await _router.GetDailyAiCallQuotaAsync(userId);
        if (used >= limit)
        {
            var msg = BuildQuotaMessage(isPh, isGuest, limit, needed: 1, remaining: 0);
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
        string resolvedSubjectName;
        string resolvedColor;
        List<string> sourceChunks;

        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var query = db.QuestionSets
                .AsNoTracking()
                .Where(qs => qs.CreatedByUserId == userId);

            if (string.IsNullOrEmpty(targetSubject))
            {
                query = query.Where(qs => qs.Topic == null || qs.Topic.Subject == null || string.IsNullOrWhiteSpace(qs.Topic.Subject.Name));
                resolvedSubjectName = isPh ? "Walang Subject" : "Uncategorized";
                resolvedColor = "#0f766e";
            }
            else
            {
                query = query.Where(qs => qs.Topic != null && qs.Topic.Subject != null && qs.Topic.Subject.Name == targetSubject);
                resolvedSubjectName = targetSubject;
                resolvedColor = await ResolveSubjectColorAsync(db, userId, targetSubject);
            }

            var sets = await query
                .Include(qs => qs.Topic)
                .Include(qs => qs.Questions)
                    .ThenInclude(q => q.Choices)
                .OrderBy(qs => qs.Topic != null ? qs.Topic.Name : "")
                .ThenBy(qs => qs.Id)
                .ToListAsync(ct);

            if (sets.Count == 0 || sets.Sum(s => s.Questions.Count) == 0)
            {
                return new(false, null, null, used, limit,
                    isPh
                        ? "Walang sapat na quizzes sa subject na ito para gawing reviewer."
                        : "No quiz items were found under this subject to summarize.");
            }

            sourceChunks = BuildSubjectSourceChunks(sets, resolvedSubjectName);
        }

        var remaining = Math.Max(0, limit - used);
        if (remaining < sourceChunks.Count)
        {
            var msg = BuildQuotaMessage(isPh, isGuest, limit, sourceChunks.Count, remaining);
            return new(false, null, null, used, limit, msg);
        }

        var allSections = new List<ReviewerSection>();
        var finalTitle = "";
        var finalOverview = "";
        var coveredTopics = new List<string>();

        for (var i = 0; i < sourceChunks.Count; i++)
        {
            var prefix = i == 0 ? "[reviewer] " : "[reviewer-chunk] ";
            var chunkLabel = sourceChunks.Count > 1
                ? $"{resolvedSubjectName} (Part {i + 1} of {sourceChunks.Count})"
                : resolvedSubjectName;

            var (ok, t, ov, secs, err) = await CallReviewerAiAsync(
                userId, sourceChunks[i], chunkLabel, isSubjectSource: true,
                lang, detailLevel, prefix, coveredTopics, i, sourceChunks.Count, ct);

            if (!ok)
            {
                if (i == 0)
                {
                    var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
                    return new(false, null, null, curUsed, curLimit, err);
                }
                break;
            }

            if (i == 0)
            {
                finalTitle = t;
                finalOverview = ov;
            }
            allSections.AddRange(secs);
            coveredTopics.AddRange(secs.Select(s => s.Topic));
        }

        if (allSections.Count == 0)
        {
            var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
            return new(false, null, null, curUsed, curLimit,
                isPh ? "Walang nabuong sections mula sa quizzes. Pakisubukan ulit." : "Could not organize sections from those quizzes.");
        }

        if (!string.IsNullOrWhiteSpace(customTitle))
            finalTitle = customTitle.Trim();
        if (string.IsNullOrWhiteSpace(finalTitle))
            finalTitle = $"{resolvedSubjectName} — Study Reviewer";
        if (finalTitle.Length > 180) finalTitle = finalTitle[..180];

        var onlineNow = await _router.GetOnlineUtcNowAsync(ct);

        SavedReviewerDetail saved;
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var entity = new global::TaraQuiz.Models.StudyReviewer
            {
                UserId = userId,
                Title = finalTitle,
                SubjectName = resolvedSubjectName,
                SubjectColor = resolvedColor,
                SourceType = "Subject",
                Language = isPh ? "ph" : "en",
                DetailLevel = string.Equals(detailLevel, "detailed", StringComparison.OrdinalIgnoreCase) ? "detailed" : "concise",
                Overview = finalOverview,
                SectionsJson = JsonSerializer.Serialize(allSections),
                CreatedAt = onlineNow,
                UpdatedAt = onlineNow
            };
            db.StudyReviewers.Add(entity);
            await db.SaveChangesAsync(ct);
            saved = ToDetail(entity);
        }

        var (newUsed, newLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
        return new(true, saved.Id, saved, newUsed, newLimit, null);
    }

    // -----------------------------------------------------------------------
    // 2) Generate & Save Zero-Loss Reviewer from PDF or Pasted Notes (+ Vision OCR)
    // -----------------------------------------------------------------------

    public Task<ReviewerGenerateResult> GenerateFromNotesAsync(
        string userId,
        string sourceType,
        string? customTitle,
        string? subjectInput,
        string rawText,
        string lang,
        string detailLevel,
        CancellationToken ct = default)
        => GenerateFromNotesAsync(userId, sourceType, customTitle, subjectInput, rawText, lang, detailLevel, null, ct);

    public async Task<ReviewerGenerateResult> GenerateFromNotesAsync(
        string userId,
        string sourceType,
        string? customTitle,
        string? subjectInput,
        string rawText,
        string lang,
        string detailLevel,
        IReadOnlyList<PdfEmbeddedImage>? pdfImages,
        CancellationToken ct = default)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var maxChars = _router.GetMaxNoteChars();
        var trimmedRaw = (rawText ?? "").Trim();
        var hasImages = pdfImages is { Count: > 0 };

        if (trimmedRaw.Length > maxChars)
        {
            return new(false, null, null, 0, 1,
                isPh
                    ? $"Lumagpas sa {maxChars:N0} character limit (~20 pages) ang notes mo ({trimmedRaw.Length:N0} chars). Bawasan o hatiin muna ito."
                    : $"Your notes exceed the {maxChars:N0}-character limit (~20 pages) ({trimmedRaw.Length:N0} chars). Please trim or split them.");
        }

        if (!string.IsNullOrWhiteSpace(trimmedRaw) && PdfTextExtractor.LooksGarbledText(trimmedRaw))
        {
            return new(false, null, null, 0, 1,
                isPh
                    ? "Mukhang garbled o sirang encoding ang teksto ng file na ito."
                    : "The extracted text looks garbled or uses unsupported font encoding.");
        }

        if (!hasImages && trimmedRaw.Count(char.IsLetterOrDigit) < MinNotesChars)
        {
            return new(false, null, null, 0, 1,
                isPh
                    ? "Masyadong maikli ang notes o PDF text. Maglagay ng mas kumpletong aralin (kahit 2-3 pangungusap)."
                    : "The notes or PDF text are too short. Please provide more study material (at least a few sentences).");
        }

        if (!string.IsNullOrWhiteSpace(trimmedRaw))
        {
            var safety = ContentSafetyFilter.CheckInput(trimmedRaw);
            if (safety == SafetyOutcome.SupportiveAdultHelp)
                return new(false, null, null, 0, 1, Strings.Get("chat.safety.support", isPh ? "ph" : "en"));
            if (safety == SafetyOutcome.Blocked)
                return new(false, null, null, 0, 1,
                    isPh ? "May hindi angkop na salita o utos sa inilagay na text." : "Please remove inappropriate words or unsafe instructions from your notes.");
        }

        if ((!string.IsNullOrWhiteSpace(customTitle) && ContentSafetyFilter.CheckInput(customTitle) != SafetyOutcome.Safe) ||
            (!string.IsNullOrWhiteSpace(subjectInput) && ContentSafetyFilter.CheckInput(subjectInput) != SafetyOutcome.Safe))
        {
            return new(false, null, null, 0, 1,
                isPh ? "May hindi angkop na salita sa pamagat o subject." : "Please remove inappropriate words from your title or subject.");
        }

        var (savedCount, savedLimit) = await GetReviewerQuotaAsync(userId);
        if (savedLimit is int gl && savedCount >= gl)
        {
            var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
            return new(false, null, null, curUsed, curLimit,
                isPh
                    ? $"Hanggang {gl} saved reviewers lang ang puwede sa Guest account. Mag-bura ng luma o mag-sign up nang libre!"
                    : $"Guest accounts can save up to {gl} reviewers. Delete one or sign up free for unlimited storage!");
        }

        var (used, limit, isGuest) = await _router.GetDailyAiCallQuotaAsync(userId);
        var estimatedNeeded = _router.EstimateReviewerCalls(trimmedRaw.Length, pdfImages?.Count ?? 0);
        var remaining = Math.Max(0, limit - used);
        if (remaining < 1 || (remaining < estimatedNeeded && remaining < 2))
        {
            var msg = BuildQuotaMessage(isPh, isGuest, limit, estimatedNeeded, remaining);
            return new(false, null, null, used, limit, msg);
        }

        // Step A: Transcribe embedded PDF figure/code/table images via Gemini Vision when present
        var combinedRaw = trimmedRaw;
        if (hasImages)
        {
            var visionItems = await _router.TranscribePdfImagesAsync(userId, pdfImages!, lang, ct);
            if (visionItems.Count > 0)
                combinedRaw = PdfTextExtractor.MergeVisionTranscriptions(trimmedRaw, visionItems);
        }

        var cleanText = NormalizeNotes(combinedRaw, maxLen: 60000);
        if (cleanText.Count(char.IsLetterOrDigit) < MinNotesChars)
        {
            var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
            return new(false, null, null, curUsed, curLimit,
                isPh
                    ? "Hindi makakuha ng sapat na teksto mula sa PDF o images na ito."
                    : "Could not extract enough readable study text from this file.");
        }

        var chunks = SplitIntoChunks(cleanText, MaxChunksPerReviewer);

        var (usedAfterVision, limitAfterVision, _) = await _router.GetDailyAiCallQuotaAsync(userId);
        var remainingForChunks = Math.Max(0, limitAfterVision - usedAfterVision);
        if (remainingForChunks < chunks.Count)
        {
            var msg = BuildQuotaMessage(isPh, isGuest, limitAfterVision, chunks.Count, remainingForChunks);
            return new(false, null, null, usedAfterVision, limitAfterVision, msg);
        }

        var cleanSubject = (subjectInput ?? "").Trim();
        if (cleanSubject.Length == 0)
            cleanSubject = isPh ? "Pangkalahatang Aralin" : "General Study";
        if (cleanSubject.Length > 120) cleanSubject = cleanSubject[..120];

        var allSections = new List<ReviewerSection>();
        var finalTitle = "";
        var finalOverview = "";
        var coveredTopics = new List<string>();

        for (var i = 0; i < chunks.Count; i++)
        {
            var prefix = i == 0 ? "[reviewer] " : "[reviewer-chunk] ";
            var chunkLabel = chunks.Count > 1
                ? $"{cleanSubject} (Part {i + 1} of {chunks.Count})"
                : cleanSubject;

            var (ok, t, ov, secs, err) = await CallReviewerAiAsync(
                userId, chunks[i], chunkLabel, isSubjectSource: false,
                lang, detailLevel, prefix, coveredTopics, i, chunks.Count, ct);

            if (!ok)
            {
                if (i == 0)
                {
                    var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
                    return new(false, null, null, curUsed, curLimit,
                        err ?? (isPh ? "Hindi ma-generate ang reviewer ngayon. Pakisubukan ulit." : "Could not generate the reviewer right now. Please try again."));
                }
                break;
            }

            if (i == 0)
            {
                finalTitle = t;
                finalOverview = ov;
            }
            allSections.AddRange(secs);
            coveredTopics.AddRange(secs.Select(s => s.Topic));
        }

        if (allSections.Count == 0)
        {
            var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
            return new(false, null, null, curUsed, curLimit,
                isPh ? "Walang nabuong sections mula sa notes. Pakisubukan ulit." : "Could not organize sections from those notes. Please try again.");
        }

        if (!string.IsNullOrWhiteSpace(customTitle))
            finalTitle = customTitle.Trim();
        if (string.IsNullOrWhiteSpace(finalTitle))
            finalTitle = $"{cleanSubject} — Study Reviewer";
        if (finalTitle.Length > 180) finalTitle = finalTitle[..180];

        var normalizedSource = sourceType?.ToLowerInvariant() switch
        {
            "pdf" => "Pdf",
            "chat" => "Chat",
            _ => "Paste"
        };

        var onlineNow = await _router.GetOnlineUtcNowAsync(ct);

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
                CreatedAt = onlineNow,
                UpdatedAt = onlineNow
            };
            db.StudyReviewers.Add(entity);
            await db.SaveChangesAsync(ct);
            saved = ToDetail(entity);
        }

        var (newUsed, newLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
        return new(true, saved.Id, saved, newUsed, newLimit, null);
    }

    // -----------------------------------------------------------------------
    // 3) Create Reviewer from Topic via TaraOwl Chat
    // -----------------------------------------------------------------------

    public async Task<ReviewerGenerateResult> GenerateTopicReviewerFromChatAsync(
        string userId,
        string topic,
        string? subject,
        string? customTitle,
        string lang,
        string detailLevel,
        CancellationToken ct = default)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var cleanTopic = (topic ?? "").Trim();

        if (cleanTopic.Length < 2)
        {
            return new(false, null, null, 0, 1,
                isPh ? "Pakisabi ang paksa para sa reviewer." : "Please specify a topic for the reviewer.");
        }

        if (ContentSafetyFilter.CheckInput(cleanTopic) != SafetyOutcome.Safe ||
            (!string.IsNullOrWhiteSpace(subject) && ContentSafetyFilter.CheckInput(subject) != SafetyOutcome.Safe) ||
            (!string.IsNullOrWhiteSpace(customTitle) && ContentSafetyFilter.CheckInput(customTitle) != SafetyOutcome.Safe))
        {
            return new(false, null, null, 0, 1, Strings.Get("chat.safety.blocked", isPh ? "ph" : "en"));
        }

        var (used, limit, isGuest) = await _router.GetDailyAiCallQuotaAsync(userId);
        if (used >= limit)
        {
            var msg = BuildQuotaMessage(isPh, isGuest, limit, needed: 1, remaining: 0);
            return new(false, null, null, used, limit, msg);
        }

        var (savedCount, savedLimit) = await GetReviewerQuotaAsync(userId);
        if (savedLimit is int gl && savedCount >= gl)
            return new(false, null, null, used, limit, "GUEST_REVIEWER_LIMIT");

        var cleanSubject = (subject ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanSubject))
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var existingSubjects = await db.QuestionSets.AsNoTracking()
                .Where(q => q.CreatedByUserId == userId && q.Topic != null && q.Topic.Subject != null)
                .Select(q => q.Topic!.Subject!.Name)
                .Concat(db.StudyReviewers.AsNoTracking().Where(r => r.UserId == userId).Select(r => r.SubjectName))
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct()
                .ToListAsync(ct);

            cleanSubject = existingSubjects.FirstOrDefault(s =>
                cleanTopic.Contains(s, StringComparison.OrdinalIgnoreCase)) ?? "";
        }

        var topicPrompt = $"""
            TOPIC REQUEST: {cleanTopic}
            {(string.IsNullOrWhiteSpace(customTitle) ? "" : $"REQUESTED TITLE: {customTitle.Trim()}")}
            {(string.IsNullOrWhiteSpace(cleanSubject) ? "" : $"SUBJECT: {cleanSubject}")}

            Create a comprehensive, well-structured study reviewer handout covering all essential concepts, definitions, historical/scientific/technical details, formulas or syntax (if applicable), comparisons, and exam takeaways for this topic.
            """;

        var label = string.IsNullOrWhiteSpace(cleanSubject) ? cleanTopic : cleanSubject;
        var (ok, aiTitle, overview, sections, err) = await CallReviewerAiAsync(
            userId, topicPrompt, label, isSubjectSource: false,
            lang, detailLevel, "[chat-reviewer] ", Array.Empty<string>(), 0, 1, ct);

        if (!ok || sections.Count == 0)
        {
            var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
            return new(false, null, null, curUsed, curLimit,
                err ?? (isPh ? "Hindi nagawa ang reviewer ngayon. Pakisubukan ulit." : "Could not create the reviewer right now."));
        }

        var finalTitle = !string.IsNullOrWhiteSpace(customTitle)
            ? customTitle.Trim()
            : (!string.IsNullOrWhiteSpace(aiTitle) ? aiTitle : cleanTopic);
        if (finalTitle.Length > 180) finalTitle = finalTitle[..180];

        var finalSubject = string.IsNullOrWhiteSpace(cleanSubject)
            ? (isPh ? "Pangkalahatang Aralin" : "General Study")
            : cleanSubject;
        if (finalSubject.Length > 120) finalSubject = finalSubject[..120];

        var onlineNow = await _router.GetOnlineUtcNowAsync(ct);

        SavedReviewerDetail saved;
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var color = await ResolveSubjectColorAsync(db, userId, finalSubject);
            var entity = new global::TaraQuiz.Models.StudyReviewer
            {
                UserId = userId,
                Title = finalTitle,
                SubjectName = finalSubject,
                SubjectColor = color,
                SourceType = "Chat",
                Language = isPh ? "ph" : "en",
                DetailLevel = string.Equals(detailLevel, "detailed", StringComparison.OrdinalIgnoreCase) ? "detailed" : "concise",
                Overview = overview,
                SectionsJson = JsonSerializer.Serialize(sections),
                CreatedAt = onlineNow,
                UpdatedAt = onlineNow
            };
            db.StudyReviewers.Add(entity);
            await db.SaveChangesAsync(ct);
            saved = ToDetail(entity);
        }

        var (newUsed, newLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
        return new(true, saved.Id, saved, newUsed, newLimit, null);
    }

    // -----------------------------------------------------------------------
    // 4) Append / Merge Additional Content into an Existing Reviewer (TaraOwl Chat)
    // -----------------------------------------------------------------------

    public Task<ReviewerGenerateResult> AppendToExistingReviewerFromChatAsync(
        string userId,
        int reviewerId,
        string additionsPrompt,
        string lang,
        CancellationToken ct = default)
        => AppendToExistingReviewerFromChatAsync(userId, reviewerId, additionsPrompt, lang, null, ct);

    public async Task<ReviewerGenerateResult> AppendToExistingReviewerFromChatAsync(
        string userId,
        int reviewerId,
        string additionsPrompt,
        string lang,
        string? detailLevel,
        CancellationToken ct = default)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);

        var (used, limit, isGuest) = await _router.GetDailyAiCallQuotaAsync(userId);
        if (used >= limit)
        {
            var msg = BuildQuotaMessage(isPh, isGuest, limit, needed: 1, remaining: 0);
            return new(false, null, null, used, limit, msg);
        }

        global::TaraQuiz.Models.StudyReviewer? existing;
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            existing = await db.StudyReviewers
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == reviewerId && r.UserId == userId, ct);
        }

        if (existing is null)
        {
            return new(false, null, null, used, limit,
                isPh ? "Hindi nahanap ang reviewer na ia-update." : "Could not find that existing reviewer to update.");
        }

        var currentSections = ParseSections(existing.SectionsJson);
        var existingTopicList = currentSections.Select(s => s.Topic).ToList();
        var effectiveDetail = string.IsNullOrWhiteSpace(detailLevel) ? existing.DetailLevel : detailLevel;

        var promptText = $"""
            EXISTING REVIEWER TITLE: {existing.Title}
            SUBJECT: {existing.SubjectName}
            ALREADY COVERED TOPICS (DO NOT repeat these identically — instead add NEW sections, deeper examples, missing syntax/details, or expansion requested below):
            {string.Join("\n", existingTopicList.Select((t, idx) => $"{idx + 1}. {t}"))}

            NEW ADDITIONS / EXPANSION REQUEST FROM STUDENT:
            {additionsPrompt}
            """;

        var (ok, _, newOverview, newSections, err) = await CallReviewerAiAsync(
            userId, promptText, existing.SubjectName, isSubjectSource: false,
            string.IsNullOrWhiteSpace(lang) ? existing.Language : lang,
            effectiveDetail, "[reviewer-update] ", existingTopicList, 0, 1, ct);

        if (!ok || newSections.Count == 0)
        {
            var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
            return new(false, null, null, curUsed, curLimit,
                err ?? (isPh ? "Hindi nadagdagan ang reviewer ngayon." : "Could not generate additional sections right now."));
        }

        foreach (var ns in newSections)
        {
            var matchIdx = currentSections.FindIndex(s =>
                s.Topic.Equals(ns.Topic, StringComparison.OrdinalIgnoreCase));

            if (matchIdx >= 0)
            {
                var cur = currentSections[matchIdx];
                var mergedPoints = new List<ReviewerKeyPoint>(cur.KeyPoints);
                foreach (var kp in ns.KeyPoints)
                {
                    if (!mergedPoints.Any(m =>
                            m.Term.Equals(kp.Term, StringComparison.OrdinalIgnoreCase) &&
                            m.Detail.Equals(kp.Detail, StringComparison.OrdinalIgnoreCase)))
                    {
                        mergedPoints.Add(kp);
                    }
                }

                var mergedTips = new List<string>(cur.Takeaways);
                foreach (var tip in ns.Takeaways)
                {
                    if (!mergedTips.Any(m => m.Equals(tip, StringComparison.OrdinalIgnoreCase)))
                        mergedTips.Add(tip);
                }

                var mergedSummary = string.IsNullOrWhiteSpace(cur.Summary)
                    ? ns.Summary
                    : (string.IsNullOrWhiteSpace(ns.Summary) || cur.Summary.Contains(ns.Summary, StringComparison.OrdinalIgnoreCase)
                        ? cur.Summary
                        : $"{cur.Summary} {ns.Summary}");

                currentSections[matchIdx] = cur with
                {
                    Summary = mergedSummary,
                    KeyPoints = mergedPoints,
                    Takeaways = mergedTips
                };
            }
            else
            {
                currentSections.Add(ns);
            }
        }

        var onlineNow = await _router.GetOnlineUtcNowAsync(ct);

        SavedReviewerDetail saved;
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var tracked = await db.StudyReviewers
                .FirstOrDefaultAsync(r => r.Id == reviewerId && r.UserId == userId, ct);

            if (tracked is null)
            {
                var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
                return new(false, null, null, curUsed, curLimit, "Reviewer no longer exists.");
            }

            if (string.IsNullOrWhiteSpace(tracked.Overview) && !string.IsNullOrWhiteSpace(newOverview))
                tracked.Overview = newOverview;

            tracked.SectionsJson = JsonSerializer.Serialize(currentSections);
            tracked.UpdatedAt = onlineNow;
            await db.SaveChangesAsync(ct);
            saved = ToDetail(tracked);
        }

        var (newUsed, newLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
        return new(true, saved.Id, saved, newUsed, newLimit, null);
    }

    // -----------------------------------------------------------------------
    // Permanent PDF-Only Export (ZERO AI Calls)
    // -----------------------------------------------------------------------

    public async Task<(byte[] Bytes, string ContentType, string FileName)?> BuildSavedDownloadFileAsync(
        string userId, int reviewerId, string format = "pdf")
    {
        var saved = await GetByIdAsync(userId, reviewerId);
        if (saved is null) return null;

        var doc = new CachedReviewerDoc(
            "",
            userId,
            saved.SubjectName,
            saved.Title,
            saved.Overview,
            saved.DetailLevel,
            saved.Sections,
            saved.UpdatedAt);

        var safeSlug = SanitizeSlug(!string.IsNullOrWhiteSpace(saved.Title) ? saved.Title : saved.SubjectName);
        var pdfBytes = BuildPdf(doc);
        return (pdfBytes, "application/pdf", $"{safeSlug}_Reviewer.pdf");
    }

    public async Task<ReviewerExportResult> GenerateForSubjectAsync(
        string userId,
        string? subjectKey,
        string lang,
        string detailLevel,
        CancellationToken ct = default)
    {
        var res = await GenerateFromSubjectAsync(userId, subjectKey, null, lang, detailLevel, ct);
        if (!res.Ok || res.Reviewer is null)
            return new(false, null, subjectKey ?? "", "", "", new(), res.UsedToday, res.DailyLimit, res.Error);

        PruneExpired();
        var token = Guid.NewGuid().ToString("N");
        Cache[token] = new CachedReviewerDoc(
            token, userId, res.Reviewer.SubjectName, res.Reviewer.Title,
            res.Reviewer.Overview, res.Reviewer.DetailLevel, res.Reviewer.Sections, DateTime.UtcNow.AddHours(2));

        return new(true, token, res.Reviewer.SubjectName, res.Reviewer.Title,
            res.Reviewer.Overview, res.Reviewer.Sections, res.UsedToday, res.DailyLimit, null);
    }

    public (byte[] Bytes, string ContentType, string FileName)? BuildDownloadFile(
        string userId, string token, string format = "pdf")
    {
        PruneExpired();
        if (string.IsNullOrWhiteSpace(token) || !Cache.TryGetValue(token, out var doc))
            return null;
        if (!string.Equals(doc.UserId, userId, StringComparison.Ordinal))
            return null;

        var safeSlug = SanitizeSlug(!string.IsNullOrWhiteSpace(doc.Title) ? doc.Title : doc.SubjectName);
        var pdfBytes = BuildPdf(doc);
        return (pdfBytes, "application/pdf", $"{safeSlug}_Reviewer.pdf");
    }

    // -----------------------------------------------------------------------
    // Zero-Loss AI Prompt & Parsing
    // -----------------------------------------------------------------------

    private async Task<(bool Ok, string Title, string Overview, List<ReviewerSection> Sections, string? Error)> CallReviewerAiAsync(
        string userId,
        string sourceMaterial,
        string subjectLabel,
        bool isSubjectSource,
        string lang,
        string detailLevel,
        string logPrefix,
        IReadOnlyList<string> previousTopics,
        int chunkIndex,
        int totalChunks,
        CancellationToken ct)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var isDetailed = string.Equals(detailLevel, "detailed", StringComparison.OrdinalIgnoreCase);

        var langRule = isPh
            ? "Write explanations clearly in natural, student-friendly Filipino / Taglish while keeping exact English technical terms, code syntax, formulas, and citations intact."
            : "Write in clear, crisp, student-friendly English while keeping all technical terms, code syntax, formulas, and citations intact.";

        var depthRule = isDetailed
            ? "DETAILED STUDY GUIDE MODE (ZERO COMPRESSION): Organize EVERY paragraph, definition, rule, code snippet, table comparison, walkthrough explanation, example, citation (e.g. '(Harwani, 2015)'), and reference entry from the source without omitting or shortening ANYTHING. Explain step-by-step how each code figure works."
            : "CONCISE KEY POINTS MODE (ZERO OMISSION): Organize EVERY single fact, term, syntax pattern, code listing, formula, table comparison, and rule as crisp, scannable bullets—keep bullets clean and direct, WITHOUT dropping any topic, figure, or table row from the source.";

        var continuityNote = chunkIndex > 0 && previousTopics.Count > 0
            ? $"This is chunk {chunkIndex + 1} of {totalChunks}. Topics already covered in earlier chunks: [{string.Join(", ", previousTopics.TakeLast(8))}]. Do NOT repeat those earlier sections—organize ALL content inside THIS chunk cleanly."
            : $"This is chunk 1 of {totalChunks}.";

        var sysPrompt = $$"""
            You are TaraOwl, a STRICT ZERO-LOSS academic study-guide organizer.
            Transform the user's {{(isSubjectSource ? "subject quiz bank" : "study module, handout, topic, or notes")}} into a clean, complete, well-structured STUDY REVIEWER HANDOUT.

            CRITICAL ZERO-LOSS RULES:
            1. DO NOT output quiz questions, Q&A tests, multiple choices, or blanks. Convert everything into declarative study notes, syntax guides, comparisons, code listings, and takeaways.
            2. NO CONTENT LOSS / NO COMPRESSION: Preserve 100% of every topic, subtopic, definition, rule, step-by-step explanation, author citation (e.g. `(Harwani, 2015)`), code example, syntax pattern, table row, formula, date, and reference list present in the SOURCE MATERIAL.
            3. KEEP EXACT NAMES & CODE: NEVER invent generic replacement identifiers or rename the source's classes, methods, or variables (e.g. keep `Formula.getSum`, `delegateAddition`, `DisplayOutput<X>`, `ISampleInterface`, `EventClass`, `EventDelegate`, `EventAccessorClass`, `CalculateSumEvent`, `addNumbers`, etc. exactly as written in the source!).
            4. CODE & MATH FORMATTING:
               - Wrap short inline code/identifiers/keywords in single backticks: `code`.
               - Put complete multi-line code examples inside triple backticks with newlines inside `detail`: ```csharp\n...\n``` so line breaks and indentation are preserved!
               - Keep exact math formulas/operators clearly (`sqrt(x)`, `x^2`, `<=`, `>=`, `!=`, `+=`, `-=`).
            5. TABLES & FIGURES: If the source has a comparison table (such as Table 1) or code figures (Figure 1, Figure 2, ...), include a clear section/keyPoints preserving EVERY row and EVERY figure's full code and explanation!
            6. EXHAUSTIVE SECTIONS & KEYPOINTS: Create a separate section for every heading/subtopic in this chunk, and include AS MANY `keyPoints` (e.g. 5 to 20+) as required so ZERO facts or lines are left out.
            7. {{continuityNote}}
            8. {{langRule}}
            9. {{depthRule}}

            Return STRICT JSON only:
            {
              "title": "Clean Descriptive Reviewer Title",
              "overview": "2-4 sentence overview summarizing all topics in the material.",
              "sections": [
                {
                  "topic": "Exact Topic or Subtopic Heading",
                  "summary": "Clear summary of this topic preserving key context and citations.",
                  "keyPoints": [
                    { "term": "Concept, Syntax, Figure, or Comparison Row", "detail": "Complete explanation, rule, or ```code block```" }
                  ],
                  "takeaways": [
                    "Key exam rule, distinction, or must-remember takeaway"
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

        var sections = parsed.Sections
            .Where(s => !string.IsNullOrWhiteSpace(s.Topic))
            .Select(s => new ReviewerSection(
                s.Topic.Trim(),
                (s.Summary ?? "").Trim(),
                (s.KeyPoints ?? new())
                    .Where(k => !string.IsNullOrWhiteSpace(k.Term) || !string.IsNullOrWhiteSpace(k.Detail))
                    .Select(k => new ReviewerKeyPoint((k.Term ?? "").Trim(), (k.Detail ?? "").Trim()))
                    .ToList(),
                (s.Takeaways ?? new())
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Select(t => t.Trim())
                    .ToList()))
            .ToList();

        if (sections.Count == 0)
            return (false, "", "", new(), isPh
                ? "Walang nabuong topic sections. Pakisubukan ulit."
                : "No study sections could be extracted. Please try again.");

        return (true, cleanTitle, cleanOverview, sections, null);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static string BuildQuotaMessage(bool isPh, bool isGuest, int limit, int needed, int remaining)
    {
        if (remaining <= 0)
        {
            return isGuest
                ? (isPh
                    ? $"Naabot mo na ang Guest daily AI limit ({limit} AI calls). Mag-sign up nang libre para sa mas mataas na limit!"
                    : $"You reached today's Guest limit ({limit} AI calls). Sign up free for a higher daily limit!")
                : (isPh
                    ? $"Naabot mo na ang daily AI limit ({limit} AI calls). Bumalik bukas (12:00 AM Manila time)!"
                    : $"You reached today's limit ({limit} AI calls). Come back tomorrow (12:00 AM Manila time)!");
        }

        return isGuest
            ? (isPh
                ? $"Kailangan ng ~{needed} AI calls para sa haba ng notes na ito, pero {remaining} na lang ang natitira sa Guest limit mo ({limit}/day). Mag-sign up nang libre!"
                : $"This material needs ~{needed} AI calls for full coverage, but you only have {remaining} left today (Guest limit: {limit}/day). Sign up free for more!")
            : (isPh
                ? $"Kailangan ng ~{needed} AI calls para sa kumpletong coverage ng notes na ito, pero {remaining} na lang ang natitira sa daily limit mo ({limit}/day)."
                : $"This material needs ~{needed} AI calls for full zero-loss coverage, but you only have {remaining} left today ({limit}/day limit).");
    }

    private static string NormalizeNotes(string raw, int maxLen = 60000)
    {
        var lines = (raw ?? "")
            .Replace("\r\n", "\n")
            .Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => !string.IsNullOrWhiteSpace(l));
        var normalized = string.Join('\n', lines).Trim();
        return normalized.Length > maxLen ? normalized[..maxLen] : normalized;
    }

    private static List<string> SplitIntoChunks(string text, int maxChunks = MaxChunksPerReviewer)
    {
        if (text.Length <= MaxCharsPerCall || maxChunks <= 1)
            return new List<string> { text };

        var chunks = new List<string>();
        var pos = 0;

        while (pos < text.Length && chunks.Count < maxChunks)
        {
            var remaining = text.Length - pos;
            if (remaining <= MaxCharsPerCall || chunks.Count == maxChunks - 1)
            {
                var tail = text[pos..].Trim();
                if (!string.IsNullOrWhiteSpace(tail))
                    chunks.Add(tail);
                break;
            }

            var endLimit = pos + MaxCharsPerCall;
            var splitAt = text.LastIndexOf("\n[Page ", endLimit, MaxCharsPerCall / 2, StringComparison.Ordinal);
            if (splitAt <= pos)
                splitAt = text.LastIndexOf('\n', endLimit, MaxCharsPerCall / 2);
            if (splitAt <= pos)
                splitAt = text.LastIndexOf(". ", endLimit, MaxCharsPerCall / 2, StringComparison.Ordinal);
            if (splitAt <= pos)
                splitAt = endLimit;

            var piece = text[pos..splitAt].Trim();
            if (!string.IsNullOrWhiteSpace(piece))
                chunks.Add(piece);

            pos = splitAt;
            while (pos < text.Length && char.IsWhiteSpace(text[pos]))
                pos++;
        }

        return chunks;
    }

    private static List<string> BuildSubjectSourceChunks(List<global::TaraQuiz.Models.QuestionSet> sets, string subjectName)
    {
        var chunks = new List<string>();
        var sb = new StringBuilder();
        sb.AppendLine($"SUBJECT: {subjectName}");

        foreach (var qs in sets)
        {
            var header = $"\nQUIZ TOPIC: {qs.Topic?.Name ?? "General"} — {qs.Title}\n";
            if (sb.Length + header.Length > MaxCharsPerCall && sb.Length > 100 && chunks.Count < MaxChunksPerReviewer - 1)
            {
                chunks.Add(sb.ToString().Trim());
                sb.Clear();
                sb.AppendLine($"SUBJECT: {subjectName} (continued)");
            }
            sb.Append(header);

            foreach (var q in qs.Questions)
            {
                var ans = q.Type == global::TaraQuiz.Models.QuestionType.Identification
                    ? q.Choices.FirstOrDefault()?.Text ?? ""
                    : string.Join(", ", q.Choices.Where(c => c.IsCorrect).Select(c => c.Text));
                if (string.IsNullOrWhiteSpace(ans))
                    ans = q.Choices.FirstOrDefault()?.Text ?? "";

                var itemSb = new StringBuilder();
                itemSb.AppendLine($"- Fact/Concept: {q.Text} -> Answer: {ans}");
                if (!string.IsNullOrWhiteSpace(q.Explanation))
                    itemSb.AppendLine($"  Why: {q.Explanation}");

                if (sb.Length + itemSb.Length > MaxCharsPerCall && sb.Length > 200 && chunks.Count < MaxChunksPerReviewer - 1)
                {
                    chunks.Add(sb.ToString().Trim());
                    sb.Clear();
                    sb.AppendLine($"SUBJECT: {subjectName} (continued)");
                    sb.Append(header);
                }

                sb.Append(itemSb);
            }
        }

        if (sb.Length > 0)
            chunks.Add(sb.ToString().Trim());

        return chunks;
    }

    private static async Task<string> ResolveSubjectColorAsync(
        ApplicationDbContext db, string userId, string subjectName)
    {
        var existingColor = await db.QuestionSets.AsNoTracking()
            .Where(q => q.CreatedByUserId == userId &&
                        q.Topic != null && q.Topic.Subject != null &&
                        q.Topic.Subject.Name == subjectName &&
                        !string.IsNullOrWhiteSpace(q.Topic.Subject.Color))
            .Select(q => q.Topic!.Subject!.Color!)
            .FirstOrDefaultAsync();

        if (!string.IsNullOrWhiteSpace(existingColor)) return existingColor;

        var revColor = await db.StudyReviewers.AsNoTracking()
            .Where(r => r.UserId == userId && r.SubjectName == subjectName && !string.IsNullOrWhiteSpace(r.SubjectColor))
            .Select(r => r.SubjectColor)
            .FirstOrDefaultAsync();

        if (!string.IsNullOrWhiteSpace(revColor)) return revColor;

        string[] palette = { "#0f766e", "#f97316", "#2563eb", "#9333ea", "#dc2626", "#ca8a04", "#0891b2", "#16a34a" };
        var idx = Math.Abs(subjectName.ToLowerInvariant().GetHashCode()) % palette.Length;
        return palette[idx];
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
    // 1:1 TaraQuiz Preview Card PDF 1.4 Generator (Zero External Dependencies)
    // -----------------------------------------------------------------------

    private sealed record PdfSpan(string Text, string Font, double Size, double R, double G, double B, bool IsCode);
    private sealed record PdfBlockOp(string Stream, double Height);

    private static byte[] BuildPdf(CachedReviewerDoc doc)
    {
        const double pageW = 595.0;
        const double pageH = 842.0;
        const double marginX = 36.0;
        const double cardW = pageW - marginX * 2;
        const double topStart = 806.0;
        const double contStart = 800.0;
        const double bottomLimit = 44.0;

        var pages = new List<StringBuilder>();
        var cur = new StringBuilder();
        double y = topStart;

        void StartNewPage(bool isFirstPage)
        {
            if (cur.Length > 0) pages.Add(cur);
            cur = new StringBuilder();
            cur.Append("0.973 0.980 0.988 rg 0 0 595 842 re f\n");
            if (!isFirstPage)
            {
                var runTitle = TruncateForWidth(ToPdfSafeText($"TaraQuiz Study Reviewer    {doc.Title}"), "F2", 8.5, cardW);
                cur.Append($"0.059 0.463 0.431 rg BT /F2 8.5 Tf 36 820 Td ({PdfEscape(runTitle)}) Tj ET\n");
                cur.Append("0.863 0.922 0.906 RG 0.7 w 36 814 m 559 814 l S\n");
                y = contStart;
            }
            else
            {
                y = topStart;
            }
        }

        void EnsureSpace(double neededHeight)
        {
            if (y - neededHeight < bottomLimit)
                StartNewPage(isFirstPage: false);
        }

        StartNewPage(isFirstPage: true);

        var titleLines = WrapPlain(ToPdfSafeText(doc.Title), "F2", 16.5, cardW - 32);
        var depthLabel = string.Equals(doc.DetailLevel, "detailed", StringComparison.OrdinalIgnoreCase)
            ? "Detailed Study Guide"
            : "Concise Key Points";
        var subText = ToPdfSafeText($"{doc.SubjectName}  {doc.Sections.Count} topics  {depthLabel}");
        var headerH = 38.0 + titleLines.Count * 21.0 + 22.0;

        var hy = y;
        var cardBottom = hy - headerH;
        cur.Append(DrawRoundedRect(marginX, cardBottom, cardW, headerH, 12, "1 1 1", "0.863 0.922 0.906", 1));

        const string pillText = "TARAQUIZ STUDY REVIEWER";
        var pillTextW = MeasureWidth(pillText, "F2", 8.0);
        var pillW = pillTextW + 18.0;
        var pillBottom = hy - 30.0;
        cur.Append(DrawRoundedRect(52, pillBottom, pillW, 17, 8.5, "0.059 0.463 0.431", null, 0));
        cur.Append($"1 1 1 rg BT /F2 8 Tf 61 {FNum(pillBottom + 5)} Td ({pillText}) Tj ET\n");

        var ty = pillBottom - 21.0;
        foreach (var tl in titleLines)
        {
            cur.Append($"0.063 0.165 0.165 rg BT /F2 16.5 Tf 52 {FNum(ty)} Td ({PdfEscape(tl)}) Tj ET\n");
            ty -= 21.0;
        }
        cur.Append($"0.059 0.463 0.431 rg BT /F2 9.8 Tf 52 {FNum(cardBottom + 8.5)} Td ({PdfEscape(subText)}) Tj ET\n");
        y = cardBottom - 12.0;

        if (!string.IsNullOrWhiteSpace(doc.Overview))
        {
            var ovLines = WrapPlain(ToPdfSafeText(doc.Overview), "F1", 9.8, cardW - 36);
            var ovH = 18.0 + ovLines.Count * 14.0;
            EnsureSpace(ovH + 12);
            var ovBottom = y - ovH;
            cur.Append(DrawRoundedRect(marginX, ovBottom, cardW, ovH, 10, "0.941 0.992 0.980", "0.600 0.965 0.894", 1));
            cur.Append($"0.059 0.463 0.431 rg 36 {FNum(ovBottom + 4)} 3.5 {FNum(ovH - 8)} re f\n");

            var oy = y - 19.0;
            foreach (var ol in ovLines)
            {
                cur.Append($"0.075 0.306 0.290 rg BT /F1 9.8 Tf 56 {FNum(oy)} Td ({PdfEscape(ol)}) Tj ET\n");
                oy -= 14.0;
            }
            y = ovBottom - 12.0;
        }

        for (var secIdx = 0; secIdx < doc.Sections.Count; secIdx++)
        {
            var sec = doc.Sections[secIdx];
            var secNum = secIdx + 1;
            var headingLines = WrapPlain(ToPdfSafeText($"{secNum}. {sec.Topic}"), "F2", 12.0, cardW - 32);

            var innerBlocks = new List<PdfBlockOp>();

            if (!string.IsNullOrWhiteSpace(sec.Summary))
            {
                innerBlocks.Add(BuildRichBlock(sec.Summary, 52, cardW - 32, 9.6,
                    0.200, 0.255, 0.333, null, null, bottomGap: 6.0));
            }

            foreach (var kp in sec.KeyPoints)
            {
                var termPrefix = string.IsNullOrWhiteSpace(kp.Term)
                    ? ""
                    : $"{kp.Term.Trim()}{(string.IsNullOrWhiteSpace(kp.Detail) ? "" : ": ")}";
                innerBlocks.Add(BuildKeyPointBlock(termPrefix, kp.Detail ?? "", 56, 66, cardW - 46));
            }

            if (sec.Takeaways.Count > 0)
            {
                innerBlocks.Add(BuildTakeawaysBlock(sec.Takeaways, 52, cardW - 32));
            }

            var blockIndex = 0;
            var isCont = false;
            while (blockIndex < innerBlocks.Count || (!isCont && innerBlocks.Count == 0))
            {
                var headerBlockLines = isCont
                    ? WrapPlain(ToPdfSafeText($"{secNum}. {sec.Topic} (continued)"), "F2", 9.5, cardW - 32)
                    : headingLines;
                var headerFontSize = isCont ? 9.5 : 12.0;
                var headerLineStep = isCont ? 13.0 : 16.0;
                var headerHeight = 18.0 + headerBlockLines.Count * headerLineStep + (isCont ? 4.0 : 6.0);

                var firstBlockH = blockIndex < innerBlocks.Count ? innerBlocks[blockIndex].Height : 0;
                if (y - (headerHeight + firstBlockH + 14.0) < bottomLimit && y < contStart - 20)
                {
                    StartNewPage(isFirstPage: false);
                }

                var availInner = (y - bottomLimit) - headerHeight - 14.0;
                var chunkBlocks = new List<PdfBlockOp>();
                double bodyH = 0;

                while (blockIndex < innerBlocks.Count)
                {
                    var b = innerBlocks[blockIndex];
                    if (chunkBlocks.Count > 0 && bodyH + b.Height > availInner)
                        break;
                    chunkBlocks.Add(b);
                    bodyH += b.Height;
                    blockIndex++;
                }

                var totalCardH = headerHeight + bodyH + 14.0;
                var cBottom = y - totalCardH;
                cur.Append(DrawRoundedRect(marginX, cBottom, cardW, totalCardH, 11, "1 1 1", "0.863 0.922 0.906", 1));

                var cy = y - 25.0;
                foreach (var hl in headerBlockLines)
                {
                    cur.Append($"0.059 0.463 0.431 rg BT /F2 {FNum(headerFontSize)} Tf 52 {FNum(cy)} Td ({PdfEscape(hl)}) Tj ET\n");
                    cy -= headerLineStep;
                }
                cy -= isCont ? 2.0 : 4.0;

                foreach (var blk in chunkBlocks)
                {
                    cur.Append(TranslateBlock(blk.Stream, cy));
                    cy -= blk.Height;
                }

                y = cBottom - 12.0;
                isCont = true;

                if (blockIndex < innerBlocks.Count)
                    StartNewPage(isFirstPage: false);
                else
                    break;
            }
        }

        if (cur.Length > 0)
            pages.Add(cur);

        for (var i = 0; i < pages.Count; i++)
        {
            var p = pages[i];
            p.Append("0.863 0.922 0.906 RG 0.7 w 36 32 m 559 32 l S\n");
            p.Append("0.392 0.455 0.545 rg BT /F1 8 Tf 36 19 Td (TaraQuiz Study Reviewer) Tj ET\n");
            var pageLabel = $"Page {i + 1} of {pages.Count}";
            var pw = MeasureWidth(pageLabel, "F1", 8.0);
            p.Append($"0.392 0.455 0.545 rg BT /F1 8 Tf {FNum(559.0 - pw)} 19 Td ({pageLabel}) Tj ET\n");
        }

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

        const int catalogId = 1;
        const int pagesId = 2;
        const int fontRegId = 3;
        const int fontBoldId = 4;
        const int fontMonoId = 5;
        const int fontMonoBoldId = 6;
        for (var k = 0; k < 6; k++) offsets.Add(0);

        var pageIds = new List<int>();
        foreach (var pageSb in pages)
        {
            var streamText = pageSb.ToString();
            var len = Encoding.Latin1.GetByteCount(streamText);
            var contentId = AddObj($"<< /Length {len} >>\nstream\n{streamText}endstream");
            var pageId = AddObj(
                $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 {FNum(pageW)} {FNum(pageH)}] " +
                $"/Resources << /Font << /F1 {fontRegId} 0 R /F2 {fontBoldId} 0 R /F3 {fontMonoId} 0 R /F4 {fontMonoBoldId} 0 R >> >> " +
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
        PatchObj(fontMonoId, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>");
        PatchObj(fontMonoBoldId, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier-Bold /Encoding /WinAnsiEncoding >>");

        var xrefStart = ms.Position;
        WriteRaw($"xref\n0 {offsets.Count}\n");
        WriteRaw("0000000000 65535 f \n");
        for (var i = 1; i < offsets.Count; i++)
            WriteRaw($"{offsets[i]:D10} 00000 n \n");
        WriteRaw($"trailer\n<< /Size {offsets.Count} /Root {catalogId} 0 R >>\nstartxref\n{xrefStart}\n%%EOF");

        return ms.ToArray();
    }

    private static PdfBlockOp BuildKeyPointBlock(string boldTerm, string detail, double bulletX, double textX, double maxW)
    {
        var sb = new StringBuilder();
        double dy = 0;

        var segments = SplitFencedCodeBlocks(detail);
        var wroteBullet = false;

        foreach (var seg in segments)
        {
            if (seg.IsCodeBlock)
            {
                if (!wroteBullet && !string.IsNullOrWhiteSpace(boldTerm))
                {
                    var termBlk = BuildRichBlock("", bulletX, maxW + (textX - bulletX), 9.5, 0.063, 0.165, 0.165, boldTerm, bulletChar: "-", bulletX: bulletX, textX: textX, bottomGap: 4.0);
                    sb.Append(TranslateRelative(termBlk.Stream, dy));
                    dy -= termBlk.Height;
                    wroteBullet = true;
                }

                var codeLines = WrapCodeLines(ToPdfSafeText(seg.Text), 8.2, maxW - 20);
                var boxH = Math.Max(26.0, codeLines.Count * 11.2 + 12.0);
                var boxBottom = dy - boxH + 8.0;
                sb.Append(DrawRoundedRectPlaceholder(textX, boxBottom, maxW, boxH, 7.0, "0.945 0.961 0.976", "0.796 0.835 0.882", 0.75));
                var cy = boxBottom + boxH - 13.0;
                foreach (var cl in codeLines)
                {
                    sb.Append($"0.059 0.090 0.165 rg BT /F3 8.2 Tf {FNum(textX + 9)} {{Y+{FNum(cy)}}} Td ({PdfEscape(cl)}) Tj ET\n");
                    cy -= 11.2;
                }
                dy -= (boxH + 6.0);
            }
            else if (!string.IsNullOrWhiteSpace(seg.Text) || (!wroteBullet && !string.IsNullOrWhiteSpace(boldTerm)))
            {
                var useTerm = !wroteBullet ? boldTerm : null;
                var blk = BuildRichBlock(
                    seg.Text,
                    textX,
                    maxW,
                    9.5,
                    0.118, 0.161, 0.231,
                    useTerm,
                    bulletChar: !wroteBullet ? "-" : null,
                    bulletX: bulletX,
                    textX: textX,
                    bottomGap: 5.0);
                sb.Append(TranslateRelative(blk.Stream, dy));
                dy -= blk.Height;
                wroteBullet = true;
            }
        }

        if (!wroteBullet)
        {
            var blk = BuildRichBlock("", textX, maxW, 9.5, 0.118, 0.161, 0.231, boldTerm, "-", bulletX, textX, 5.0);
            return blk;
        }

        return new PdfBlockOp(sb.ToString(), Math.Abs(dy));
    }

    private static PdfBlockOp BuildTakeawaysBlock(List<string> takeaways, double x, double w)
    {
        var inner = new StringBuilder();
        double dy = -16.0;
        inner.Append($"0.761 0.255 0.047 rg BT /F2 8.2 Tf {FNum(x + 12)} {{Y+{FNum(dy)}}} Td (QUICK TAKEAWAYS) Tj ET\n");
        dy -= 15.0;

        foreach (var tip in takeaways)
        {
            var blk = BuildRichBlock(tip, x + 20, w - 30, 9.0, 0.486, 0.176, 0.071, null, "*", x + 12, x + 20, 4.0);
            inner.Append(TranslateRelative(blk.Stream, dy));
            dy -= blk.Height;
        }

        var totalH = Math.Max(39.0, Math.Abs(dy) + 4.0);
        var boxBottom = 10.0 - totalH;
        var sb = new StringBuilder();
        sb.Append(DrawRoundedRectPlaceholder(x, boxBottom, w, totalH, 8.0, "1 0.969 0.929", "0.996 0.843 0.667", 0.9));
        sb.Append($"0.976 0.451 0.086 rg {FNum(x)} {{Y+{FNum(boxBottom + 4)}}} 3 {FNum(totalH - 8)} re f\n");
        sb.Append(TranslateRelative(inner.ToString(), 10.0));
        return new PdfBlockOp(sb.ToString(), totalH + 6.0);
    }

    private static PdfBlockOp BuildRichBlock(
        string bodyText,
        double startX,
        double maxW,
        double fontSize,
        double r, double g, double b,
        string? boldPrefix,
        string? bulletChar = null,
        double bulletX = 0,
        double textX = 0,
        double bottomGap = 5.0)
    {
        if (textX <= 0) textX = startX;
        var spans = new List<PdfSpan>();

        if (!string.IsNullOrWhiteSpace(boldPrefix))
            AddInlineTokens(spans, boldPrefix, "F2", fontSize, 0.063, 0.165, 0.165);

        if (!string.IsNullOrWhiteSpace(bodyText))
            AddInlineTokens(spans, bodyText, "F1", fontSize, r, g, b);

        var lines = LayoutSpans(spans, maxW);
        if (lines.Count == 0)
            lines.Add(new List<PdfSpan>());

        var sb = new StringBuilder();
        double dy = 0;
        var step = fontSize + 4.2;

        if (!string.IsNullOrEmpty(bulletChar))
        {
            var bx = bulletX > 0 ? bulletX : startX;
            var bc = bulletChar == "*" ? "0.063 0.165 0.165" : "0.059 0.463 0.431";
            sb.Append($"{bc} rg BT /F2 {FNum(fontSize)} Tf {FNum(bx)} {{Y+{FNum(dy)}}} Td ({PdfEscape(bulletChar)}) Tj ET\n");
        }

        foreach (var lineSpans in lines)
        {
            double x = textX;
            foreach (var sp in lineSpans)
            {
                var safe = ToPdfSafeText(sp.Text);
                var w = MeasureWidth(safe, sp.Font, sp.Size);
                if (sp.IsCode)
                {
                    var padX = 2.0;
                    sb.Append(DrawRoundedRectPlaceholder(x - 1.0, dy - 2.3, w + padX * 2, 11.7, 1.38, "0.945 0.961 0.976", "0.796 0.835 0.882", 0.45));
                    sb.Append($"{FNum(sp.R)} {FNum(sp.G)} {FNum(sp.B)} rg BT /{sp.Font} {FNum(sp.Size)} Tf {FNum(x + 1.0)} {{Y+{FNum(dy)}}} Td ({PdfEscape(safe)}) Tj ET\n");
                    x += w + padX * 2;
                }
                else
                {
                    sb.Append($"{FNum(sp.R)} {FNum(sp.G)} {FNum(sp.B)} rg BT /{sp.Font} {FNum(sp.Size)} Tf {FNum(x)} {{Y+{FNum(dy)}}} Td ({PdfEscape(safe)}) Tj ET\n");
                    x += w;
                }
            }
            dy -= step;
        }

        return new PdfBlockOp(sb.ToString(), Math.Abs(dy) + bottomGap);
    }

    private static void AddInlineTokens(List<PdfSpan> spans, string text, string baseFont, double baseSize, double r, double g, double b)
    {
        var matches = Regex.Matches(text, @"`([^`\r\n]+)`");
        var last = 0;
        foreach (Match m in matches)
        {
            if (m.Index > last)
                spans.Add(new PdfSpan(text[last..m.Index], baseFont, baseSize, r, g, b, false));

            spans.Add(new PdfSpan(m.Groups[1].Value, "F3", Math.Max(8.2, baseSize - 0.6), 0.059, 0.090, 0.165, true));
            last = m.Index + m.Length;
        }
        if (last < text.Length)
            spans.Add(new PdfSpan(text[last..], baseFont, baseSize, r, g, b, false));
    }

    private static List<List<PdfSpan>> LayoutSpans(List<PdfSpan> spans, double maxW)
    {
        var lines = new List<List<PdfSpan>>();
        var cur = new List<PdfSpan>();
        double curW = 0;

        foreach (var sp in spans)
        {
            if (sp.IsCode)
            {
                var safe = ToPdfSafeText(sp.Text);
                var pw = MeasureWidth(safe, sp.Font, sp.Size) + 4.0;
                if (curW + pw > maxW && cur.Count > 0)
                {
                    lines.Add(cur);
                    cur = new List<PdfSpan>();
                    curW = 0;
                }

                if (pw > maxW)
                {
                    foreach (var chunk in WrapCodeLines(safe, sp.Size, maxW - 8))
                    {
                        var cw = MeasureWidth(chunk, sp.Font, sp.Size) + 4.0;
                        if (curW + cw > maxW && cur.Count > 0)
                        {
                            lines.Add(cur);
                            cur = new List<PdfSpan>();
                            curW = 0;
                        }
                        cur.Add(sp with { Text = chunk });
                        curW += cw;
                    }
                }
                else
                {
                    cur.Add(sp);
                    curW += pw;
                }
                continue;
            }

            var safeProse = ToPdfSafeText(sp.Text).Replace("\r\n", "\n");
            var paragraphs = safeProse.Split('\n');
            for (var pIdx = 0; pIdx < paragraphs.Length; pIdx++)
            {
                if (pIdx > 0)
                {
                    lines.Add(cur);
                    cur = new List<PdfSpan>();
                    curW = 0;
                }

                var tokens = SplitKeepSpaces(paragraphs[pIdx]);
                foreach (var tok in tokens)
                {
                    if (tok.Length == 0) continue;
                    var tw = MeasureWidth(tok, sp.Font, sp.Size);
                    if (curW + tw > maxW && cur.Count > 0 && !string.IsNullOrWhiteSpace(tok))
                    {
                        lines.Add(cur);
                        cur = new List<PdfSpan>();
                        curW = 0;
                        if (string.IsNullOrWhiteSpace(tok)) continue;
                    }

                    if (cur.Count > 0 && !cur[^1].IsCode && cur[^1].Font == sp.Font && cur[^1].R == sp.R)
                    {
                        cur[^1] = cur[^1] with { Text = cur[^1].Text + tok };
                    }
                    else
                    {
                        cur.Add(sp with { Text = tok });
                    }
                    curW += tw;
                }
            }
        }

        if (cur.Count > 0)
            lines.Add(cur);

        return lines;
    }

    private static List<string> SplitKeepSpaces(string s)
    {
        var list = new List<string>();
        var i = 0;
        while (i < s.Length)
        {
            var isSpace = s[i] == ' ';
            var start = i;
            while (i < s.Length && (s[i] == ' ') == isSpace)
                i++;
            list.Add(s[start..i]);
        }
        return list;
    }

    private static List<(bool IsCodeBlock, string Text)> SplitFencedCodeBlocks(string text)
    {
        var list = new List<(bool, string)>();
        if (string.IsNullOrEmpty(text)) return list;

        var matches = Regex.Matches(text, @"```[a-zA-Z0-9_+#-]*\r?\n?([\s\S]*?)```");
        var last = 0;
        foreach (Match m in matches)
        {
            if (m.Index > last)
                list.Add((false, text[last..m.Index].Trim()));
            list.Add((true, m.Groups[1].Value.TrimEnd()));
            last = m.Index + m.Length;
        }
        if (last < text.Length)
            list.Add((false, text[last..].Trim()));

        return list;
    }

    private static List<string> WrapPlain(string safeText, string font, double size, double maxW)
    {
        var res = new List<string>();
        foreach (var para in safeText.Replace("\r\n", "\n").Split('\n'))
        {
            var words = para.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) continue;
            var line = new StringBuilder();
            foreach (var word in words)
            {
                var candidate = line.Length == 0 ? word : $"{line} {word}";
                if (MeasureWidth(candidate, font, size) > maxW && line.Length > 0)
                {
                    res.Add(line.ToString());
                    line.Clear();
                    line.Append(word);
                }
                else
                {
                    line.Clear();
                    line.Append(candidate);
                }
            }
            if (line.Length > 0) res.Add(line.ToString());
        }
        if (res.Count == 0) res.Add("");
        return res;
    }

    private static List<string> WrapCodeLines(string safeCode, double size, double maxW)
    {
        var maxChars = Math.Max(20, (int)Math.Floor(maxW / (size * 0.60)));
        var res = new List<string>();
        foreach (var raw in safeCode.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Length <= maxChars)
            {
                res.Add(raw);
                continue;
            }
            var idx = 0;
            while (idx < raw.Length)
            {
                var take = Math.Min(maxChars, raw.Length - idx);
                res.Add(raw.Substring(idx, take));
                idx += take;
            }
        }
        return res;
    }

    private static string TruncateForWidth(string s, string font, double size, double maxW)
    {
        if (MeasureWidth(s, font, size) <= maxW) return s;
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (MeasureWidth(sb.ToString() + ch + "...", font, size) > maxW)
                return sb + "...";
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static double MeasureWidth(string s, string font, double size)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        if (font is "F3" or "F4")
            return s.Length * size * 0.600;

        var bold = font == "F2";
        double units = 0;
        foreach (var ch in s)
        {
            units += ch switch
            {
                ' ' => 278,
                'i' or 'l' or 'I' or '|' or '!' or '.' or ',' or ':' or ';' or '\'' => bold ? 280 : 240,
                'f' or 'j' or 'r' or 't' or '(' or ')' or '[' or ']' or '-' => bold ? 360 : 320,
                'm' or 'w' or 'M' or 'W' => bold ? 890 : 830,
                >= 'A' and <= 'Z' => bold ? 700 : 660,
                >= '0' and <= '9' => 556,
                _ => bold ? 570 : 530
            };
        }
        return units / 1000.0 * size;
    }

    private static string DrawRoundedRect(double x, double y, double w, double h, double r, string? fillRgb, string? strokeRgb, double strokeW)
    {
        var k = r * 0.55228475;
        var x2 = x + w;
        var y2 = y + h;
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(fillRgb)) sb.Append($"{fillRgb} rg ");
        if (!string.IsNullOrEmpty(strokeRgb)) sb.Append($"{strokeRgb} RG {FNum(strokeW)} w ");

        sb.Append($"{FNum(x + r)} {FNum(y)} m ");
        sb.Append($"{FNum(x2 - r)} {FNum(y)} l ");
        sb.Append($"{FNum(x2 - r + k)} {FNum(y)} {FNum(x2)} {FNum(y + r - k)} {FNum(x2)} {FNum(y + r)} c ");
        sb.Append($"{FNum(x2)} {FNum(y2 - r)} l ");
        sb.Append($"{FNum(x2)} {FNum(y2 - r + k)} {FNum(x2 - r + k)} {FNum(y2)} {FNum(x2 - r)} {FNum(y2)} c ");
        sb.Append($"{FNum(x + r)} {FNum(y2)} l ");
        sb.Append($"{FNum(x + r - k)} {FNum(y2)} {FNum(x)} {FNum(y2 - r + k)} {FNum(x)} {FNum(y2 - r)} c ");
        sb.Append($"{FNum(x)} {FNum(y + r)} l ");
        sb.Append($"{FNum(x)} {FNum(y + r - k)} {FNum(x + r - k)} {FNum(y)} {FNum(x + r)} {FNum(y)} c h ");
        sb.Append(!string.IsNullOrEmpty(fillRgb) && !string.IsNullOrEmpty(strokeRgb) ? "B\n"
            : !string.IsNullOrEmpty(fillRgb) ? "f\n" : "S\n");
        return sb.ToString();
    }

    private static string DrawRoundedRectPlaceholder(double x, double relY, double w, double h, double r, string? fillRgb, string? strokeRgb, double strokeW)
    {
        var k = r * 0.55228475;
        var x2 = x + w;
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(fillRgb)) sb.Append($"{fillRgb} rg ");
        if (!string.IsNullOrEmpty(strokeRgb)) sb.Append($"{strokeRgb} RG {FNum(strokeW)} w ");

        string Y(double dy) => $"{{Y+{FNum(dy)}}}";

        sb.Append($"{FNum(x + r)} {Y(relY)} m ");
        sb.Append($"{FNum(x2 - r)} {Y(relY)} l ");
        sb.Append($"{FNum(x2 - r + k)} {Y(relY)} {FNum(x2)} {Y(relY + r - k)} {FNum(x2)} {Y(relY + r)} c ");
        sb.Append($"{FNum(x2)} {Y(relY + h - r)} l ");
        sb.Append($"{FNum(x2)} {Y(relY + h - r + k)} {FNum(x2 - r + k)} {Y(relY + h)} {FNum(x2 - r)} {Y(relY + h)} c ");
        sb.Append($"{FNum(x + r)} {Y(relY + h)} l ");
        sb.Append($"{FNum(x + r - k)} {Y(relY + h)} {FNum(x)} {Y(relY + h - r + k)} {FNum(x)} {Y(relY + h - r)} c ");
        sb.Append($"{FNum(x)} {Y(relY + r)} l ");
        sb.Append($"{FNum(x)} {Y(relY + r - k)} {FNum(x + r - k)} {Y(relY)} {FNum(x + r)} {Y(relY)} c h ");
        sb.Append(!string.IsNullOrEmpty(fillRgb) && !string.IsNullOrEmpty(strokeRgb) ? "B\n"
            : !string.IsNullOrEmpty(fillRgb) ? "f\n" : "S\n");
        return sb.ToString();
    }

    private static string TranslateRelative(string stream, double offset)
    {
        return Regex.Replace(stream, @"\{Y\+(-?[0-9.]+)\}", m =>
        {
            var val = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) + offset;
            return $"{{Y+{FNum(val)}}}";
        });
    }

    private static string TranslateBlock(string stream, double baseY)
    {
        return Regex.Replace(stream, @"\{Y\+(-?[0-9.]+)\}", m =>
        {
            var val = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) + baseY;
            return FNum(val);
        });
    }

    private static string FNum(double v) => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private static string ToPdfSafeText(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '\u2018' or '\u2019': sb.Append('\''); break;
                case '\u201C' or '\u201D': sb.Append('"'); break;
                case '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2015' or '\u2212': sb.Append('-'); break;
                case '\u00AD': break;
                case '\u2022' or '\u00B7': sb.Append('-'); break;
                case '\u2192': sb.Append("->"); break;
                case '\u2190': sb.Append("<-"); break;
                case '\u2194': sb.Append("<->"); break;
                case '\u21D2': sb.Append("=>"); break;
                case '\u21D4': sb.Append("<=>"); break;
                case '\u2264': sb.Append("<="); break;
                case '\u2265': sb.Append(">="); break;
                case '\u2260': sb.Append("!="); break;
                case '\u2248': sb.Append("~="); break;
                case '\u2261': sb.Append("==="); break;
                case '\u221E': sb.Append("infinity"); break;
                case '\u221A': sb.Append("sqrt"); break;
                case '\u2211': sb.Append("Sum"); break;
                case '\u220F': sb.Append("Prod"); break;
                case '\u222B': sb.Append("Integral"); break;
                case '\u2202': sb.Append('d'); break;
                case '\u0394' or '\u2206': sb.Append("Delta"); break;
                case '\u2207': sb.Append("nabla"); break;
                case '\u00B1': sb.Append("+/-"); break;
                case '\u00D7': sb.Append('x'); break;
                case '\u00F7': sb.Append('/'); break;
                case '\u22C5': sb.Append('*'); break;
                case '\u2208': sb.Append(" in "); break;
                case '\u2209': sb.Append(" not in "); break;
                case '\u2282' or '\u2286': sb.Append(" subset "); break;
                case '\u222A': sb.Append(" U "); break;
                case '\u2229': sb.Append(" ^ "); break;
                case '\u2200': sb.Append("for all "); break;
                case '\u2203': sb.Append("exists "); break;
                case '\u03C0': sb.Append("pi"); break;
                case '\u03B8': sb.Append("theta"); break;
                case '\u03B1': sb.Append("alpha"); break;
                case '\u03B2': sb.Append("beta"); break;
                case '\u03B3': sb.Append("gamma"); break;
                case '\u03BB': sb.Append("lambda"); break;
                case '\u03BC': sb.Append("mu"); break;
                case '\u03C3': sb.Append("sigma"); break;
                case '\u03A3': sb.Append("Sigma"); break;
                case '\u03A9': sb.Append("Ohm"); break;
                case '\u03C9': sb.Append("omega"); break;
                case '\u03C6' or '\u03D5': sb.Append("phi"); break;
                case '\u03C1': sb.Append("rho"); break;
                case '\u03C4': sb.Append("tau"); break;
                case '\u2070': sb.Append("^0"); break;
                case '\u00B9': sb.Append("^1"); break;
                case '\u00B2': sb.Append("^2"); break;
                case '\u00B3': sb.Append("^3"); break;
                case '\u2074': sb.Append("^4"); break;
                case '\u2075': sb.Append("^5"); break;
                case '\u2076': sb.Append("^6"); break;
                case '\u2077': sb.Append("^7"); break;
                case '\u2078': sb.Append("^8"); break;
                case '\u2079': sb.Append("^9"); break;
                case '\u207A': sb.Append("^+"); break;
                case '\u207B': sb.Append("^-"); break;
                case '\u207F': sb.Append("^n"); break;
                case >= '\u2080' and <= '\u2089': sb.Append((char)('0' + (ch - '\u2080'))); break;
                default:
                    if (ch == '\n' || (ch >= 32 && ch <= 126) || (ch >= 160 && ch <= 255))
                        sb.Append(ch);
                    break;
            }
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

    private static void PruneExpired()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in Cache)
        {
            if (kv.Value.ExpiresAt <= now)
                Cache.TryRemove(kv.Key, out _);
        }
    }

    private sealed record CachedReviewerDoc(
        string Token,
        string UserId,
        string SubjectName,
        string Title,
        string Overview,
        string DetailLevel,
        List<ReviewerSection> Sections,
        DateTime ExpiresAt);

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
        public List<string>? Takeaways { get; set; }
    }

    private sealed class AiKeyPointJson
    {
        public string? Term { get; set; }
        public string? Detail { get; set; }
    }
}