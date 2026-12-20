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
    internal SemaphoreSlim PersistLock { get; } = new(1, 1);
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

    private const string RecentChatProvider = "taraquiz-chat";
    private readonly ConcurrentDictionary<string, byte> _hydratedUsers = new(StringComparer.Ordinal);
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
        if (string.IsNullOrWhiteSpace(jobId)) return null;
        if (!_jobs.TryGetValue(jobId, out var job)) return null;
        if (!string.IsNullOrWhiteSpace(job.UserId) && !string.Equals(job.UserId, userId, StringComparison.Ordinal))
            return null;
        return job;
    }

    public async Task<UniversalQuizJob?> GetJobAsync(string jobId, string? userId)
    {
        await HydrateUserJobsAsync(userId);
        return GetJob(jobId, userId);
    }

    public List<UniversalQuizJob> GetRecentJobs(string? userId, int take = 10)
    {
        if (string.IsNullOrWhiteSpace(userId)) return new();
        return _jobs.Values
            .Where(j => string.Equals(j.UserId, userId, StringComparison.Ordinal))
            .OrderByDescending(j => j.CreatedUtc)
            .Take(take)
            .ToList();
    }

    public async Task<List<UniversalQuizJob>> GetRecentJobsAsync(string? userId, int take = 12)
    {
        await HydrateUserJobsAsync(userId);
        return GetRecentJobs(userId, take);
    }

    public async Task DeleteJobAsync(string userId, string jobId)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(jobId)) return;
        _jobs.TryRemove(jobId, out _);
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.AiJobs
                .Where(a => a.Provider == RecentChatProvider && a.Model == jobId && a.CreatedByUserId == userId)
                .ExecuteDeleteAsync();
        }
        catch { }
        SignalJob(userId);
    }

    public void RestoreJobInMemory(UniversalQuizJob job)
    {
        _jobs[job.JobId] = job;
        SignalJob(job.UserId);
    }

    public void RemoveJobInMemory(string jobId, string userId)
    {
        _jobs.TryRemove(jobId, out _);
        SignalJob(userId);
    }

    private async Task HydrateUserJobsAsync(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        if (!_hydratedUsers.TryAdd(userId, 1)) return;

        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var rows = await db.AiJobs.AsNoTracking()
                .Where(a => a.Provider == RecentChatProvider && a.CreatedByUserId == userId)
                .OrderByDescending(a => a.CreatedAt)
                .Take(30)
                .ToListAsync();

            foreach (var row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.Model) || _jobs.ContainsKey(row.Model)) continue;
                var snap = string.IsNullOrWhiteSpace(row.ResponseJson)
                    ? null
                    : JsonSerializer.Deserialize<PersistedChatSnapshot>(row.ResponseJson, JsonOpts);

                var nodes = snap?.Nodes ?? new List<LiveTopicNode>();
                // If server restarted while job was still "running", settle status cleanly
                var status = row.Status == "running"
                    ? (nodes.Count > 0 ? "completed" : "failed")
                    : (string.IsNullOrWhiteSpace(row.Status) ? "completed" : row.Status);

                var job = new UniversalQuizJob
                {
                    JobId = row.Model,
                    UserId = userId,
                    SubjectName = !string.IsNullOrWhiteSpace(snap?.SubjectName) ? snap!.SubjectName : (row.ProgressMessage ?? "Study Notes"),
                    Status = status,
                    Stage = "building",
                    Error = snap?.Error,
                    TotalTopics = snap?.TotalTopics > 0 ? snap.TotalTopics : nodes.Count,
                    CreatedUtc = row.CreatedAt
                };
                foreach (var n in nodes.OrderBy(x => x.OrderIndex))
                    job.AddNode(n, snap?.LatestQuestionPreview);
                _jobs[job.JobId] = job;
            }
        }
        catch
        {
            _hydratedUsers.TryRemove(userId, out _);
        }
    }

    private async Task PersistJobAsync(UniversalQuizJob job)
    {
        if (string.IsNullOrWhiteSpace(job.UserId) || string.IsNullOrWhiteSpace(job.JobId)) return;
        await job.PersistLock.WaitAsync();
        try
        {
            // Skip if the user deleted this chat while generation was in flight
            if (!_jobs.ContainsKey(job.JobId)) return;

            var snap = new PersistedChatSnapshot
            {
                SubjectName = job.SubjectName,
                TotalTopics = job.TotalTopics,
                LatestQuestionPreview = job.LatestQuestionPreview,
                Error = job.Error,
                Nodes = job.GetNodesSnapshot()
            };
            var json = JsonSerializer.Serialize(snap);

            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var existing = await db.AiJobs.FirstOrDefaultAsync(a =>
                a.Provider == RecentChatProvider && a.Model == job.JobId && a.CreatedByUserId == job.UserId);

            if (existing is null)
            {
                db.AiJobs.Add(new AiJob
                {
                    CreatedByUserId = job.UserId,
                    Provider = RecentChatProvider,
                    Model = job.JobId,
                    Status = job.Status,
                    ProgressMessage = Clamp(job.SubjectName, 200),
                    RequestJson = "quiz",
                    ResponseJson = json,
                    CreatedAt = job.CreatedUtc
                });
            }
            else
            {
                existing.Status = job.Status;
                existing.ProgressMessage = Clamp(job.SubjectName, 200);
                existing.ResponseJson = json;
            }

            await db.SaveChangesAsync();
        }
        catch { }
        finally
        {
            job.PersistLock.Release();
        }
    }

    private sealed class PersistedChatSnapshot
    {
        public string SubjectName { get; set; } = "";
        public int TotalTopics { get; set; }
        public string? LatestQuestionPreview { get; set; }
        public string? Error { get; set; }
        public List<LiveTopicNode> Nodes { get; set; } = new();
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
    /// chronological SortOrder on BOTH Topic and QuestionSet, persists Recent Chats to MySQL,
    /// and live-refreshes Sidebar & Library.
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
        _ = Task.Run(() => PersistJobAsync(job));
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
                await PersistJobAsync(job);
                return;
            }

            var fullText = rawText.Replace("\r\n", "\n").Trim();
            if (fullText.Length < 40)
            {
                job.Status = "failed";
                job.Error = "Not enough readable text found.";
                SignalJob(job.UserId);
                await PersistJobAsync(job);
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
            await PersistJobAsync(job);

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
                    await PersistJobAsync(job);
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
                await PersistJobAsync(job);
                return;
            }

            job.Status = "completed";
            _refresh.Notify(job.UserId);
            SignalJob(job.UserId);
            await PersistJobAsync(job);
        }
        catch (Exception ex)
        {
            job.Status = "failed";
            job.Error = Clamp(ex.Message, 200);
            SignalJob(job.UserId);
            await PersistJobAsync(job);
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
        var localConceptSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? desc = null;
        string? lastErr = null;

        var source = topicSlice.Length > 7000 ? topicSlice[..7000] : topicSlice;

        var sys = $$"""
            You are TaraQuiz, a careful exam-quality quiz creator for any academic subject.

            TASK
            Create a high-quality multiple-choice quiz using ONLY the TOPIC EXCERPT.
            Follow the concepts in the EXACT chronological order they appear in the excerpt.

            INPUTS
            - Target question count: {{targetCount}}
            - Output language: {{languageLabel}}

            STEP 1 — CONCEPT EXTRACTION (put "concept" FIRST in each object)
            1. Identify each distinct definition, concept, rule, operator, command, process, or explicit relationship in the excerpt, top to bottom.
            2. Create AT MOST ONE question per distinct concept. Never test the same fact twice by rewording.
            3. Aim for the target count, but NEVER pad. If the excerpt supports fewer distinct concepts, return fewer.
            4. Preserve exact chronological order. Do not invent facts or use outside knowledge.

            STEP 2 — QUESTION QUALITY
            5. Every "text" MUST be a complete, natural, grammatical QUESTION ending with "?".
               - FORBIDDEN: statements/fragments like "Human safety: protect public safety." or "Example: robotics automate bathing."
            6. Each question must test ONE clear idea with ONE unambiguously correct answer supported explicitly by the excerpt.
            7. NEVER include the correct answer (verbatim or exact key phrase) inside the question "text".
            8. Vary question forms naturally (identify term from definition, choose a rule's result, distinguish related concepts, identify a process step).

            STEP 3 — SHORT 1–3 WORD CHOICES (for seamless MC + Identification mode)
            9. Every question MUST have EXACTLY 4 UNIQUE choices (NEVER 2, NEVER 3).
            10. Every choice MUST be concise: 1–3 words (or 1 short code/operator/command/number token).
            11. All 4 choices must be the SAME kind of thing and similar length/specificity (all terms, all commands, or all short outcomes).
            12. Make distractors plausible using nearby concepts from the excerpt when possible — never synonyms, joke answers, "all of the above", "none of the above", or True/False.
            13. Never make the correct choice noticeably longer or more detailed than distractors.

            STEP 4 — ANSWER & EXPLANATION
            14. "correctIndex": integer 0 to 3 pointing to the only correct choice.
            15. "explanation": 1 crisp sentence in {{languageLabel}} grounded strictly in the excerpt.

            SILENT SELF-CHECK BEFORE RETURNING:
            - Chronological order, 1 concept = 1 question, no answer leakage, ends with "?", exactly 4 unique short choices, valid JSON only.

            OUTPUT — STRICT JSON ONLY (no Markdown, no extra text):
            {
              "description": "One short sentence summarizing the quiz.",
              "questions": [
                {
                  "concept": "Short name of the exact concept from the excerpt",
                  "text": "A clear, specific question ending with a question mark?",
                  "choices": ["Choice A", "Choice B", "Choice C", "Choice D"],
                  "correctIndex": 0,
                  "explanation": "One concise sentence grounded in the excerpt."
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
                    // Must be a real grammatical question ending with '?' (or fill-in-the-blank '___')
                    if (qText.Length < 12 || (!qText.EndsWith('?') && !qText.Contains("___"))) continue;
                    if (!localSeen.Add(NormalizeKey(qText))) continue;

                    // Concept-first dedupe: never test the same concept twice in one topic
                    var conceptKey = NormalizeKey(raw.Concept ?? "");
                    if (conceptKey.Length >= 3 && !localConceptSeen.Add(conceptKey)) continue;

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
                        // Block banned lazy choices
                        var low = c.ToLowerInvariant();
                        if (low is "all of the above" or "none of the above" or "both a and b" or "true" or "false")
                            continue;
                        if (cSeen.Add(c)) distinct.Add(c);
                        if (distinct.Count == 4) break;
                    }

                    // STRICT: Exactly 4 unique choices ONLY
                    if (distinct.Count != 4) continue;

                    // Every choice must stay concise (1–4 words / short code token) so MC + Identification stay crisp
                    if (distinct.Any(c => CountWords(c) > 4 || c.Length > 55)) continue;

                    var finalCorrectIdx = distinct.FindIndex(c => string.Equals(c, correctText, StringComparison.OrdinalIgnoreCase));
                    if (finalCorrectIdx < 0) continue;

                    var finalCorrect = distinct[finalCorrectIdx];

                    // ZERO answer leakage: reject if exact answer term appears verbatim inside question text
                    var ansKey = NormalizeKey(finalCorrect);
                    if (ansKey.Length >= 4 && !qText.Contains("___"))
                    {
                        var qNorm = " " + NormalizeKey(qText) + " ";
                        if (qNorm.Contains(" " + ansKey + " ", StringComparison.Ordinal))
                            continue;
                    }

                    // Prevent duplicate correct-answer terms within the same topic
                    if (ansKey.Length >= 3 && !localAnsSeen.Add(ansKey)) continue;

                    var exp = Clamp((raw.Explanation ?? "").Trim(), QuizRules.ExplanationMax);
                    if (string.IsNullOrWhiteSpace(exp)) continue;

                    collected.Add(new QuestionInput
                    {
                        Type = QuestionType.MultipleChoice,
                        Text = qText,
                        Choices = distinct.Select(t => new ChoiceInput { Text = t }).ToList(),
                        Correct = finalCorrectIdx,
                        Answer = "",
                        Explanation = exp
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
        // Recent chats persist permanently in MySQL (AiJobs) until the user deletes them.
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
        public string? Concept { get; set; }
        public string? Text { get; set; }
        public List<string>? Choices { get; set; }
        public int CorrectIndex { get; set; }
        public string? Explanation { get; set; }
    }
}