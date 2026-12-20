using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

public sealed class HandoutTopicPlan
{
    public string Title { get; set; } = "";
    public string StartAnchor { get; set; } = "";
    public int SuggestedQuestions { get; set; } = 8;
}

public sealed class HandoutOutlineResult
{
    public bool Ok { get; set; }
    public string SubjectName { get; set; } = "Study Notes";
    public List<HandoutTopicPlan> Topics { get; set; } = new();
    public string? Error { get; set; }
}

public sealed record LiveTopicNode(int QuizId, int OrderIndex, string Title, int QuestionCount);

public sealed class UniversalQuizJob
{
    private readonly object _lock = new();

    public string JobId { get; init; } = "";
    public string UserId { get; init; } = "";
    public string SubjectName { get; set; } = "Study Notes";
    public string Status { get; set; } = "running"; // running | completed | failed
    public string Stage { get; set; } = "scanning"; // scanning | generating | building
    public string? Error { get; set; }
    public int TotalTopics { get; set; }
    public int CompletedTopics { get; set; }
    public int TotalQuestionsCreated { get; set; }
    public string? LatestQuestionPreview { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;

    private readonly List<LiveTopicNode> _nodes = new();

    public void AddNode(LiveTopicNode node, string? latestQuestion)
    {
        lock (_lock)
        {
            _nodes.Add(node);
            _nodes.Sort((a, b) => a.OrderIndex.CompareTo(b.OrderIndex));
            CompletedTopics = _nodes.Count;
            TotalQuestionsCreated = _nodes.Sum(n => n.QuestionCount);
            if (!string.IsNullOrWhiteSpace(latestQuestion))
                LatestQuestionPreview = latestQuestion.Trim();
        }
    }

    public List<LiveTopicNode> GetNodesSnapshot()
    {
        lock (_lock)
            return _nodes.ToList();
    }
}

public sealed class UniversalQuizEngine
{
    private readonly IServiceScopeFactory _scopes;
    private readonly AiProviderRouter _router;
    private readonly ConcurrentDictionary<string, UniversalQuizJob> _jobs = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public UniversalQuizEngine(IServiceScopeFactory scopes, AiProviderRouter router)
    {
        _scopes = scopes;
        _router = router;
    }

    public UniversalQuizJob? GetJob(string jobId, string? userId)
    {
        CleanupExpired();
        if (string.IsNullOrWhiteSpace(jobId)) return null;
        if (!_jobs.TryGetValue(jobId, out var job)) return null;
        if (!string.IsNullOrWhiteSpace(job.UserId) && !string.Equals(job.UserId, userId, StringComparison.Ordinal))
            return null;
        return job;
    }

    /// <summary>
    /// Universal Pass 1: AI reads the handout (ANY subject/language) and returns a clean
    /// content-based Subject Name + real chronological topics with flexible question counts.
    /// Zero regex guessing, zero course codes, zero sentence fragments.
    /// </summary>
    public async Task<HandoutOutlineResult> AnalyzeHandoutAsync(
        string? userId,
        string rawText,
        string? fileName,
        string lang,
        CancellationToken ct = default)
    {
        var result = new HandoutOutlineResult();
        var clean = (rawText ?? "").Replace("\r\n", "\n").Trim();
        if (clean.Length < 40)
        {
            result.Error = lang == "ph" ? "Masyadong maikli ang notes." : "Not enough readable text found.";
            return result;
        }

        // Send full handout up to 34k chars so Pass 1 sees ALL sections & headings chronologically
        var sample = clean.Length > 34000 ? clean[..34000] : clean;
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);

        var sys = $$"""
            You are TaraQuiz's universal curriculum analyzer. Works for ANY academic subject (IT, Science, Math, Nursing, Law, Accounting, History, Literature, etc.).
            Read the ENTIRE handout carefully and extract:
            1. "subjectName": A clean, recognizable, human-friendly title (2 to 6 words, Title Case) representing WHAT the handout is actually about.
               - STRICTLY FORBIDDEN: course codes (e.g. IT2003, CS101, BM2011), file names (e.g. 08_Handout_1), school/publisher headers (e.g. STI, Property of...), emails, or random sentence fragments.
            2. "topics": The EXACT real chronological topics/sub-topics covered in the handout itself (from start to finish). Do NOT invent fake generic parts like "Part 1" or "Chunk 2".
               - Typically 4 to 14 topics depending on the handout's real structure and density.
               - "title": Crisp, natural topic name matching the handout's concept (e.g. "Inserting documents", "Cell division phases", "Contract formation").
               - "startAnchor": A short EXACT verbatim phrase (3 to 7 words) appearing in the handout where that topic begins.
               - "suggestedQuestions": Flexible question count (between 5 and 25 — DO NOT cap at 10!) scaled purely by how dense and detailed that topic is (brief concept = 5-7, medium = 8-12, rich/multi-rule/multi-operator = 13-22).
            Language for titles: {{(isPh ? "Natural English/Taglish keeping technical terms exact" : "Clean English")}}.
            Respond ONLY with strict JSON:
            {
              "subjectName": "string",
              "topics": [
                { "title": "string", "startAnchor": "exact short phrase from handout", "suggestedQuestions": 10 }
              ]
            }
            """;

