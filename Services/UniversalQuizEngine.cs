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
    public int SuggestedQuestions { get; set; } = 0; // Kept for compatibility; uncapped in v6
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
    private const int ChunkSoftLimitChars = 800;
    private const int ChunkSingleLimitChars = 850;
    private const int ChunkMinTailChars = 180;
    private const int MaxChunksPerTopic = 6;
    private const int MaxAiConcurrency = 2;

    private readonly ConcurrentDictionary<string, byte> _hydratedUsers = new(StringComparer.Ordinal);
    public event Action<string>? OnJobChanged;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
    };

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "that", "this", "with", "from", "are", "was", "were", "will",
        "would", "could", "should", "have", "has", "had", "been", "being", "into", "onto",
        "about", "which", "what", "when", "where", "who", "whom", "whose", "why", "how",
        "does", "did", "can", "may", "might", "must", "shall", "not", "but", "they", "them",
        "their", "there", "then", "than", "also", "more", "most", "some", "such", "only",
        "very", "just", "over", "under", "between", "through", "during", "before", "after",
        "above", "below", "each", "other", "both", "same", "own", "its", "his", "her", "our",
        "your", "you", "one", "two", "use", "used", "using", "make", "makes", "made",
        "according", "handout", "excerpt", "following", "statement", "statements", "best",
        "term", "refers", "means", "called", "known", "based", "given", "describes"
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
    /// Universal Pass 1: Reads ANY academic handout strictly by content/subtopics (NOT page count,
    /// so 2-up landscape PDFs work accurately) and returns cohesive, non-misleading topics in exact
    /// chronological reading order with exact verbatim start anchors.
    /// </summary>
    public async Task<HandoutOutlineResult> AnalyzeHandoutAsync(
        string? userId,
        string rawText,
        string? fileName,
        string lang,
        CancellationToken ct = default)
    {
        var result = new HandoutOutlineResult();
        var clean = StripTrailingReferences((rawText ?? "").Replace("\r\n", "\n").Trim());
        if (clean.Length < 40)
        {
            result.Error = lang == "ph" ? "Masyadong maikli ang notes." : "Not enough readable text found.";
            return result;
        }

        var sample = clean.Length > 20000 ? clean[..20000] : clean;
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);

        var sys = $$"""
            You are TaraQuiz's universal curriculum outliner. Works for ANY academic subject (IT, Science, Math, Nursing, Law, Accounting, History, Literature, Engineering, etc.).

            Read the ENTIRE handout chronologically from top to bottom and output JSON with:
            1. "subjectName": Clean, recognizable Title Case name (2 to 5 words) representing WHAT the handout is about.
               - STRICTLY FORBIDDEN: course codes (IT2222, CS101, etc.), filenames (08_Handout_1), school/publisher headers, emails, or sentence fragments.
            2. "topics": Partition the ENTIRE handout into cohesive, logically grouped topics in EXACT reading order (no skipped sections, no overlap, no backward jumps).
               - BASE TOPIC COUNT STRICTLY ON ACTUAL SUBTOPICS AND CONTENT DENSITY — NEVER on page count (a single landscape page can hold 2 full pages of content).
               - Group adjacent closely-related sub-items naturally (e.g., 1–3 sub-items per topic, roughly 450–1,500 chars each when possible). Do NOT stuff 3 large separate sub-sections into 1 giant catch-all topic, and do NOT split single sentences into micro-topics.
               - A dense 3–6 page handout usually yields 5 to 9 clean focused topics; longer handouts yield 8 to 14 topics.
               - HONEST, ACCURATE TITLES: Every topic "title" MUST accurately describe ALL sub-items contained inside its slice! NEVER name a topic after only 1 item when other items are inside, and NEVER put items from one section under another section's misleading heading.
               - "startAnchor": EXACT verbatim phrase (3 to 7 consecutive words) copied directly from the handout where that topic starts. Do NOT paraphrase the anchor.
               - NEVER include References / Bibliography / Works Cited as a topic.

            Language for titles: {{(isPh ? "Natural English/Taglish keeping technical terms exact" : "Clean English")}}.
            Respond ONLY with strict JSON (no Markdown, no commentary):
            {
              "subjectName": "string",
              "topics": [
                { "title": "string", "startAnchor": "exact verbatim phrase from handout" }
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
                    if (Regex.IsMatch(title, @"^(references?|bibliography|works\s+cited)$", RegexOptions.IgnoreCase))
                        continue;

                    result.Topics.Add(new HandoutTopicPlan
                    {
                        Title = Clamp(title, QuizRules.NameMax),
                        StartAnchor = (t.StartAnchor ?? "").Trim(),
                        SuggestedQuestions = 0
                    });
                }
            }

            result.Ok = result.Topics.Count > 0 || subj is not null;
            Console.WriteLine($"[OUTLINE] Subject=\"{result.SubjectName}\" | Topics={result.Topics.Count}");
            for (var i = 0; i < result.Topics.Count; i++)
                Console.WriteLine($"  {i + 1}. \"{result.Topics[i].Title}\" | anchor=\"{result.Topics[i].StartAnchor}\"");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[OUTLINE] JSON parse error: {ex.Message}");
            result.Error = ex.Message;
        }

        return result;
    }

    /// <summary>
    /// Background streaming quiz generator: NEVER tied to any page lifecycle.
    /// Splits large topics into sequential micro-chunks for uncapped, exhaustive multi-angle coverage,
    /// saves each topic with 1-based FIFO chronological SortOrder on BOTH Topic and QuestionSet,
    /// persists Recent Chats to MySQL, and live-refreshes Sidebar & Library.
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

            var fullText = StripTrailingReferences(rawText.Replace("\r\n", "\n").Trim());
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

            for (var i = 0; i < plans.Count; i++)
                Console.WriteLine($"[SLICE {i + 1}/{plans.Count}] \"{plans[i].Title}\" len={slices[i].Length} chars");

            job.TotalTopics = plans.Count;
            job.Stage = "generating";
            SignalJob(job.UserId);
            await PersistJobAsync(job);

            var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
            var languageLabel = isPh ? "Taglish/Filipino (keep technical terms, syntax, numbers & code exact)" : "English";

            using var aiGate = new SemaphoreSlim(MaxAiConcurrency, MaxAiConcurrency);
            using var saveGate = new SemaphoreSlim(1, 1);
            var globalSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? firstError = null;

            var topicTasks = new List<Task>();
            for (var idx = 0; idx < plans.Count; idx++)
            {
                var topicIdx = idx;
                var plan = plans[topicIdx];
                var slice = slices[topicIdx];

                topicTasks.Add(Task.Run(async () =>
                {
                    if (string.IsNullOrWhiteSpace(slice) || slice.Length < 25)
                        return;

                    var chunks = SplitIntoMicroChunks(slice);
                    var chunkTasks = chunks.Select((chunkText, chunkIdx) => Task.Run(async () =>
                    {
                        await aiGate.WaitAsync();
                        try
                        {
                            return await GenerateChunkQuestionsAsync(
                                job.UserId,
                                job.SubjectName,
                                plan.Title,
                                chunkText,
                                topicIdx + 1,
                                chunkIdx + 1,
                                chunks.Count,
                                languageLabel);
                        }
                        finally
                        {
                            aiGate.Release();
                        }
                    })).ToArray();

                    var chunkResults = await Task.WhenAll(chunkTasks);

                    // Assemble sequentially in exact chronological chunk order (0, 1, 2...)
                    var topicQs = new List<QuestionInput>();
                    var localExactSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var localAccepted = new List<(string AnsKey, HashSet<string> StemTokens)>();
                    string? topicDesc = null;

                    foreach (var cr in chunkResults)
                    {
                        if (cr.Error is not null && firstError is null)
                            firstError = cr.Error;
                        if (string.IsNullOrWhiteSpace(topicDesc) && !string.IsNullOrWhiteSpace(cr.Description))
                            topicDesc = cr.Description;

                        foreach (var candidate in cr.Questions)
                        {
                            var qKey = NormalizeKey(candidate.Q.Text);
                            if (!localExactSeen.Add(qKey)) continue;

                            // Block ONLY near-identical rewordings targeting the exact SAME answer!
                            // Distinct angles/facts sharing a paragraph (different answers) ALL pass.
                            var tokens = ContentTokens(candidate.Q.Text);
                            if (IsSameAnswerNearDuplicate(candidate.AnsKey, tokens, localAccepted))
                                continue;

                            localAccepted.Add((candidate.AnsKey, tokens));
                            topicQs.Add(candidate.Q);
                        }
                    }

                    if (topicQs.Count == 0)
                        return;

                    List<QuestionInput> finalQs;
                    lock (globalSeen)
                    {
                        // Cross-topic: block ONLY literal duplicate question text.
                        // Concepts legitimately reappearing in another topic stay preserved!
                        finalQs = topicQs
                            .Where(q => globalSeen.Add(NormalizeKey(q.Text)))
                            .Take(QuizRules.MaxQuestions)
                            .ToList();
                    }
                    if (finalQs.Count == 0) return;

                    var quizInput = new QuizInput
                    {
                        Title = Clamp(plan.Title, QuizRules.TitleMax),
                        Description = Clamp(
                            topicDesc ?? $"Comprehensive practice covering {plan.Title}.",
                            QuizRules.DescriptionMax),
                        IsNewSubject = true,
                        NewSubjectName = Clamp(job.SubjectName, QuizRules.NameMax),
                        IsNewTopic = true,
                        NewTopicName = Clamp(plan.Title, QuizRules.NameMax),
                        Language = isPh ? "Filipino" : "English",
                        Questions = finalQs
                    };

                    if (QuizRules.Validate(quizInput) is { } vErr)
                    {
                        Console.WriteLine($"[SAVE-SKIP] Topic \"{plan.Title}\" failed QuizRules: {vErr.Key} ({vErr.Arg})");
                        return;
                    }

                    var oneBasedOrder = topicIdx + 1;
                    int savedId;
                    await saveGate.WaitAsync();
                    try
                    {
                        using var scope = _scopes.CreateScope();
                        var quizSvc = scope.ServiceProvider.GetRequiredService<QuizService>();
                        savedId = await quizSvc.SaveAsync(job.UserId, quizInput);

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

                    _refresh.Notify(job.UserId);
                    SignalJob(job.UserId);
                    await PersistJobAsync(job);
                }));
            }

            await Task.WhenAll(topicTasks);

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
            Console.WriteLine($"[DONE] \"{job.SubjectName}\": {job.TotalQuestionsCreated} questions across {job.CompletedTopics}/{job.TotalTopics} topics.");
            _refresh.Notify(job.UserId);
            SignalJob(job.UserId);
            await PersistJobAsync(job);
        }
        catch (Exception ex)
        {
            job.Status = "failed";
            job.Error = Clamp(ex.Message, 200);
            Console.WriteLine($"[JOB-ERR] {ex.Message}");
            SignalJob(job.UserId);
            await PersistJobAsync(job);
        }
    }

    private sealed record ValidatedQuestion(QuestionInput Q, string AnsKey);

    private async Task<(List<ValidatedQuestion> Questions, string? Description, string? Error)> GenerateChunkQuestionsAsync(
        string userId,
        string subjectName,
        string topicTitle,
        string chunkText,
        int topicNumber,
        int chunkNumber,
        int totalChunks,
        string languageLabel)
    {
        var source = chunkText.Length > 2600 ? chunkText[..2600] : chunkText;
        var partNote = totalChunks > 1 ? $" (Section Part {chunkNumber} of {totalChunks})" : "";

        var sys = $$"""
            You are TaraQuiz, a thorough, exam-ready quiz author for ANY academic subject.

            GOAL — EXHAUSTIVE, MULTI-ANGLE COVERAGE (NOT A SUMMARY!)
            Walk through the EXCERPT strictly sentence-by-sentence, bullet-by-bullet, and clause-by-clause in EXACT chronological order.
            DO NOT compress a whole paragraph or definition into just 1 question!
            A single substantive item or paragraph SHOULD yield MULTIPLE distinct questions testing every worthwhile fact, detail, and angle inside it.

            QUESTION ANGLES TO EXTRACT FROM EACH SENTENCE/ITEM (use ALL that actually appear in the EXCERPT):
            1. Exact Term / Concept from its definition or description.
            2. Key condition, qualifier, requirement, or completing phrase (great for fill-in-the-blank "___").
            3. Specific example, brand, product, tool, case, or mechanism mentioned.
            4. Named source, author, organization, study, year, date, statistic, ratio, or measurement unit.
            5. Cause, effect, benefit, purpose, limitation, risk, or consequence.
            6. Short realistic scenario/situation asking which term, principle, or outcome from the EXCERPT applies.
            7. Contrast / accurate distinction among ideas mentioned in the EXCERPT (as a 4-choice MC — NEVER True/False).

            STRICT RULES:
            - Output language: {{languageLabel}}
            - Stay 100% INSIDE the EXCERPT. Zero outside facts. Zero hallucination.
            - EXACT CHRONOLOGICAL ORDER: Questions must appear in the exact top-to-bottom order their facts appear in the EXCERPT.
            - NO artificial cap: Generate as many distinct, high-value questions as the EXCERPT genuinely supports — never skip useful numbers, years, ratios, examples, qualifiers, or secondary clauses!
            - Do NOT invent filler or ask the exact same fact with the exact same answer twice.

            EXACT HANDOUT ACCURACY (CRITICAL FOR EXAMS):
            - Every correct answer MUST use the EXACT term, phrase, name, ratio, or number from the EXCERPT.
            - NEVER paraphrase, generalize, or replace handout terms with synonyms.

            MIX 3 NATURAL QUESTION STYLES:
            1. Direct question ending with "?" (e.g., asking for a term, year, ratio, example, cause, or effect).
            2. Fill-in-the-blank containing "___" (replacing one exact key term/phrase/number).
            3. Complete definition / clue statement ending with "." (at least 7 words, NO labels like "Definition:" or "Example:").

            CHOICES — STRICTLY 4 UNIQUE SHORT OPTIONS (for both Multiple Choice & Identification mode):
            - EXACTLY 4 unique choices per question (NEVER 2, NEVER 3).
            - Each choice MUST be concise: 1 to 3 words (max 4 words; or 1 short number/code/symbol/ratio token).
            - All 4 choices MUST be the same kind of thing and similar length (all terms, all years, all ratios, all examples, or all short phrases).
            - Use plausible distractors from nearby ideas/values in the EXCERPT (or realistic parallel values for years/ratios).
            - FORBIDDEN choices: "True", "False", "All of the above", "None of the above", "Both A and B".
            - NEVER leak the exact correct answer inside the question "text" (unless blanked out with "___").

            GROUNDING:
            - Include "evidence": a SHORT exact verbatim phrase copied straight from the EXCERPT proving the answer.
            - Include "correctIndex": integer 0 to 3.
            - Include "explanation": 1 crisp sentence strictly grounded in the EXCERPT.

            OUTPUT — STRICT JSON ONLY (no Markdown, no extra text):
            {
              "description": "One short sentence summarizing the section.",
              "questions": [
                {
                  "evidence": "exact short quote copied verbatim from excerpt",
                  "text": "Clear question (?), blank (___), or 7+ word clue statement (.).",
                  "choices": ["Option A", "Option B", "Option C", "Option D"],
                  "correctIndex": 0,
                  "explanation": "One crisp sentence grounded in the excerpt."
                }
              ]
            }
            """;

        var userPrompt =
            $"Subject: {subjectName}\nTopic: {topicTitle}{partNote}\n" +
            $"Extract ALL distinct testable facts, clauses, details, numbers, years, examples, and scenarios in exact reading order.\n\n" +
            $"EXCERPT:\n{source}";

        var attempt = await RunSingleChunkAttemptAsync(userId, sys, userPrompt, topicTitle, topicNumber, chunkNumber, source);
        if (attempt.Questions.Count == 0 && source.Length >= 60)
        {
            // One automatic retry so fast free-tier hiccups never drop an entire chunk
            Console.WriteLine($"[CHUNK {topicNumber}.{chunkNumber}] retrying after 0 valid ({attempt.Error ?? "empty"})");
            await Task.Delay(350);
            attempt = await RunSingleChunkAttemptAsync(userId, sys, userPrompt, topicTitle, topicNumber, chunkNumber, source);
        }

        return attempt;
    }

    private async Task<(List<ValidatedQuestion> Questions, string? Description, string? Error)> RunSingleChunkAttemptAsync(
        string userId,
        string sys,
        string userPrompt,
        string topicTitle,
        int topicNumber,
        int chunkNumber,
        string source)
    {
        var collected = new List<ValidatedQuestion>();
        var rejected = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Reject(string reason) => rejected[reason] = rejected.TryGetValue(reason, out var c) ? c + 1 : 1;

        var res = await _router.CompleteChatJsonAsync(
            userId, sys, Array.Empty<ChatTurn>(), userPrompt, $"[c{topicNumber}.{chunkNumber}] ");
        if (!res.Ok)
            return (collected, null, res.Error);

        string? desc = null;
        string? lastErr = null;
        var rawCount = 0;

        try
        {
            var json = ExtractJsonObject(res.Json);
            var parsed = JsonSerializer.Deserialize<TopicQuizJsonDto>(json, JsonOpts);
            desc = parsed?.Description?.Trim();

            if (parsed?.Questions is { Count: > 0 })
            {
                rawCount = parsed.Questions.Count;
                var localSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var localAccepted = new List<(string AnsKey, HashSet<string> StemTokens)>();
                var sourceStemSet = StemTokenSet(source);
                var sourceNorm = NormalizeKey(source);
                var sourceRawLower = CollapseWs(source.ToLowerInvariant());

                foreach (var raw in parsed.Questions)
                {
                    var qText = Clamp(CollapseWs((raw.Text ?? "").Trim()), QuizRules.QuestionMax);
                    if (!IsValidQuestionText(qText))
                    {
                        Reject("style");
                        continue;
                    }

                    if (!localSeen.Add(NormalizeKey(qText)))
                    {
                        Reject("dup");
                        continue;
                    }

                    var rawChoices = (raw.Choices ?? new List<string>())
                        .Select(c => Clamp(CollapseWs((c ?? "").Trim()), QuizRules.ChoiceMax))
                        .Where(c => !string.IsNullOrWhiteSpace(c))
                        .ToList();

                    if (rawChoices.Count < 4)
                    {
                        Reject("badChoices");
                        continue;
                    }

                    var rawIdx = Math.Clamp(raw.CorrectIndex, 0, rawChoices.Count - 1);
                    var correctText = rawChoices[rawIdx];

                    var distinct = new List<string>();
                    var cSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var c in rawChoices)
                    {
                        if (IsBannedChoice(c)) continue;
                        if (cSeen.Add(c)) distinct.Add(c);
                        if (distinct.Count == 4) break;
                    }

                    if (distinct.Count != 4)
                    {
                        Reject("badChoices");
                        continue;
                    }

                    if (distinct.Any(c => CountWords(c) > 4 || c.Length > 55))
                    {
                        Reject("longChoice");
                        continue;
                    }

                    var correctIdx = distinct.FindIndex(c => string.Equals(c, correctText, StringComparison.OrdinalIgnoreCase));
                    if (correctIdx < 0)
                    {
                        Reject("badChoices");
                        continue;
                    }

                    var finalCorrect = distinct[correctIdx];
                    var ansKey = KeyOrRaw(finalCorrect);

                    // ZERO answer leakage: reject if exact answer term appears verbatim inside non-blank stem
                    if (ansKey.Length >= 4 && !qText.Contains("___", StringComparison.Ordinal))
                    {
                        var qKey = " " + KeyOrRaw(qText) + " ";
                        if (qKey.Contains(" " + ansKey + " ", StringComparison.Ordinal))
                        {
                            Reject("leak");
                            continue;
                        }
                    }

                    // Verbatim quote grounding (with strict source fallback if model omitted quote)
                    var evidence = Clamp(CollapseWs((raw.Evidence ?? "").Trim()), 500);
                    var hasEvidence = evidence.Length >= 8;
                    if (hasEvidence)
                    {
                        if (!EvidenceFoundInSource(evidence, sourceNorm, sourceRawLower, sourceStemSet))
                        {
                            Reject("noEvid");
                            continue;
                        }
                    }
                    else
                    {
                        var qTokens = ContentTokens(qText);
                        if (qTokens.Count >= 2)
                        {
                            var hits = qTokens.Count(t => sourceStemSet.Contains(StemToken(t)));
                            if (hits * 2 < qTokens.Count)
                            {
                                Reject("noEvid");
                                continue;
                            }
                        }
                    }

                    // Correct answer must be supported by the excerpt OR its verified evidence quote
                    if (!AnswerSupportedBySource(finalCorrect, sourceNorm, sourceRawLower, sourceStemSet, evidence))
                    {
                        Reject("noAns");
                        continue;
                    }

                    // Same-chunk near-duplicate guard (ONLY blocks same answer + very similar wording)
                    var qStemTokens = ContentTokens(qText);
                    if (IsSameAnswerNearDuplicate(ansKey, qStemTokens, localAccepted))
                    {
                        Reject("dup");
                        continue;
                    }

                    var exp = Clamp(CollapseWs((raw.Explanation ?? "").Trim()), QuizRules.ExplanationMax);
                    if (string.IsNullOrWhiteSpace(exp))
                        exp = hasEvidence ? Clamp(evidence, QuizRules.ExplanationMax) : $"Based on the handout section covering {topicTitle}.";

                    var (shuffled, newCorrectIdx) = ShuffleChoices(distinct, correctIdx);

                    localAccepted.Add((ansKey, qStemTokens));
                    collected.Add(new ValidatedQuestion(new QuestionInput
                    {
                        Type = QuestionType.MultipleChoice,
                        Text = qText,
                        Choices = shuffled.Select(t => new ChoiceInput { Text = t }).ToList(),
                        Correct = newCorrectIdx,
                        Answer = "",
                        Explanation = exp,
                        SourcePassage = hasEvidence ? evidence : null
                    }, ansKey));
                }
            }
        }
        catch (Exception ex)
        {
            lastErr = ex.Message;
            Console.WriteLine($"[CHUNK {topicNumber}.{chunkNumber}] JSON parse error: {ex.Message}");
        }

        var rejText = rejected.Count == 0
            ? "none"
            : string.Join(", ", rejected.Select(kv => $"{kv.Key}:{kv.Value}"));
        Console.WriteLine($"[CHUNK {topicNumber}.{chunkNumber}] kept {collected.Count}/{rawCount} | rejected: {rejText}");

        return (collected, desc, collected.Count > 0 ? null : lastErr);
    }

    private static bool IsValidQuestionText(string qText)
    {
        if (qText.Length < 14) return false;
        if (Regex.IsMatch(qText, @"^(example|definition|note|topic|summary|answer|q\d+)\s*:", RegexOptions.IgnoreCase))
            return false;
        if (qText.EndsWith('?')) return true;
        if (qText.Contains("___", StringComparison.Ordinal)) return true;
        return qText.EndsWith('.') && CountWords(qText) >= 7;
    }

    private static bool IsBannedChoice(string c)
    {
        var low = c.Trim().TrimEnd('.').ToLowerInvariant();
        return low is "all of the above" or "none of the above" or "both a and b" or "both a & b"
            or "true" or "false" or "true or false" or "none" or "n/a" or "a and b" or "all of these";
    }

    private static bool EvidenceFoundInSource(
        string evidence,
        string sourceNorm,
        string sourceRawLower,
        HashSet<string> sourceStemSet)
    {
        var evRaw = CollapseWs(evidence.ToLowerInvariant());
        if (NoLetters(evidence))
            return sourceRawLower.Contains(evRaw, StringComparison.Ordinal);

        var evNorm = NormalizeKey(evidence);
        if (evNorm.Length >= 8 && sourceNorm.Contains(evNorm, StringComparison.Ordinal))
            return true;

        var tokens = ContentTokens(evidence);
        if (tokens.Count == 0)
            return evNorm.Length > 0 && sourceNorm.Contains(evNorm, StringComparison.Ordinal);

        var hits = tokens.Count(t => sourceStemSet.Contains(StemToken(t)));
        return hits >= Math.Max(1, (int)Math.Ceiling(tokens.Count * 0.65));
    }

    private static bool AnswerSupportedBySource(
        string answer,
        string sourceNorm,
        string sourceRawLower,
        HashSet<string> sourceStemSet,
        string evidence)
    {
        var ansTrim = CollapseWs(answer.ToLowerInvariant());
        var evRaw = CollapseWs(evidence.ToLowerInvariant());
        var evNorm = NormalizeKey(evidence);

        if (NoLetters(answer))
        {
            if (sourceRawLower.Contains(ansTrim, StringComparison.Ordinal)) return true;
            if (evRaw.Length > 0 && evRaw.Contains(ansTrim, StringComparison.Ordinal)) return true;
            var ansNormNum = NormalizeKey(answer);
            return ansNormNum.Length > 0 && (sourceNorm.Contains(ansNormNum, StringComparison.Ordinal) || evNorm.Contains(ansNormNum, StringComparison.Ordinal));
        }

        var ansNorm = NormalizeKey(answer);
        if (ansNorm.Length > 0 && (sourceNorm.Contains(ansNorm, StringComparison.Ordinal) || evNorm.Contains(ansNorm, StringComparison.Ordinal)))
            return true;

        var ansTokens = ContentTokens(answer);
        if (ansTokens.Count == 0) return false;

        var evStems = evidence.Length > 0 ? StemTokenSet(evidence) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hits = ansTokens.Count(t =>
        {
            var st = StemToken(t);
            return sourceStemSet.Contains(st) || evStems.Contains(st);
        });

        return hits >= Math.Max(1, (int)Math.Ceiling(ansTokens.Count * 0.60));
    }

    private static bool IsSameAnswerNearDuplicate(
        string ansKey,
        HashSet<string> tokens,
        List<(string AnsKey, HashSet<string> StemTokens)> existing)
    {
        if (tokens.Count == 0) return false;
        foreach (var item in existing)
        {
            if (!string.Equals(item.AnsKey, ansKey, StringComparison.OrdinalIgnoreCase))
                continue;
            if (item.StemTokens.Count == 0) continue;

            var inter = tokens.Count(t => item.StemTokens.Contains(t));
            var union = tokens.Count + item.StemTokens.Count - inter;
            if (union > 0 && (double)inter / union >= 0.72)
                return true;
        }
        return false;
    }

    private static (List<string> Shuffled, int NewCorrectIdx) ShuffleChoices(List<string> choices, int correctIdx)
    {
        var items = choices.Select((text, idx) => (text, isCorrect: idx == correctIdx)).ToList();
        for (var i = items.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
        var newIdx = items.FindIndex(x => x.isCorrect);
        return (items.Select(x => x.text).ToList(), newIdx >= 0 ? newIdx : 0);
    }

    /// <summary>
    /// Splits any long topic slice into sequential, sentence-safe micro-chunks (~550–800 chars)
    /// so fast models never summarize a large section into only 3–6 questions.
    /// </summary>
    private static List<string> SplitIntoMicroChunks(string slice)
    {
        var clean = slice.Trim();
        if (clean.Length <= ChunkSingleLimitChars)
            return new List<string> { clean };

        // Step 1: break into natural paragraph units first
        var blocks = new List<string>();
        foreach (var para in Regex.Split(clean, @"\n\s*\n+"))
        {
            var p = para.Trim();
            if (p.Length == 0) continue;
            if (p.Length <= ChunkSoftLimitChars)
            {
                blocks.Add(p);
                continue;
            }

            // Step 2: break oversized paragraph by lines / bullet entries
            foreach (var line in p.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var l = line.Trim();
                if (l.Length == 0) continue;
                if (l.Length <= ChunkSoftLimitChars)
                {
                    blocks.Add(l);
                    continue;
                }

                // Step 3: break oversized line by sentence boundaries
                var sentences = Regex.Split(l, @"(?<=[.?!])\s+(?=[A-Z0-9""'\(\[])");
                foreach (var sent in sentences)
                {
                    var s = sent.Trim();
                    if (s.Length > 0) blocks.Add(s);
                }
            }
        }

        // Step 4: greedily pack sequential blocks into micro-chunks
        var chunks = new List<string>();
        var current = "";
        foreach (var b in blocks)
        {
            if (current.Length == 0)
            {
                current = b;
            }
            else if (current.Length + 2 + b.Length <= ChunkSoftLimitChars)
            {
                current = current + "\n\n" + b;
            }
            else
            {
                chunks.Add(current);
                current = b;
            }
        }
        if (current.Length > 0)
            chunks.Add(current);

        // Merge tiny trailing fragment back into previous chunk
        if (chunks.Count >= 2 && chunks[^1].Length < ChunkMinTailChars)
        {
            chunks[^2] = chunks[^2] + "\n\n" + chunks[^1];
            chunks.RemoveAt(chunks.Count - 1);
        }

        // Keep chunk count bounded while preserving 100% of text in chronological order
        while (chunks.Count > MaxChunksPerTopic)
        {
            var bestIdx = 0;
            var bestLen = int.MaxValue;
            for (var i = 0; i < chunks.Count - 1; i++)
            {
                var combined = chunks[i].Length + chunks[i + 1].Length;
                if (combined < bestLen)
                {
                    bestLen = combined;
                    bestIdx = i;
                }
            }
            chunks[bestIdx] = chunks[bestIdx] + "\n\n" + chunks[bestIdx + 1];
            chunks.RemoveAt(bestIdx + 1);
        }

        return chunks;
    }

    /// <summary>
    /// Zero-bleed exact slicing using whitespace- & punctuation-flexible monotonic anchor matching.
    /// </summary>
    private static List<string> SliceByAnchors(string text, List<HandoutTopicPlan> plans)
    {
        var anchors = new int[plans.Count];
        var searchFrom = 0;

        for (var i = 0; i < plans.Count; i++)
        {
            var found = FindAnchorMonotonic(text, plans[i].StartAnchor, searchFrom);
            anchors[i] = found;
            if (found >= 0) searchFrom = found + 1;
        }

        var foundCount = anchors.Count(x => x >= 0);
        if (foundCount < Math.Max(1, plans.Count / 2))
        {
            // Fallback proportional non-overlapping split on paragraph boundaries
            var segLen = Math.Max(300, text.Length / plans.Count);
            var outList = new List<string>(plans.Count);
            var cursor = 0;
            for (var i = 0; i < plans.Count; i++)
            {
                if (i == plans.Count - 1)
                {
                    outList.Add(text[cursor..].Trim());
                    break;
                }
                var target = Math.Min(text.Length, (i + 1) * segLen);
                var cut = text.IndexOf('\n', target);
                if (cut < 0 || cut - target > 250) cut = target;
                cut = Math.Clamp(cut, cursor, text.Length);
                outList.Add(text[cursor..cut].Trim());
                cursor = cut;
            }
            return outList;
        }

        // Fill any missing anchors proportionally between neighboring found anchors (zero overlap!)
        var resolved = (int[])anchors.Clone();
        for (var i = 0; i < resolved.Length; i++)
        {
            if (resolved[i] >= 0) continue;

            var prevIdx = -1;
            for (var p = i - 1; p >= 0; p--)
                if (resolved[p] >= 0) { prevIdx = p; break; }

            var nextIdx = -1;
            for (var n = i + 1; n < resolved.Length; n++)
                if (resolved[n] >= 0) { nextIdx = n; break; }

            var leftPos = prevIdx >= 0 ? resolved[prevIdx] : 0;
            var rightPos = nextIdx >= 0 ? resolved[nextIdx] : text.Length;
            var spanCount = (nextIdx >= 0 ? nextIdx : resolved.Length) - prevIdx;
            var step = Math.Max(1, (rightPos - leftPos) / Math.Max(1, spanCount));
            resolved[i] = Math.Clamp(leftPos + step, leftPos, rightPos);
        }

        var slices = new string[plans.Count];
        for (var i = 0; i < plans.Count; i++)
        {
            var start = i == 0 ? 0 : resolved[i];
            var end = i == plans.Count - 1 ? text.Length : resolved[i + 1];
            start = Math.Clamp(start, 0, text.Length);
            end = Math.Clamp(end, start, text.Length);
            slices[i] = text[start..end].Trim();
        }

        return slices.ToList();
    }

    private static int FindAnchorMonotonic(string text, string? anchor, int searchFrom)
    {
        if (string.IsNullOrWhiteSpace(anchor) || searchFrom >= text.Length) return -1;

        var raw = anchor.Trim();
        var direct = text.IndexOf(raw, searchFrom, StringComparison.OrdinalIgnoreCase);
        if (direct >= 0) return direct;

        var tokens = Regex.Matches(raw, @"[A-Za-z0-9]+")
            .Select(m => m.Value)
            .ToList();
        if (tokens.Count == 0) return -1;

        // Flexible whitespace/punctuation regex: try up to 6, 4, then 3 tokens
        foreach (var take in new[] { Math.Min(6, tokens.Count), 4, 3, 2 }.Distinct())
        {
            if (tokens.Count < take) continue;
            if (take == 1 && tokens[0].Length < 5) continue;
            var pattern = string.Join(@"[\s\p{P}]+", tokens.Take(take).Select(Regex.Escape));
            var m = Regex.Match(text[searchFrom..], pattern, RegexOptions.IgnoreCase);
            if (m.Success) return searchFrom + m.Index;
        }

        return -1;
    }

    private static string StripTrailingReferences(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var match = Regex.Match(
            text,
            @"(?m)^\s*(?:references|bibliography|works\s+cited)\s*:?\s*$",
            RegexOptions.IgnoreCase);
        if (match.Success && match.Index > text.Length / 2)
            return text[..match.Index].TrimEnd();
        return text;
    }

    private static List<HandoutTopicPlan> BuildFallbackPlans(string text)
    {
        var count = Math.Clamp((int)Math.Ceiling(text.Length / 1800.0), 4, 10);
        return Enumerable.Range(1, count)
            .Select(i => new HandoutTopicPlan { Title = $"Section {i}" })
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

    private static bool NoLetters(string s) => !s.Any(char.IsLetter);

    private static string KeyOrRaw(string s) =>
        NoLetters(s) ? CollapseWs(s.ToLowerInvariant()) : NormalizeKey(s);

    private static string NormalizeKey(string s) =>
        Regex.Replace((s ?? "").ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();

    private static string CollapseWs(string s) =>
        Regex.Replace(s ?? "", @"\s+", " ").Trim();

    private static int CountWords(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        return s.Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static HashSet<string> ContentTokens(string s)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches((s ?? "").ToLowerInvariant(), @"[a-z0-9]+"))
        {
            var t = m.Value;
            if (t.Length < 2) continue;
            if (!StopWords.Contains(t)) set.Add(t);
        }
        return set;
    }

    private static HashSet<string> StemTokenSet(string s)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches((s ?? "").ToLowerInvariant(), @"[a-z0-9]+"))
        {
            var t = m.Value;
            if (t.Length < 2) continue;
            set.Add(t);
            set.Add(StemToken(t));
        }
        return set;
    }

    private static string StemToken(string t)
    {
        if (t.Length < 5) return t;
        if (t.EndsWith("ies", StringComparison.Ordinal) && t.Length > 5) return t[..^3] + "y";
        if (t.EndsWith("tion", StringComparison.Ordinal) && t.Length > 6) return t[..^3] + "t";
        if (t.EndsWith("ment", StringComparison.Ordinal) && t.Length > 6) return t[..^4];
        if (t.EndsWith("ing", StringComparison.Ordinal) && t.Length > 6) return t[..^3];
        if (t.EndsWith("ed", StringComparison.Ordinal) && t.Length > 5) return t[..^2];
        if (t.EndsWith("es", StringComparison.Ordinal) && t.Length > 5) return t[..^2];
        if (t.EndsWith("s", StringComparison.Ordinal) && !t.EndsWith("ss", StringComparison.Ordinal)) return t[..^1];
        return t;
    }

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
    }

    private sealed class TopicQuizJsonDto
    {
        public string? Description { get; set; }
        public List<TopicQuestionDto>? Questions { get; set; }
    }

    private sealed class TopicQuestionDto
    {
        public string? Evidence { get; set; }
        public string? Text { get; set; }
        public List<string>? Choices { get; set; }
        public int CorrectIndex { get; set; }
        public string? Explanation { get; set; }
    }
}