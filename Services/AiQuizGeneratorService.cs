using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

public sealed record StartGenerationResult(
    bool Ok,
    int JobId,
    string? ErrorKey,
    int Arg = 0,
    string? ErrorMessage = null);

public sealed record ChatQuizCreateResult(
    bool Ok,
    int QuizId,
    string? Title,
    string? SubjectName,
    int QuestionCount,
    string? Error);

public sealed record AiJobStatusView(
    int JobId,
    string Status,
    string ProgressMessage,
    List<int> CreatedQuizIds,
    string? SubjectName);

public sealed class AiQuizGeneratorService
{
    private const int ChunkTargetChars = 4500;
    private static readonly ConcurrentDictionary<int, IReadOnlyList<PdfEmbeddedImage>> PendingJobImages = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IServiceScopeFactory _scopes;
    private readonly AiProviderRouter _router;
    private readonly QuizService _quizzes;
    private readonly IOptionsMonitor<AiSettings> _options;

    public AiQuizGeneratorService(
        IServiceScopeFactory scopes,
        AiProviderRouter router,
        QuizService quizzes,
        IOptionsMonitor<AiSettings> options)
    {
        _scopes = scopes;
        _router = router;
        _quizzes = quizzes;
        _options = options;
    }

    public async Task<(int UsedToday, int Limit)> GetDailyUsageAsync(string userId)
    {
        var (used, limit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
        return (used, limit);
    }

    public Task<StartGenerationResult> EnqueueFromTextAsync(
        string userId,
        string fileName,
        string contentType,
        string extractedText,
        string? userInstruction,
        string fallbackUiLang,
        string questionMode = "both")
        => EnqueueFromTextAsync(userId, fileName, contentType, extractedText, userInstruction, fallbackUiLang, questionMode, null);

    public async Task<StartGenerationResult> EnqueueFromTextAsync(
        string userId,
        string fileName,
        string contentType,
        string extractedText,
        string? userInstruction,
        string fallbackUiLang,
        string questionMode,
        IReadOnlyList<PdfEmbeddedImage>? pdfImages)
    {
        var isPh = string.Equals(fallbackUiLang, "ph", StringComparison.OrdinalIgnoreCase);
        var cfg = _options.CurrentValue;
        var maxChars = _router.GetMaxNoteChars();
        var cleanText = (extractedText ?? "").Trim();
        var hasImages = pdfImages is { Count: > 0 };

        if (cleanText.Length > maxChars)
        {
            return new(false, 0, "ai.err.toobig", 0,
                isPh
                    ? $"Lumagpas sa {maxChars:N0} character limit (~20 pages) ang text mo ({cleanText.Length:N0} chars)."
                    : $"Your text exceeds the {maxChars:N0}-character limit (~20 pages) ({cleanText.Length:N0} chars).");
        }

        if (!string.IsNullOrWhiteSpace(cleanText) && PdfTextExtractor.LooksGarbledText(cleanText))
        {
            return new(false, 0, "ai.err.badpdf", 0,
                isPh
                    ? "Mukhang garbled o sirang encoding ang teksto ng file na ito."
                    : "The extracted text looks garbled or uses unsupported font encoding.");
        }

        if (!hasImages && cleanText.Count(char.IsLetterOrDigit) < PdfTextExtractor.MinReadableChars)
            return new(false, 0, "ai.err.tooshort");

        if (!string.IsNullOrWhiteSpace(cleanText))
        {
            var safety = ContentSafetyFilter.CheckInput(cleanText);
            if (safety == SafetyOutcome.SupportiveAdultHelp)
                return new(false, 0, "ai.err.unsafe", 0, Strings.Get("chat.safety.support", fallbackUiLang));
            if (safety == SafetyOutcome.Blocked)
                return new(false, 0, "ai.err.unsafe", 0,
                    isPh ? "May hindi angkop na salita o utos sa inilagay na text." : "Please remove inappropriate words or unsafe instructions.");
        }

        var (usedToday, dailyLimit, isGuest) = await _router.GetDailyAiCallQuotaAsync(userId);
        if (usedToday >= dailyLimit)
        {
            var msg = isGuest
                ? (isPh ? $"Naabot mo na ang Guest limit ({dailyLimit} AI calls). Mag-sign up nang libre!" : $"You reached today's Guest limit ({dailyLimit} AI calls). Sign up free for more!")
                : (isPh ? $"Naabot mo na ang daily AI limit ({dailyLimit} AI calls). Bumalik bukas (12:00 AM Manila time)!" : $"You reached today's limit ({dailyLimit} AI calls). Come back tomorrow (12:00 AM Manila time)!");
            return new(false, 0, "ai.err.dailylimit", dailyLimit, msg);
        }

        var normMode = NormalizeQuestionMode(questionMode);
        var onlineNow = await _router.GetOnlineUtcNowAsync();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        if (isGuest)
        {
            var guestQuizCount = await db.QuestionSets.CountAsync(q => q.CreatedByUserId == userId);
            if (guestQuizCount >= QuizService.GuestMaxQuizzes)
                return new(false, 0, "ai.err.guestlimit", QuizService.GuestMaxQuizzes);
        }

        var doc = new Document
        {
            FileName = $"{Guid.NewGuid():N}_{SanitizeName(fileName)}",
            OriginalFileName = fileName.Length > 255 ? fileName[..255] : fileName,
            ContentType = contentType,
            FilePath = "db://extracted",
            ExtractedText = cleanText,
            UploadedByUserId = userId,
            CreatedAt = onlineNow
        };
        db.Documents.Add(doc);
        await db.SaveChangesAsync();

        var job = new AiJob
        {
            Provider = "Auto",
            Model = "Router",
            Status = "queued",
            ProgressMessage = isPh ? "Sinisimulan na…" : "Queued...",
            CreatedByUserId = userId,
            CreatedAt = onlineNow,
            RequestJson = JsonSerializer.Serialize(new JobRequestPayload(doc.Id, userInstruction ?? "", fallbackUiLang, normMode))
        };
        db.AiJobs.Add(job);
        await db.SaveChangesAsync();

        if (hasImages)
            PendingJobImages[job.Id] = pdfImages!;

        _ = Task.Run(() => RunJobAsync(job.Id, userId, cleanText, userInstruction ?? "", fallbackUiLang, normMode));
        return new(true, job.Id, null);
    }

    public async Task<AiJobStatusView?> GetJobAsync(string userId, int jobId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var job = await db.AiJobs.AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == jobId && j.CreatedByUserId == userId);
        if (job is null) return null;

        var payload = string.IsNullOrWhiteSpace(job.ResponseJson)
            ? null
            : JsonSerializer.Deserialize<JobResponsePayload>(job.ResponseJson, JsonOpts);

        return new AiJobStatusView(
            job.Id,
            job.Status,
            job.ProgressMessage ?? job.Status,
            payload?.QuizIds ?? new List<int>(),
            payload?.SubjectName);
    }