        var res = await _router.CompleteChatJsonAsync(
            userId, sys, Array.Empty<ChatTurn>(),
            $"FILE NAME HINT (ignore numbers/codes): {fileName ?? "notes"}\n\nHANDOUT TEXT:\n{sample}",
            "[outline] ", ct);

        if (!res.Ok)
        {
            result.Error = res.Error ?? "Could not analyze handout.";
            return result;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<OutlineJsonDto>(ExtractJsonObject(res.Json), JsonOpts);
            var subj = CleanSubjectName(parsed?.SubjectName);
            result.SubjectName = subj ?? "Study Notes";

            if (parsed?.Topics is { Count: > 0 })
            {
                foreach (var t in parsed.Topics)
                {
                    var title = (t.Title ?? "").Trim();
                    if (title.Length < 2) continue;
                    result.Topics.Add(new HandoutTopicPlan
                    {
                        Title = Clamp(title, QuizRules.NameMax),
                        StartAnchor = (t.StartAnchor ?? "").Trim(),
                        SuggestedQuestions = Math.Clamp(t.SuggestedQuestions > 0 ? t.SuggestedQuestions : 8, 4, 25)
                    });
                }
            }

            result.Ok = result.Topics.Count > 0;
            if (!result.Ok && subj is not null)
                result.Ok = true;
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }

        return result;
    }

    /// <summary>
    /// High-speed streaming parallel quiz generation:
    /// - Uses real semantic topics from the handout (NO fixed char chunks, NO cap at 10 Qs/topic).
    /// - Fires up to 6 topics concurrently using ONLY each topic's exact source slice (2-4x faster!).
    /// - Saves EACH topic quiz to DB immediately upon completion & updates live UI snapshot.
    /// </summary>
    public string StartStreamingGeneration(
        string userId,
        string subjectName,
        string rawText,
        string? fileName,
        string lang,
        IReadOnlyList<PdfEmbeddedImage>? pdfImages,
        HandoutOutlineResult? precomputedOutline)
    {
        CleanupExpired();
        var jobId = Guid.NewGuid().ToString("N")[..12];
        var cleanSubject = CleanSubjectName(subjectName) ?? CleanSubjectName(precomputedOutline?.SubjectName) ?? "Study Notes";

        var job = new UniversalQuizJob
        {
            JobId = jobId,
            UserId = userId,
            SubjectName = cleanSubject,
            Status = "running",
            Stage = "scanning"
        };
        _jobs[jobId] = job;

        _ = Task.Run(() => RunStreamingJobAsync(job, rawText ?? "", fileName, lang, pdfImages, precomputedOutline));
        return jobId;
    }

