using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

public sealed record StartGenerationResult(bool Ok, int JobId, string? ErrorKey, int Arg = 0);

public sealed record AiJobStatusView(
    int JobId,
    string Status,          // "queued" | "running" | "completed" | "failed"
    string ProgressMessage,
    List<int> CreatedQuizIds,
    string? SubjectName);

public sealed class AiQuizGeneratorService
{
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
        var limit = _options.CurrentValue.DailyUploadLimit;
        var startUtc = GetManilaTodayStartUtc();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var used = await db.Documents
            .AsNoTracking()
            .CountAsync(d => d.UploadedByUserId == userId && d.CreatedAt >= startUtc);

        return (used, limit);
    }

    public async Task<StartGenerationResult> EnqueueFromTextAsync(
        string userId,
        string fileName,
        string contentType,
        string extractedText,
        string? userInstruction,
        string fallbackUiLang)
    {
        var cfg = _options.CurrentValue;
        var startUtc = GetManilaTodayStartUtc();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var usedToday = await db.Documents.CountAsync(d =>
            d.UploadedByUserId == userId && d.CreatedAt >= startUtc);

        if (usedToday >= cfg.DailyUploadLimit)
            return new(false, 0, "ai.err.dailylimit", cfg.DailyUploadLimit);

        if (extractedText.Count(char.IsLetterOrDigit) < PdfTextExtractor.MinReadableChars)
            return new(false, 0, "ai.err.tooshort");

        var doc = new Document
        {
            FileName = $"{Guid.NewGuid():N}_{SanitizeName(fileName)}",
            OriginalFileName = fileName.Length > 255 ? fileName[..255] : fileName,
            ContentType = contentType,
            FilePath = "db://extracted",
            ExtractedText = extractedText,
            UploadedByUserId = userId,
            CreatedAt = DateTime.UtcNow
        };
        db.Documents.Add(doc);
        await db.SaveChangesAsync();

        var job = new AiJob
        {
            CreatedByUserId = userId,
            Provider = cfg.Providers.FirstOrDefault()?.Name ?? "Groq",
            Model = cfg.Providers.FirstOrDefault()?.Model ?? "",
            Status = "queued",
            ProgressMessage = "Queued...",
            RequestJson = JsonSerializer.Serialize(new { docId = doc.Id, instruction = userInstruction ?? "", fallbackUiLang }),
            CreatedAt = DateTime.UtcNow
        };
        db.AiJobs.Add(job);
        await db.SaveChangesAsync();

        _ = Task.Run(() => ProcessJobAsync(job.Id, doc.Id, userId, extractedText, userInstruction ?? "", fallbackUiLang));

        return new(true, job.Id, null);
    }

    public async Task<AiJobStatusView?> GetJobAsync(string userId, int jobId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var job = await db.AiJobs.AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == jobId && j.CreatedByUserId == userId);

        return job is null ? null : ToStatusView(job);
    }

    public async Task<AiJobStatusView?> GetLatestJobAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var activeCutoff = DateTime.UtcNow.AddMinutes(-5);
        var recentCutoff = DateTime.UtcNow.AddMinutes(-10);

        var job = await db.AiJobs.AsNoTracking()
            .Where(j => j.CreatedByUserId == userId &&
                        (((j.Status == "queued" || j.Status == "running") && j.CreatedAt >= activeCutoff) ||
                         ((j.Status == "completed" || j.Status == "failed") && j.CreatedAt >= recentCutoff)))
            .OrderByDescending(j => j.Id)
            .FirstOrDefaultAsync();

        return job is null ? null : ToStatusView(job);
    }

    private static AiJobStatusView ToStatusView(AiJob job)
    {
        var quizIds = new List<int>();
        string? subject = null;
        if (!string.IsNullOrWhiteSpace(job.ResponseJson))
        {
            try
            {
                var payload = JsonSerializer.Deserialize<JobResponsePayload>(job.ResponseJson, JsonOpts);
                if (payload is not null)
                {
                    quizIds = payload.QuizIds;
                    subject = payload.SubjectName;
                }
            }
            catch { }
        }

        return new AiJobStatusView(job.Id, job.Status, job.ProgressMessage ?? "", quizIds, subject);
    }

    private async Task ProcessJobAsync(
        int jobId, int docId, string userId, string fullText, string instruction, string fallbackUiLang)
    {
        var cfg = _options.CurrentValue;
        var createdIds = new List<int>();
        string? subjectName = null;

        try
        {
            await UpdateJobAsync(jobId, "running", "Analyzing topics and language...", null);

            var maxForLength = Math.Clamp((int)Math.Ceiling(fullText.Length / 2500.0), 1, cfg.MaxBatchesPerUpload);

            // Step 1: Plan Subject, Language, and Topic Batches
            var (plan, planError) = await PlanTopicsAsync(userId, fullText, instruction, fallbackUiLang, maxForLength);
            if (plan is null || plan.Batches.Count == 0)
            {
                await UpdateJobAsync(jobId, "failed", planError ?? "Could not detect study topics from the provided text.", null);
                return;
            }

            subjectName = Clamp(plan.SubjectName, QuizRules.NameMax, "Study Notes");
            var language = plan.Language.Equals("Filipino", StringComparison.OrdinalIgnoreCase) ? "Filipino" : "English";

            var batches = plan.Batches.Take(maxForLength).ToList();
            var seenQuestions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? lastBatchError = null;

            for (var i = 0; i < batches.Count; i++)
            {
                var batch = batches[i];
                var stepNum = i + 1;
                await UpdateJobAsync(jobId, "running",
                    $"Creating quiz {stepNum} of {batches.Count}: {batch.TopicName}...",
                    new JobResponsePayload(subjectName, createdIds),
                    batch.LastProvider, batch.LastModel);

                var (quizInput, batchError) = await GenerateVerifiedBatchAsync(
                    userId, subjectName, language, batch, fullText, instruction,
                    cfg.MinQuestionsPerBatch, cfg.MaxQuestionsPerBatch, seenQuestions);

                if (batchError is not null) lastBatchError = batchError;

                if (quizInput is not null && quizInput.Questions.Count > 0)
                {
                    var quizId = await _quizzes.SaveAsync(userId, quizInput);
                    createdIds.Add(quizId);
                }

                await UpdateJobAsync(jobId, "running",
                    $"Saved quiz {stepNum} of {batches.Count}...",
                    new JobResponsePayload(subjectName, createdIds));
            }

            if (createdIds.Count == 0)
            {
                await UpdateJobAsync(jobId, "failed",
                    lastBatchError ?? "No valid grounded questions could be generated from this text.",
                    new JobResponsePayload(subjectName, createdIds));
                return;
            }

            await UpdateJobAsync(jobId, "completed",
                $"Done! Created {createdIds.Count} quiz(zes) under {subjectName}.",
                new JobResponsePayload(subjectName, createdIds));
        }
        catch (Exception ex)
        {
            await UpdateJobAsync(jobId, "failed", $"Error: {Clamp(ex.Message, 180, "Generation failed")}",
                new JobResponsePayload(subjectName, createdIds));
        }
    }

    private async Task<(DocumentPlan? Plan, string? Error)> PlanTopicsAsync(
        string userId, string fullText, string instruction, string fallbackUiLang, int recommendedMaxBatches)
    {
        var cfg = _options.CurrentValue;
        // Sample up to 35,000 chars for planning if PDF is huge, while still slicing actual chunks for generation
        var preview = fullText.Length > 35000 ? fullText[..35000] : fullText;

        var sys = $$"""
            You are a curriculum analyzer for TaraQuiz. Analyze the study material and output STRICT JSON only.
            Rules:
            1. Detect the main language of the material ("English" or "Filipino"). Only change it if the user's instruction explicitly requests English or Filipino.
            2. Identify ONE overarching SubjectName (e.g. "Biology", "Philippine History", "Database Systems").
            3. Split the material into logical Topics, producing at most {{recommendedMaxBatches}} batch(es) total (10-15 questions per batch). If the text is short, use just 1 batch.
            4. For each batch, provide:
               - "topicName": concise topic name (max 80 chars)
               - "batchLabel": e.g. "Batch 1" if topic has multiple batches, or "" if only 1 batch for that topic
               - "focusHint": key concepts/sections in the text for this batch
               - "questionCount": integer between 10 and 15
               - "startFraction": number 0.0 to 1.0 indicating where in the text this topic starts
               - "endFraction": number 0.0 to 1.0 indicating where in the text this topic ends
            Return JSON:
            {
              "language": "English" | "Filipino",
              "subjectName": "string",
              "batches": [
                { "topicName": "string", "batchLabel": "string", "focusHint": "string", "questionCount": 12, "startFraction": 0.0, "endFraction": 1.0 }
              ]
            }
            """;

        var user = $"User instruction (may be empty): {instruction}\nFallback UI language: {fallbackUiLang}\n\nSTUDY MATERIAL:\n{preview}";
        var res = await _router.CompleteJsonAsync(userId, sys, user);
        if (!res.Ok) return (null, res.Error);

        var raw = JsonSerializer.Deserialize<PlanJson>(res.Json, JsonOpts);
        if (raw is null || raw.Batches is null || raw.Batches.Count == 0)
        {
            var lang = DetectSimpleLanguage(fullText, fallbackUiLang);
            return (new DocumentPlan(lang, "Study Material", new List<PlannedBatch>
            {
                new("General Review", "", "", Math.Clamp(12, cfg.MinQuestionsPerBatch, cfg.MaxQuestionsPerBatch), 0, 1, res.Provider, res.Model)
            }), null);
        }

        var batches = raw.Batches.Select(b =>
        {
            var s = Math.Clamp(b.StartFraction, 0.0, 0.95);
            var e = Math.Clamp(b.EndFraction, s + 0.05, 1.0);
            var qCount = Math.Clamp(b.QuestionCount, cfg.MinQuestionsPerBatch, cfg.MaxQuestionsPerBatch);
            return new PlannedBatch(
                Clamp(b.TopicName, QuizRules.NameMax, "General Topic"),
                b.BatchLabel ?? "",
                b.FocusHint ?? "",
                qCount, s, e, res.Provider, res.Model);
        }).ToList();

        return (new DocumentPlan(
            string.IsNullOrWhiteSpace(raw.Language) ? DetectSimpleLanguage(fullText, fallbackUiLang) : raw.Language,
            Clamp(raw.SubjectName, QuizRules.NameMax, "Study Notes"),
            batches), null);
    }

    private async Task<(QuizInput? Quiz, string? Error)> GenerateVerifiedBatchAsync(
        string userId,
        string subjectName,
        string language,
        PlannedBatch batch,
        string fullText,
        string instruction,
        int minQ,
        int maxQ,
        HashSet<string> seenQuestions)
    {
        var chunk = SliceChunk(fullText, batch.StartFraction, batch.EndFraction);

        var sys = $$"""
            You are TaraQuiz's strict study quiz generator.
            CRITICAL ACCURACY RULES:
            1. Use ONLY facts explicitly written in the provided SOURCE TEXT. Do NOT invent outside facts, terms, or trivia.
            2. Every question MUST match the exact terminology and details in the SOURCE TEXT.
            3. Language: Write all questions, choices, and explanations in {{language}}.
            4. Generate {{batch.QuestionCount}} questions (mix of "MultipleChoice" with 4 distinct choices, and "Identification" with short exact answers).
            5. Every question MUST include "sourcePassage": an EXACT verbatim quote (40 to 250 characters) copied directly from the SOURCE TEXT that proves the answer.
            6. For MultipleChoice, set "correctIndex" (0..3) and ensure all 4 choices are unique and plausible from the text.
            7. Avoid repeating these already-asked questions: {{string.Join(" | ", seenQuestions.Take(30))}}

            Return STRICT JSON only:
            {
              "quizTitle": "string (max 100 chars)",
              "description": "string (1 short sentence)",
              "questions": [
                {
                  "type": "MultipleChoice" | "Identification",
                  "text": "string",
                  "choices": ["A", "B", "C", "D"],
                  "correctIndex": 0,
                  "answer": "string (only for Identification)",
                  "explanation": "string (1 short sentence citing why)",
                  "sourcePassage": "exact verbatim quote from SOURCE TEXT"
                }
              ]
            }
            """;

        var user = $"Subject: {subjectName}\nTopic: {batch.TopicName}\nFocus: {batch.FocusHint}\nUser instruction: {instruction}\n\nSOURCE TEXT:\n{chunk}";

        string? lastError = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var res = await _router.CompleteJsonAsync(userId, sys, user);
            if (!res.Ok)
            {
                lastError = res.Error;
                continue;
            }

            GeneratedQuizJson? parsed;
            try { parsed = JsonSerializer.Deserialize<GeneratedQuizJson>(res.Json, JsonOpts); }
            catch (Exception ex)
            {
                lastError = $"Invalid JSON from {res.Provider}: {ex.Message}";
                continue;
            }

            if (parsed?.Questions is null || parsed.Questions.Count == 0)
            {
                lastError = $"{res.Provider} returned 0 questions.";
                continue;
            }

            var normalizedSource = NormalizeForMatch(fullText);
            var validQuestions = new List<QuestionInput>();

            foreach (var gq in parsed.Questions)
            {
                if (string.IsNullOrWhiteSpace(gq.Text) || string.IsNullOrWhiteSpace(gq.SourcePassage))
                    continue;

                if (!PassageExistsInSource(gq.SourcePassage, normalizedSource))
                    continue;

                var qNorm = NormalizeForMatch(gq.Text);
                if (!seenQuestions.Add(qNorm))
                    continue;

                var qInput = BuildQuestionInput(gq);
                if (qInput is not null)
                    validQuestions.Add(qInput);
            }

            if (validQuestions.Count == 0)
            {
                lastError = $"{res.Provider} questions failed source-passage check.";
                continue;
            }

            if (validQuestions.Count > maxQ)
                validQuestions = validQuestions.Take(maxQ).ToList();

            var title = string.IsNullOrWhiteSpace(batch.BatchLabel)
                ? (string.IsNullOrWhiteSpace(parsed.QuizTitle) ? batch.TopicName : parsed.QuizTitle)
                : $"{batch.TopicName} ({batch.BatchLabel})";

            var quiz = new QuizInput
            {
                Title = Clamp(title, QuizRules.TitleMax, batch.TopicName),
                Description = Clamp(parsed.Description ?? "", QuizRules.DescriptionMax, ""),
                IsNewSubject = true,
                NewSubjectName = subjectName,
                IsNewTopic = true,
                NewTopicName = batch.TopicName,
                Language = language,
                Questions = validQuestions
            };

            var ruleError = QuizRules.Validate(quiz);
            if (ruleError is null)
                return (quiz, null);

            lastError = $"Validation rule failed: {ruleError.Key}";
        }

        return (null, lastError);
    }

    private static QuestionInput? BuildQuestionInput(GeneratedQuestionJson gq)
    {
        var isId = gq.Type.Equals("Identification", StringComparison.OrdinalIgnoreCase);
        var passage = Clamp(gq.SourcePassage, 500, "");
        var explanation = Clamp(gq.Explanation ?? "", QuizRules.ExplanationMax, "");
        var qText = Clamp(gq.Text, QuizRules.QuestionMax, "");

        if (isId)
        {
            var ans = Clamp(gq.Answer ?? "", QuizRules.AnswerMax, "");
            if (string.IsNullOrWhiteSpace(ans) || !ans.Any(char.IsLetterOrDigit)) return null;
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
        if (normPassage.Length < 15) return false;
        if (normalizedSource.Contains(normPassage, StringComparison.Ordinal)) return true;

        if (normPassage.Length >= 36)
        {
            var window = normPassage.Substring(4, 32);
            return normalizedSource.Contains(window, StringComparison.Ordinal);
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

    private static string SliceChunk(string fullText, double startFrac, double endFrac)
    {
        const int maxChunk = 18000;
        var start = Math.Clamp((int)(fullText.Length * startFrac), 0, Math.Max(0, fullText.Length - 1));
        var end = Math.Clamp((int)(fullText.Length * endFrac), start + 1, fullText.Length);
        var len = Math.Min(maxChunk, end - start);
        if (len < 2000 && fullText.Length > 0)
        {
            start = Math.Max(0, start - 1000);
            len = Math.Min(maxChunk, fullText.Length - start);
        }
        return fullText.Substring(start, len);
    }

    private static string DetectSimpleLanguage(string text, string fallback)
    {
        var lower = text.ToLowerInvariant();
        string[] tagalogMarkers = { " ang ", " mga ", " nang ", " ito ", " ayon ", " bilang ", " para sa " };
        var hits = tagalogMarkers.Count(m => lower.Contains(m, StringComparison.Ordinal));
        return hits >= 3 ? "Filipino" : (fallback == "ph" ? "Filipino" : "English");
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

    private static DateTime GetManilaTodayStartUtc()
    {
        var manilaNow = DateTime.UtcNow.AddHours(8);
        return manilaNow.Date.AddHours(-8);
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

    private sealed record DocumentPlan(string Language, string SubjectName, List<PlannedBatch> Batches);
    private sealed record PlannedBatch(string TopicName, string BatchLabel, string FocusHint, int QuestionCount, double StartFraction, double EndFraction, string LastProvider, string LastModel);
    private sealed record JobResponsePayload(string? SubjectName, List<int> QuizIds);

    private sealed class PlanJson
    {
        public string Language { get; set; } = "";
        public string SubjectName { get; set; } = "";
        public List<BatchJson> Batches { get; set; } = new();
    }

    private sealed class BatchJson
    {
        public string TopicName { get; set; } = "";
        public string? BatchLabel { get; set; }
        public string? FocusHint { get; set; }
        public int QuestionCount { get; set; } = 12;
        public double StartFraction { get; set; }
        public double EndFraction { get; set; } = 1.0;
    }

    private sealed class GeneratedQuizJson
    {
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