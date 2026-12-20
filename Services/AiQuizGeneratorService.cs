using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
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
    private const int ChunkTargetChars = 2200;
    private static readonly ConcurrentDictionary<int, IReadOnlyList<PdfEmbeddedImage>> PendingJobImages = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private static readonly JsonSerializerOptions TopicChatJsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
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
            var safety = ContentSafetyFilter.CheckInput(cleanText, isDocument: true);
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

        _ = Task.Run(() => RunJobAsync(job.Id, userId, fileName, cleanText, userInstruction ?? "", fallbackUiLang, normMode));
        return new(true, job.Id, null);
    }

    public async Task<ChatQuizCreateResult> GenerateTopicQuizFromChatAsync(
         string userId,
         string topic,
         string? preferredSubject,
         string questionMode,
         int questionCount,
         string fallbackUiLang,
         CancellationToken ct = default,
         bool lockTopicToInput = false)
    {
        var count = Math.Clamp(questionCount, 5, 15);
        var normMode = NormalizeQuestionMode(questionMode);
        var isPh = string.Equals(fallbackUiLang, "ph", StringComparison.OrdinalIgnoreCase);
        var lang = DetectLanguageOverride(topic) ?? (isPh ? "Filipino" : "English");

        var (usedToday, dailyLimit, isGuest) = await _router.GetDailyAiCallQuotaAsync(userId);
        if (usedToday >= dailyLimit)
        {
            var msg = isGuest
                ? (isPh ? $"Naabot mo na ang Guest limit ({dailyLimit} AI calls). Mag-sign up nang libre!" : $"You reached today's Guest limit ({dailyLimit} AI calls). Sign up free for more!")
                : (isPh ? $"Naabot mo na ang daily AI limit ({dailyLimit} AI calls). Bumalik bukas (12:00 AM Manila time)!" : $"You reached today's limit ({dailyLimit} AI calls). Come back tomorrow (12:00 AM Manila time)!");
            return new(false, 0, null, null, 0, msg);
        }

        var (existingCount, guestLimit) = await _quizzes.GetQuizQuotaAsync(userId);
        if (guestLimit is int gl && existingCount >= gl)
            return new(false, 0, null, null, 0, "GUEST_QUIZ_LIMIT");

        var sys = BuildTopicChatSystemPrompt(normMode, count, lang);
        var basePrompt = lockTopicToInput
            ? $"Exact weak topic to drill: {topic}\nPreferred subject (if any): {preferredSubject ?? "auto"}"
            : $"Topic request: {topic}\nPreferred subject (if any): {preferredSubject ?? "auto"}";

        TopicChatQuizJson? parsed = null;
        var validQuestions = new List<QuestionInput>();
        string? lastError = null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0)
            {
                if (ct.IsCancellationRequested) break;
                var (uCheck, lCheck, _) = await _router.GetDailyAiCallQuotaAsync(userId);
                if (uCheck >= lCheck) break;
            }

            var userPrompt = attempt == 0
                ? basePrompt
                : $"{basePrompt}\n\nIMPORTANT: Return ONLY ONE valid JSON object with a non-empty \"questions\" array containing EXACTLY {count} complete items. Do not omit \"questions\" or use markdown prose.";

            var res = await _router.CompleteChatJsonAsync(userId, sys, Array.Empty<ChatTurn>(), userPrompt, "[chat] ", ct);
            if (!res.Ok)
                return new(false, 0, null, null, 0, res.Error ?? "Could not generate quiz right now.");

            parsed = ParseTopicChatResponse(res.Json, normMode);
            if (parsed is null || parsed.Questions.Count == 0)
            {
                lastError = "No questions returned by AI.";
                continue;
            }

            validQuestions = ExtractValidTopicChatQuestions(parsed.Questions, normMode);
            if (validQuestions.Count > 0)
                break;

            lastError = "No valid questions could be parsed from AI output.";
        }

        if (parsed is null || validQuestions.Count == 0)
            return new(false, 0, null, null, 0, lastError ?? "No questions returned by AI.");

        var subject = ClampTopicText(!string.IsNullOrWhiteSpace(preferredSubject) ? preferredSubject : parsed.SubjectName, QuizRules.NameMax, "General Study");
        var topicName = lockTopicToInput && !string.IsNullOrWhiteSpace(topic)
            ? ClampTopicText(topic, QuizRules.NameMax, "Study Topic")
            : ClampTopicText(parsed.TopicName, QuizRules.NameMax, ClampTopicText(topic, QuizRules.NameMax, "Study Topic"));
        var title = ClampTopicText(parsed.QuizTitle, QuizRules.TitleMax, topicName);

        var quiz = new QuizInput
        {
            Title = title,
            Description = ClampTopicText(parsed.Description, QuizRules.DescriptionMax, ""),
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

    private static string BuildTopicChatSystemPrompt(string normMode, int count, string lang)
    {
        if (normMode == "multiple_choice")
        {
            return $$"""
                You are TaraOwl, TaraQuiz's study quiz generator.
                Create an accurate, well-structured Multiple Choice study quiz on the requested topic.

                RULES:
                1. Language: Write all questions, choices, and explanations in {{lang}} (unless the topic explicitly requests English or Filipino).
                2. Identify an appropriate concise SubjectName (max 80 chars) and concise TopicName (max 80 chars).
                3. Create EXACTLY {{count}} MultipleChoice questions ONLY. Never create Identification or open-ended questions.
                4. Every question MUST have exactly 4 distinct, plausible choices and an integer "correctIndex" (0, 1, 2, or 3).
                5. If the topic uses math/science formulas, write clean readable equations (e.g. `x = (-b +/- sqrt(b^2 - 4ac)) / (2a)`, `pi * r^2`) instead of noisy `$...$` LaTeX.

                Return STRICT JSON only:
                {
                  "subjectName": "string",
                  "topicName": "string",
                  "quizTitle": "string (max 100 chars)",
                  "description": "string (1 short sentence)",
                  "questions": [
                    {
                      "type": "MultipleChoice",
                      "text": "string",
                      "choices": ["Choice A", "Choice B", "Choice C", "Choice D"],
                      "correctIndex": 0,
                      "explanation": "string (1 short sentence)"
                    }
                  ]
                }
                """;
        }

        if (normMode == "identification")
        {
            return $$"""
                You are TaraOwl, TaraQuiz's study quiz generator.
                Create an accurate, well-structured Identification study quiz on the requested topic.

                RULES:
                1. Language: Write all questions and explanations in {{lang}} (unless the topic explicitly requests English or Filipino).
                2. Identify an appropriate concise SubjectName (max 80 chars) and concise TopicName (max 80 chars).
                3. Create EXACTLY {{count}} Identification questions ONLY.
                4. CRITICAL FOR IDENTIFICATION QUESTIONS: Every "answer" MUST be STRICTLY 1 to 2 words ONLY (under 35 characters — e.g. a name, year, acronym, keyword, exact term, or concise formula). NEVER use a long phrase or full sentence.
                5. If the topic uses math/science formulas, write clean readable equations instead of noisy `$...$` LaTeX.

                Return STRICT JSON only:
                {
                  "subjectName": "string",
                  "topicName": "string",
                  "quizTitle": "string (max 100 chars)",
                  "description": "string (1 short sentence)",
                  "questions": [
                    {
                      "type": "Identification",
                      "text": "string",
                      "answer": "short 1-2 word answer",
                      "explanation": "string (1 short sentence)"
                    }
                  ]
                }
                """;
        }

        return $$"""
            You are TaraOwl, TaraQuiz's study quiz generator.
            Create an accurate, well-structured study quiz on the requested topic.

            RULES:
            1. Language: Write all questions, choices, and explanations in {{lang}} (unless the topic explicitly requests English or Filipino).
            2. Identify an appropriate concise SubjectName (max 80 chars, e.g. "Philippine History", "C# Programming") and concise TopicName (max 80 chars).
            3. Create {{count}} questions mixing roughly half MultipleChoice and half Identification.
            4. CRITICAL FOR IDENTIFICATION QUESTIONS: Every Identification "answer" MUST be STRICTLY 1 to 2 words ONLY (under 35 characters — e.g. a name, year, acronym, keyword, exact term, or concise formula). NEVER use a long phrase or full sentence.
            5. For MultipleChoice, provide 4 unique, plausible choices and set "correctIndex" (0..3).
            6. If the topic uses math/science formulas, write clean readable equations (e.g. `x = (-b +/- sqrt(b^2 - 4ac)) / (2a)`, `pi * r^2`) instead of noisy `$...$` LaTeX.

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
    }

    private static List<QuestionInput> ExtractValidTopicChatQuestions(
        IEnumerable<TopicChatQuestionJson> items,
        string normMode)
    {
        var validQuestions = new List<QuestionInput>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var gq in items)
        {
            var qText = ClampTopicText(gq.Text, QuizRules.QuestionMax, "");
            if (qText.Length < 4 || !seen.Add(qText.ToLowerInvariant())) continue;

            var wantId = normMode == "identification" ||
                         (normMode == "both" && IsIdentificationType(gq.Type, gq.Choices));

            if (wantId)
            {
                var ans = ClampTopicText(gq.Answer, QuizRules.AnswerMax, "");
                if (string.IsNullOrWhiteSpace(ans) || !ans.Any(char.IsLetterOrDigit)) continue;
                validQuestions.Add(new QuestionInput
                {
                    Type = QuestionType.Identification,
                    Text = qText,
                    Answer = ans,
                    Explanation = ClampTopicText(gq.Explanation, QuizRules.ExplanationMax, ""),
                    SourcePassage = "[TaraOwl AI]"
                });
            }
            else
            {
                var originalChoices = (gq.Choices ?? new List<string>())
                    .Select(c => ClampTopicText(c, QuizRules.ChoiceMax, ""))
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .ToList();

                var rawChoices = originalChoices
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(QuizRules.MaxChoices)
                    .ToList();

                if (rawChoices.Count < QuizRules.MinChoices) continue;

                var idx = ResolveCorrectChoiceIndex(originalChoices, rawChoices, gq.CorrectIndex, gq.Answer);
                validQuestions.Add(new QuestionInput
                {
                    Type = QuestionType.MultipleChoice,
                    Text = qText,
                    Choices = rawChoices.Select(c => new ChoiceInput { Text = c }).ToList(),
                    Correct = idx,
                    Explanation = ClampTopicText(gq.Explanation, QuizRules.ExplanationMax, ""),
                    SourcePassage = "[TaraOwl AI]"
                });
            }
        }

        return validQuestions;
    }

    private static string ClampTopicText(string? text, int max, string fallback)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return fallback;
        return t.Length > max ? t[..max].TrimEnd() : t;
    }

    private sealed class TopicChatQuizJson
    {
        public string? SubjectName { get; set; }
        public string? TopicName { get; set; }
        public string? QuizTitle { get; set; }
        public string? Description { get; set; }
        public List<TopicChatQuestionJson> Questions { get; set; } = new();
    }

    private sealed class TopicChatQuestionJson
    {
        public string Type { get; set; } = "MultipleChoice";
        public string Text { get; set; } = "";
        public List<string>? Choices { get; set; }
        public int? CorrectIndex { get; set; }
        public string? Answer { get; set; }
        public string? Explanation { get; set; }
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

    // -----------------------------------------------------------------------
    // TaraOwl Chat Direct Topic Quiz Generation (1 AI call)
    // -----------------------------------------------------------------------
    public async Task<ChatQuizCreateResult> GenerateSingleQuizFromChatAsync(
        string userId,
        string topic,
        string? preferredSubject,
        int questionCount,
        string questionMode,
        string uiLang,
        CancellationToken ct = default)
    {
        var isPh = string.Equals(uiLang, "ph", StringComparison.OrdinalIgnoreCase);

        var (used, dailyLimit, isGuest) = await _router.GetDailyAiCallQuotaAsync(userId);
        if (used >= dailyLimit)
        {
            return new(false, 0, null, null, 0,
                isGuest
                    ? (isPh ? $"Naabot mo na ang Guest limit ({dailyLimit} AI calls)." : $"Guest limit reached ({dailyLimit} AI calls).")
                    : (isPh ? $"Naubos na ang AI calls mo ngayon ({dailyLimit}/{dailyLimit}). Bumalik bukas (12:00 AM Manila time)." : $"AI calls exhausted ({dailyLimit}/{dailyLimit}). Come back tomorrow (12:00 AM Manila time)."));
        }

        var (_, guestLimit) = await _quizzes.GetQuizQuotaAsync(userId);
        if (guestLimit is int gl)
        {
            var (curCount, _) = await _quizzes.GetQuizQuotaAsync(userId);
            if (curCount >= gl)
                return new(false, 0, null, null, 0,
                    isPh ? $"Guest accounts ay hanggang {gl} quizzes lang." : $"Guest accounts can save up to {gl} quizzes.");
        }

        var count = Math.Clamp(questionCount, 5, Math.Min(25, QuizRules.MaxQuestions));
        var normMode = NormalizeQuestionMode(questionMode);
        var lang = DetectLanguageOverride(topic) ?? (isPh ? "Filipino" : "English");
        var sys = BuildTopicChatSystemPrompt(normMode, count, lang);

        var user = $"Topic request: {topic}\nPreferred subject (if any): {preferredSubject ?? "auto"}";
        var res = await _router.CompleteChatJsonAsync(userId, sys, Array.Empty<ChatTurn>(), user, "[chat] ", ct);
        if (!res.Ok)
            return new(false, 0, null, null, 0, res.Error ?? "Could not generate quiz right now.");

        var parsed = ParseGeneratedQuizResponse(res.Json, normMode);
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
    // Full-Coverage Parallel Job Runner (Prose + Tables + Formulas + Detected Figure Text)
    // -----------------------------------------------------------------------
    private async Task RunJobAsync(
        int jobId,
        string userId,
        string fileName,
        string fullText,
        string instruction,
        string fallbackUiLang,
        string questionMode)
    {
        var createdIds = new List<int>();
        string? subjectName = null;
        var isPh = string.Equals(fallbackUiLang, "ph", StringComparison.OrdinalIgnoreCase);

        try
        {
            var cfg = _options.CurrentValue;

            // Step 1: Parallel Vision OCR + Text-vs-Photo + Math Formula Detection for PDF Figures
            if (PendingJobImages.TryRemove(jobId, out var images) && images.Count > 0)
            {
                await UpdateJobAsync(jobId, "running",
                    isPh
                        ? $"Binabasa at sinusuri ang {images.Count} image(s)/figures sa PDF…"
                        : $"Scanning {images.Count} embedded figure/code image(s) from your PDF...",
                    null);

                var visionItems = await _router.TranscribePdfImagesAsync(userId, images, fallbackUiLang);
                if (visionItems.Count > 0)
                    fullText = PdfTextExtractor.MergeVisionTranscriptions(fullText, visionItems);
            }

            // Strip bibliography and purely visual textless photos (keep tables, math formulas & [FIGURE_TEXT] figures!)
            var quizReadyText = StripVisualOnlyFigures(StripTrailingReferencesBlock(fullText));

            if (quizReadyText.Count(char.IsLetterOrDigit) < PdfTextExtractor.MinReadableChars)
            {
                await UpdateJobAsync(jobId, "failed",
                    isPh ? "Walang sapat na teksto na makuha mula sa file." : "Not enough readable study text was found in this file.",
                    null);
                return;
            }

            await UpdateJobAsync(jobId, "running",
                isPh ? "Inaayos ang mga paksa para sakop lahat ng notes, tables, at figures…" : "Organizing full document coverage (text, tables, formulas & figures)...",
                null);

            var (existingQuizCount, guestLimit) = await _quizzes.GetQuizQuotaAsync(userId);
            var maxAllowedBatches = Math.Clamp(cfg.MaxBatchesPerUpload > 0 ? cfg.MaxBatchesPerUpload : 28, 1, 30);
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
            var chunks = SplitFullCoverageChunks(quizReadyText, maxBatches);
            if (chunks.Count == 0)
            {
                await UpdateJobAsync(jobId, "failed", "No study text chunks available.", null);
                return;
            }

            var language = DetectLanguageOverride(instruction) ?? DetectSimpleLanguage(quizReadyText, fallbackUiLang);
            var canonicalSubject = ExtractSubjectFromInstruction(instruction)
                ?? GuessDocumentSubject(quizReadyText, fileName);

            await UpdateJobAsync(jobId, "running",
                isPh
                    ? $"Sabay-sabay na ginagawa ang {chunks.Count} quiz(zes) (mabilis na full coverage)…"
                    : $"Creating {chunks.Count} quiz(zes) in parallel (covering prose, tables, formulas & figures)...",
                new JobResponsePayload(canonicalSubject, createdIds));

            var results = new (QuizInput? Quiz, string? DetectedSubject, string? Error)[chunks.Count];
            using var gate = new SemaphoreSlim(4, 4);
            var completedChunks = 0;
            var totalGeneratedQs = 0;

            var tasks = Enumerable.Range(0, chunks.Count).Select(async idx =>
            {
                await gate.WaitAsync();
                try
                {
                    var targetCount = Math.Clamp(
                        (int)Math.Ceiling(chunks[idx].Length / 240.0),
                        Math.Max(8, cfg.MinQuestionsPerBatch),
                        16);
                    targetCount = Math.Min(targetCount, QuizRules.MaxQuestions);

                    results[idx] = await GenerateVerifiedChunkQuizAsync(
                        userId,
                        canonicalSubject,
                        language,
                        chunks[idx],
                        idx + 1,
                        chunks.Count,
                        targetCount,
                        quizReadyText,
                        instruction,
                        questionMode);

                    var doneNow = Interlocked.Increment(ref completedChunks);
                    var qsNow = Interlocked.Add(ref totalGeneratedQs, results[idx].Quiz?.Questions.Count ?? 0);
                    await UpdateJobAsync(jobId, "running",
                        isPh
                            ? $"Natapos ang {doneNow} ng {chunks.Count} topics ({qsNow} Qs ready)…"
                            : $"Completed {doneNow} of {chunks.Count} topics ({qsNow} Qs ready)...",
                        new JobResponsePayload(canonicalSubject ?? "Study Notes", createdIds));
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks);

            // Recovery pass: if any chunk (e.g. Part 2) failed during parallel burst, retry it cleanly once so NO Part disappears!
            for (var idx = 0; idx < results.Length; idx++)
            {
                if (results[idx].Quiz is { Questions.Count: > 0 })
                    continue;

                var (uCheck, lCheck, _) = await _router.GetDailyAiCallQuotaAsync(userId);
                if (uCheck >= lCheck) break;

                results[idx] = await GenerateVerifiedChunkQuizAsync(
                    userId,
                    canonicalSubject,
                    language,
                    chunks[idx],
                    idx + 1,
                    chunks.Count,
                    Math.Max(8, cfg.MinQuestionsPerBatch),
                    quizReadyText,
                    instruction,
                    questionMode);
            }

            // Force ONE canonical subject across ALL created quizzes so Library never splits them!
            subjectName = canonicalSubject
                ?? results.Select(r => r.DetectedSubject).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                ?? "Study Notes";
            subjectName = Clamp(subjectName, QuizRules.NameMax, "Study Notes");

            var globalSeenQuestions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? lastBatchError = null;

            for (var i = 0; i < results.Length; i++)
            {
                var r = results[i];
                if (r.Error is not null) lastBatchError = r.Error;
                if (r.Quiz is null || r.Quiz.Questions.Count == 0) continue;

                // Deduplicate identical questions across parallel chunks
                var deduped = r.Quiz.Questions
                    .Where(q => globalSeenQuestions.Add(NormalizeForMatch(q.Text)))
                    .ToList();

                if (deduped.Count == 0) continue;
                r.Quiz.Questions = deduped;
                r.Quiz.IsNewSubject = true;
                r.Quiz.NewSubjectName = subjectName;

                var quizId = await _quizzes.SaveAsync(userId, r.Quiz);
                createdIds.Add(quizId);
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
                    ? $"Tapos na! Nakagawa ng {createdIds.Count} quiz(zes) sa {subjectName}."
                    : $"Done! Created {createdIds.Count} quiz(zes) under {subjectName}.",
                new JobResponsePayload(subjectName, createdIds));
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
        string questionMode)
    {
        var normSource = NormalizeForMatch(fullText);
        var compactSource = ToCompactAlnum(normSource);
        var collected = new List<QuestionInput>();
        var localSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? detectedSubject = knownSubject;
        string? topicName = null;
        string? quizTitle = null;
        string? description = null;
        string? lastError = "Failed to generate valid questions.";

        var minAcceptable = Math.Max(5, targetCount / 2);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var needed = Math.Max(4, targetCount - collected.Count);
            var remainingMode = DetermineAttemptMode(questionMode, collected);
            var modePrompt = GetQuestionModePrompt(remainingMode, needed);

            var existingFocus = collected.Count > 0
                ? $"You already generated {collected.Count} questions; now generate {needed} MORE questions covering DIFFERENT facts, tables, formulas, syntax, and [FIGURE_TEXT] blocks from this SOURCE TEXT that were not tested yet."
                : "Cover EVERY topic, definition, syntax rule, math/science formula, pipe-delimited comparison TABLE row, AND every [FIGURE_TEXT] code/diagram image present in this SOURCE TEXT chunk.";

            var subjectRule = string.IsNullOrWhiteSpace(knownSubject)
                ? "Identify ONE overarching \"subjectName\" (max 60 chars, e.g. \"Delegates and Events\", \"Calculus\") and a clear \"topicName\" for this section."
                : $"ALWAYS set \"subjectName\" EXACTLY to \"{knownSubject}\" and pick a clear \"topicName\" (max 60 chars) for this section.";

            var sys = $$"""
                You are TaraQuiz's strict study quiz generator.
                CRITICAL ACCURACY & FULL-COVERAGE RULES:
                1. Use ONLY facts, prose, tables, formulas, and [FIGURE_TEXT ...] blocks explicitly present in the SOURCE TEXT. Do NOT invent outside trivia.
                2. {{existingFocus}}
                3. TABLES, FORMULAS & FIGURES RULE:
                   - Whenever the SOURCE TEXT includes pipe-separated tables (e.g. "DELEGATES | INTERFACES"), create comparison/feature questions from those table rows.
                   - Whenever the SOURCE TEXT includes math/science formulas or equations, ask about formulas, variable meanings, units, or short calculations cleanly (use readable ASCII/Unicode math like `a^2 + b^2 = c^2`, `(-b +/- sqrt(b^2 - 4ac)) / (2a)`, `pi * r^2`; avoid noisy `$...$` LaTeX).
                   - Whenever the SOURCE TEXT includes `[FIGURE_TEXT IMG_k ...]` blocks (code screenshots, formulas, diagrams with labels, or table images), test the class names, delegate/event signatures, methods, operators (`+=`, `-=`), formulas, or outputs shown inside them!
                   - If a marker says `[FIGURE_VISUAL ... kind=photo]` (a plain textless illustration/photo), do NOT invent code or text for it.
                4. {{subjectRule}}
                5. Language: Write all questions, choices, and explanations in {{language}}.
                6. {{modePrompt}}
                7. CRITICAL FOR IDENTIFICATION QUESTIONS: Every Identification "answer" MUST be STRICTLY 1 to 2 words ONLY (under 35 characters — e.g. a single class/method name, keyword like `delegate`, symbol like `+=`, author like `Harwani`, or concise math formula). NEVER output a 3+ word sentence or phrase for Identification.
                8. Every question MUST include "sourcePassage": an EXACT short verbatim snippet (15 to 220 characters) copied from the SOURCE TEXT (prose, table row, formula, or `[FIGURE_TEXT]` code) that proves the answer.
                9. For MultipleChoice, set "correctIndex" (0..3) and ensure all 4 choices are unique and plausible from the text.
                10. Avoid repeating any of these already-asked questions: {{string.Join(" | ", localSeen.Take(24))}}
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

            var parsed = ParseGeneratedQuizResponse(res.Json, remainingMode);
            if (parsed is null || parsed.Questions.Count == 0)
            {
                lastError = $"{res.Provider} returned invalid or empty JSON.";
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

            var ungroundedFallback = new List<QuestionInput>();
            foreach (var gq in parsed.Questions)
            {
                if (string.IsNullOrWhiteSpace(gq.Text))
                    continue;

                var qNorm = NormalizeForMatch(gq.Text);
                if (!localSeen.Add(qNorm))
                    continue;

                var qInput = BuildQuestionInput(gq, questionMode);
                if (qInput is null)
                    continue;

                if (!string.IsNullOrWhiteSpace(gq.SourcePassage) &&
                    PassageExistsInSource(gq.SourcePassage, normSource, compactSource))
                {
                    collected.Add(qInput);
                }
                else
                {
                    ungroundedFallback.Add(qInput);
                }
            }

            // Never drop an entire quiz part if all generated questions failed overly strict text matching
            if (collected.Count == 0 && ungroundedFallback.Count > 0)
                collected.AddRange(ungroundedFallback);

            var mcCount = collected.Count(q => q.Type == QuestionType.MultipleChoice);
            var idCount = collected.Count(q => q.Type == QuestionType.Identification);
            var balancedOk = questionMode != "both" || (mcCount >= 2 && idCount >= 2);
            if (collected.Count >= minAcceptable && balancedOk)
                break;

            var (curUsed, curLimit, _) = await _router.GetDailyAiCallQuotaAsync(userId);
            if (curUsed >= curLimit)
                break;
        }

        if (collected.Count == 0)
            return (null, detectedSubject, lastError);

        if (collected.Count > QuizRules.MaxQuestions)
            collected = collected.Take(QuizRules.MaxQuestions).ToList();

        var finalSubject = Clamp(knownSubject ?? detectedSubject, QuizRules.NameMax, "Study Notes");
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

    // -----------------------------------------------------------------------
    // Resilient JSON Parsing Helpers (Handles alternate LLM field names & shapes)
    // -----------------------------------------------------------------------
    private static TopicChatQuizJson? ParseTopicChatResponse(string rawJson, string normMode)
    {
        var direct = TryDeserializeJson<TopicChatQuizJson>(rawJson, TopicChatJsonOpts);
        if (direct is { Questions.Count: > 0 })
            return direct;

        var extracted = ExtractQuizDataViaJsonDocument(rawJson, normMode);
        if (extracted is null || extracted.Questions.Count == 0)
            return direct;

        return new TopicChatQuizJson
        {
            SubjectName = extracted.SubjectName ?? direct?.SubjectName,
            TopicName = extracted.TopicName ?? direct?.TopicName,
            QuizTitle = extracted.QuizTitle ?? direct?.QuizTitle,
            Description = extracted.Description ?? direct?.Description,
            Questions = extracted.Questions.Select(q => new TopicChatQuestionJson
            {
                Type = q.Type,
                Text = q.Text,
                Choices = q.Choices,
                CorrectIndex = q.CorrectIndex,
                Answer = q.Answer,
                Explanation = q.Explanation
            }).ToList()
        };
    }

    private static GeneratedChatQuizJson? ParseGeneratedQuizResponse(string rawJson, string normMode)
    {
        var direct = TryDeserializeJson<GeneratedChatQuizJson>(rawJson, JsonOpts);
        if (direct is { Questions.Count: > 0 })
            return direct;

        var extracted = ExtractQuizDataViaJsonDocument(rawJson, normMode);
        if (extracted is null || extracted.Questions.Count == 0)
            return direct;

        return extracted;
    }

    private static GeneratedChatQuizJson? ExtractQuizDataViaJsonDocument(string rawJson, string normMode)
    {
        var slice = ExtractJsonSlice(rawJson);
        if (string.IsNullOrWhiteSpace(slice)) return null;

        try
        {
            using var doc = JsonDocument.Parse(slice, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            var root = doc.RootElement;
            JsonElement metaSource = root.ValueKind == JsonValueKind.Object ? root : default;
            JsonElement qArray = default;

            if (root.ValueKind == JsonValueKind.Array)
            {
                qArray = root;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (!TryFindQuestionArray(root, out qArray))
                {
                    foreach (var wrapperName in new[] { "quiz", "data", "result", "payload", "response" })
                    {
                        if (TryGetPropertyIgnoreCase(root, wrapperName, out var inner) &&
                            inner.ValueKind == JsonValueKind.Object)
                        {
                            metaSource = inner;
                            if (TryFindQuestionArray(inner, out qArray))
                                break;
                        }
                    }
                }
            }

            if (qArray.ValueKind != JsonValueKind.Array)
                return null;

            var result = new GeneratedChatQuizJson
            {
                SubjectName = metaSource.ValueKind == JsonValueKind.Object
                    ? ReadStringProp(metaSource, "subjectName", "subject_name", "subject", "course")
                    : null,
                TopicName = metaSource.ValueKind == JsonValueKind.Object
                    ? ReadStringProp(metaSource, "topicName", "topic_name", "topic")
                    : null,
                QuizTitle = metaSource.ValueKind == JsonValueKind.Object
                    ? ReadStringProp(metaSource, "quizTitle", "quiz_title", "title", "name")
                    : null,
                Description = metaSource.ValueKind == JsonValueKind.Object
                    ? ReadStringProp(metaSource, "description", "summary", "desc")
                    : null
            };

            foreach (var item in qArray.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;

                var text = ReadStringProp(item, "text", "question", "questionText", "question_text", "prompt", "stem", "q");
                if (string.IsNullOrWhiteSpace(text)) continue;

                var choices = ReadChoicesList(item);
                var rawType = ReadStringProp(item, "type", "questionType", "question_type", "kind");
                var defaultType = normMode == "identification" || (normMode == "both" && choices.Count < QuizRules.MinChoices)
                    ? "Identification"
                    : "MultipleChoice";

                var resolvedType = string.IsNullOrWhiteSpace(rawType) ? defaultType : rawType;
                var answer = ReadStringProp(item, "answer", "correctAnswer", "correct_answer", "expectedAnswer", "solution");
                var correctIdx = ReadCorrectIndex(item, choices, answer);

                result.Questions.Add(new GeneratedQuestionJson
                {
                    Type = resolvedType,
                    Text = text,
                    Choices = choices.Count > 0 ? choices : null,
                    CorrectIndex = correctIdx,
                    Answer = answer,
                    Explanation = ReadStringProp(item, "explanation", "rationale", "reason", "feedback"),
                    SourcePassage = ReadStringProp(item, "sourcePassage", "source_passage", "passage", "reference") ?? ""
                });
            }

            return result;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryFindQuestionArray(JsonElement obj, out JsonElement array)
    {
        foreach (var key in new[] { "questions", "items", "quizQuestions", "quiz_questions", "mcqs", "cards" })
        {
            if (TryGetPropertyIgnoreCase(obj, key, out var prop) && prop.ValueKind == JsonValueKind.Array)
            {
                array = prop;
                return true;
            }
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0)
            {
                array = prop.Value;
                return true;
            }
        }

        array = default;
        return false;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value))
                return true;

            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? ReadStringProp(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGetPropertyIgnoreCase(obj, name, out var val)) continue;
            if (val.ValueKind == JsonValueKind.String)
            {
                var s = val.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }
            else if (val.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            {
                return val.ToString();
            }
        }

        return null;
    }

    private static List<string> ReadChoicesList(JsonElement obj)
    {
        var list = new List<string>();
        foreach (var key in new[] { "choices", "options", "answers", "alternatives" })
        {
            if (!TryGetPropertyIgnoreCase(obj, key, out var val)) continue;

            if (val.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in val.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String)
                    {
                        var s = el.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(s)) list.Add(s);
                    }
                    else if (el.ValueKind == JsonValueKind.Object)
                    {
                        var s = ReadStringProp(el, "text", "label", "value", "option", "choice", "name");
                        if (!string.IsNullOrEmpty(s)) list.Add(s);
                    }
                    else if (el.ValueKind == JsonValueKind.Number)
                    {
                        list.Add(el.ToString());
                    }
                }
                if (list.Count > 0) return list;
            }
            else if (val.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in val.EnumerateObject())
                {
                    var s = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString()?.Trim()
                        : prop.Value.ToString();
                    if (!string.IsNullOrEmpty(s)) list.Add(s);
                }
                if (list.Count > 0) return list;
            }
        }

        return list;
    }

    private static int? ReadCorrectIndex(JsonElement obj, List<string> choices, string? answerText)
    {
        foreach (var key in new[] { "correctIndex", "correct_index", "answerIndex", "answer_index", "correctOptionIndex", "correctOption", "correct_option", "correct", "rightAnswer" })
        {
            if (!TryGetPropertyIgnoreCase(obj, key, out var val)) continue;

            if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var num))
                return num;

            if (val.ValueKind == JsonValueKind.String)
            {
                var raw = val.GetString()?.Trim();
                if (string.IsNullOrEmpty(raw)) continue;

                if (int.TryParse(raw, out var parsedNum))
                    return parsedNum;

                var letterMatch = Regex.Match(raw, @"^(?:option|choice)?\s*([A-Da-d])[\.\):]?$", RegexOptions.IgnoreCase);
                if (letterMatch.Success)
                    return char.ToUpperInvariant(letterMatch.Groups[1].Value[0]) - 'A';

                var matchIdx = choices.FindIndex(c => c.Equals(raw, StringComparison.OrdinalIgnoreCase));
                if (matchIdx >= 0) return matchIdx;
            }
        }

        if (!string.IsNullOrWhiteSpace(answerText) && choices.Count > 0)
        {
            var trimmed = answerText.Trim();
            var letterMatch = Regex.Match(trimmed, @"^(?:option|choice)?\s*([A-Da-d])[\.\):]?$", RegexOptions.IgnoreCase);
            if (letterMatch.Success)
            {
                var li = char.ToUpperInvariant(letterMatch.Groups[1].Value[0]) - 'A';
                if (li >= 0 && li < choices.Count) return li;
            }

            var exactIdx = choices.FindIndex(c => c.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (exactIdx >= 0) return exactIdx;
        }

        return null;
    }

    private static string? ExtractJsonSlice(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var objStart = raw.IndexOf('{');
        var arrStart = raw.IndexOf('[');
        if (objStart < 0 && arrStart < 0) return null;

        var useArray = arrStart >= 0 && (objStart < 0 || arrStart < objStart);
        if (useArray)
        {
            var arrEnd = raw.LastIndexOf(']');
            return arrEnd > arrStart ? raw[arrStart..(arrEnd + 1)] : null;
        }

        var objEnd = raw.LastIndexOf('}');
        return objEnd > objStart ? raw[objStart..(objEnd + 1)] : null;
    }

    private static int ResolveCorrectChoiceIndex(
        List<string> originalChoices,
        List<string> dedupedChoices,
        int? rawCorrectIndex,
        string? answerFallback)
    {
        if (rawCorrectIndex is int ci && ci >= 0 && ci < originalChoices.Count)
        {
            var origText = originalChoices[ci].Trim();
            var mapped = dedupedChoices.FindIndex(c => c.Equals(origText, StringComparison.OrdinalIgnoreCase));
            if (mapped >= 0) return mapped;
        }

        if (!string.IsNullOrWhiteSpace(answerFallback))
        {
            var trimmed = answerFallback.Trim();
            var matched = dedupedChoices.FindIndex(c => c.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (matched >= 0) return matched;
        }

        return 0;
    }

    private static bool IsIdentificationType(string? rawType, List<string>? choices)
    {
        if (!string.IsNullOrWhiteSpace(rawType))
        {
            if (rawType.Contains("ident", StringComparison.OrdinalIgnoreCase) ||
                rawType.Equals("id", StringComparison.OrdinalIgnoreCase) ||
                rawType.Contains("short", StringComparison.OrdinalIgnoreCase) ||
                rawType.Contains("fill", StringComparison.OrdinalIgnoreCase))
                return true;

            if (rawType.Contains("mult", StringComparison.OrdinalIgnoreCase) ||
                rawType.Equals("mc", StringComparison.OrdinalIgnoreCase) ||
                rawType.Equals("mcq", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return choices is null || choices.Count < QuizRules.MinChoices;
    }

    private static T? TryDeserializeJson<T>(string json, JsonSerializerOptions opts) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, opts);
        }
        catch
        {
            var start = json.IndexOf('{');
            var end = json.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                try
                {
                    return JsonSerializer.Deserialize<T>(json[start..(end + 1)], opts);
                }
                catch { }
            }
            return null;
        }
    }

    private static string DetermineAttemptMode(string requestedMode, List<QuestionInput> collected)
    {
        if (requestedMode != "both" || collected.Count == 0)
            return requestedMode;

        var mcCount = collected.Count(q => q.Type == QuestionType.MultipleChoice);
        var idCount = collected.Count(q => q.Type == QuestionType.Identification);

        if (idCount < 3 && mcCount >= 3) return "identification";
        if (mcCount < 3 && idCount >= 3) return "multiple_choice";
        return "both";
    }

    private static string NormalizeQuestionMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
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
        var idCount = Math.Max(3, count - mcCount);
        return $"Generate {count} questions TOTAL: {mcCount} \"MultipleChoice\" questions (with 4 distinct choices each) AND {idCount} \"Identification\" questions (with strictly 1 to 2 word exact answers each). Do NOT output only 1 of each.";
    }

    private static QuestionInput? BuildQuestionInput(GeneratedQuestionJson gq, string questionMode)
    {
        var isId = IsIdentificationType(gq.Type, gq.Choices);
        if (questionMode == "multiple_choice" && isId) return null;
        if (questionMode == "identification" && !isId) return null;

        var passage = Clamp(gq.SourcePassage, 500, "");
        var explanation = Clamp(gq.Explanation ?? "", QuizRules.ExplanationMax, "");
        var qText = Clamp(gq.Text, QuizRules.QuestionMax, "");

        if (isId)
        {
            var ans = Clamp(gq.Answer ?? "", QuizRules.AnswerMax, "");
            if (string.IsNullOrWhiteSpace(ans) || !ans.Any(char.IsLetterOrDigit)) return null;

            var isMathOrCode = ans.IndexOfAny(new[] { '=', '+', '*', '/', '^', '√', '(', ')', '<', '>' }) >= 0;
            var words = ans.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (isMathOrCode)
            {
                if (ans.Length > 55 || words.Length > 10)
                    return null;
            }
            else if (words.Length > 3 || (words.Length == 3 && ans.Length > 24) || ans.Length > 35)
            {
                return null;
            }

            return new QuestionInput
            {
                Type = QuestionType.Identification,
                Text = qText,
                Answer = ans,
                Explanation = explanation,
                SourcePassage = passage
            };
        }

        var originalChoices = (gq.Choices ?? new List<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => Clamp(c, QuizRules.ChoiceMax, ""))
            .ToList();

        var choices = originalChoices
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(QuizRules.MaxChoices)
            .ToList();

        if (choices.Count < QuizRules.MinChoices) return null;

        var mappedIndex = ResolveCorrectChoiceIndex(originalChoices, choices, gq.CorrectIndex, gq.Answer);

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

    private static bool PassageExistsInSource(string passage, string normalizedSource, string compactSource)
    {
        var normPassage = NormalizeForMatch(passage);
        if (normPassage.Length < 4) return false;
        if (normalizedSource.Contains(normPassage, StringComparison.Ordinal)) return true;

        var compactPassage = ToCompactAlnum(normPassage);
        if (compactPassage.Length >= 4 && compactSource.Contains(compactPassage, StringComparison.Ordinal))
            return true;

        if (compactPassage.Length >= 20)
        {
            for (var i = 0; i <= compactPassage.Length - 16; i += 6)
            {
                var window = compactPassage.Substring(i, 16);
                if (compactSource.Contains(window, StringComparison.Ordinal))
                    return true;
            }
        }

        var words = normPassage.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 3)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (words.Count >= 2)
        {
            var hits = words.Count(w => normalizedSource.Contains(w, StringComparison.Ordinal) ||
                                        compactSource.Contains(w, StringComparison.Ordinal));
            if (hits >= Math.Ceiling(words.Count * 0.50))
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

    private static string ToCompactAlnum(string normalized)
    {
        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string StripVisualOnlyFigures(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var s = Regex.Replace(
            text,
            @"(?im)^\s*(?:\[ImageRef:[^\r\n]*\]\s*\r?\n)?\[FIGURE_VISUAL\b[\s\S]*?\[/FIGURE\]\s*",
            "");
        return Regex.Replace(s, @"\n{3,}", "\n\n").Trim();
    }

    private static string StripTrailingReferencesBlock(string text)
    {
        var match = Regex.Match(
            text,
            @"(?im)^\s*(?:REFERENCES?|REFERENCE\s+LIST|BIBLIOGRAPHY|WORKS\s+CITED|FURTHER\s+READING|MGA\s+SANGGUNIAN)\s*:?\s*$",
            RegexOptions.Multiline);
        if (!match.Success || match.Index < text.Length * 0.35)
            return text;
        return text[..match.Index].Trim();
    }

    private static bool IsCourseCodeOrHeaderNoise(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length < 4) return true;
        if (trimmed.StartsWith("[Page ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("[ImageRef:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("[FIGURE_", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("[/", StringComparison.OrdinalIgnoreCase))
            return true;

        if (Regex.IsMatch(trimmed, @"^[A-Z]{2,6}\s*[-_]?\s*\d{2,5}[A-Z]?$", RegexOptions.IgnoreCase))
            return true;
        if (Regex.IsMatch(trimmed, @"^(?:\d+\s+)?(?:handout|module|lecture|chapter|unit|week|lesson)\s*#?\d*\b", RegexOptions.IgnoreCase))
            return true;
        if (Regex.IsMatch(trimmed, @"^page\s+\d+(?:\s+of\s+\d+)?$", RegexOptions.IgnoreCase))
            return true;
        if (Regex.IsMatch(trimmed, @"^[\d\W]+$"))
            return true;

        var lower = trimmed.ToLowerInvariant();
        return lower.Contains('@') ||
               lower.Contains("property of") ||
               lower.Contains("student.feedback") ||
               lower.Contains("all rights reserved") ||
               lower.Contains("http://") ||
               lower.Contains("https://") ||
               lower.Contains("www.") ||
               lower == "sti";
    }

    private static string? ExtractSubjectFromInstruction(string? instruction)
    {
        if (string.IsNullOrWhiteSpace(instruction)) return null;
        var m = Regex.Match(instruction, @"(?:^|\n|\.\s*)Subject:\s*([^.\r\n]{3,80})", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var val = m.Groups[1].Value.Trim(' ', '.', ':', '"', '\'');
        if (IsCourseCodeOrHeaderNoise(val) || val.Count(char.IsLetter) < 3)
            return null;
        return Clamp(val, QuizRules.NameMax, "Study Notes");
    }

    private static string? GuessDocumentSubject(string fullText, string? fileName)
    {
        var lines = fullText.Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => Regex.Replace(l.Trim(), @"\s+", " "))
            .Take(40);

        foreach (var raw in lines)
        {
            var line = raw.Trim('•', '-', '–', '—', '*', '#', ':', '.', ' ', '\t');
            if (IsCourseCodeOrHeaderNoise(line)) continue;

            line = Regex.Replace(line, @"^(?:[A-Z]|[IVX]+|\d+(?:\.\d+)*)[.)]\s+", "").Trim();
            if (line.Length < 5 || line.Length > 68) continue;
            if (IsCourseCodeOrHeaderNoise(line)) continue;
            if (line.Count(char.IsLetter) < 4 || line.EndsWith('.')) continue;
            if (line.Contains("db.") || line.Contains('{') || line.Contains('}') || line.Contains(';')) continue;

            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length is >= 2 and <= 9)
                return Clamp(line, QuizRules.NameMax, "Study Notes");
        }

        if (!string.IsNullOrWhiteSpace(fileName))
        {
            var baseName = Path.GetFileNameWithoutExtension(fileName);
            baseName = Regex.Replace(baseName, @"\(\d+\)$", "").Replace('_', ' ').Replace('-', ' ');
            baseName = Regex.Replace(baseName, @"^\d+\s*(?:handout|module|lecture|lesson|week)\s*\d*\s*", "", RegexOptions.IgnoreCase);
            baseName = Regex.Replace(baseName, @"\s+", " ").Trim();
            if (baseName.Length >= 3 && !IsCourseCodeOrHeaderNoise(baseName))
                return Clamp(baseName, QuizRules.NameMax, "Study Notes");
        }

        return null;
    }

    private static int FindHeadingSplitIndex(string text, int startPos, int endLimit, int searchWindow)
    {
        var windowStart = Math.Max(startPos + 1, endLimit - searchWindow);
        if (windowStart >= endLimit) return -1;

        var slice = text[windowStart..endLimit];
        // Prefer major outline headers (A. ..., B. ..., 1. ...) or concise "Topic Name:" lines
        var matches = Regex.Matches(
            slice,
            @"(?:^|\n)(?:(?:[A-Z]|[IVX]+|\d+)\.\s+[A-Z][^\n]{3,65}|#{1,3}\s+[^\n]{3,65}|[A-Z][A-Za-z0-9\s&\$\-\(\)/]{3,42}:\s*(?=\n|[A-Z]))",
            RegexOptions.Multiline);

        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var m = matches[i];
            var candidate = windowStart + m.Index + (m.Value.StartsWith('\n') ? 1 : 0);
            if (candidate > startPos + 400 && candidate < endLimit)
                return candidate;
        }
        return -1;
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

            var endLimit = Math.Min(clean.Length - 1, pos + ChunkTargetChars);
            var searchWindow = Math.Min((int)(ChunkTargetChars * 0.65), endLimit - pos);

            var splitAt = FindHeadingSplitIndex(clean, pos, endLimit, searchWindow);
            if (splitAt <= pos)
                splitAt = clean.LastIndexOf("\n[Page ", endLimit, searchWindow, StringComparison.Ordinal);
            if (splitAt <= pos)
                splitAt = clean.LastIndexOf("\n\n", endLimit, searchWindow, StringComparison.Ordinal);
            if (splitAt <= pos)
                splitAt = clean.LastIndexOf('\n', endLimit, searchWindow);
            if (splitAt <= pos)
                splitAt = clean.LastIndexOf(". ", endLimit, searchWindow, StringComparison.Ordinal);
            if (splitAt <= pos)
                splitAt = endLimit;

            // Avoid cutting inside an open [FIGURE_TEXT] ... [/FIGURE] block
            var openFig = clean.LastIndexOf("[FIGURE_", splitAt, Math.Min(splitAt - pos, 1800), StringComparison.Ordinal);
            var closeFig = openFig >= 0
                ? clean.IndexOf("[/FIGURE]", openFig, Math.Min(clean.Length - openFig, 2500), StringComparison.Ordinal)
                : -1;
            if (openFig >= pos && closeFig > splitAt)
                splitAt = closeFig + "[/FIGURE]".Length;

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
        public int? CorrectIndex { get; set; }
        public string? Answer { get; set; }
        public string? Explanation { get; set; }
        public string SourcePassage { get; set; } = "";
    }
}