    private async Task RunStreamingJobAsync(
        UniversalQuizJob job,
        string rawText,
        string? fileName,
        string lang,
        IReadOnlyList<PdfEmbeddedImage>? pdfImages,
        HandoutOutlineResult? precomputedOutline)
    {
        try
        {
            var safety = ContentSafetyFilter.CheckInput(rawText, isDocument: true);
            if (safety != SafetyOutcome.Safe)
            {
                job.Status = "failed";
                job.Error = lang == "ph"
                    ? "May hindi angkop na salita o instruction sa notes."
                    : "Please remove inappropriate words or unsafe instructions.";
                return;
            }

            // Prepare full text (optional fast Vision OCR if PDF has images)
            var fullText = rawText.Replace("\r\n", "\n").Trim();
            if (pdfImages is { Count: > 0 })
            {
                job.Stage = "scanning";
                try
                {
                    var visionItems = await _router.TranscribePdfImagesAsync(job.UserId, pdfImages, lang);
                    if (visionItems.Count > 0)
                        fullText = PdfTextExtractor.MergeVisionTranscriptions(fullText, visionItems);
                }
                catch { }
            }

            // Pass 1: Reuse precomputed outline if already analyzed on upload (instant start!)
            var outline = precomputedOutline is { Ok: true, Topics.Count: > 0 }
                ? precomputedOutline
                : await AnalyzeHandoutAsync(job.UserId, fullText, fileName, lang);

            if (!string.IsNullOrWhiteSpace(outline.SubjectName) &&
                string.Equals(job.SubjectName, "Study Notes", StringComparison.OrdinalIgnoreCase))
            {
                job.SubjectName = outline.SubjectName;
            }

            var plans = outline.Topics.Count > 0
                ? outline.Topics
                : BuildFallbackPlans(fullText);

            var slices = SliceByAnchors(fullText, plans);
            job.TotalTopics = plans.Count;
            job.Stage = "generating";

            var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
            var languageLabel = isPh ? "Taglish/Filipino (keep technical terms, syntax & code exact)" : "English";

            // High-speed parallelism (6 concurrent topics) + instant per-topic DB save
            using var aiGate = new SemaphoreSlim(6, 6);
            using var saveGate = new SemaphoreSlim(1, 1);
            var globalSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? firstError = null;

            var tasks = Enumerable.Range(0, plans.Count).Select(async idx =>
            {
                await aiGate.WaitAsync();
                try
                {
                    var plan = plans[idx];
                    var slice = slices[idx];
                    var targetCount = Math.Clamp(plan.SuggestedQuestions, 4, Math.Min(25, QuizRules.MaxQuestions));

                    var generated = await GenerateSingleTopicQuizAsync(
                        job.UserId, job.SubjectName, plan.Title, slice, targetCount, languageLabel);

                    if (generated.Error is not null && firstError is null)
                        firstError = generated.Error;

                    if (generated.Questions.Count == 0)
                        return;

                    // Deduplicate & validate against QuizRules before saving
                    List<QuestionInput> finalQs;
                    lock (globalSeen)
                    {
                        finalQs = generated.Questions
                            .Where(q => globalSeen.Add(NormalizeKey(q.Text)))
                            .Take(QuizRules.MaxQuestions)
                            .ToList();
                    }
                    if (finalQs.Count == 0) return;

                    var quizInput = new QuizInput
                    {
                        Title = Clamp(plan.Title, QuizRules.TitleMax),
                        Description = Clamp(
                            generated.Description ?? $"Practice questions covering {plan.Title}.",
                            QuizRules.DescriptionMax),
                        IsNewSubject = true,
                        NewSubjectName = Clamp(job.SubjectName, QuizRules.NameMax),
                        IsNewTopic = true,
                        NewTopicName = Clamp(plan.Title, QuizRules.NameMax),
                        Language = isPh ? "Filipino" : "English",
                        Questions = finalQs
                    };

                    if (QuizRules.Validate(quizInput) is not null)
                        return;

                    int savedId;
                    await saveGate.WaitAsync();
                    try
                    {
                        using var scope = _scopes.CreateScope();
                        var quizSvc = scope.ServiceProvider.GetRequiredService<QuizService>();
                        savedId = await quizSvc.SaveAsync(job.UserId, quizInput);

                        // Persist exact handout chronological order so Library & Path stay sorted!
                        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                        var qs = await db.QuestionSets.FirstOrDefaultAsync(x => x.Id == savedId);
                        if (qs is not null)
                        {
                            qs.SortOrder = idx;
                            await db.SaveChangesAsync();
                        }
                    }
                    finally
                    {
                        saveGate.Release();
                    }

                    job.Stage = "building";
                    job.AddNode(
                        new LiveTopicNode(savedId, idx, plan.Title, finalQs.Count),
                        finalQs[0].Text);
                }
                finally
                {
                    aiGate.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks);

            if (job.CompletedTopics == 0)
            {
                job.Status = "failed";
                job.Error = firstError ?? (isPh
                    ? "Walang nabuong valid questions mula sa handout. Pakisubukan ulit."
                    : "Could not generate valid questions from this handout. Please try again.");
                return;
            }

            job.Status = "completed";
        }
        catch (Exception ex)
        {
            job.Status = "failed";
            job.Error = Clamp(ex.Message, 200);
        }
    }

    private async Task<(List<QuestionInput> Questions, string? Description, string? Error)> GenerateSingleTopicQuizAsync(
        string userId,
        string subjectName,
        string topicTitle,
        string topicSlice,
        int targetCount,
        string languageLabel)
    {
        var collected = new List<QuestionInput>();
        var localSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? desc = null;
        string? lastErr = null;

        // Cut bloated slices cleanly to keep prompt ultra-fast
        var source = topicSlice.Length > 7500 ? topicSlice[..7500] : topicSlice;

        var sys = $$"""
            You are TaraQuiz's high-speed, high-precision quiz creator. Works for ANY academic subject.
            Create {{targetCount}} thoroughly grounded, distinct, exam-quality questions covering EVERY important concept, term, rule, operator, command, formula, comparison, and example inside this topic excerpt.
            Rules:
            - Language: {{languageLabel}}.
            - Use ONLY facts present in the TOPIC EXCERPT. Do NOT invent outside trivia.
            - Mix question angles naturally (concept, syntax/application, comparison, "what happens when...", True/False style with 2 choices OR crisp 4-choice Multiple Choice).
            - For each question:
              - "choices": 2 to 4 UNIQUE, clear, concise choices (no duplicates, max 400 chars each).
              - "correctIndex": integer 0 to choices.length-1.
              - "explanation": 1 crisp helpful sentence explaining WHY it's correct (no fluff).
            - Respond ONLY with strict JSON:
            {
              "description": "1 short sentence summary of this topic",
              "questions": [
                {
                  "text": "question text",
                  "choices": ["A", "B", "C", "D"],
                  "correctIndex": 0,
                  "explanation": "short explanation"
                }
              ]
            }
            """;

        var userPrompt = $"Subject: {subjectName}\nTopic: {topicTitle}\nTarget questions: {targetCount}\n\nTOPIC EXCERPT:\n{source}";
        var res = await _router.CompleteChatJsonAsync(userId, sys, Array.Empty<ChatTurn>(), userPrompt, "[topic-q] ");
        if (!res.Ok)
            return (collected, null, res.Error);

        try
        {
            var parsed = JsonSerializer.Deserialize<TopicQuizJsonDto>(ExtractJsonObject(res.Json), JsonOpts);
            desc = parsed?.Description?.Trim();
            if (parsed?.Questions is { Count: > 0 })
            {
                foreach (var raw in parsed.Questions)
                {
                    var qText = Clamp((raw.Text ?? "").Trim(), QuizRules.QuestionMax);
                    if (qText.Length < 8 || !localSeen.Add(NormalizeKey(qText))) continue;

                    var choices = (raw.Choices ?? new List<string>())
                        .Select(c => Clamp((c ?? "").Trim(), QuizRules.ChoiceMax))
                        .Where(c => !string.IsNullOrWhiteSpace(c))
                        .ToList();

                    // Preserve correct choice before deduplicating case-insensitively
                    var rawIdx = Math.Clamp(raw.CorrectIndex, 0, Math.Max(0, choices.Count - 1));
                    var correctText = choices.Count > 0 ? choices[rawIdx] : "";

                    var distinct = new List<string>();
                    var cSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var c in choices)
                    {
                        if (cSeen.Add(c))
                            distinct.Add(c);
                        if (distinct.Count >= QuizRules.MaxChoices) break;
                    }

                    if (distinct.Count < QuizRules.MinChoices) continue;

                    var finalCorrectIdx = distinct.FindIndex(c => string.Equals(c, correctText, StringComparison.OrdinalIgnoreCase));
                    if (finalCorrectIdx < 0) finalCorrectIdx = 0;

                    collected.Add(new QuestionInput
                    {
                        Type = QuestionType.MultipleChoice,
                        Text = qText,
                        Choices = distinct.Select(t => new ChoiceInput { Text = t }).ToList(),
                        Correct = finalCorrectIdx,
                        Answer = "",
                        Explanation = Clamp((raw.Explanation ?? "").Trim(), QuizRules.ExplanationMax)
                    });
                }
            }
        }
        catch (Exception ex)
        {
            lastErr = ex.Message;
        }

        return (collected, desc, collected.Count > 0 ? null : lastErr);
    }

    private static List<string> SliceByAnchors(string text, List<HandoutTopicPlan> plans)
    {
        var anchors = new int[plans.Count];
        var searchFrom = 0;
        for (var i = 0; i < plans.Count; i++)
        {
            var a = plans[i].StartAnchor;
            if (!string.IsNullOrWhiteSpace(a) && a.Length >= 4)
            {
                var found = text.IndexOf(a, searchFrom, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                {
                    // Try first 3 words as softer anchor
                    var words = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (words.Length >= 3)
                        found = text.IndexOf(string.Join(' ', words.Take(3)), searchFrom, StringComparison.OrdinalIgnoreCase);
                }
                anchors[i] = found;
                if (found >= 0) searchFrom = found + 1;
            }
            else
            {
                anchors[i] = -1;
            }
        }

        var foundCount = anchors.Count(x => x >= 0);
        if (foundCount < Math.Max(2, plans.Count / 2))
        {
            // Proportional clean paragraph slicing matching exact topic count
            var segLen = Math.Max(400, text.Length / plans.Count);
            var outList = new List<string>(plans.Count);
            for (var i = 0; i < plans.Count; i++)
            {
                var s = Math.Max(0, i * segLen - 150);
                var e = i == plans.Count - 1 ? text.Length : Math.Min(text.Length, (i + 1) * segLen + 200);
                outList.Add(text[s..e].Trim());
            }
            return outList;
        }

        // Fill slices from matched anchors with slight overlap so zero boundary concepts are lost
        var slices = new string[plans.Count];
        var valid = new List<(int pos, int idx)>();
        for (var i = 0; i < plans.Count; i++)
            if (anchors[i] >= 0) valid.Add((anchors[i], i));

        for (var k = 0; k < valid.Count; k++)
        {
            var s = k == 0 ? 0 : Math.Max(0, valid[k].pos - 80);
            var e = k == valid.Count - 1 ? text.Length : Math.Min(text.Length, valid[k + 1].pos + 120);
            slices[valid[k].idx] = text[s..e].Trim();
        }

        for (var i = 0; i < slices.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(slices[i]))
            {
                var segLen = Math.Max(400, text.Length / plans.Count);
                var s = Math.Max(0, i * segLen - 120);
                var e = Math.Min(text.Length, (i + 1) * segLen + 150);
                slices[i] = text[s..e].Trim();
            }
        }

        return slices.ToList();
    }

    private static List<HandoutTopicPlan> BuildFallbackPlans(string text)
    {
        var count = Math.Clamp((int)Math.Ceiling(text.Length / 2400.0), 3, 10);
        return Enumerable.Range(1, count)
            .Select(i => new HandoutTopicPlan { Title = $"Section {i}", SuggestedQuestions = 8 })
            .ToList();
    }

    private static string? CleanSubjectName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim(' ', '"', '\'', '.', ':', '-');
        if (s.Length < 3) return null;
        if (Regex.IsMatch(s, @"^[A-Z]{2,6}\s*[-_]?\s*\d{2,5}[A-Z]?$", RegexOptions.IgnoreCase))
            return null;
        if (Regex.IsMatch(s, @"^(?:\d+\s*)?(?:handout|module|lesson|lecture)\s*#?\d*$", RegexOptions.IgnoreCase))
            return null;
        return Clamp(s, QuizRules.NameMax);
    }

