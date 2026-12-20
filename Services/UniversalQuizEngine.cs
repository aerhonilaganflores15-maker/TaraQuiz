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
    public int SuggestedQuestions { get; set; } = 6;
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
    private readonly LibraryRefreshService _refresh;
    private readonly ConcurrentDictionary<string, UniversalQuizJob> _jobs = new();

    public event Action<string>? OnJobChanged;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
    };

    public UniversalQuizEngine(
        IServiceScopeFactory scopes,
        AiProviderRouter router,
        LibraryRefreshService refresh)
    {
        _scopes = scopes;
        _router = router;
        _refresh = refresh;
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

    public List<UniversalQuizJob> GetRecentJobs(string? userId, int take = 10)
    {
        CleanupExpired();
        if (string.IsNullOrWhiteSpace(userId)) return new();
        return _jobs.Values
            .Where(j => string.Equals(j.UserId, userId, StringComparison.Ordinal))
            .OrderByDescending(j => j.CreatedUtc)
            .Take(take)
            .ToList();
    }

    private void SignalJob(string userId)
    {
        try { OnJobChanged?.Invoke(userId); } catch { }
    }

    /// <summary>
    /// Universal Pass 1: Reads ANY academic handout and produces a clean content-based
    /// Subject Name + tight, natural chronological major topics (1 definition = 1 question).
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

        var refCut = Regex.Match(clean, @"(?m)^\s*references\s*:?\s*$", RegexOptions.IgnoreCase);
        if (refCut.Success && refCut.Index > clean.Length / 2)
            clean = clean[..refCut.Index].TrimEnd();
        var sample = clean.Length > 18000 ? clean[..18000] : clean;
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);

        var sys = $$"""
            You are TaraQuiz's universal curriculum analyzer. Works for ANY academic subject (IT, Science, Math, Nursing, Law, Accounting, History, Literature, etc.).
            Read the ENTIRE handout chronologically and output:
            1. "subjectName": Clean, recognizable Title Case name (2 to 5 words) representing WHAT the handout is about.
               - STRICTLY FORBIDDEN: course codes (IT2003, CS101, etc.), filenames (08_Handout_1), school/publisher headers, emails, or sentence fragments.
            2. "topics": Group the handout into NATURAL, cohesive major topics/sections in exact reading order (top to bottom).
               - Standard 3–6 page handout: aim for 5 to 8 topics (DO NOT over-split into 12–15 tiny micro-topics!).
               - Longer 7–15+ page handout: 8 to 12 topics max.
               - "title": Crisp, natural topic name matching the handout's real concept (never "Part 1" or "Chunk 2").
               - "startAnchor": Short EXACT verbatim phrase (3 to 7 words) from the handout where that topic starts.
               - "suggestedQuestions": Count ONLY the DISTINCT testable definitions, terms, rules, operators, or key facts in that topic (1 definition = 1 question; NO duplicates or filler). Typically 5–10 per topic; go higher only when a section genuinely has more unique facts.
            Language for titles: {{(isPh ? "Natural English/Taglish keeping technical terms exact" : "Clean English")}}.
            Respond ONLY with strict JSON:
            {
              "subjectName": "string",
              "topics": [
                { "title": "string", "startAnchor": "exact short phrase from handout", "suggestedQuestions": 7 }
              ]
            }
            """;

        var res = await _router.CompleteChatJsonAsync(
            userId, sys, Array.Empty<ChatTurn>(),
            $"FILE NAME HINT (ignore numbers/codes): {fileName ?? "notes"}\n\nHANDOUT TEXT:\n{sample}",
            "[outline] ", ct);

        if (!res.Ok)
        {
            result.SubjectName = "";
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
                        SuggestedQuestions = Math.Clamp((int)Math.Round(t.SuggestedQuestions is > 0 ? t.SuggestedQuestions.Value : 7), 4, 20)
                    });
                }
            }

            result.Ok = result.Topics.Count > 0 || subj is not null;
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }

        return result;
    }

    /// <summary>
    /// Background streaming quiz generator: NEVER tied to any page lifecycle.
    /// Keeps running even if the user navigates away, saves each topic with 1-based
    /// chronological SortOrder on BOTH Topic and QuestionSet, and live-refreshes Sidebar & Library.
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
        SignalJob(userId);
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
                    ? "May hindi angkop na content sa handout."
                    : "Please remove inappropriate words or unsafe instructions.";
                SignalJob(job.UserId);
                return;
            }

            var fullText = rawText.Replace("\r\n", "\n").Trim();
            if (fullText.Length < 40)
            {
                job.Status = "failed";
                job.Error = "Not enough readable text found.";
                SignalJob(job.UserId);
                return;
            }

            var outline = precomputedOutline is { Ok: true, Topics.Count: > 0 }
                ? precomputedOutline
                : await AnalyzeHandoutAsync(job.UserId, fullText, fileName, lang);

            if (!string.IsNullOrWhiteSpace(outline.SubjectName) &&
                string.Equals(job.SubjectName, "Study Notes", StringComparison.OrdinalIgnoreCase))
            {
                job.SubjectName = outline.SubjectName;
            }

            var plans = outline.Topics.Count > 0 ? outline.Topics : BuildFallbackPlans(fullText);
            var slices = SliceByAnchors(fullText, plans);

            job.TotalTopics = plans.Count;
            job.Stage = "generating";
            SignalJob(job.UserId);

            var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
            var languageLabel = isPh ? "Taglish/Filipino (keep technical terms, syntax & code exact)" : "English";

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
                    var targetCount = Math.Clamp(plan.SuggestedQuestions, 4, Math.Min(20, QuizRules.MaxQuestions));

                    var generated = await GenerateSingleTopicQuizAsync(
                        job.UserId, job.SubjectName, plan.Title, slice, targetCount, languageLabel);

                    if (generated.Error is not null && firstError is null)
                        firstError = generated.Error;
                    if (generated.Questions.Count == 0)
                        return;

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

                    var oneBasedOrder = idx + 1;
                    int savedId;
                    await saveGate.WaitAsync();
                    try
                    {
                        using var scope = _scopes.CreateScope();
                        var quizSvc = scope.ServiceProvider.GetRequiredService<QuizService>();
                        savedId = await quizSvc.SaveAsync(job.UserId, quizInput);

                        // Stamp 1-based FIFO handout order on BOTH QuestionSet AND Topic!
                        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                        var qs = await db.QuestionSets
                            .Include(x => x.Topic)
                            .FirstOrDefaultAsync(x => x.Id == savedId);
                        if (qs is not null)
                        {
                            qs.SortOrder = oneBasedOrder;
                            if (qs.Topic is not null)
                                qs.Topic.SortOrder = oneBasedOrder;
                            await db.SaveChangesAsync();
                        }
                    }
                    finally
                    {
                        saveGate.Release();
                    }

                    job.Stage = "building";
                    job.AddNode(new LiveTopicNode(savedId, oneBasedOrder, plan.Title, finalQs.Count), finalQs[0].Text);

                    // Auto-refresh Sidebar MY SUBJECTS, Library, and Home Recent Chats immediately!
                    _refresh.Notify(job.UserId);
                    SignalJob(job.UserId);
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
                SignalJob(job.UserId);
                return;
            }

            job.Status = "completed";
            _refresh.Notify(job.UserId);
            SignalJob(job.UserId);
        }
        catch (Exception ex)
        {
            job.Status = "failed";
            job.Error = Clamp(ex.Message, 200);
            SignalJob(job.UserId);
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
        var localAnsSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? desc = null;
        string? lastErr = null;

        var source = topicSlice.Length > 7000 ? topicSlice[..7000] : topicSlice;

        var sys = $$"""
            You are TaraQuiz's precision quiz creator. Works for ANY academic subject.
            Follow the EXACT chronological order of the TOPIC EXCERPT (top to bottom).

            STRICT RULES:
            1. ONE DEFINITION / CONCEPT / RULE = ONE QUESTION. Target around {{targetCount}} questions. Do NOT pad, repeat, or paraphrase the same fact twice.
            2. Language: {{languageLabel}}.
            3. Use ONLY facts inside the TOPIC EXCERPT. Zero outside trivia.
            4. EVERY question MUST have EXACTLY 4 UNIQUE choices (NEVER 2, NEVER 3, NO True/False!).
            5. CRITICAL — SHORT CHOICES (so Multiple Choice AND Identification mode both work cleanly):
               - Put the definition, clue, scenario, or description inside "text".
               - Every choice (correct answer AND all 3 distractors) MUST be ONLY 1 to 3 words (or 1 short code/operator/command token like "$set", "insertOne()", "1985", "Pro bono publico").
               - STRICTLY FORBIDDEN: full sentences or long clauses as choices!
            6. "correctIndex": integer 0 to 3.
            7. "explanation": 1 crisp sentence explaining why (keep short for speed).

            Respond ONLY with strict JSON:
            {
              "description": "1 short sentence summary",
              "questions": [
                {
                  "text": "clear definition, clue, or scenario question?",
                  "choices": ["Short term A", "Short term B", "Short term C", "Short term D"],
                  "correctIndex": 0,
                  "explanation": "1 concise sentence."
                }
              ]
            }
            """;

        var userPrompt = $"Subject: {subjectName}\nTopic: {topicTitle}\nTarget distinct questions: {targetCount}\n\nTOPIC EXCERPT:\n{source}";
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

                    var rawIdx = Math.Clamp(raw.CorrectIndex, 0, Math.Max(0, choices.Count - 1));
                    var correctText = choices.Count > 0 ? choices[rawIdx] : "";

                    var distinct = new List<string>();
                    var cSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var c in choices)
                    {
                        if (cSeen.Add(c)) distinct.Add(c);
                        if (distinct.Count == 4) break;
                    }

                    // STRICT: Locked 4 choices ONLY — never allow 2- or 3-choice questions!
                    if (distinct.Count != 4) continue;

                    var finalCorrectIdx = distinct.FindIndex(c => string.Equals(c, correctText, StringComparison.OrdinalIgnoreCase));
                    if (finalCorrectIdx < 0) finalCorrectIdx = 0;

                    var finalCorrect = distinct[finalCorrectIdx];

                    // Skip obvious full-sentence answers so Identification stays crisp (1–4 words / 1 code token)
                    if (CountWords(finalCorrect) > 5 || finalCorrect.Length > 60) continue;

                    // Prevent two questions in the same topic testing the exact same answer term
                    var ansKey = NormalizeKey(finalCorrect);
                    if (ansKey.Length >= 3 && !localAnsSeen.Add(ansKey)) continue;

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

    private static int CountWords(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        return s.Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).Length;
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
            var segLen = Math.Max(400, text.Length / plans.Count);
            var outList = new List<string>(plans.Count);
            for (var i = 0; i < plans.Count; i++)
            {
                var s = Math.Max(0, i * segLen - 120);
                var e = i == plans.Count - 1 ? text.Length : Math.Min(text.Length, (i + 1) * segLen + 160);
                outList.Add(text[s..e].Trim());
            }
            return outList;
        }

        var slices = new string[plans.Count];
        var valid = new List<(int pos, int idx)>();
        for (var i = 0; i < plans.Count; i++)
            if (anchors[i] >= 0) valid.Add((anchors[i], i));

        for (var k = 0; k < valid.Count; k++)
        {
            var s = k == 0 ? 0 : Math.Max(0, valid[k].pos - 60);
            var e = k == valid.Count - 1 ? text.Length : Math.Min(text.Length, valid[k + 1].pos + 80);
            slices[valid[k].idx] = text[s..e].Trim();
        }

        for (var i = 0; i < slices.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(slices[i]))
            {
                var segLen = Math.Max(400, text.Length / plans.Count);
                var s = Math.Max(0, i * segLen - 100);
                var e = Math.Min(text.Length, (i + 1) * segLen + 120);
                slices[i] = text[s..e].Trim();
            }
        }

        return slices.ToList();
    }

    private static List<HandoutTopicPlan> BuildFallbackPlans(string text)
    {
        var count = Math.Clamp((int)Math.Ceiling(text.Length / 2600.0), 4, 8);
        return Enumerable.Range(1, count)
            .Select(i => new HandoutTopicPlan { Title = $"Section {i}", SuggestedQuestions = 7 })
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
        var cutoff = DateTime.UtcNow.AddHours(-12);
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
        public double? SuggestedQuestions { get; set; }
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