    public async Task<AiJobStatusView?> GetLatestJobAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var cutoff = (await _router.GetOnlineUtcNowAsync()).AddMinutes(-10);
        var job = await db.AiJobs.AsNoTracking()
            .Where(j => j.CreatedByUserId == userId &&
                        (j.Status == "queued" || j.Status == "running") &&
                        j.CreatedAt >= cutoff)
            .OrderByDescending(j => j.Id)
            .FirstOrDefaultAsync();

        if (job is null) return null;

        var payload = string.IsNullOrWhiteSpace(job.ResponseJson)
            ? null
            : JsonSerializer.Deserialize<JobResponsePayload>(job.ResponseJson, JsonOpts);

        return new AiJobStatusView(
            job.Id,
            job.Status,
            job.ProgressMessage ?? job.Status,
            payload?.QuizIds ?? new List<int>(),
            payload?.SubjectName);
    }

    public async Task<ChatQuizCreateResult> GenerateTopicQuizFromChatAsync(
        string userId,
        string topic,
        string? preferredSubject,
        string questionMode,
        int questionCount,
        string fallbackUiLang,
        CancellationToken ct = default)
    {
        var count = Math.Clamp(questionCount, 5, 15);
        var normMode = NormalizeQuestionMode(questionMode);
        var lang = DetectSimpleLanguage(topic, fallbackUiLang);
        var modeInstruction = GetQuestionModePrompt(normMode, count);

        var (existingCount, guestLimit) = await _quizzes.GetQuizQuotaAsync(userId);
        if (guestLimit is int gl && existingCount >= gl)
            return new(false, 0, null, null, 0, "GUEST_QUIZ_LIMIT");

        var sys = $$"""
            You are TaraOwl, TaraQuiz's study quiz generator.
            Create an accurate, well-structured study quiz on the requested topic.
            RULES:
            1. Language: Write all questions, choices, and explanations in {{lang}} (unless the topic explicitly requests English or Filipino).
            2. Identify an appropriate concise SubjectName (max 80 chars, e.g. "Philippine History", "Biology") and concise TopicName (max 80 chars).
            3. {{modeInstruction}}
            4. CRITICAL FOR IDENTIFICATION QUESTIONS: Every Identification "answer" MUST be STRICTLY 1 to 2 words ONLY (under 35 characters — e.g. a name, year, acronym, keyword, or exact term). NEVER use a long phrase or full sentence.
            5. For MultipleChoice, provide 4 unique, plausible choices and set "correctIndex" (0..3).
            Return STRICT JSON only:
            {
              "subjectName": "string",
              "topicName": "string",
              "quizTitle": "string (max 100 chars)",
              "description": "string (1 short sentence)",
              "questions": [
                {
                  "type": "MultipleChoice" | "Identification",
                  "text": "string",
                  "choices": ["A", "B", "C", "D"],
                  "correctIndex": 0,
                  "answer": "short 1-2 word answer (only for Identification)",
                  "explanation": "string (1 short sentence)"
                }
              ]
            }
            """;

        var user = $"Topic request: {topic}\nPreferred subject (if any): {preferredSubject ?? "auto"}";
        var res = await _router.CompleteChatJsonAsync(userId, sys, Array.Empty<ChatTurn>(), user, "[chat] ", ct);
        if (!res.Ok)
            return new(false, 0, null, null, 0, res.Error ?? "Could not generate quiz right now.");

        GeneratedChatQuizJson? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<GeneratedChatQuizJson>(res.Json, JsonOpts);
        }
        catch (Exception ex)
        {
            return new(false, 0, null, null, 0, $"Invalid AI format: {ex.Message}");
        }

        if (parsed is null || parsed.Questions.Count == 0)
            return new(false, 0, null, null, 0, "No questions returned by AI.");

        var validQuestions = new List<QuestionInput>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gq in parsed.Questions)
        {
            if (string.IsNullOrWhiteSpace(gq.Text)) continue;
            var qNorm = NormalizeForMatch(gq.Text);
            if (!seen.Add(qNorm)) continue;

            var qInput = BuildQuestionInput(gq, normMode);
            if (qInput is not null)
            {
                if (string.IsNullOrWhiteSpace(qInput.SourcePassage))
                    qInput.SourcePassage = "[TaraOwl AI]";
                validQuestions.Add(qInput);
            }
        }

        if (validQuestions.Count == 0)
            return new(false, 0, null, null, 0, "No valid questions could be parsed from AI output.");

        var subject = Clamp(!string.IsNullOrWhiteSpace(preferredSubject) ? preferredSubject : parsed.SubjectName, QuizRules.NameMax, "General Study");
        var topicName = Clamp(parsed.TopicName, QuizRules.NameMax, Clamp(topic, QuizRules.NameMax, "Study Topic"));
        var title = Clamp(parsed.QuizTitle, QuizRules.TitleMax, topicName);

        var quiz = new QuizInput
        {
            Title = title,
            Description = Clamp(parsed.Description ?? "", QuizRules.DescriptionMax, ""),
            IsNewSubject = true,
            NewSubjectName = subject,
            IsNewTopic = true,
            NewTopicName = topicName,
            Language = lang,
            Questions = validQuestions
        };

        var ruleError = QuizRules.Validate(quiz);
        if (ruleError is not null)
            return new(false, 0, null, null, 0, $"Quiz rule error: {ruleError.Key}");

        var quizId = await _quizzes.SaveAsync(userId, quiz);
        return new(true, quizId, title, subject, validQuestions.Count, null);
    }

    // -----------------------------------------------------------------------
    // Full-Coverage Sequential Job Runner (Covers 100% of PDF / Notes)
    // -----------------------------------------------------------------------

    private async Task RunJobAsync(
        int jobId, string userId, string fullText, string instruction, string fallbackUiLang, string questionMode)
    {
        var createdIds = new List<int>();
        string? subjectName = null;
        var isPh = string.Equals(fallbackUiLang, "ph", StringComparison.OrdinalIgnoreCase);

        try
        {
            var cfg = _options.CurrentValue;

            // Step 1: Read any embedded PDF code/figure/table images with Gemini Vision
            if (PendingJobImages.TryRemove(jobId, out var images) && images.Count > 0)
            {
                await UpdateJobAsync(jobId, "running",
                    isPh
                        ? $"Binabasa ang {images.Count} code/figure image(s) sa PDF…"
                        : $"Reading {images.Count} embedded figure/code image(s) from your PDF...",
                    null);

                var visionItems = await _router.TranscribePdfImagesAsync(userId, images, fallbackUiLang);
                if (visionItems.Count > 0)
                    fullText = PdfTextExtractor.MergeVisionTranscriptions(fullText, visionItems);
            }

            if (fullText.Count(char.IsLetterOrDigit) < PdfTextExtractor.MinReadableChars)
            {
                await UpdateJobAsync(jobId, "failed",
                    isPh ? "Walang sapat na teksto na makuha mula sa file." : "Not enough readable study text was found in this file.",
                    null);
                return;
            }

            await UpdateJobAsync(jobId, "running",
                isPh ? "Inaayos ang mga paksa para sakop lahat ng notes…" : "Organizing full document coverage into quiz batches...",
                null);

            var (existingQuizCount, guestLimit) = await _quizzes.GetQuizQuotaAsync(userId);
            var maxAllowedBatches = Math.Clamp(cfg.MaxBatchesPerUpload, 1, 12);
            var maxRoom = guestLimit is int gl
                ? Math.Max(0, gl - existingQuizCount)
                : maxAllowedBatches;

            if (maxRoom <= 0)
            {
                await UpdateJobAsync(jobId, "failed", "Guest limit reached (5 quizzes max).", new JobResponsePayload(subjectName, createdIds));
                return;
            }

            var (usedNow, limitNow, _) = await _router.GetDailyAiCallQuotaAsync(userId);
            var remainingCalls = Math.Max(0, limitNow - usedNow);
            if (remainingCalls <= 0)
            {
                await UpdateJobAsync(jobId, "failed",
                    isPh ? "Naabot na ang daily AI limit. Bumalik bukas (12:00 AM Manila time)." : "Daily AI limit reached. Come back tomorrow (12:00 AM Manila time).",
                    new JobResponsePayload(subjectName, createdIds));
                return;
            }

            var maxBatches = Math.Min(maxAllowedBatches, Math.Min(maxRoom, remainingCalls));
            var chunks = SplitFullCoverageChunks(fullText, maxBatches);
            if (chunks.Count == 0)
            {
                await UpdateJobAsync(jobId, "failed", "No study text chunks available.", null);
                return;
            }

            var language = DetectLanguageOverride(instruction) ?? DetectSimpleLanguage(fullText, fallbackUiLang);
            var seenQuestions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? lastBatchError = null;

            for (var i = 0; i < chunks.Count; i++)
            {
                var stepNum = i + 1;
                await UpdateJobAsync(jobId, "running",
                    isPh
                        ? $"Ginagawa ang quiz {stepNum} ng {chunks.Count} (buong coverage)…"
                        : $"Creating quiz {stepNum} of {chunks.Count} (full coverage)...",
                    new JobResponsePayload(subjectName, createdIds));

                var targetCount = Math.Clamp((int)Math.Ceiling(chunks[i].Length / 260.0), Math.Max(10, cfg.MinQuestionsPerBatch), 20);
                targetCount = Math.Min(targetCount, QuizRules.MaxQuestions);

                var (quizInput, detectedSubject, batchError) = await GenerateVerifiedChunkQuizAsync(
                    userId,
                    subjectName,
                    language,
                    chunks[i],
                    stepNum,
                    chunks.Count,
                    targetCount,
                    fullText,
                    instruction,
                    seenQuestions,
                    questionMode);

                if (string.IsNullOrWhiteSpace(subjectName) && !string.IsNullOrWhiteSpace(detectedSubject))
                    subjectName = Clamp(detectedSubject, QuizRules.NameMax, "Study Notes");

                if (batchError is not null) lastBatchError = batchError;

                if (quizInput is not null && quizInput.Questions.Count > 0)
                {
                    var quizId = await _quizzes.SaveAsync(userId, quizInput);
                    createdIds.Add(quizId);
                }

                await UpdateJobAsync(jobId, "running",
                    isPh
                        ? $"Na-save ang quiz {stepNum} ng {chunks.Count}…"
                        : $"Saved quiz {stepNum} of {chunks.Count}...",
                    new JobResponsePayload(subjectName ?? "Study Notes", createdIds));
            }

            if (createdIds.Count == 0)
            {
                await UpdateJobAsync(jobId, "failed",
                    lastBatchError ?? "No valid grounded questions could be generated from this text.",
                    new JobResponsePayload(subjectName, createdIds));
                return;
            }

            await UpdateJobAsync(jobId, "completed",
                isPh
                    ? $"Tapos na! Nakagawa ng {createdIds.Count} quiz(zes) sa {subjectName ?? "Study Notes"}."
                    : $"Done! Created {createdIds.Count} quiz(zes) under {subjectName ?? "Study Notes"}.",
                new JobResponsePayload(subjectName ?? "Study Notes", createdIds));
        }
        catch (Exception ex)
        {
            await UpdateJobAsync(jobId, "failed", $"Error: {Clamp(ex.Message, 180, "Generation failed")}",
                new JobResponsePayload(subjectName, createdIds));
        }
        finally
        {
            PendingJobImages.TryRemove(jobId, out _);
        }
    }

    private async Task<(QuizInput? Quiz, string? DetectedSubject, string? Error)> GenerateVerifiedChunkQuizAsync(
        string userId,
        string? knownSubject,
        string language,
        string chunk,
        int partIndex,
        int totalParts,
        int targetCount,
        string fullText,
        string instruction,
        HashSet<string> seenQuestions,
        string questionMode)
    {
        var normSource = NormalizeForMatch(fullText);
        var collected = new List<QuestionInput>();
        string? detectedSubject = knownSubject;
        string? topicName = null;
        string? quizTitle = null;
        string? description = null;
        string? lastError = "Failed to generate valid questions.";

        var minAcceptable = Math.Max(6, targetCount / 2);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var needed = Math.Max(4, targetCount - collected.Count);
            var remainingMode = DetermineAttemptMode(questionMode, collected, needed);
            var modePrompt = GetQuestionModePrompt(remainingMode, needed);

            var existingFocus = collected.Count > 0
                ? $"You already generated {collected.Count} questions; now generate {needed} MORE questions covering DIFFERENT facts, tables, syntax, code figures, and examples from this SOURCE TEXT that were not tested yet."
                : "Cover EVERY topic, subtopic, definition, syntax rule, table row, code snippet, and example present in this SOURCE TEXT chunk.";

            var subjectRule = string.IsNullOrWhiteSpace(knownSubject)
                ? "Identify ONE overarching \"subjectName\" (max 60 chars, e.g. \"C# Programming\", \"Database Systems\") and a clear \"topicName\" for this section."
                : $"Use subjectName \"{knownSubject}\" and pick a clear \"topicName\" (max 60 chars) describing this section.";

            var sys = $$"""
                You are TaraQuiz's strict study quiz generator.
                CRITICAL ACCURACY & FULL-COVERAGE RULES:
                1. Use ONLY facts, syntax, code, tables, and details explicitly present in the provided SOURCE TEXT. Do NOT invent outside trivia.
                2. {{existingFocus}}
                3. {{subjectRule}}
                4. Language: Write all questions, choices, and explanations in {{language}}.
                5. {{modePrompt}}
                6. CRITICAL FOR IDENTIFICATION QUESTIONS: Every Identification "answer" MUST be STRICTLY 1 to 2 words ONLY (under 35 characters — e.g. a single class/method name, keyword like `delegate`, symbol like `+=`, author like `Harwani`, or year). NEVER output a 3+ word sentence or phrase for Identification.
                7. Every question MUST include "sourcePassage": an EXACT short verbatim snippet (30 to 220 characters) copied from the SOURCE TEXT that supports the answer.
                8. For MultipleChoice, set "correctIndex" (0..3) and ensure all 4 choices are unique and plausible from the text.
                9. Avoid repeating any of these already-asked questions: {{string.Join(" | ", seenQuestions.Take(30))}}
                Return STRICT JSON only:
                {
                  "subjectName": "string",
                  "topicName": "string",
                  "quizTitle": "string (max 100 chars)",
                  "description": "string (1 short sentence)",
                  "questions": [
                    {
                      "type": "MultipleChoice" | "Identification",
                      "text": "string",
                      "choices": ["A", "B", "C", "D"],
                      "correctIndex": 0,
                      "answer": "1-2 word exact answer (only for Identification)",
                      "explanation": "string (1 short sentence citing why)",
                      "sourcePassage": "exact verbatim snippet from SOURCE TEXT"
                    }
                  ]
                }
                """;

            var partLabel = totalParts > 1 ? $"Part {partIndex} of {totalParts}" : "Complete Material";
            var user = $"Section: {partLabel}\nUser instruction: {instruction}\n\nSOURCE TEXT:\n{chunk}";

            var res = await _router.CompleteJsonAsync(userId, sys, user);
            if (!res.Ok)
            {
                lastError = res.Error ?? lastError;
                continue;
            }

            GeneratedChatQuizJson? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<GeneratedChatQuizJson>(res.Json, JsonOpts);
            }
            catch (Exception ex)
            {
                lastError = $"{res.Provider} invalid JSON: {ex.Message}";
                continue;
            }

            if (parsed is null || parsed.Questions.Count == 0)
            {
                lastError = $"{res.Provider} returned 0 questions.";
                continue;
            }

            if (string.IsNullOrWhiteSpace(detectedSubject) && !string.IsNullOrWhiteSpace(parsed.SubjectName))
                detectedSubject = parsed.SubjectName.Trim();
            if (string.IsNullOrWhiteSpace(topicName) && !string.IsNullOrWhiteSpace(parsed.TopicName))
                topicName = parsed.TopicName.Trim();
            if (string.IsNullOrWhiteSpace(quizTitle) && !string.IsNullOrWhiteSpace(parsed.QuizTitle))
                quizTitle = parsed.QuizTitle.Trim();
            if (string.IsNullOrWhiteSpace(description) && !string.IsNullOrWhiteSpace(parsed.Description))
                description = parsed.Description.Trim();

            foreach (var gq in parsed.Questions)
            {
                if (string.IsNullOrWhiteSpace(gq.Text) || string.IsNullOrWhiteSpace(gq.SourcePassage))
                    continue;
                if (!PassageExistsInSource(gq.SourcePassage, normSource))
                    continue;

                var qNorm = NormalizeForMatch(gq.Text);
                if (!seenQuestions.Add(qNorm))
                    continue;

                var qInput = BuildQuestionInput(gq, questionMode);
                if (qInput is not null)
                    collected.Add(qInput);
            }

            // Check if we have enough questions AND balanced MC+ID when mode == "both"
            var mcCount = collected.Count(q => q.Type == QuestionType.MultipleChoice);
            var idCount = collected.Count(q => q.Type == QuestionType.Identification);
            var balancedOk = questionMode != "both" || (mcCount >= 3 && idCount >= 3);

            if (collected.Count >= minAcceptable && balancedOk)
                break;

            // Stop retrying if quota is exhausted
            var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
            if (curUsed >= curLimit)
                break;
        }

        if (collected.Count == 0)
            return (null, detectedSubject, lastError);

        if (collected.Count > QuizRules.MaxQuestions)
            collected = collected.Take(QuizRules.MaxQuestions).ToList();

        var finalSubject = Clamp(detectedSubject, QuizRules.NameMax, "Study Notes");
        var finalTopic = Clamp(topicName, QuizRules.NameMax, totalParts > 1 ? $"Part {partIndex}" : "Study Review");
        var baseTitle = string.IsNullOrWhiteSpace(quizTitle) ? finalTopic : quizTitle;
        var finalTitle = totalParts > 1 && !baseTitle.Contains($"Part {partIndex}", StringComparison.OrdinalIgnoreCase)
            ? $"{baseTitle} (Part {partIndex})"
            : baseTitle;

        var quiz = new QuizInput
        {
            Title = Clamp(finalTitle, QuizRules.TitleMax, finalTopic),
            Description = Clamp(description ?? "", QuizRules.DescriptionMax, ""),
            IsNewSubject = true,
            NewSubjectName = finalSubject,
            IsNewTopic = true,
            NewTopicName = finalTopic,
            Language = language,
            Questions = collected
        };

        var ruleError = QuizRules.Validate(quiz);
        if (ruleError is null)
            return (quiz, finalSubject, null);

        return (null, finalSubject, $"Validation rule failed: {ruleError.Key}");
    }

    private static string DetermineAttemptMode(string requestedMode, List<QuestionInput> collected, int needed)
    {
        if (requestedMode != "both" || collected.Count == 0)
            return requestedMode;

        var mcCount = collected.Count(q => q.Type == QuestionType.MultipleChoice);
        var idCount = collected.Count(q => q.Type == QuestionType.Identification);

        if (idCount < 3 && mcCount >= 3) return "identification";
        if (mcCount < 3 && idCount >= 3) return "multiple_choice";
        return "both";
    }

    private static string NormalizeQuestionMode(string? mode) => mode?.ToLowerInvariant() switch
    {
        "multiple_choice" or "mc" => "multiple_choice",
        "identification" or "id" => "identification",
        _ => "both"
    };

    private static string GetQuestionModePrompt(string mode, int count)
    {
        if (mode == "multiple_choice")
            return $"Generate EXACTLY {count} questions: ALL {count} must be \"MultipleChoice\" with 4 distinct choices. Do NOT generate Identification.";

        if (mode == "identification")
            return $"Generate EXACTLY {count} questions: ALL {count} must be \"Identification\" with strictly 1 to 2 word exact answers. Do NOT generate MultipleChoice.";

        var mcCount = (count + 1) / 2;
        var idCount = Math.Max(2, count - mcCount);
        return $"Generate {count} questions TOTAL: {mcCount} \"MultipleChoice\" questions (with 4 distinct choices each) AND {idCount} \"Identification\" questions (with strictly 1 to 2 word exact answers each). Do NOT output only 1 of each.";
    }

    private static QuestionInput? BuildQuestionInput(GeneratedQuestionJson gq, string questionMode)
    {
        var isId = gq.Type.Equals("Identification", StringComparison.OrdinalIgnoreCase);
        if (questionMode == "multiple_choice" && isId) return null;
        if (questionMode == "identification" && !isId) return null;

        var passage = Clamp(gq.SourcePassage, 500, "");
        var explanation = Clamp(gq.Explanation ?? "", QuizRules.ExplanationMax, "");
        var qText = Clamp(gq.Text, QuizRules.QuestionMax, "");

        if (isId)
        {
            var ans = Clamp(gq.Answer ?? "", QuizRules.AnswerMax, "");
            if (string.IsNullOrWhiteSpace(ans) || !ans.Any(char.IsLetterOrDigit)) return null;

            // Keep Identification answers crisp: up to 2 words (or 3 very short words <= 24 chars like "add and remove")
            var words = ans.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 3 || (words.Length == 3 && ans.Length > 24) || ans.Length > 35)
                return null;

            return new QuestionInput
            {
                Type = QuestionType.Identification,
                Text = qText,
                Answer = ans,
                Explanation = explanation,
                SourcePassage = passage
            };
        }

        var choices = (gq.Choices ?? new List<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => Clamp(c, QuizRules.ChoiceMax, ""))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(QuizRules.MaxChoices)
            .ToList();

        if (choices.Count < QuizRules.MinChoices) return null;

        var origCorrectText = (gq.Choices is not null && gq.CorrectIndex >= 0 && gq.CorrectIndex < gq.Choices.Count)
            ? gq.Choices[gq.CorrectIndex].Trim()
            : "";
        var mappedIndex = choices.FindIndex(c => c.Equals(origCorrectText, StringComparison.OrdinalIgnoreCase));
        if (mappedIndex < 0) mappedIndex = 0;

        return new QuestionInput
        {
            Type = QuestionType.MultipleChoice,
            Text = qText,
            Choices = choices.Select(c => new ChoiceInput { Text = c }).ToList(),
            Correct = mappedIndex,
            Explanation = explanation,
            SourcePassage = passage
        };
    }

    private static bool PassageExistsInSource(string passage, string normalizedSource)
    {
        var normPassage = NormalizeForMatch(passage);
        if (normPassage.Length < 10) return false;
        if (normalizedSource.Contains(normPassage, StringComparison.Ordinal)) return true;

        // Sliding 20-char windows to tolerate minor symbol/whitespace differences in code/math
        if (normPassage.Length >= 24)
        {
            for (var i = 0; i <= normPassage.Length - 20; i += 8)
            {
                var window = normPassage.Substring(i, 20);
                if (normalizedSource.Contains(window, StringComparison.Ordinal))
                    return true;
            }
        }

        // Token-overlap fallback (>= 60% of 4+ char keywords exist in source)
        var words = normPassage.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 4)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (words.Count >= 3)
        {
            var hits = words.Count(w => normalizedSource.Contains(w, StringComparison.Ordinal));
            if (hits >= Math.Ceiling(words.Count * 0.6))
                return true;
        }

        return false;
    }

    private static string NormalizeForMatch(string s)
    {
        var sb = new StringBuilder(s.Length);
        var lastSpace = true;
        foreach (var ch in s.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastSpace = false;
            }
            else if (!lastSpace)
            {
                sb.Append(' ');
                lastSpace = true;
            }
        }
        return sb.ToString().Trim();
    }

    private static List<string> SplitFullCoverageChunks(string fullText, int maxChunks)
    {
        var clean = fullText.Replace("\r\n", "\n").Trim();
        if (clean.Length <= ChunkTargetChars || maxChunks <= 1)
            return new List<string> { clean };

        var chunks = new List<string>();
        var pos = 0;

        while (pos < clean.Length && chunks.Count < maxChunks)
        {
            var remaining = clean.Length - pos;
            if (remaining <= ChunkTargetChars || chunks.Count == maxChunks - 1)
            {
                var tail = clean[pos..].Trim();
                if (!string.IsNullOrWhiteSpace(tail))
                    chunks.Add(tail);
                break;
            }

            var endLimit = pos + ChunkTargetChars;
            var splitAt = clean.LastIndexOf("\n[Page ", endLimit, ChunkTargetChars / 2, StringComparison.Ordinal);
            if (splitAt <= pos)
                splitAt = clean.LastIndexOf('\n', endLimit, ChunkTargetChars / 2);
            if (splitAt <= pos)
                splitAt = clean.LastIndexOf(". ", endLimit, ChunkTargetChars / 2, StringComparison.Ordinal);
            if (splitAt <= pos)
                splitAt = endLimit;

            var piece = clean[pos..splitAt].Trim();
            if (!string.IsNullOrWhiteSpace(piece))
                chunks.Add(piece);

            pos = splitAt;
            while (pos < clean.Length && char.IsWhiteSpace(clean[pos]))
                pos++;
        }

        return chunks;
    }

    private static string? DetectLanguageOverride(string? instruction)
    {
        if (string.IsNullOrWhiteSpace(instruction)) return null;
        var lower = instruction.ToLowerInvariant();
        if (lower.Contains("filipino", StringComparison.Ordinal) || lower.Contains("tagalog", StringComparison.Ordinal) || lower.Contains("taglish", StringComparison.Ordinal))
            return "Filipino";
        if (lower.Contains("english", StringComparison.Ordinal))
            return "English";
        return null;
    }

    private static string DetectSimpleLanguage(string text, string fallback)
    {
        var lower = text.ToLowerInvariant();
        string[] tagalogMarkers = { " ang ", " mga ", " nang ", " ito ", " ayon ", " bilang ", " para sa ", " tungkol " };
        var hits = tagalogMarkers.Count(m => lower.Contains(m, StringComparison.Ordinal));
        return hits >= 2 ? "Filipino" : (fallback == "ph" ? "Filipino" : "English");
    }

    private async Task UpdateJobAsync(
        int jobId, string status, string progress, JobResponsePayload? payload,
        string? provider = null, string? model = null)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var job = await db.AiJobs.FirstOrDefaultAsync(j => j.Id == jobId);
        if (job is null) return;

        job.Status = status;
        job.ProgressMessage = Clamp(progress, 200, status);
        if (!string.IsNullOrWhiteSpace(provider)) job.Provider = provider;
        if (!string.IsNullOrWhiteSpace(model)) job.Model = model;
        if (payload is not null) job.ResponseJson = JsonSerializer.Serialize(payload);
        await db.SaveChangesAsync();
    }

    private static string Clamp(string? text, int max, string fallback)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return fallback;
        return t.Length > max ? t[..max].TrimEnd() : t;
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private sealed record JobRequestPayload(int DocId, string Instruction, string FallbackUiLang, string QuestionMode);
    private sealed record JobResponsePayload(string? SubjectName, List<int> QuizIds);

    private sealed class GeneratedChatQuizJson
    {
        public string? SubjectName { get; set; }
        public string? TopicName { get; set; }
        public string? QuizTitle { get; set; }
        public string? Description { get; set; }
        public List<GeneratedQuestionJson> Questions { get; set; } = new();
    }

    private sealed class GeneratedQuestionJson
    {
        public string Type { get; set; } = "MultipleChoice";
        public string Text { get; set; } = "";
        public List<string>? Choices { get; set; }
        public int CorrectIndex { get; set; }
        public string? Answer { get; set; }
        public string? Explanation { get; set; }
        public string SourcePassage { get; set; } = "";
    }
}