    private static string NormalizeKey(string s) =>
        Regex.Replace((s ?? "").ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();

    private static string Clamp(string s, int max) =>
        s.Length <= max ? s : s[..max].TrimEnd();

    private static string ExtractJsonObject(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "{}";
        var s = raw.Trim();
        var start = s.IndexOf('{');
        var end = s.LastIndexOf('}');
        if (start >= 0 && end > start)
            return s[start..(end + 1)];
        return s;
    }

    private void CleanupExpired()
    {
        var cutoff = DateTime.UtcNow.AddHours(-4);
        foreach (var kv in _jobs)
            if (kv.Value.CreatedUtc < cutoff) _jobs.TryRemove(kv.Key, out _);
    }

    private sealed class OutlineJsonDto
    {
        public string? SubjectName { get; set; }
        public List<OutlineTopicDto>? Topics { get; set; }
    }

    private sealed class OutlineTopicDto
    {
        public string? Title { get; set; }
        public string? StartAnchor { get; set; }
        public int SuggestedQuestions { get; set; }
    }

    private sealed class TopicQuizJsonDto
    {
        public string? Description { get; set; }
        public List<TopicQuestionDto>? Questions { get; set; }
    }

    private sealed class TopicQuestionDto
    {
        public string? Text { get; set; }
        public List<string>? Choices { get; set; }
        public int CorrectIndex { get; set; }
        public string? Explanation { get; set; }
    }
}