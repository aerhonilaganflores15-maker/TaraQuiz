using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

public sealed class ReviewerExportService
{
    public const int GuestMaxSavedReviewers = 3;
    private const int MaxCharsPerCall = 15500;
    private const int MaxChunksPerReviewer = 10;

    private static readonly ConcurrentDictionary<string, CachedReviewerDoc> Cache = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    private readonly IServiceScopeFactory _scopes;
    private readonly AiProviderRouter _router;

    public ReviewerExportService(IServiceScopeFactory scopes, AiProviderRouter router)
    {
        _scopes = scopes;
        _router = router;
    }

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

        var count = await db.StudyReviewers.CountAsync(r => r.UserId == userId);
        return (count, isGuest ? GuestMaxSavedReviewers : null);
    }

    // -----------------------------------------------------------------------
    // Saved Reviewers Hub CRUD
    // -----------------------------------------------------------------------
    public async Task<List<SavedReviewerSummary>> GetAllAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var rows = await db.StudyReviewers.AsNoTracking()
            .Where(r => r.UserId == userId)
            .OrderByDescending(r => r.UpdatedAt)
            .ToListAsync();

        return rows.Select(r =>
        {
            var secs = ParseSections(r.SectionsJson);
            return new SavedReviewerSummary(
                r.Id,
                r.Title,
                r.SubjectName,
                string.IsNullOrWhiteSpace(r.SubjectColor) ? "#0f766e" : r.SubjectColor,
                r.SourceType,
                r.Language,
                r.DetailLevel,
                secs.Count,
                r.CreatedAt,
                r.UpdatedAt);
        }).ToList();
    }

    public async Task<SavedReviewerDetail?> GetByIdAsync(string userId, int reviewerId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var row = await db.StudyReviewers.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == reviewerId);
        if (row is null) return null;

        if (!string.Equals(row.UserId, userId, StringComparison.Ordinal))
        {
            bool blockedBetween = await db.UserBlocks.AsNoTracking()
                .AnyAsync(b => (b.BlockerId == userId && b.BlockedUserId == row.UserId)
                            || (b.BlockerId == row.UserId && b.BlockedUserId == userId));
            if (blockedBetween) return null;

            bool sharedInChat = await db.UserChatMessages.AsNoTracking()
                .AnyAsync(m => m.SharedType == "reviewer"
                            && m.SharedReviewerId == reviewerId
                            && m.SenderId == row.UserId
                            && (m.SenderId == userId || m.RecipientId == userId));
            if (!sharedInChat) return null;
        }

        return ToDetail(row);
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



    public async Task<(bool Ok, SavedReviewerDetail? Detail, string? Error)> UpdateContentAsync(
        string userId,
        int reviewerId,
        string title,
        string overview,
        List<ReviewerSection> sections,
        string lang = "en")
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var cleanTitle = (title ?? "").Trim();
        if (cleanTitle.Length < 2)
            return (false, null, isPh ? "Maglagay ng mas mahabang pamagat (min 2 letters)." : "Please enter a title (at least 2 characters).");
        if (ContentSafetyFilter.CheckInput(cleanTitle) != SafetyOutcome.Safe)
            return (false, null, isPh ? "May hindi angkop na salita sa pamagat." : "Please use an appropriate title.");
        if (cleanTitle.Length > 180) cleanTitle = cleanTitle[..180];

        var safeSections = (sections ?? new())
            .Where(s => !string.IsNullOrWhiteSpace(s.Topic) || !string.IsNullOrWhiteSpace(s.Summary) || (s.KeyPoints?.Count ?? 0) > 0 || (s.Figures?.Count ?? 0) > 0 || (s.Takeaways?.Count ?? 0) > 0)
            .Select(s => new ReviewerSection(
                string.IsNullOrWhiteSpace(s.Topic) ? "Section" : s.Topic.Trim(),
                (s.Summary ?? "").Trim(),
                (s.KeyPoints ?? new()).Select(k => new ReviewerKeyPoint((k.Term ?? "").Trim(), (k.Detail ?? "").Trim())).Where(k => !string.IsNullOrWhiteSpace(k.Term) || !string.IsNullOrWhiteSpace(k.Detail)).ToList(),
                (s.Takeaways ?? new()).Select(t => (t ?? "").Trim()).Where(t => !string.IsNullOrWhiteSpace(t)).ToList(),
                s.Figures is { Count: > 0 } ? s.Figures : null))
            .ToList();

        var onlineNow = await _router.GetOnlineUtcNowAsync();
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var row = await db.StudyReviewers
            .FirstOrDefaultAsync(r => r.Id == reviewerId && r.UserId == userId);
        if (row is null)
            return (false, null, isPh ? "Hindi nahanap ang reviewer." : "Reviewer not found.");

        row.Title = cleanTitle;
        row.Overview = (overview ?? "").Trim();
        row.SectionsJson = JsonSerializer.Serialize(safeSections, JsonOpts);
        row.UpdatedAt = onlineNow;
        await db.SaveChangesAsync();
        scope.ServiceProvider.GetService<LibraryRefreshService>()?.Notify(userId);
        return (true, ToDetail(row), null);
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
        scope.ServiceProvider.GetService<LibraryRefreshService>()?.Notify(userId);
        return true;
    }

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

        var (savedCount, savedLimit) = await GetReviewerQuotaAsync(userId);
        if (savedLimit is int gl && savedCount >= gl)
            return new(false, null, null, 0, gl, "GUEST_REVIEWER_LIMIT");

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

            Create a comprehensive, student-friendly, well-structured study reviewer handout covering all essential concepts, clear definitions, step-by-step explanations, rules, comparisons, formulas or syntax (with variable breakdowns and worked examples if applicable), and quick takeaways for this topic. Do NOT include a References or Bibliography section.
            """;

        return await GenerateFromNotesAsync(
            userId,
            "Chat",
            customTitle ?? "",
            cleanSubject,
            topicPrompt,
            lang,
            detailLevel,
            null);
    }

    // -----------------------------------------------------------------------
    // 1) Generate & Save Reviewer from Library Subject Quizzes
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

        var (savedCount, savedLimit) = await GetReviewerQuotaAsync(userId);
        if (savedLimit is int sl && savedCount >= sl)
        {
            return new(false, null, null, 0, 1,
                isPh
                    ? $"Hanggang {sl} saved reviewers lang ang puwede sa Guest account. Mag-sign up nang libre para sa unlimited storage!"
                    : $"Guest accounts can save up to {sl} reviewers. Sign up free for unlimited storage!");
        }

        var (used, limit, isGuest) = await _router.GetDailyAiCallQuotaAsync(userId);
        if (used >= limit)
        {
            var msg = BuildQuotaMessage(isPh, isGuest, limit, needed: 1, remaining: 0);
            return new(false, null, null, used, limit, msg);
        }

        string resolvedSubjectName;
        string resolvedColor = "#0f766e";
        List<string> sourceChunks;

        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var targetSubject = string.IsNullOrWhiteSpace(subjectKey) ? null : subjectKey.Trim();

            var query = db.QuestionSets
                .AsNoTracking()
                .Where(qs => qs.CreatedByUserId == userId);

            if (targetSubject is null)
            {
                query = query.Where(qs => qs.Topic == null || qs.Topic.Subject == null);
                resolvedSubjectName = Strings.Get("library.nosubject", lang);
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

        var chunkResults = new (bool Ok, string Title, string Overview, List<ReviewerSection> Sections, string? Error)[sourceChunks.Count];
        using (var gate = new SemaphoreSlim(Math.Min(3, Math.Max(1, sourceChunks.Count))))
        {
            var tasks = Enumerable.Range(0, sourceChunks.Count).Select(async idx =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var prefix = idx == 0 ? "[reviewer] " : "[reviewer-chunk] ";
                    chunkResults[idx] = await CallReviewerAiAsync(
                        userId, sourceChunks[idx], resolvedSubjectName, isSubjectSource: true,
                        lang, detailLevel, prefix, Array.Empty<string>(), idx, sourceChunks.Count, ct);
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks);
        }

        for (var i = 0; i < chunkResults.Length; i++)
        {
            if (!chunkResults[i].Ok && !ct.IsCancellationRequested)
            {
                var prefix = i == 0 ? "[reviewer] " : "[reviewer-chunk] ";
                chunkResults[i] = await CallReviewerAiAsync(
                    userId, sourceChunks[i], resolvedSubjectName, isSubjectSource: true,
                    lang, detailLevel, prefix, Array.Empty<string>(), i, sourceChunks.Count, ct);
            }
        }

        var allSections = new List<ReviewerSection>();
        var finalTitle = "";
        var finalOverview = "";
        string? firstErr = null;

        for (var i = 0; i < chunkResults.Length; i++)
        {
            var r = chunkResults[i];
            if (!r.Ok)
            {
                firstErr ??= r.Error;
                continue;
            }

            if (string.IsNullOrWhiteSpace(finalTitle) && !string.IsNullOrWhiteSpace(r.Title))
                finalTitle = r.Title;
            if (string.IsNullOrWhiteSpace(finalOverview) && !string.IsNullOrWhiteSpace(r.Overview))
                finalOverview = r.Overview;

            allSections.AddRange(r.Sections);
        }

        allSections = MergeAndCleanSections(allSections);

        if (allSections.Count == 0)
        {
            var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
            return new(false, null, null, curUsed, curLimit,
                firstErr ?? (isPh ? "Walang nabuong sections mula sa quizzes. Pakisubukan ulit." : "Could not organize sections from those quizzes."));
        }

        if (!string.IsNullOrWhiteSpace(customTitle))
            finalTitle = customTitle.Trim();
        finalTitle = CleanReviewerTitle(finalTitle, resolvedSubjectName);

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
                Overview = CleanReviewerProse(finalOverview),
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
    // 2) Generate & Save Zero-Loss Reviewer from PDF or Pasted Notes (+ Vision OCR & Embedded Figures)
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
                    ? "Mukhang garbled o sirang encoding ang teksto ng PDF na ito."
                    : "The extracted PDF text looks garbled or uses unsupported font encoding.");
        }

        if (!hasImages && trimmedRaw.Count(char.IsLetterOrDigit) < PdfTextExtractor.MinReadableChars)
        {
            return new(false, null, null, 0, 1,
                isPh
                    ? "Masyadong maikli o walang mabasang teksto sa notes mo."
                    : "Your notes don't have enough readable study text.");
        }

        if (!string.IsNullOrWhiteSpace(trimmedRaw))
        {
            var safety = ContentSafetyFilter.CheckInput(trimmedRaw, isDocument: true);
            if (safety == SafetyOutcome.SupportiveAdultHelp)
                return new(false, null, null, 0, 1, Strings.Get("chat.safety.support", lang));
            if (safety == SafetyOutcome.Blocked)
                return new(false, null, null, 0, 1,
                    isPh ? "May hindi angkop na salita sa inilagay na notes." : "Please remove inappropriate words or unsafe instructions.");
        }

        var (savedCount, savedLimit) = await GetReviewerQuotaAsync(userId);
        if (savedLimit is int sl && savedCount >= sl)
        {
            return new(false, null, null, 0, 1,
                isPh
                    ? $"Hanggang {sl} saved reviewers lang ang puwede sa Guest account. Mag-sign up nang libre para sa unlimited storage!"
                    : $"Guest accounts can save up to {sl} reviewers. Sign up free for unlimited storage!");
        }

        var (used, limit, isGuest) = await _router.GetDailyAiCallQuotaAsync(userId);
        var estimatedNeeded = _router.EstimateReviewerCalls(trimmedRaw.Length, pdfImages?.Count ?? 0);
        var remaining = Math.Max(0, limit - used);

        if (remaining <= 0)
        {
            var msg = BuildQuotaMessage(isPh, isGuest, limit, estimatedNeeded, 0);
            return new(false, null, null, used, limit, msg);
        }

        var combinedRaw = trimmedRaw;
        var visionItems = new List<PdfImageTranscription>();
        if (hasImages)
        {
            visionItems = await _router.TranscribePdfImagesAsync(userId, pdfImages!, lang, ct);
            if (visionItems.Count > 0)
                combinedRaw = PdfTextExtractor.MergeVisionTranscriptions(trimmedRaw, visionItems);
        }

        // Remove trailing References / Bibliography before chunking (zero References policy)
        combinedRaw = StripTrailingReferencesBlock(combinedRaw);

        var notes = NormalizeNotes(combinedRaw, maxChars + 50000);
        if (notes.Count(char.IsLetterOrDigit) < PdfTextExtractor.MinReadableChars)
        {
            return new(false, null, null, used, limit,
                isPh
                    ? "Walang sapat na teksto o malinaw na larawan na makuha mula sa file."
                    : "Not enough readable study text or clear figures could be extracted from this file.");
        }

        var chunks = SplitIntoChunks(notes, MaxChunksPerReviewer);
        var (curUsedAfterVis, curLimitAfterVis, curIsGuest) = await _router.GetDailyAiCallQuotaAsync(userId);
        var curRem = Math.Max(0, curLimitAfterVis - curUsedAfterVis);

        if (curRem < chunks.Count)
        {
            var msg = BuildQuotaMessage(isPh, curIsGuest, curLimitAfterVis, chunks.Count, curRem);
            return new(false, null, null, curUsedAfterVis, curLimitAfterVis, msg);
        }

        var cleanSubject = string.IsNullOrWhiteSpace(subjectInput)
            ? (isPh ? "Pangkalahatang Aralin" : "General Study")
            : subjectInput.Trim();
        if (cleanSubject.Length > 120) cleanSubject = cleanSubject[..120];

        var chunkResults = new (bool Ok, string Title, string Overview, List<ReviewerSection> Sections, string? Error)[chunks.Count];
        using (var gate = new SemaphoreSlim(1, 1))
        {
            var tasks = Enumerable.Range(0, chunks.Count).Select(async idx =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var prefix = idx == 0 ? "[reviewer] " : "[reviewer-chunk] ";
                    chunkResults[idx] = await CallReviewerAiAsync(
                        userId, chunks[idx], cleanSubject, isSubjectSource: false,
                        lang, detailLevel, prefix, Array.Empty<string>(), idx, chunks.Count, ct);
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks);
        }

        // Recovery retry pass for any chunk that hit a transient error
        for (var i = 0; i < chunkResults.Length; i++)
        {
            if (!chunkResults[i].Ok && !ct.IsCancellationRequested)
            {
                var prefix = i == 0 ? "[reviewer] " : "[reviewer-chunk] ";
                chunkResults[i] = await CallReviewerAiAsync(
                    userId, chunks[i], cleanSubject, isSubjectSource: false,
                    lang, detailLevel, prefix, Array.Empty<string>(), i, chunks.Count, ct);
            }
        }

        var allSections = new List<ReviewerSection>();
        var sectionChunkIndices = new List<int>();
        var finalTitle = "";
        var finalOverview = "";
        string? firstErr = null;

        for (var i = 0; i < chunkResults.Length; i++)
        {
            var r = chunkResults[i];
            if (!r.Ok)
            {
                firstErr ??= r.Error;
                continue;
            }

            if (string.IsNullOrWhiteSpace(finalTitle) && !string.IsNullOrWhiteSpace(r.Title))
                finalTitle = r.Title;
            if (string.IsNullOrWhiteSpace(finalOverview) && !string.IsNullOrWhiteSpace(r.Overview))
                finalOverview = r.Overview;

            foreach (var sec in r.Sections)
            {
                allSections.Add(sec);
                sectionChunkIndices.Add(i);
            }
        }

        if (allSections.Count == 0)
        {
            var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
            return new(false, null, null, curUsed, curLimit,
                firstErr ?? (isPh ? "Walang nabuong sections. Pakisubukan ulit." : "Could not generate reviewer sections. Please try again."));
        }

        // Pure study guide mode: Vision OCR already transcribed all images/diagrams/code/tables into text above.
        // Do not embed raw base64 image files inside reviewer sections.

        // Clean leaked IMG_x / placeholder / citation strings & merge split duplicate headings
        allSections = MergeAndCleanSections(allSections);

        if (!string.IsNullOrWhiteSpace(customTitle))
            finalTitle = customTitle.Trim();
        finalTitle = CleanReviewerTitle(finalTitle, cleanSubject);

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
                SourceType = sourceType.Equals("Pdf", StringComparison.OrdinalIgnoreCase) ? "Pdf" : "Paste",
                Language = isPh ? "ph" : "en",
                DetailLevel = string.Equals(detailLevel, "detailed", StringComparison.OrdinalIgnoreCase) ? "detailed" : "concise",
                Overview = CleanReviewerProse(finalOverview),
                SectionsJson = JsonSerializer.Serialize(allSections),
                CreatedAt = onlineNow,
                UpdatedAt = onlineNow
            };
            db.StudyReviewers.Add(entity);
            await db.SaveChangesAsync(ct);
            scope.ServiceProvider.GetService<LibraryRefreshService>()?.Notify(userId);
            saved = ToDetail(entity);
        }

        var (newUsed, newLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
        return new(true, saved.Id, saved, newUsed, newLimit, null);
    }

    // -----------------------------------------------------------------------
    // 3) Generate & Save Reviewer Directly from TaraOwl AI Chat
    // -----------------------------------------------------------------------
    public async Task<ReviewerGenerateResult> GenerateTopicReviewerFromChatAsync(
        string userId,
        string topic,
        string? preferredSubject,
        string lang,
        string detailLevel,
        CancellationToken ct = default)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);

        var (savedCount, savedLimit) = await GetReviewerQuotaAsync(userId);
        if (savedLimit is int sl && savedCount >= sl)
        {
            return new(false, null, null, 0, 1,
                isPh
                    ? $"Hanggang {sl} saved reviewers lang ang puwede sa Guest account. Mag-sign up nang libre para sa unlimited storage!"
                    : $"Guest accounts can save up to {sl} reviewers. Sign up free for unlimited storage!");
        }

        var (used, limit, isGuest) = await _router.GetDailyAiCallQuotaAsync(userId);
        if (used >= limit)
        {
            var msg = BuildQuotaMessage(isPh, isGuest, limit, needed: 1, remaining: 0);
            return new(false, null, null, used, limit, msg);
        }

        var finalSubject = string.IsNullOrWhiteSpace(preferredSubject)
            ? (isPh ? "Pangkalahatang Aralin" : "General Study")
            : preferredSubject.Trim();
        if (finalSubject.Length > 120) finalSubject = finalSubject[..120];

        var promptText = $"""
            THERE IS NO SOURCE DOCUMENT. Use accurate, well-established knowledge. If a detail is uncertain or changes over time, say so instead of guessing.

            STUDENT REQUESTED STUDY REVIEWER TOPIC:
            {topic}

            Cover definitions, rules, how it works, examples, formulas or code (with variables explained and a worked example if applicable), common confusions, and short exam tips. Order it from basic to advanced. Do not include a references section.
            """;
        var (ok, title, overview, sections, err) = await CallReviewerAiAsync(
            userId, promptText, finalSubject, isSubjectSource: false,
            lang, detailLevel, "[reviewer-chat] ", Array.Empty<string>(), 0, 1, ct);

        if (!ok || sections.Count == 0)
        {
            var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
            return new(false, null, null, curUsed, curLimit,
                err ?? (isPh ? "Hindi nagawa ang reviewer ngayon. Pakisubukan ulit." : "Could not generate reviewer right now. Please try again."));
        }

        sections = MergeAndCleanSections(sections);
        var finalTitle = CleanReviewerTitle(title, topic);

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
                Overview = CleanReviewerProse(overview),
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
    // 4) Append / Merge Additional Content Into an Existing Saved Reviewer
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
            ALREADY COVERED TOPICS:
            {string.Join("\n", existingTopicList.Select((t, idx) => $"{idx + 1}. {t}"))}

            NEW ADDITIONS / EXPANSION REQUEST FROM STUDENT:
            {additionsPrompt}

            Return ONLY new sections that answer the request. Do not rewrite the covered topics and do not add a "Key Points" section. If the request goes beyond the existing reviewer, there is no source document for it: use accurate, well-established knowledge and do not guess.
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
            currentSections.Add(ns);

        currentSections = MergeAndCleanSections(currentSections);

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
                tracked.Overview = CleanReviewerProse(newOverview);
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
    // Student-Friendly, Zero-Loss AI Prompt & Parsing (Detailed & Concise + STEM Math)
    // -----------------------------------------------------------------------
    private async Task<(bool Ok, string Title, string Overview, List<ReviewerSection> Sections, string? Error)> CallReviewerAiAsync(
        string userId,
        string chunkText,
        string subjectLabel,
        bool isSubjectSource,
        string lang,
        string detailLevel,
        string logPrefix,
        IReadOnlyList<string> alreadyCoveredTopics,
        int chunkIndex,
        int totalChunks,
        CancellationToken ct)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var langRule = isPh
            ? "Write in natural, clear Filipino/Taglish, like a helpful classmate explaining. Keep technical, programming, and math terms, names of people/companies/programs, syntax, formulas, constants, keywords, code, numbers, and table values exactly as written in the material."
            : "Write in plain, clear English that is quick to read. Use short sentences. Avoid filler, hype, and robotic phrasing such as \"In this section we will discuss\".";

        var isDetailed = string.Equals(detailLevel, "detailed", StringComparison.OrdinalIgnoreCase);
        var depthRule = isDetailed
            ? """
              STUDY STYLE — DETAILED STUDY GUIDE:
              - Follow the headings and subheadings of the material in their original order. One heading = one section. Never scramble, merge unrelated headings, split one heading into duplicates, or repeat a section.
              - "summary": 2 to 4 sentences that define the main idea and say why it matters, using only what the material supports.
              - "keyPoints": one entry per subtopic, rule, method, operator, example, named item, or statistic group. "term" is the subheading; "detail" is 1 to 4 short sentences, followed by the example, code, list, or table that belongs to it.
              - Put each example immediately after the idea it illustrates. Say what the example does or shows.
              - Explain HOW or WHY when the material gives the reason or when it follows directly from the material.
              - When the material warns about an exception, default behavior, limitation, or common confusion, state it as its own keyPoint.
              - "takeaways": 1 to 3 short exam tips per section. No repetition of the summary.
              """
            : """
              STUDY STYLE — CONCISE KEY POINTS (short sentences, complete coverage):
              - Follow the headings of the material in their original order.
              - Concise means shorter wording, NOT fewer topics. Keep every term, rule, method, operator, formula, name, number, table, and figure.
              - "summary": 1 or 2 sentences.
              - "keyPoints": "detail" is 1 or 2 short sentences, plus the code, formula, or table if there is one. One short example per method or operator.
              - "takeaways": at most 1 per section.
              """;

        var continuityNote = totalChunks > 1
            ? $"You are organizing Segment {chunkIndex + 1} of {totalChunks} of the document. Cover ALL topics in THIS segment without repeating other segments. If the segment starts in the middle of a heading, continue it using the same heading name. Do not add \"(Part 1)\" to the title."
            : "Cover 100% of the topics in the material. Do not add \"(Part 1)\" to the title.";

        var coveredHint = alreadyCoveredTopics.Count > 0
            ? $"Already covered topics (do not repeat them; continue with what follows or add only what is new): {string.Join(", ", alreadyCoveredTopics)}"
            : "";

        var keyPointsRule = (totalChunks == 1 && alreadyCoveredTopics.Count == 0)
            ? """Make the FIRST section {"topic": "Key Points", "summary": "", "keyPoints": [...], "imageRefs": [], "takeaways": []} containing 4 to 6 entries: the most important ideas of the whole material, one sentence each. "term" is a 1 to 4 word label and "detail" is the sentence. Then continue with the normal sections."""
            : "";

        var sourceKindNote = isSubjectSource
            ? "The input is verified quiz items and explanations. Group related items into cohesive study sections. Teach the concepts; do not list the questions one by one."
            : "The input is student study material (notes plus inline [ImageRef: IMG_k | caption | Page N] and [FIGURE_TEXT IMG_k ...] or [FIGURE_VISUAL ...]).";

        var sys = $$"""
            You are TaraOwl, TaraQuiz's friendly expert study-guide architect. Your reviewer must let a student study for an exam without opening the original material.
            {{sourceKindNote}}

            RULES:

            1. COMPLETENESS. Before writing, silently list every heading, term, definition, rule, method, operator, command, formula, example, named person/company/program/study, number, date, statistic, table, and figure in the material. Every item on that list must appear in your output.

            2. EXACT DETAILS. Keep proper names, product names, organization names, study names, years, percentages, and measurements exactly. Never replace a name with a vague phrase such as "a startup", "one study", "researchers", or "a program".

            3. GROUNDING. Use only facts from the material. Do not add outside facts, invented statistics, or invented history. A tiny illustration of your own is allowed only when it makes a hard idea clearer, and it must start with "Illustration:". The only exception to this rule is when the STUDY MATERIAL says there is no source document.

            4. ERRORS IN THE MATERIAL. If the material contains an obvious inconsistency or broken code (for example the text names one value but the code uses another, or a bracket is missing), do not silently copy or silently change it. Show the correct-looking version and add one short line starting with "Note:" saying what the material shows. If you are not sure it is an error, keep it as written.

            5. CHOOSE THE FORMAT FROM THE CONTENT:
               - Definition: bold the term, then one plain sentence.
               - Three or more parallel items that each have a description (methods, operators, types, responsibilities), or any comparison: a Markdown pipe table with at most 3 columns and short cells, plus one sentence on what to remember.
               - A list of examples or statistics: a Markdown bullet list.
               - A process or sequence: a numbered list.
               - A single idea: normal short sentences. Do not force it into a table or bullets.
               Include every table from the material in full. Never write "not included" or "not provided".

            6. CODE, OPERATORS, AND FORMULAS.
               - Put code, commands, queries, operators, field names, and formulas in inline backticks, or in fenced code blocks when longer than one line.
               - Anything containing a dollar sign (for example `$set`, `$ne`, `$gte`) MUST be inside backticks, everywhere: summary, detail, table cells, and takeaways. Never write a bare $ and never use $...$ or $$...$$ math markup.
               - Copy code character for character (except as rule 4 allows).
               - For each formula, state what every variable means and its unit, and show one short worked example.

            7. VISUAL CONTENT & DIAGRAMS (PURE TEXT MODE). Never create a bullet titled "Figure 1", "Figure 2", or "Figure N", and never write "Figure 1 shows..." or "See image reference IMG_k". Instead, put the actual transcribed content from [FIGURE_TEXT ...] or [FIGURE_VISUAL ...] directly inside the concept it belongs to (as a fenced code block for code/JSON/schemas, a Markdown table for tabular data, or a clear bullet/arrow explanation for diagram flows and relationships). Always leave "imageRefs": []. Skip purely decorative images.

            8. EXCLUDE bibliography and "REFERENCES" sections, source URLs under figures, citations, course codes, page numbers, headers, and footers.

            9. STYLE. Paragraphs of at most 3 sentences. No repeated points across sections. No introductions that only announce what comes next.

            10. {{depthRule}}
            11. {{langRule}}
            12. {{continuityNote}}
            {{keyPointsRule}}
            {{coveredHint}}

            FINAL SILENT CHECK: every listed item from rule 1 is present; names and numbers are exact; no bare $ outside backticks; every table row has the same number of columns; the JSON is valid (escape quotes, backslashes, and newlines inside strings).

            OUTPUT STRICT JSON ONLY:
            {
              "title": "Clean concise study guide title",
              "overview": "2 sentences: what this guide covers and why it is worth knowing",
              "sections": [
                {
                  "topic": "Heading from the material (no leading number)",
                  "summary": "The core idea in plain words",
                  "keyPoints": [
                    { "term": "Subtopic / Method / Operator / Formula / Table name", "detail": "Explanation, `inline code`, fenced code block, list, or Markdown table" }
                  ],
                  "imageRefs": [],
                  "takeaways": ["Short exam tip"]
                }
              ]
            }
            """;

        var user = $"SUBJECT: {subjectLabel}\n\nSTUDY MATERIAL:\n{chunkText}";
        var res = await _router.CompleteChatJsonAsync(userId, sys, Array.Empty<ChatTurn>(), user, logPrefix, ct);
        if (!res.Ok)
            return (false, "", "", new(), res.Error ?? "AI provider error.");

        var parsed = TryParseAiJson(res.Json);
        if (parsed is null || parsed.Sections.Count == 0)
        {
            if (parsed is not null && parsed.Sections.Count == 0)
                Console.WriteLine($"[REVIEWER JSON FAIL] Parsed OK but sections.Count == 0 (len={res.Json.Length})");
            return (false, "", "", new(), isPh
                ? "Hindi maayos ang format ng nabuong reviewer. Pakisubukan ulit."
                : "The generated reviewer format was incomplete. Please try again.");
        }

        var cleanTitle = string.IsNullOrWhiteSpace(parsed.Title)
            ? $"{subjectLabel} — Study Reviewer"
            : parsed.Title.Trim();
        var cleanOverview = (parsed.Overview ?? "").Trim();

        var sections = new List<ReviewerSection>();
        foreach (var s in parsed.Sections)
        {
            if (string.IsNullOrWhiteSpace(s.Topic) || IsReferencesTopic(s.Topic))
                continue;

            var kps = (s.KeyPoints ?? new())
                .Where(k => !string.IsNullOrWhiteSpace(k.Term) || !string.IsNullOrWhiteSpace(k.Detail))
                .Select(k => new ReviewerKeyPoint(CleanReviewerProse(k.Term), CleanReviewerProse(k.Detail)))
                .Where(k => !IsGarbagePlaceholder(k.Detail) && !IsCitationBullet(k.Term, k.Detail))
                .ToList();

            var isKeyPtsSec = s.Topic.Trim().Equals("Key Points", StringComparison.OrdinalIgnoreCase);
            var tips = isKeyPtsSec
                ? new List<string>()
                : (s.Takeaways ?? new())
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Select(CleanReviewerProse)
                    .Where(t => !string.IsNullOrWhiteSpace(t) && !IsGarbagePlaceholder(t))
                    .ToList();

            var summary = CleanReviewerProse(s.Summary);
            if (IsGarbagePlaceholder(summary)) summary = "";

            var placeholderFigs = (s.ImageRefs ?? new())
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(r => r.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(r => new ReviewerFigureImage(r, "", "", ""))
                .ToList();

            sections.Add(new ReviewerSection(
                StripLeadingSectionNum(s.Topic.Trim()),
                summary,
                kps,
                tips,
                placeholderFigs.Count > 0 ? placeholderFigs : null));
        }

        if (sections.Count == 0)
            return (false, "", "", new(), isPh
                ? "Walang nabuong topic sections. Pakisubukan ulit."
                : "No study sections could be extracted. Please try again.");

        return (true, cleanTitle, cleanOverview, sections, null);
    }

    private static AiReviewerJson? TryParseAiJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            Console.WriteLine("[REVIEWER JSON FAIL] Empty JSON response.");
            return null;
        }

        string? firstErr = null;
        try
        {
            return JsonSerializer.Deserialize<AiReviewerJson>(json, JsonOpts);
        }
        catch (Exception ex)
        {
            firstErr = ex.Message;
        }

        var start = json.IndexOf('{');
        var end = json.LastIndexOf('}');
        var slice = (start >= 0 && end > start) ? json[start..(end + 1)] : json;

        try
        {
            return JsonSerializer.Deserialize<AiReviewerJson>(slice, JsonOpts);
        }
        catch { }

        try
        {
            var repaired = RepairJsonForDeserialize(slice);
            var res = JsonSerializer.Deserialize<AiReviewerJson>(repaired, JsonOpts);
            if (res is not null)
                Console.WriteLine($"[REVIEWER JSON REPAIR OK] Recovered {res.Sections.Count} sections.");
            return res;
        }
        catch (Exception ex2)
        {
            Console.WriteLine($"[REVIEWER JSON FAIL] len={json.Length} err1={firstErr} | err2={ex2.Message}");
            var head = json[..Math.Min(220, json.Length)].Replace('\r', ' ').Replace('\n', ' ');
            var tail = json[Math.Max(0, json.Length - 220)..].Replace('\r', ' ').Replace('\n', ' ');
            Console.WriteLine($"[REVIEWER JSON HEAD] {head}");
            Console.WriteLine($"[REVIEWER JSON TAIL] {tail}");
            return null;
        }
    }

    internal static string RepairJsonForDeserialize(string s)
    {
        var sb = new StringBuilder(s.Length + 64);
        var inString = false;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (inString)
            {
                if (ch == '\\' && i + 1 < s.Length)
                {
                    var next = s[i + 1];
                    if (next is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't')
                    {
                        sb.Append('\\').Append(next);
                        i++;
                    }
                    else if (next == 'u' && i + 5 < s.Length && IsHex4(s, i + 2))
                    {
                        sb.Append(s, i, 6);
                        i += 5;
                    }
                    else
                    {
                        sb.Append("\\\\").Append(next);
                        i++;
                    }
                }
                else if (ch == '"')
                {
                    sb.Append(ch);
                    inString = false;
                }
                else if (ch == '\n') sb.Append("\\n");
                else if (ch == '\r') sb.Append("\\r");
                else if (ch == '\t') sb.Append("\\t");
                else if (ch >= ' ') sb.Append(ch);
            }
            else
            {
                sb.Append(ch);
                if (ch == '"') inString = true;
            }
        }
        return sb.ToString();
    }

    private static bool IsHex4(string s, int start)
    {
        for (var k = 0; k < 4; k++)
        {
            var c = s[start + k];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    // -----------------------------------------------------------------------
    // Figure Attachment (100% Deduplicated + Numeric Figure Order)
    // -----------------------------------------------------------------------
    private static List<PdfEmbeddedImage> FilterEmbeddableDiagramImages(
        IReadOnlyList<PdfEmbeddedImage> pdfImages,
        IReadOnlyList<PdfImageTranscription> visionItems)
    {
        var byRef = visionItems
            .GroupBy(v => v.RefId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var kept = new List<PdfEmbeddedImage>();
        foreach (var img in pdfImages)
        {
            if (byRef.TryGetValue(img.RefId, out var vis))
            {
                var kind = (vis.Kind ?? "").Trim().ToLowerInvariant();
                var keep = kind is "diagram" or "photo" or "illustration" or "figure" or "image" or "chart" or "graph" or "flowchart"
                    || (img.MimeType == "image/jpeg" && kind is not ("code" or "table" or "text"));
                Console.WriteLine($"[FIG] {img.RefId} mime={img.MimeType} kind={kind} keep={keep} cap={img.Caption}");
                if (keep)
                    kept.Add(img);
                continue;
            }

            // Fallback when Vision didn't classify this ref: only keep explicit "Figure N" / "Fig. N" diagrams
            var cap = img.Caption ?? "";
            if (Regex.IsMatch(cap, @"\b(?:Figure|Fig\.?)\s*\d+\b", RegexOptions.IgnoreCase) &&
                !Regex.IsMatch(cap, @"\bTable\s*\d+\b", RegexOptions.IgnoreCase))
            {
                kept.Add(img);
            }
        }
        return kept;
    }

    private static List<ReviewerSection> AttachFiguresToSections(
        List<ReviewerSection> sections,
        List<int> sectionChunkIndices,
        List<string> chunks,
        IReadOnlyList<PdfEmbeddedImage> pdfImages)
    {
        if (sections.Count == 0 || pdfImages.Count == 0)
            return sections;

        var byRef = pdfImages.ToDictionary(i => i.RefId, StringComparer.OrdinalIgnoreCase);

        var refsPerChunk = chunks.Select(ch =>
            Regex.Matches(ch, @"\bIMG_(\d+)\b", RegexOptions.IgnoreCase)
                .Select(m => $"IMG_{m.Groups[1].Value}")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList())
            .ToList();

        var byFigNum = new Dictionary<int, PdfEmbeddedImage>();
        foreach (var img in pdfImages)
        {
            if (string.IsNullOrWhiteSpace(img.Caption)) continue;
            var fm = Regex.Match(img.Caption, @"(?:Figure|Fig\.?)\s*(\d+)", RegexOptions.IgnoreCase);
            if (fm.Success && int.TryParse(fm.Groups[1].Value, out var fnum) && !byFigNum.ContainsKey(fnum))
                byFigNum[fnum] = img;
        }

        var usedGlobalRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var attached = new List<ReviewerFigureImage>[sections.Count];
        for (var i = 0; i < sections.Count; i++) attached[i] = new List<ReviewerFigureImage>();

        for (var sIdx = 0; sIdx < sections.Count; sIdx++)
        {
            var sec = sections[sIdx];
            var chunkIdx = sIdx < sectionChunkIndices.Count ? sectionChunkIndices[sIdx] : 0;
            var chunkRefs = chunkIdx >= 0 && chunkIdx < refsPerChunk.Count ? refsPerChunk[chunkIdx] : new List<string>();

            var secText = $"{sec.Topic}\n{sec.Summary}\n{string.Join("\n", sec.KeyPoints.Select(k => $"{k.Term} {k.Detail}"))}";

            foreach (Match fm in Regex.Matches(secText, @"(?:Figure|Figures|Fig\.?)\s*(\d+)(?:\s*(?:and|&|-|to)\s*(\d+))?", RegexOptions.IgnoreCase))
            {
                if (int.TryParse(fm.Groups[1].Value, out var f1) && byFigNum.TryGetValue(f1, out var img1))
                {
                    if (usedGlobalRefs.Add(img1.RefId))
                        attached[sIdx].Add(ToReviewerFigure(img1));
                }
                if (fm.Groups[2].Success && int.TryParse(fm.Groups[2].Value, out var f2) && byFigNum.TryGetValue(f2, out var img2))
                {
                    if (usedGlobalRefs.Add(img2.RefId))
                        attached[sIdx].Add(ToReviewerFigure(img2));
                }
            }

            if (sec.Figures is { Count: > 0 })
            {
                foreach (var ph in sec.Figures)
                {
                    if (!byRef.TryGetValue(ph.RefId, out var img)) continue;
                    if (chunkRefs.Count > 0 && !chunkRefs.Contains(img.RefId, StringComparer.OrdinalIgnoreCase)) continue;
                    if (usedGlobalRefs.Add(img.RefId))
                        attached[sIdx].Add(ToReviewerFigure(img));
                }
            }
        }

        foreach (var img in pdfImages)
        {
            if (usedGlobalRefs.Contains(img.RefId)) continue;

            var ownerChunkIdx = refsPerChunk.FindIndex(list => list.Contains(img.RefId, StringComparer.OrdinalIgnoreCase));
            var candidateIndices = Enumerable.Range(0, sections.Count)
                .Where(si => ownerChunkIdx < 0 || (si < sectionChunkIndices.Count && sectionChunkIndices[si] == ownerChunkIdx))
                .ToList();

            if (candidateIndices.Count == 0)
                candidateIndices = Enumerable.Range(0, sections.Count).ToList();

            var imgWords = ExtractMatchTokens(img.Caption ?? "");
            var bestIdx = candidateIndices[^1];
            var bestScore = -1;

            foreach (var si in candidateIndices)
            {
                var sec = sections[si];
                var secText = $"{sec.Topic} {sec.Summary} {string.Join(" ", sec.KeyPoints.Select(k => $"{k.Term} {k.Detail}"))}".ToLowerInvariant();
                var score = imgWords.Count(w => secText.Contains(w, StringComparison.Ordinal));
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = si;
                }
            }

            if (usedGlobalRefs.Add(img.RefId))
                attached[bestIdx].Add(ToReviewerFigure(img));
        }

        var result = new List<ReviewerSection>(sections.Count);
        for (var i = 0; i < sections.Count; i++)
        {
            var figs = attached[i]
                .OrderBy(f => ExtractFigureSortNumber(f.Caption, f.RefId))
                .ThenBy(f => ExtractRefNum(f.RefId))
                .ToList();

            result.Add(sections[i] with { Figures = figs.Count > 0 ? figs : null });
        }

        return result;
    }

    private static ReviewerFigureImage ToReviewerFigure(PdfEmbeddedImage img) => new(
        img.RefId,
        img.Caption ?? $"Figure ({img.RefId})",
        img.MimeType,
        Convert.ToBase64String(img.Bytes));

    private static int ExtractFigureSortNumber(string? caption, string refId)
    {
        if (!string.IsNullOrWhiteSpace(caption))
        {
            var m = Regex.Match(caption, @"(?:Figure|Fig\.?|Table|Diagram)\s*(\d+)", RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var n)) return n;
        }
        return ExtractRefNum(refId) + 1000;
    }

    private static int ExtractRefNum(string refId)
    {
        var m = Regex.Match(refId ?? "", @"\d+");
        return m.Success && int.TryParse(m.Value, out var n) ? n : 9999;
    }

    private static List<string> ExtractMatchTokens(string s) =>
        Regex.Matches(s.ToLowerInvariant(), @"[a-z]{4,}")
            .Select(m => m.Value)
            .Where(w => w is not ("figure" or "diagram" or "page" or "example" or "sample" or "program" or "code" or "using"))
            .Distinct()
            .ToList();

    // -----------------------------------------------------------------------
    // Cleaning, Deduplication & Same-Topic Merging
    // -----------------------------------------------------------------------
    private static List<ReviewerSection> MergeAndCleanSections(List<ReviewerSection> rawSections)
    {
        var cleaned = new List<ReviewerSection>();

        foreach (var sec in rawSections)
        {
            if (string.IsNullOrWhiteSpace(sec.Topic) || IsReferencesTopic(sec.Topic))
                continue;

            var cleanKps = (sec.KeyPoints ?? new())
                .Where(k => !IsGarbagePlaceholder(k.Detail) && !IsCitationBullet(k.Term, k.Detail))
                .ToList();

            var realFigs = sec.Figures?
                .Where(f => !string.IsNullOrWhiteSpace(f.Base64Data))
                .ToList();

            var cur = sec with
            {
                KeyPoints = cleanKps,
                Figures = realFigs is { Count: > 0 } ? realFigs : null
            };
            var normKey = NormalizeTopicKey(cur.Topic);

            var existingIdx = cleaned.FindIndex(x => NormalizeTopicKey(x.Topic) == normKey);
            if (existingIdx < 0)
            {
                cleaned.Add(cur);
                continue;
            }

            var prev = cleaned[existingIdx];

            var mergedSummary = string.IsNullOrWhiteSpace(prev.Summary)
                ? cur.Summary
                : (string.IsNullOrWhiteSpace(cur.Summary) || prev.Summary.Contains(cur.Summary, StringComparison.OrdinalIgnoreCase)
                    ? prev.Summary
                    : $"{prev.Summary}\n{cur.Summary}");

            var mergedKps = new List<ReviewerKeyPoint>(prev.KeyPoints);
            foreach (var kp in cur.KeyPoints)
            {
                if (!mergedKps.Any(m =>
                        m.Term.Equals(kp.Term, StringComparison.OrdinalIgnoreCase) &&
                        m.Detail.Equals(kp.Detail, StringComparison.OrdinalIgnoreCase)))
                {
                    mergedKps.Add(kp);
                }
            }

            var mergedTips = new List<string>(prev.Takeaways);
            foreach (var tip in cur.Takeaways)
            {
                if (!mergedTips.Any(t => t.Equals(tip, StringComparison.OrdinalIgnoreCase)))
                    mergedTips.Add(tip);
            }

            var mergedFigs = new List<ReviewerFigureImage>(prev.Figures ?? Enumerable.Empty<ReviewerFigureImage>());
            if (cur.Figures is not null)
            {
                foreach (var f in cur.Figures)
                {
                    if (!mergedFigs.Any(mf => mf.RefId.Equals(f.RefId, StringComparison.OrdinalIgnoreCase)))
                        mergedFigs.Add(f);
                }
            }
            mergedFigs = mergedFigs
                .OrderBy(f => ExtractFigureSortNumber(f.Caption, f.RefId))
                .ThenBy(f => ExtractRefNum(f.RefId))
                .ToList();

            cleaned[existingIdx] = prev with
            {
                Summary = mergedSummary,
                KeyPoints = mergedKps,
                Takeaways = mergedTips,
                Figures = mergedFigs.Count > 0 ? mergedFigs : null
            };
        }

        return cleaned;
    }

    private static string CleanReviewerProse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var s = text.Trim();

        s = Regex.Replace(s, @"(?:See\s+)?(?:image\s+reference\s*)?\bIMG_\d+\b\.?", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\[/?(?:ImageRef|FIGURE_TEXT|FIGURE_VISUAL|FIGURE)[^\]]*\]", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s*\*?(?:Table\s+content\s+not\s+provided\s+in\s+source|not\s+included\s+in\s+the\s+provided\s+excerpt)\*?\.", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"[ \t]{2,}", " ");
        s = Regex.Replace(s, @":\s*$", "");
        return s.Trim();
    }

    private static bool IsGarbagePlaceholder(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var lower = text.ToLowerInvariant();
        return lower.Contains("not provided in source", StringComparison.Ordinal) ||
               lower.Contains("not included in the provided excerpt", StringComparison.Ordinal) ||
               lower.Contains("see image reference", StringComparison.Ordinal);
    }

    private static bool IsCitationBullet(string? term, string? detail)
    {
        var t = (term ?? "").Trim().ToLowerInvariant();
        var d = (detail ?? "").Trim();
        if (t is "citation" or "citations" or "source citation" or "bibliography")
            return true;
        if (t is "reference" or "references")
        {
            return string.IsNullOrWhiteSpace(d)
                || Regex.IsMatch(d, @"(?i)(?:retrieved\s+(?:on|from)|\(n\.d\.\)|https?://|doi:|isbn|\[web\s+article\]|\(\d{4}\)\.)");
        }
        return string.IsNullOrWhiteSpace(t) && Regex.IsMatch(d, @"^\([A-Z][A-Za-z-]+,\s*\d{4}\)$");
    }

    private static bool IsReferencesTopic(string topic)
    {
        var t = StripLeadingSectionNum(topic).Trim().ToLowerInvariant();
        return t is "reference list" or "course references"
            or "bibliography" or "works cited" or "mga sanggunian"
            or "further reading" or "cited works" or "reference materials"
            || t.StartsWith("bibliography ", StringComparison.Ordinal);
    }

    private static string StripLeadingSectionNum(string topic) =>
        Regex.Replace(topic, @"^\s*(?:\d+|[A-Za-z])[\.\)]\s+", "").Trim();

    private static string NormalizeTopicKey(string topic) =>
        Regex.Replace(StripLeadingSectionNum(topic).ToLowerInvariant(), @"[^a-z0-9]+", "");

    private static string CleanReviewerTitle(string? rawTitle, string fallbackSubject)
    {
        var title = string.IsNullOrWhiteSpace(rawTitle) ? $"{fallbackSubject} — Study Reviewer" : rawTitle.Trim();
        title = Regex.Replace(title, @"\s*[\(\[]?\bPart\s*1\b[\)\]]?\s*$", "", RegexOptions.IgnoreCase).Trim();
        if (title.Length > 180) title = title[..180].TrimEnd();
        return string.IsNullOrWhiteSpace(title) ? $"{fallbackSubject} — Study Reviewer" : title;
    }

    internal static string StripTrailingReferencesBlock(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var matches = Regex.Matches(
            text,
            @"(?im)^\s*(?:REFERENCES?|REFERENCE\s+LIST|BIBLIOGRAPHY|WORKS\s+CITED|FURTHER\s+READING|MGA\s+SANGGUNIAN)\s*:?\s*$");
        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var m = matches[i];
            if (m.Index < text.Length * 0.45) continue;
            var after = text[(m.Index + m.Length)..];
            var looksLikeBib = Regex.IsMatch(after, @"(?i)(?:retrieved\s+(?:on|from)|\(n\.d\.\)|https?://|doi:|isbn|\[web\s+article\]|\(\d{4}\))");
            if (looksLikeBib)
            {
                var before = text[..m.Index].Trim();
                var keptFigures = Regex.Matches(
                        after,
                        @"(?is)(?:\[ImageRef:[^\]]*\]\s*)?\[FIGURE_TEXT[^\]]*\].*?\[/FIGURE\]")
                    .Select(fm => fm.Value.Trim())
                    .ToList();
                return keptFigures.Count > 0
                    ? before + "\n\n" + string.Join("\n\n", keptFigures)
                    : before;
            }
        }
        return text;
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

    private static string NormalizeNotes(string raw, int maxLen = 150000)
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

            var endLimit = Math.Min(text.Length - 1, pos + MaxCharsPerCall);
            var window = Math.Min(MaxCharsPerCall / 2, endLimit - pos);

            var splitAt = text.LastIndexOf("\n[Page ", endLimit, window, StringComparison.Ordinal);
            if (splitAt <= pos)
                splitAt = text.LastIndexOf('\n', endLimit, window);
            if (splitAt <= pos)
                splitAt = text.LastIndexOf(". ", endLimit, window, StringComparison.Ordinal);
            if (splitAt <= pos)
                splitAt = endLimit;

            var openFig = text.LastIndexOf("[FIGURE_", splitAt, Math.Min(splitAt - pos, 2000), StringComparison.Ordinal);
            var closeFig = openFig >= 0
                ? text.IndexOf("[/FIGURE]", openFig, Math.Min(text.Length - openFig, 2500), StringComparison.Ordinal)
                : -1;
            if (openFig >= pos && closeFig > splitAt)
                splitAt = closeFig + "[/FIGURE]".Length;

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
        r.Overview ?? "",
        ParseSections(r.SectionsJson),
        r.CreatedAt,
        r.UpdatedAt);

    private static List<ReviewerSection> ParseSections(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            var list = JsonSerializer.Deserialize<List<ReviewerSection>>(json, JsonOpts) ?? new();
            return list
                .Where(s => !string.IsNullOrWhiteSpace(s.Topic) && !IsReferencesTopic(s.Topic))
                .Select(s =>
                {
                    var kps = (s.KeyPoints ?? new())
                        .Where(k => !IsGarbagePlaceholder(k.Detail) && !IsCitationBullet(k.Term, k.Detail))
                        .ToList();
                    return s with { Topic = StripLeadingSectionNum(s.Topic), KeyPoints = kps };
                })
                .ToList();
        }
        catch
        {
            return new();
        }
    }
    // -----------------------------------------------------------------------
    // 1:1 TaraQuiz Preview Card PDF 1.4 Generator + Bordered Tables + Real Figures
    // -----------------------------------------------------------------------
    private sealed record PdfSpan(string Text, string Font, double Size, double R, double G, double B, bool IsCode);
    private sealed record PdfBlockOp(string Stream, double Height);

    private sealed class PdfImageAsset
    {
        public required string Name { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required bool IsJpeg { get; init; }
        public required byte[] Data { get; init; }
    }

    private static byte[] BuildPdf(CachedReviewerDoc doc)
    {
        const double pageW = 595.0;
        const double pageH = 842.0;
        const double marginX = 36.0;
        const double cardW = pageW - marginX * 2;
        const double topStart = 806.0;
        const double contStart = 800.0;
        const double bottomLimit = 44.0;

        var imageAssets = new List<PdfImageAsset>();
        var assetByKey = new Dictionary<string, PdfImageAsset>(StringComparer.Ordinal);

        PdfImageAsset? RegisterFigureAsset(ReviewerFigureImage fig)
        {
            if (string.IsNullOrWhiteSpace(fig.Base64Data)) return null;
            var cacheKey = $"{fig.RefId}:{fig.Base64Data.Length}:{fig.Base64Data[..Math.Min(16, fig.Base64Data.Length)]}";
            if (assetByKey.TryGetValue(cacheKey, out var cached)) return cached;

            try
            {
                var raw = Convert.FromBase64String(fig.Base64Data);
                var parsed = TryParseImageForPdf(raw, $"Im{imageAssets.Count + 1}");
                if (parsed is null) return null;
                imageAssets.Add(parsed);
                assetByKey[cacheKey] = parsed;
                return parsed;
            }
            catch
            {
                return null;
            }
        }

        var pages = new List<StringBuilder>();
        var pageImageNames = new List<HashSet<string>>();
        var cur = new StringBuilder();
        var curPageImgs = new HashSet<string>(StringComparer.Ordinal);
        double y = topStart;

        void StartNewPage(bool isFirstPage)
        {
            if (cur.Length > 0)
            {
                pages.Add(cur);
                pageImageNames.Add(curPageImgs);
            }
            cur = new StringBuilder();
            curPageImgs = new HashSet<string>(StringComparer.Ordinal);
            cur.Append("0.973 0.980 0.988 rg 0 0 595 842 re f\n");

            if (!isFirstPage)
            {
                var runTitle = TruncateForWidth(ToPdfSafeText($"TaraQuiz Study Reviewer · {doc.Title}"), "F2", 8.5, cardW);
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
        var subText = ToPdfSafeText($"{doc.SubjectName} · {doc.Sections.Count} topics · {depthLabel}");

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
            var ovLines = WrapPlain(ToPdfSafeText(doc.Overview), "F1", 10.0, cardW - 24);
            var ovH = 10.0 + ovLines.Count * 14.5 + 10.0;
            EnsureSpace(ovH + 8);
            var oy = y - 12.0;
            foreach (var ol in ovLines)
            {
                cur.Append($"0.200 0.255 0.300 rg BT /F1 10 Tf {FNum(marginX + 8)} {FNum(oy)} Td ({PdfEscape(ol)}) Tj ET\n");
                oy -= 14.5;
            }
            var ruleY = oy + 4.0;
            cur.Append($"0.84 0.89 0.88 RG 0.6 w {FNum(marginX)} {FNum(ruleY)} m {FNum(marginX + cardW)} {FNum(ruleY)} l S\n");
            y = ruleY - 12.0;
        }

        var pdfLetterIdx = 0;
        for (var secIdx = 0; secIdx < doc.Sections.Count; secIdx++)
        {
            var sec = doc.Sections[secIdx];
            var isKeyPts = secIdx == 0 && sec.Topic.Trim().Equals("Key Points", StringComparison.OrdinalIgnoreCase);
            var headingLabel = isKeyPts
                ? sec.Topic
                : $"{(pdfLetterIdx < 26 ? $"{(char)('A' + pdfLetterIdx)}. " : $"{pdfLetterIdx + 1}. ")}{sec.Topic}";
            if (!isKeyPts) pdfLetterIdx++;
            var headingLines = WrapPlain(ToPdfSafeText(headingLabel), "F2", 12.4, cardW - 16);

            var innerBlocks = new List<(PdfBlockOp Op, string? ImageName)>();

            if (!string.IsNullOrWhiteSpace(sec.Summary))
            {
                foreach (var op in BuildProseOrTableBlocks(sec.Summary, 52, cardW - 32, 9.6, 0.200, 0.255, 0.333))
                    innerBlocks.Add((op, null));
            }

            foreach (var kp in sec.KeyPoints)
            {
                var termPrefix = string.IsNullOrWhiteSpace(kp.Term)
                    ? ""
                    : $"{kp.Term.Trim()}{(string.IsNullOrWhiteSpace(kp.Detail) ? "" : ": ")}";
                innerBlocks.Add((BuildKeyPointBlock(termPrefix, kp.Detail ?? "", 56, 66, cardW - 46), null));
            }

            if (sec.Figures is { Count: > 0 })
            {
                foreach (var fig in sec.Figures)
                {
                    var asset = RegisterFigureAsset(fig);
                    if (asset is null) continue;
                    var op = BuildFigureImageBlock(asset, fig.Caption, 52, cardW - 32);
                    innerBlocks.Add((op, asset.Name));
                }
            }

            if (sec.Takeaways.Count > 0)
                innerBlocks.Add((BuildTakeawaysBlock(sec.Takeaways, 52, cardW - 32), null));

            var blockIndex = 0;
            var isCont = false;
            while (blockIndex < innerBlocks.Count || (!isCont && innerBlocks.Count == 0))
            {
                var headerBlockLines = isCont
                    ? WrapPlain(ToPdfSafeText($"{headingLabel} (continued)"), "F2", 9.6, cardW - 16)
                    : headingLines;
                var headerFontSize = isCont ? 9.6 : 12.4;
                var headerLineStep = isCont ? 13.0 : 16.5;
                var headerHeight = 14.0 + headerBlockLines.Count * headerLineStep + (isCont ? 4.0 : 6.0);

                var firstBlockH = blockIndex < innerBlocks.Count ? innerBlocks[blockIndex].Op.Height : 0;
                if (y - (headerHeight + firstBlockH + 8.0) < bottomLimit && y < contStart - 20)
                    StartNewPage(isFirstPage: false);

                var availInner = (y - bottomLimit) - headerHeight - 8.0;
                var chunkBlocks = new List<(PdfBlockOp Op, string? ImageName)>();
                double bodyH = 0;

                while (blockIndex < innerBlocks.Count)
                {
                    var b = innerBlocks[blockIndex];
                    if (chunkBlocks.Count > 0 && bodyH + b.Op.Height > availInner)
                        break;
                    chunkBlocks.Add(b);
                    bodyH += b.Op.Height;
                    blockIndex++;
                }

                var totalCardH = headerHeight + bodyH + 10.0;
                var cBottom = y - totalCardH;

                var cy = y - 18.0;
                foreach (var hl in headerBlockLines)
                {
                    cur.Append($"0.059 0.463 0.431 rg BT /F2 {FNum(headerFontSize)} Tf 52 {FNum(cy)} Td ({PdfEscape(hl)}) Tj ET\n");
                    cy -= headerLineStep;
                }

                cy -= isCont ? 2.0 : 4.0;
                foreach (var (blk, imgName) in chunkBlocks)
                {
                    cur.Append(TranslateBlock(blk.Stream, cy));
                    if (!string.IsNullOrEmpty(imgName))
                        curPageImgs.Add(imgName);
                    cy -= blk.Height;
                }

                if (blockIndex >= innerBlocks.Count && secIdx < doc.Sections.Count - 1)
                    cur.Append($"0.86 0.90 0.89 RG 0.5 w {FNum(marginX)} {FNum(cBottom + 2)} m {FNum(marginX + cardW)} {FNum(cBottom + 2)} l S\n");

                y = cBottom - 8.0;
                isCont = true;
                if (blockIndex < innerBlocks.Count)
                    StartNewPage(isFirstPage: false);
                else
                    break;
            }
        }

        if (cur.Length > 0)
        {
            pages.Add(cur);
            pageImageNames.Add(curPageImgs);
        }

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

        int AddObj(string body, byte[]? binaryStream = null, string? streamDictSuffix = null)
        {
            offsets.Add(ms.Position);
            var id = offsets.Count - 1;
            if (binaryStream is not null)
            {
                WriteRaw($"{id} 0 obj\n<< {body} /Length {binaryStream.Length} >>\nstream\n");
                ms.Write(binaryStream, 0, binaryStream.Length);
                WriteRaw("\nendstream\nendobj\n");
            }
            else
            {
                WriteRaw($"{id} 0 obj\n{body}\nendobj\n");
            }
            return id;
        }

        const int catalogId = 1;
        const int pagesId = 2;
        const int fontRegId = 3;
        const int fontBoldId = 4;
        const int fontMonoId = 5;
        const int fontMonoBoldId = 6;
        for (var k = 0; k < 6; k++) offsets.Add(0);

        var imgObjIds = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var asset in imageAssets)
        {
            var filter = asset.IsJpeg ? "/DCTDecode" : "/FlateDecode";
            var dict = $"/Type /XObject /Subtype /Image /Width {asset.Width} /Height {asset.Height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter {filter}";
            imgObjIds[asset.Name] = AddObj(dict, asset.Data);
        }

        var pageIds = new List<int>();
        for (var pIdx = 0; pIdx < pages.Count; pIdx++)
        {
            var streamBytes = Encoding.Latin1.GetBytes(pages[pIdx].ToString());
            var contentId = AddObj("", streamBytes);

            var xObjEntries = pageImageNames[pIdx]
                .Where(name => imgObjIds.ContainsKey(name))
                .Select(name => $"/{name} {imgObjIds[name]} 0 R")
                .ToList();

            var xObjDict = xObjEntries.Count > 0 ? $"/XObject << {string.Join(" ", xObjEntries)} >> " : "";

            var pageId = AddObj(
                $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 {FNum(pageW)} {FNum(pageH)}] " +
                $"/Resources << /Font << /F1 {fontRegId} 0 R /F2 {fontBoldId} 0 R /F3 {fontMonoId} 0 R /F4 {fontMonoBoldId} 0 R >> {xObjDict}>> " +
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

    private static List<PdfBlockOp> BuildProseOrTableBlocks(
        string text, double x, double w, double fontSize, double r, double g, double b)
    {
        var list = new List<PdfBlockOp>();
        foreach (var seg in SplitFencedCodeAndTables(text))
        {
            if (seg.Kind == "code")
                list.Add(BuildCodeBoxBlock(seg.Text, x, w));
            else if (seg.Kind == "table")
                list.Add(BuildMarkdownTableBlock(seg.TableRows!, x, w));
            else if (!string.IsNullOrWhiteSpace(seg.Text))
                list.Add(BuildRichBlock(seg.Text, x, w, fontSize, r, g, b, null, bottomGap: 6.0));
        }
        return list;
    }

    private static PdfBlockOp BuildKeyPointBlock(string boldTerm, string detail, double bulletX, double textX, double maxW)
    {
        var sb = new StringBuilder();
        double dy = 0;
        var segments = SplitFencedCodeAndTables(detail);
        var wroteBullet = false;

        foreach (var seg in segments)
        {
            if (seg.Kind is "code" or "table")
            {
                if (!wroteBullet && !string.IsNullOrWhiteSpace(boldTerm))
                {
                    var termBlk = BuildRichBlock("", bulletX, maxW + (textX - bulletX), 9.5, 0.063, 0.165, 0.165, boldTerm, bulletChar: "-", bulletX: bulletX, textX: textX, bottomGap: 4.0);
                    sb.Append(TranslateRelative(termBlk.Stream, dy));
                    dy -= termBlk.Height;
                    wroteBullet = true;
                }

                var subBlk = seg.Kind == "code"
                    ? BuildCodeBoxBlock(seg.Text, textX, maxW)
                    : BuildMarkdownTableBlock(seg.TableRows!, textX, maxW);

                sb.Append(TranslateRelative(subBlk.Stream, dy));
                dy -= subBlk.Height;
            }
            else if (!string.IsNullOrWhiteSpace(seg.Text) || (!wroteBullet && !string.IsNullOrWhiteSpace(boldTerm)))
            {
                var useTerm = !wroteBullet ? boldTerm : null;
                var blk = BuildRichBlock(
                    seg.Text, textX, maxW, 9.5, 0.118, 0.161, 0.231,
                    useTerm, bulletChar: !wroteBullet ? "-" : null,
                    bulletX: bulletX, textX: textX, bottomGap: 5.0);
                sb.Append(TranslateRelative(blk.Stream, dy));
                dy -= blk.Height;
                wroteBullet = true;
            }
        }

        if (!wroteBullet)
            return BuildRichBlock("", textX, maxW, 9.5, 0.118, 0.161, 0.231, boldTerm, "-", bulletX, textX, 5.0);

        return new PdfBlockOp(sb.ToString(), Math.Abs(dy));
    }

    private static PdfBlockOp BuildCodeBoxBlock(string code, double x, double maxW)
    {
        var codeLines = WrapCodeLines(ToPdfSafeText(code), 8.2, maxW - 20);
        var boxH = Math.Max(26.0, codeLines.Count * 11.2 + 12.0);
        var boxBottom = 8.0 - boxH;
        var sb = new StringBuilder();
        sb.Append(DrawRoundedRectPlaceholder(x, boxBottom, maxW, boxH, 7.0, "0.945 0.961 0.976", "0.796 0.835 0.882", 0.75));
        var cy = boxBottom + boxH - 13.0;
        foreach (var cl in codeLines)
        {
            sb.Append($"0.059 0.090 0.165 rg BT /F3 8.2 Tf {FNum(x + 9)} {{Y+{FNum(cy)}}} Td ({PdfEscape(cl)}) Tj ET\n");
            cy -= 11.2;
        }
        return new PdfBlockOp(sb.ToString(), boxH + 6.0);
    }

    private static PdfBlockOp BuildMarkdownTableBlock(List<string[]> rows, double x, double maxW)
    {
        if (rows.Count == 0) return new PdfBlockOp("", 0);
        var cols = Math.Max(1, rows.Max(r => r.Length));
        var colW = maxW / cols;
        var cellPad = 7.0;
        var textMaxW = Math.Max(30.0, colW - cellPad * 2);

        var rowLayouts = new List<(bool IsHeader, double Height, List<List<string>> CellLines)>();
        foreach (var (rIdx, row) in rows.Select((r, i) => (i, r)))
        {
            var isHeader = rIdx == 0;
            var font = isHeader ? "F2" : "F1";
            var size = isHeader ? 8.6 : 8.4;
            var cellLines = new List<List<string>>(cols);
            var maxLines = 1;

            for (var c = 0; c < cols; c++)
            {
                var cellRaw = c < row.Length ? row[c] : "";
                var cleanCell = ToPdfSafeText(cellRaw.Replace("`", "").Replace("**", ""));
                var wrapped = WrapPlain(cleanCell, font, size, textMaxW);
                cellLines.Add(wrapped);
                if (wrapped.Count > maxLines) maxLines = wrapped.Count;
            }

            var rowH = Math.Max(20.0, maxLines * 11.4 + 10.0);
            rowLayouts.Add((isHeader, rowH, cellLines));
        }

        var sb = new StringBuilder();
        double dy = 8.0;

        for (var rIdx = 0; rIdx < rowLayouts.Count; rIdx++)
        {
            var (isHeader, rowH, cellLines) = rowLayouts[rIdx];
            var rowBottom = dy - rowH;
            var fill = isHeader ? "0.941 0.992 0.980" : (rIdx % 2 == 0 ? "0.973 0.980 0.988" : "1 1 1");

            for (var c = 0; c < cols; c++)
            {
                var cx = x + c * colW;
                sb.Append($"{fill} rg 0.796 0.835 0.882 RG 0.65 w {FNum(cx)} {{Y+{FNum(rowBottom)}}} {FNum(colW)} {FNum(rowH)} re B\n");
                var font = isHeader ? "F2" : "F1";
                var size = isHeader ? 8.6 : 8.4;
                var color = isHeader ? "0.059 0.463 0.431" : "0.118 0.161 0.231";
                var ty = dy - 13.0;
                foreach (var line in cellLines[c])
                {
                    sb.Append($"{color} rg BT /{font} {FNum(size)} Tf {FNum(cx + cellPad)} {{Y+{FNum(ty)}}} Td ({PdfEscape(line)}) Tj ET\n");
                    ty -= 11.4;
                }
            }

            dy -= rowH;
        }

        return new PdfBlockOp(sb.ToString(), Math.Abs(dy - 8.0) + 6.0);
    }

    private static PdfBlockOp BuildFigureImageBlock(PdfImageAsset asset, string? caption, double x, double maxW)
    {
        var maxDrawW = Math.Min(maxW - 16.0, 410.0);
        var maxDrawH = 235.0;
        var scale = Math.Min(maxDrawW / Math.Max(1, asset.Width), maxDrawH / Math.Max(1, asset.Height));
        if (scale > 1.0) scale = 1.0;

        var drawW = Math.Round(asset.Width * scale, 2);
        var drawH = Math.Round(asset.Height * scale, 2);
        var imgX = x + (maxW - drawW) / 2.0;

        var capSafe = ToPdfSafeText(caption ?? "");
        var capLines = string.IsNullOrWhiteSpace(capSafe) ? new List<string>() : WrapPlain(capSafe, "F2", 8.5, maxW - 20.0);
        var capH = capLines.Count * 11.5;

        var framePad = 8.0;
        var totalBoxH = framePad * 2 + drawH + (capLines.Count > 0 ? capH + 6.0 : 0.0);
        var boxBottom = 8.0 - totalBoxH;
        var imgBottom = 8.0 - framePad - drawH;

        var sb = new StringBuilder();
        sb.Append(DrawRoundedRectPlaceholder(x, boxBottom, maxW, totalBoxH, 8.0, "0.973 0.980 0.988", "0.796 0.835 0.882", 0.7));
        sb.Append($"q {FNum(drawW)} 0 0 {FNum(drawH)} {FNum(imgX)} {{Y+{FNum(imgBottom)}}} cm /{asset.Name} Do Q\n");

        var cy = imgBottom - 12.0;
        foreach (var cl in capLines)
        {
            var cw = MeasureWidth(cl, "F2", 8.5);
            var cx = x + (maxW - cw) / 2.0;
            sb.Append($"0.059 0.463 0.431 rg BT /F2 8.5 Tf {FNum(cx)} {{Y+{FNum(cy)}}} Td ({PdfEscape(cl)}) Tj ET\n");
            cy -= 11.5;
        }

        return new PdfBlockOp(sb.ToString(), totalBoxH + 6.0);
    }

    private static PdfBlockOp BuildTakeawaysBlock(List<string> takeaways, double x, double w)
    {
        var inner = new StringBuilder();
        double dy = -16.0;
        inner.Append($"0.761 0.255 0.047 rg BT /F2 8.2 Tf {FNum(x + 12)} {{Y+{FNum(dy)}}} Td (EXAM TIP:) Tj ET\n");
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
        if (lines.Count == 0) lines.Add(new List<PdfSpan>());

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
        var matches = Regex.Matches(text, @"`([^`\r\n]+)`|\*\*([^*\r\n]+?)\*\*");
        var last = 0;
        foreach (Match m in matches)
        {
            if (m.Index > last)
                spans.Add(new PdfSpan(text[last..m.Index], baseFont, baseSize, r, g, b, false));

            if (m.Groups[1].Success)
                spans.Add(new PdfSpan(m.Groups[1].Value, "F3", Math.Max(8.2, baseSize - 0.6), 0.059, 0.090, 0.165, true));
            else if (m.Groups[2].Success)
                spans.Add(new PdfSpan(m.Groups[2].Value, "F2", baseSize, 0.063, 0.165, 0.165, false));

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

                foreach (var tok in SplitKeepSpaces(paragraphs[pIdx]))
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
                        cur[^1] = cur[^1] with { Text = cur[^1].Text + tok };
                    else
                        cur.Add(sp with { Text = tok });

                    curW += tw;
                }
            }
        }

        if (cur.Count > 0) lines.Add(cur);
        return lines;
    }

    private sealed record RichSeg(string Kind, string Text, List<string[]>? TableRows = null);

    private static List<RichSeg> SplitFencedCodeAndTables(string text)
    {
        var list = new List<RichSeg>();
        if (string.IsNullOrEmpty(text)) return list;

        var codeMatches = Regex.Matches(text, @"```[a-zA-Z0-9_+#-]*\r?\n?([\s\S]*?)```");
        var last = 0;
        foreach (Match m in codeMatches)
        {
            if (m.Index > last)
                SplitTablesFromText(text[last..m.Index], list);
            list.Add(new RichSeg("code", m.Groups[1].Value.TrimEnd()));
            last = m.Index + m.Length;
        }
        if (last < text.Length)
            SplitTablesFromText(text[last..], list);

        return list;
    }

    private static void SplitTablesFromText(string text, List<RichSeg> dest)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var proseSb = new StringBuilder();
        var i = 0;

        while (i < lines.Length)
        {
            var t = lines[i].Trim();
            if (t.StartsWith('|') && t.EndsWith('|') && t.Length >= 3 &&
                i + 1 < lines.Length && Regex.IsMatch(lines[i + 1].Trim(), @"^\|(\s*:?-{2,}:?\s*\|)+$"))
            {
                if (proseSb.Length > 0)
                {
                    var p = proseSb.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(p)) dest.Add(new RichSeg("text", p));
                    proseSb.Clear();
                }

                var rows = new List<string[]> { t.Trim('|').Split('|').Select(c => c.Trim()).ToArray() };
                i += 2;
                while (i < lines.Length)
                {
                    var rt = lines[i].Trim();
                    if (!(rt.StartsWith('|') && rt.EndsWith('|'))) break;
                    if (!Regex.IsMatch(rt, @"^\|(\s*:?-{2,}:?\s*\|)+$"))
                        rows.Add(rt.Trim('|').Split('|').Select(c => c.Trim()).ToArray());
                    i++;
                }
                dest.Add(new RichSeg("table", "", rows));
                continue;
            }

            proseSb.AppendLine(lines[i]);
            i++;
        }

        if (proseSb.Length > 0)
        {
            var p = proseSb.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(p)) dest.Add(new RichSeg("text", p));
        }
    }

    // -----------------------------------------------------------------------
    // Pure-C# JPEG / PNG Decoder for PDF /XObject Embedding
    // -----------------------------------------------------------------------
    private static PdfImageAsset? TryParseImageForPdf(byte[] raw, string name)
    {
        if (raw.Length < 24) return null;

        if (raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF)
        {
            var pos = 2;
            while (pos + 9 < raw.Length)
            {
                if (raw[pos] != 0xFF) { pos++; continue; }
                while (pos < raw.Length && raw[pos] == 0xFF) pos++;
                if (pos >= raw.Length) break;

                var marker = raw[pos++];
                if (marker is 0xD8 or 0xD9 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                    continue;
                if (pos + 1 >= raw.Length) break;

                var segLen = (raw[pos] << 8) | raw[pos + 1];
                if (segLen < 2 || pos + segLen > raw.Length) break;

                if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3)
                {
                    if (pos + 7 < raw.Length)
                    {
                        var h = (raw[pos + 3] << 8) | raw[pos + 4];
                        var w = (raw[pos + 5] << 8) | raw[pos + 6];
                        var comps = raw[pos + 7];
                        if (w > 0 && h > 0 && comps == 3)
                            return new PdfImageAsset { Name = name, Width = w, Height = h, IsJpeg = true, Data = raw };
                    }
                    break;
                }
                pos += segLen;
            }
            return null;
        }

        if (raw.Length > 33 && raw[0] == 0x89 && raw[1] == 0x50 && raw[2] == 0x4E && raw[3] == 0x47)
        {
            try
            {
                int w = 0, h = 0, bitDepth = 0, colorType = 0;
                using var idatMs = new MemoryStream();
                var pos = 8;
                while (pos + 8 <= raw.Length)
                {
                    var len = (raw[pos] << 24) | (raw[pos + 1] << 16) | (raw[pos + 2] << 8) | raw[pos + 3];
                    var type = Encoding.ASCII.GetString(raw, pos + 4, 4);
                    pos += 8;
                    if (len < 0 || pos + len + 4 > raw.Length) break;

                    if (type == "IHDR" && len >= 13)
                    {
                        w = (raw[pos] << 24) | (raw[pos + 1] << 16) | (raw[pos + 2] << 8) | raw[pos + 3];
                        h = (raw[pos + 4] << 24) | (raw[pos + 5] << 16) | (raw[pos + 6] << 8) | raw[pos + 7];
                        bitDepth = raw[pos + 8];
                        colorType = raw[pos + 9];
                    }
                    else if (type == "IDAT")
                    {
                        idatMs.Write(raw, pos, len);
                    }
                    else if (type == "IEND")
                    {
                        break;
                    }
                    pos += len + 4;
                }

                if (w <= 0 || h <= 0 || bitDepth != 8 || colorType is not (0 or 2 or 6))
                    return null;

                var bpp = colorType == 6 ? 4 : (colorType == 2 ? 3 : 1);
                var stride = w * bpp;

                idatMs.Position = 0;
                using var zLib = new ZLibStream(idatMs, CompressionMode.Decompress);
                using var rawPixels = new MemoryStream();
                zLib.CopyTo(rawPixels);
                var scan = rawPixels.ToArray();
                if (scan.Length < h * (1 + stride)) return null;

                var prev = new byte[stride];
                var curr = new byte[stride];
                var rgbOut = new byte[w * h * 3];

                for (var row = 0; row < h; row++)
                {
                    var srcOff = row * (1 + stride);
                    var filter = scan[srcOff];
                    for (var x = 0; x < stride; x++)
                    {
                        var val = scan[srcOff + 1 + x];
                        var a = x >= bpp ? curr[x - bpp] : (byte)0;
                        var b = prev[x];
                        var c = x >= bpp ? prev[x - bpp] : (byte)0;
                        curr[x] = filter switch
                        {
                            1 => (byte)(val + a),
                            2 => (byte)(val + b),
                            3 => (byte)(val + ((a + b) >> 1)),
                            4 => (byte)(val + Paeth(a, b, c)),
                            _ => val
                        };
                    }

                    var dstRow = row * w * 3;
                    for (var col = 0; col < w; col++)
                    {
                        if (colorType == 2)
                        {
                            rgbOut[dstRow + col * 3] = curr[col * 3];
                            rgbOut[dstRow + col * 3 + 1] = curr[col * 3 + 1];
                            rgbOut[dstRow + col * 3 + 2] = curr[col * 3 + 2];
                        }
                        else if (colorType == 6)
                        {
                            var alpha = curr[col * 4 + 3] / 255.0;
                            rgbOut[dstRow + col * 3] = (byte)Math.Round(curr[col * 4] * alpha + 255.0 * (1.0 - alpha));
                            rgbOut[dstRow + col * 3 + 1] = (byte)Math.Round(curr[col * 4 + 1] * alpha + 255.0 * (1.0 - alpha));
                            rgbOut[dstRow + col * 3 + 2] = (byte)Math.Round(curr[col * 4 + 2] * alpha + 255.0 * (1.0 - alpha));
                        }
                        else
                        {
                            rgbOut[dstRow + col * 3] = curr[col];
                            rgbOut[dstRow + col * 3 + 1] = curr[col];
                            rgbOut[dstRow + col * 3 + 2] = curr[col];
                        }
                    }

                    Buffer.BlockCopy(curr, 0, prev, 0, stride);
                }

                using var compMs = new MemoryStream();
                using (var comp = new ZLibStream(compMs, CompressionLevel.Fastest, leaveOpen: true))
                    comp.Write(rgbOut, 0, rgbOut.Length);

                return new PdfImageAsset { Name = name, Width = w, Height = h, IsJpeg = false, Data = compMs.ToArray() };
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    private static List<string> SplitKeepSpaces(string s)
    {
        var list = new List<string>();
        var i = 0;
        while (i < s.Length)
        {
            var isSpace = s[i] == ' ';
            var start = i;
            while (i < s.Length && (s[i] == ' ') == isSpace) i++;
            list.Add(s[start..i]);
        }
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
            if (raw.Length <= maxChars) { res.Add(raw); continue; }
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
        if (font is "F3" or "F4") return s.Length * size * 0.600;
        var bold = font == "F2";
        double units = 0;
        foreach (var ch in s)
        {
            units += ch switch
            {
                ' ' => 278,
                ':' or ';' => bold ? 333 : 278,
                'i' or 'l' or 'I' or '|' or '!' or '.' or ',' or '\'' => bold ? 280 : 240,
                'r' => bold ? 389 : 333,
                'f' or 'j' or 't' or '(' or ')' or '[' or ']' or '-' => bold ? 360 : 320,
                '&' => bold ? 722 : 667,
                'm' or 'M' or 'W' => bold ? 890 : 833,
                'w' => bold ? 778 : 722,
                'b' or 'd' or 'g' or 'h' or 'n' or 'o' or 'p' or 'q' or 'u' => bold ? 611 : 556,
                >= 'A' and <= 'Z' => bold ? 700 : 667,
                >= '0' and <= '9' => 556,
                _ => bold ? 556 : 520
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
        if (string.IsNullOrEmpty(s)) return "";

        // Translate common LaTeX math helpers cleanly if any slipped through
        if (s.Contains('\\'))
        {
            s = Regex.Replace(s, @"\\frac\{([^{}]+)\}\{([^{}]+)\}", "($1)/($2)");
            s = Regex.Replace(s, @"\\sqrt\{([^{}]+)\}", "sqrt($1)");
            s = Regex.Replace(s, @"\\(?:times|cdot|leq|le|geq|ge|neq|ne|approx|infty|pm|div|pi|theta|alpha|beta|gamma|delta|Delta|epsilon|lambda|mu|sigma|Sigma|phi|omega|Omega)\b",
                m => m.Value switch
                {
                    "\\times" => " x ",
                    "\\cdot" => " * ",
                    "\\div" => " / ",
                    "\\pm" => "+/-",
                    "\\leq" or "\\le" => "<=",
                    "\\geq" or "\\ge" => ">=",
                    "\\neq" or "\\ne" => "!=",
                    "\\approx" => "~=",
                    "\\infty" => "infinity",
                    _ => m.Value[1..]
                });
        }

        if (s.Contains('\u221A'))
            s = Regex.Replace(s, @"\u221A([A-Za-z0-9]+)", "sqrt($1)");

        if (s.Contains("__") || s.Contains("~~"))
        {
            s = Regex.Replace(s, @"__([^_\r\n]+?)__", "$1");
            s = Regex.Replace(s, @"~~([^~\r\n]+?)~~", "$1");
        }
        if (s.Contains("### ") || s.Contains("## ") || s.Contains("> "))
            s = Regex.Replace(s, @"(?m)^(?:#{2,3}|>)\s+", "");
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '\u2018' or '\u2019' or '\u2032': sb.Append('\''); break;
                case '\u201C' or '\u201D' or '\u2033': sb.Append('"'); break;
                case '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2015' or '\u2212': sb.Append('-'); break;
                case '\u00AD': break;
                case '\u2022' or '\u00B7': sb.Append('-'); break;
                case '\u22C5' or '\u2219': sb.Append(" * "); break;
                case '\u2192': sb.Append("->"); break;
                case '\u2190': sb.Append("<-"); break;
                case '\u2194': sb.Append("<->"); break;
                case '\u21D2': sb.Append("=>"); break;
                case '\u2264': sb.Append("<="); break;
                case '\u2265': sb.Append(">="); break;
                case '\u2260': sb.Append("!="); break;
                case '\u2248': sb.Append("~="); break;
                case '\u2261': sb.Append("==="); break;
                case '\u221D': sb.Append("~"); break;
                case '\u00B1': sb.Append("+/-"); break;
                case '\u00D7': sb.Append('x'); break;
                case '\u00F7': sb.Append('/'); break;
                case '\u221A': sb.Append("sqrt"); break;
                case '\u221E': sb.Append("infinity"); break;
                case '\u2211': sb.Append("sum "); break;
                case '\u220F': sb.Append("prod "); break;
                case '\u222B': sb.Append("integral "); break;
                case '\u2202': sb.Append('d'); break;
                case '\u2207': sb.Append("grad "); break;
                case '\u2208': sb.Append(" in "); break;
                case '\u2209': sb.Append(" not in "); break;
                case '\u2282': sb.Append(" subset "); break;
                case '\u2286': sb.Append(" subseteq "); break;
                case '\u222A': sb.Append(" U "); break;
                case '\u2229': sb.Append(" intersect "); break;
                case '\u2205': sb.Append("{}"); break;
                case '\u2200': sb.Append("for all "); break;
                case '\u2203': sb.Append("exists "); break;
                case '\u2234': sb.Append("therefore "); break;
                case '\u2235': sb.Append("because "); break;

                // Superscripts & subscripts -> ASCII math exponents / indices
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
                case '\u2080': sb.Append("_0"); break;
                case '\u2081': sb.Append("_1"); break;
                case '\u2082': sb.Append("_2"); break;
                case '\u2083': sb.Append("_3"); break;
                case '\u2084': sb.Append("_4"); break;
                case '\u2085': sb.Append("_5"); break;
                case '\u2086': sb.Append("_6"); break;
                case '\u2087': sb.Append("_7"); break;
                case '\u2088': sb.Append("_8"); break;
                case '\u2089': sb.Append("_9"); break;
                case '\u208A': sb.Append("_+"); break;
                case '\u208B': sb.Append("_-"); break;

                // Common Unicode fractions
                case '\u00BC': sb.Append("1/4"); break;
                case '\u00BD': sb.Append("1/2"); break;
                case '\u00BE': sb.Append("3/4"); break;
                case '\u2153': sb.Append("1/3"); break;
                case '\u2154': sb.Append("2/3"); break;

                // Greek letters
                case '\u03B1': sb.Append("alpha"); break;
                case '\u03B2': sb.Append("beta"); break;
                case '\u03B3': sb.Append("gamma"); break;
                case '\u03B4': sb.Append("delta"); break;
                case '\u0394': sb.Append("Delta"); break;
                case '\u03B5': sb.Append("epsilon"); break;
                case '\u03B6': sb.Append("zeta"); break;
                case '\u03B7': sb.Append("eta"); break;
                case '\u03B8': sb.Append("theta"); break;
                case '\u0398': sb.Append("Theta"); break;
                case '\u03BB': sb.Append("lambda"); break;
                case '\u03BC' or '\u00B5': sb.Append("mu"); break;
                case '\u03BD': sb.Append("nu"); break;
                case '\u03C0': sb.Append("pi"); break;
                case '\u03A0': sb.Append("Pi"); break;
                case '\u03C1': sb.Append("rho"); break;
                case '\u03C3': sb.Append("sigma"); break;
                case '\u03A3': sb.Append("Sigma"); break;
                case '\u03C4': sb.Append("tau"); break;
                case '\u03C6' or '\u03D5': sb.Append("phi"); break;
                case '\u03A6': sb.Append("Phi"); break;
                case '\u03C7': sb.Append("chi"); break;
                case '\u03C8': sb.Append("psi"); break;
                case '\u03C9': sb.Append("omega"); break;
                case '\u03A9': sb.Append("Omega"); break;

                // Checkmarks / bullets
                case '\u2713' or '\u2714': sb.Append("[v]"); break;
                case '\u2717' or '\u2718': sb.Append("[x]"); break;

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
        public List<string>? ImageRefs { get; set; }
        public List<string>? Takeaways { get; set; }
    }

    private sealed class AiKeyPointJson
    {
        public string? Term { get; set; }
        public string? Detail { get; set; }
    }
}