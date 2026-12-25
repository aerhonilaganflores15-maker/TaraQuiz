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
    public string ParentSection { get; set; } = "";
    public int SuggestedQuestions { get; set; } = 0; // Kept for compatibility; qualitative & uncapped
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
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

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

    public void ReplaceNode(LiveTopicNode node, string? latestQuestion)
    {
        lock (_lock)
        {
            var idx = _nodes.FindIndex(n => n.QuizId == node.QuizId);
            if (idx >= 0) _nodes[idx] = node;
            else _nodes.Add(node);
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
    private const int RecentChatMaxIdleDays = 7;
    // Balanced real-character target so topics have even study weight (qualitative, zero hardcoded counts)
    private const int MaxBalancedGroupChars = 1450;
    private const int SplitFourMinChars = 1500;
    private const int MinQuestionsPerTopic = 5;
    // Sequential calls keep Groq TPM usage clean so stronger models handle more topics
    private const int MaxAiConcurrency = 1;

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

    public async Task TouchJobActivityAsync(string userId, string jobId)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(jobId)) return;
        var now = DateTime.UtcNow;
        if (_jobs.TryGetValue(jobId, out var job) && string.Equals(job.UserId, userId, StringComparison.Ordinal))
            job.CreatedUtc = now;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.AiJobs
                .Where(a => a.Provider == RecentChatProvider && a.Model == jobId && a.CreatedByUserId == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, now));
        }
        catch { }
        SignalJob(userId);
    }

    private async Task HydrateUserJobsAsync(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        if (!_hydratedUsers.TryAdd(userId, 1)) return;
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-RecentChatMaxIdleDays);
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.AiJobs
                .Where(a => a.Provider == RecentChatProvider && a.CreatedByUserId == userId && a.CreatedAt < cutoff)
                .ExecuteDeleteAsync();
            var rows = await db.AiJobs.AsNoTracking()
                .Where(a => a.Provider == RecentChatProvider && a.CreatedByUserId == userId)
                .OrderByDescending(a => a.CreatedAt)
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
    /// Universal Pass 1 (compact prompt): Extracts every atomic sub-item in exact reading order
    /// with parent section + verbatim anchor. C# measures exact lengths & groups them into balanced topics.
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
            Extract the exact chronological structure of this academic handout (any subject).
            Rules:
            - "subjectName": Clean Title Case topic name (2-5 words). No course codes, filenames, school headers, or emails.
            - "items": List EVERY distinct numbered item or sub-heading in exact top-to-bottom order. Do NOT merge separate items. Ignore bibliography/citation References (author/year/URL lists), but KEEP actual concept headings (e.g., a topic named "References"). Base strictly on content (never page count).
            - Each item has:
              - "parentSection": Exact major heading it sits under (same string for siblings under that heading).
              - "title": Short exact label of THIS sub-item (1-5 words).
              - "startAnchor": Exact verbatim phrase (3-7 consecutive words) where THIS sub-item starts.
            Language: {{(isPh ? "English/Taglish keeping technical terms exact" : "English")}}.
            Strict JSON only:
            {"subjectName":"string","items":[{"parentSection":"string","title":"string","startAnchor":"exact words"}]}
            """;

        var res = await _router.CompleteChatJsonAsync(
            userId, sys, Array.Empty<ChatTurn>(),
            $"HINT: {fileName ?? "notes"}\n\n{sample}",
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

            var rawList = parsed?.Items is { Count: > 0 } ? parsed.Items : parsed?.Topics;
            if (rawList is { Count: > 0 })
            {
                foreach (var t in rawList)
                {
                    var title = (t.Title ?? "").Trim();
                    if (title.Length < 2) continue;
                    if (Regex.IsMatch(title, @"^(reference\s+list|bibliography|works\s+cited|further\s+reading|mga\s+sanggunian)$", RegexOptions.IgnoreCase))
                        continue;

                    result.Topics.Add(new HandoutTopicPlan
                    {
                        Title = Clamp(title, QuizRules.NameMax),
                        StartAnchor = (t.StartAnchor ?? "").Trim(),
                        ParentSection = (t.ParentSection ?? "").Trim(),
                        SuggestedQuestions = 0
                    });
                }
            }

            result.Ok = result.Topics.Count > 0 || subj is not null;
            Console.WriteLine($"[OUTLINE] Subject=\"{result.SubjectName}\" | AtomicItems={result.Topics.Count}");
            for (var i = 0; i < result.Topics.Count; i++)
                Console.WriteLine($"  {i + 1}. [{result.Topics[i].ParentSection}] \"{result.Topics[i].Title}\" | anchor=\"{result.Topics[i].StartAnchor}\"");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[OUTLINE] JSON parse error: {ex.Message}");
            result.Error = ex.Message;
        }

        return result;
    }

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

    private sealed record AtomicSlice(HandoutTopicPlan Plan, string Text);
    private sealed record BalancedTopicGroup(string Title, string CombinedText, List<string> SubItemTitles);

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
            if (pdfImages is { Count: > 0 })
            {
                var visionItems = await _router.TranscribePdfImagesAsync(job.UserId, pdfImages, lang);
                if (visionItems.Count > 0)
                    fullText = PdfTextExtractor.MergeVisionTranscriptions(fullText, visionItems);
            }
            fullText = StripTrailingReferences(fullText);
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
            var rawSlices = SliceByAnchors(fullText, plans);
            var atomicItems = new List<AtomicSlice>(plans.Count);
            for (var i = 0; i < plans.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(rawSlices[i]) && rawSlices[i].Length >= 25)
                    atomicItems.Add(new AtomicSlice(plans[i], rawSlices[i]));
            }

            var balancedGroups = GroupItemsBalanced(atomicItems);

            for (var i = 0; i < balancedGroups.Count; i++)
                Console.WriteLine($"[TOPIC {i + 1}/{balancedGroups.Count}] \"{balancedGroups[i].Title}\" len={balancedGroups[i].CombinedText.Length} chars | items={balancedGroups[i].SubItemTitles.Count}");

            job.TotalTopics = balancedGroups.Count;
            job.Stage = "generating";
            SignalJob(job.UserId);
            await PersistJobAsync(job);

            var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
            var languageLabel = isPh ? "Taglish/Filipino (keep technical terms, syntax, numbers & code exact)" : "English";

            using var aiGate = new SemaphoreSlim(MaxAiConcurrency, MaxAiConcurrency);
            var globalSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? firstError = null;
            var savedOrder = 0;
            var mergedTopicsCount = 0;
            var pendingSubTitles = new List<string>();
            var pendingQs = new List<QuestionInput>();
            string? pendingDesc = null;
            (int QuizId, int OrderIndex, List<string> SubTitles, int QuestionCount)? lastSaved = null;

            async Task SaveBatchAsync(List<string> subTitles, List<QuestionInput> questions, string? description)
            {
                if (questions.Count == 0) return;
                var title = BuildHonestGroupTitle("", subTitles);
                var quizInput = new QuizInput
                {
                    Title = Clamp(title, QuizRules.TitleMax),
                    Description = Clamp(description ?? $"Practice questions covering {title}.", QuizRules.DescriptionMax),
                    IsNewSubject = true,
                    NewSubjectName = Clamp(job.SubjectName, QuizRules.NameMax),
                    IsNewTopic = true,
                    NewTopicName = Clamp(title, QuizRules.NameMax),
                    Language = isPh ? "Filipino" : "English",
                    Questions = questions
                };

                if (QuizRules.Validate(quizInput) is { } vErr)
                {
                    Console.WriteLine($"[SAVE-SKIP] Topic \"{title}\" failed QuizRules: {vErr.Key} ({vErr.Arg})");
                    return;
                }

                var oneBasedOrder = ++savedOrder;
                int savedId;
                using (var scope = _scopes.CreateScope())
                {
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

                lastSaved = (savedId, oneBasedOrder, subTitles.ToList(), questions.Count);
                job.Stage = "building";
                job.TotalTopics = Math.Max(savedOrder, balancedGroups.Count - mergedTopicsCount);
                job.AddNode(new LiveTopicNode(savedId, oneBasedOrder, title, questions.Count), questions[0].Text);
                _refresh.Notify(job.UserId);
                SignalJob(job.UserId);
                await PersistJobAsync(job);
            }

            for (var topicIdx = 0; topicIdx < balancedGroups.Count; topicIdx++)
            {
                if (topicIdx > 0) await Task.Delay(1500);
                var group = balancedGroups[topicIdx];
                await aiGate.WaitAsync();
                TopicAttemptResult generated;
                try
                {
                    generated = await GenerateTopicQuestionsAsync(
                        job.UserId,
                        job.SubjectName,
                        group,
                        topicIdx + 1,
                        languageLabel);
                }
                finally
                {
                    aiGate.Release();
                }

                if (generated.Error is not null && firstError is null)
                    firstError = generated.Error;
                if (generated.Questions.Count == 0)
                    continue;

                var topicQs = new List<QuestionInput>();
                var localExactSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var localAccepted = new List<AcceptedQuestionMeta>();
                foreach (var candidate in generated.Questions)
                {
                    var qKey = NormalizeKey(candidate.Q.Text);
                    if (!localExactSeen.Add(qKey)) continue;
                    var tokens = ContentTokens(candidate.Q.Text);
                    if (ShouldSkipDuplicateOrSameLogic(candidate.AnsKey, tokens, candidate.EvidenceNorm, candidate.EvidenceTokens, localAccepted) is not null)
                        continue;
                    // Cross-topic: block ONLY literal duplicate question text.
                    // Concepts reappearing legitimately in another topic stay preserved.
                    if (!globalSeen.Add(qKey)) continue;
                    localAccepted.Add(new AcceptedQuestionMeta(candidate.AnsKey, tokens, candidate.EvidenceNorm, candidate.EvidenceTokens));
                    topicQs.Add(candidate.Q);
                    if (topicQs.Count >= QuizRules.MaxQuestions) break;
                }

                if (topicQs.Count == 0)
                    continue;

                var curSubTitles = group.SubItemTitles.Count > 0
                    ? group.SubItemTitles.ToList()
                    : new List<string> { group.Title };

                if (pendingQs.Count > 0 && pendingQs.Count + topicQs.Count > QuizRules.MaxQuestions)
                {
                    await SaveBatchAsync(pendingSubTitles, pendingQs, pendingDesc);
                    pendingSubTitles = new List<string>();
                    pendingQs = new List<QuestionInput>();
                    pendingDesc = null;
                }

                var wasMerged = pendingQs.Count > 0;
                if (wasMerged)
                    mergedTopicsCount++;

                pendingSubTitles.AddRange(curSubTitles);
                pendingQs.AddRange(topicQs);
                pendingDesc = wasMerged ? null : generated.Description;

                if (pendingQs.Count < MinQuestionsPerTopic)
                {
                    Console.WriteLine($"[HOLD-SMALL] \"{BuildHonestGroupTitle("", pendingSubTitles)}\" ({pendingQs.Count} Qs < {MinQuestionsPerTopic}) — merging with neighbor.");
                    continue;
                }

                if (wasMerged)
                    Console.WriteLine($"[MERGE-TOPIC] \"{BuildHonestGroupTitle("", pendingSubTitles)}\" ({pendingQs.Count} Qs, chronological)");

                await SaveBatchAsync(pendingSubTitles, pendingQs, pendingDesc);
                pendingSubTitles = new List<string>();
                pendingQs = new List<QuestionInput>();
                pendingDesc = null;
            }

            // Flush any trailing < 5 topic chronologically into the last saved topic
            if (pendingQs.Count > 0)
            {
                if (lastSaved is { } prev && prev.QuestionCount + pendingQs.Count <= QuizRules.MaxQuestions)
                {
                    var mergedSubTitles = prev.SubTitles.Concat(pendingSubTitles).ToList();
                    var mergedTitle = BuildHonestGroupTitle("", mergedSubTitles);
                    var newCount = prev.QuestionCount + pendingQs.Count;
                    var language = isPh ? "Filipino" : "English";

                    using (var scope = _scopes.CreateScope())
                    {
                        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                        var qs = await db.QuestionSets
                            .Include(x => x.Topic)
                            .FirstOrDefaultAsync(x => x.Id == prev.QuizId);
                        if (qs is not null)
                        {
                            qs.Title = Clamp(mergedTitle, QuizRules.TitleMax);
                            qs.Description = Clamp($"Practice questions covering {mergedTitle}.", QuizRules.DescriptionMax);
                            if (qs.Topic is not null)
                                qs.Topic.Name = Clamp(mergedTitle, QuizRules.NameMax);

                            foreach (var q in pendingQs)
                            {
                                var cleanPassage = q.SourcePassage?.Trim();
                                if (string.IsNullOrEmpty(cleanPassage)) cleanPassage = null;
                                else if (cleanPassage.Length > 500) cleanPassage = cleanPassage[..500];

                                var cleanExp = string.IsNullOrWhiteSpace(q.Explanation) ? null : q.Explanation.Trim();
                                var preBaked = cleanExp is null
                                    ? null
                                    : System.Text.Json.JsonSerializer.Serialize(new
                                    {
                                        explanation = cleanExp,
                                        sourcePassage = cleanPassage
                                    });

                                var question = new Question
                                {
                                    Text = q.Text.Trim(),
                                    Explanation = cleanExp,
                                    Difficulty = "Medium",
                                    Language = language,
                                    Type = q.Type,
                                    SourcePassage = cleanPassage,
                                    PreBakedExplanationJson = preBaked,
                                    Topic = qs.Topic
                                };

                                if (q.Type == QuestionType.Identification)
                                {
                                    question.Choices.Add(new Choice { Text = q.Answer.Trim(), IsCorrect = true });
                                }
                                else
                                {
                                    for (var i = 0; i < q.Choices.Count; i++)
                                    {
                                        if (string.IsNullOrWhiteSpace(q.Choices[i].Text)) continue;
                                        question.Choices.Add(new Choice { Text = q.Choices[i].Text.Trim(), IsCorrect = i == q.Correct });
                                    }
                                }
                                qs.Questions.Add(question);
                            }
                            await db.SaveChangesAsync();
                        }
                    }

                    mergedTopicsCount++;
                    Console.WriteLine($"[MERGE-TAIL] \"{mergedTitle}\" ({newCount} Qs, chronological)");
                    job.ReplaceNode(new LiveTopicNode(prev.QuizId, prev.OrderIndex, mergedTitle, newCount), pendingQs[^1].Text);
                    _refresh.Notify(job.UserId);
                    SignalJob(job.UserId);
                    await PersistJobAsync(job);
                }
                else
                {
                    await SaveBatchAsync(pendingSubTitles, pendingQs, pendingDesc);
                }
            }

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

            job.TotalTopics = job.CompletedTopics;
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

    /// <summary>
    /// Deterministically balances adjacent sibling sub-items INSIDE the same parent section.
    /// Keeps natural pairs intact (e.g., [1+2] | [3+4] instead of [1] | [2+3] | [4]).
    /// </summary>
    private static List<BalancedTopicGroup> GroupItemsBalanced(List<AtomicSlice> items)
    {
        var result = new List<BalancedTopicGroup>();
        if (items.Count == 0) return result;

        var runs = new List<List<AtomicSlice>>();
        foreach (var item in items)
        {
            var pKey = NormalizeParent(item.Plan.ParentSection);
            if (runs.Count == 0 || NormalizeParent(runs[^1][0].Plan.ParentSection) != pKey)
                runs.Add(new List<AtomicSlice> { item });
            else
                runs[^1].Add(item);
        }

        foreach (var run in runs)
        {
            foreach (var br in SplitRunBalanced(run))
            {
                var subTitles = br.Select(x => x.Plan.Title.Trim()).Where(s => s.Length > 0).ToList();
                var title = BuildHonestGroupTitle(br[0].Plan.ParentSection, subTitles);
                var combined = string.Join("\n\n", br.Select(x => x.Text.Trim()).Where(s => s.Length > 0));
                result.Add(new BalancedTopicGroup(title, combined, subTitles));
            }
        }

        return result;
    }

    private static List<List<AtomicSlice>> SplitRunBalanced(List<AtomicSlice> run)
    {
        var total = run.Sum(x => x.Text.Length);
        if (run.Count <= 1)
            return new List<List<AtomicSlice>> { run };

        // Natural 2-by-2 pairing for 4-item sections (prevents breaking [A,B] | [C,D] into [A] | [B,C] | [D])
        if (run.Count == 4 && total >= SplitFourMinChars)
        {
            var firstPair = run.Take(2).ToList();
            var secondPair = run.Skip(2).ToList();
            var w1 = firstPair.Sum(x => x.Text.Length);
            var w2 = secondPair.Sum(x => x.Text.Length);
            var maxW = Math.Max(w1, w2);
            var minW = Math.Max(1, Math.Min(w1, w2));
            if (maxW <= minW * 1.9)
                return new List<List<AtomicSlice>> { firstPair, secondPair };
        }

        if (total <= MaxBalancedGroupChars)
            return new List<List<AtomicSlice>> { run };

        // For 5+ or 3-item oversized sections, choose the most balanced adjacent split point
        var bestSplit = 1;
        var bestDiff = int.MaxValue;
        var leftSum = 0;
        for (var i = 0; i < run.Count - 1; i++)
        {
            leftSum += run[i].Text.Length;
            var rightSum = total - leftSum;
            var diff = Math.Abs(leftSum - rightSum);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestSplit = i + 1;
            }
        }

        var left = run.Take(bestSplit).ToList();
        var right = run.Skip(bestSplit).ToList();

        var outList = new List<List<AtomicSlice>>();
        outList.AddRange(SplitRunBalanced(left));
        outList.AddRange(SplitRunBalanced(right));
        return outList;
    }

    private static string BuildHonestGroupTitle(string parentSection, List<string> subTitles)
    {
        if (subTitles.Count == 0)
            return Clamp(string.IsNullOrWhiteSpace(parentSection) ? "Study Topic" : parentSection.Trim(), QuizRules.NameMax);
        if (subTitles.Count == 1)
            return Clamp(subTitles[0], QuizRules.NameMax);
        if (subTitles.Count == 2)
            return Clamp($"{ShortTitlePart(subTitles[0])} and {ShortTitlePart(subTitles[1])}", QuizRules.NameMax);
        if (subTitles.Count == 3)
        {
            var three = $"{ShortTitlePart(subTitles[0])}, {ShortTitlePart(subTitles[1])}, and {ShortTitlePart(subTitles[2])}";
            if (three.Length <= QuizRules.NameMax) return three;
        }
        var prefix = !string.IsNullOrWhiteSpace(parentSection) ? $"{parentSection.Trim()}: " : "";
        return Clamp($"{prefix}{ShortTitlePart(subTitles[0])} to {ShortTitlePart(subTitles[^1])}", QuizRules.NameMax);
    }

    private static string ShortTitlePart(string s)
    {
        var clean = Regex.Replace(s.Trim(), @"^\s*(?:\d+|[A-Za-z])[\.\)]\s+", "").TrimEnd(':', '.', ',');
        if (clean.Length <= 42) return clean;
        var cut = clean.LastIndexOf(' ', 42);
        return cut > 12 ? clean[..cut].TrimEnd() : clean[..42].TrimEnd();
    }

    private static string NormalizeParent(string? p)
    {
        var key = NormalizeKey(p ?? "");
        if (key.StartsWith("the ", StringComparison.Ordinal)) key = key[4..];
        return key;
    }

    private sealed record AcceptedQuestionMeta(
        string AnsKey,
        HashSet<string> StemTokens,
        string EvidenceNorm,
        HashSet<string> EvidenceTokens);

    private sealed record ValidatedQuestion(
        QuestionInput Q,
        string AnsKey,
        string EvidenceNorm,
        HashSet<string> EvidenceTokens);

    private sealed record TopicAttemptResult(
        List<ValidatedQuestion> Questions,
        string? Description,
        string? Error,
        int RawCount,
        int RejectedCount);

    private async Task<TopicAttemptResult> GenerateTopicQuestionsAsync(
        string userId,
        string subjectName,
        BalancedTopicGroup group,
        int topicNumber,
        string languageLabel)
    {
        var source = group.CombinedText.Length > 3800 ? group.CombinedText[..3800] : group.CombinedText;
        var itemChecklist = group.SubItemTitles.Count > 0
            ? string.Join("\n", group.SubItemTitles.Select((t, i) => $"{i + 1}. {t}"))
            : $"1. {group.Title}";

        // Compact prompt to stay inside Groq free-tier TPM
        var sys = $$"""
            You are TaraQuiz. Write a thorough, balanced, exam-ready quiz strictly from EXCERPT in exact chronological order.
            Language: {{languageLabel}}.

            COVERAGE (qualitative — NO fixed count, NO filler):
            - Cover EVERY listed sub-item in order.
            - Short 1-2 sentence item: 1-2 focused questions (core term/fact).
            - Richer multi-sentence/paragraph item: 1 distinct question per important concept, definition, mechanism, example, named source, year, ratio, statistic, cause, effect, or scenario. Do NOT summarize a rich paragraph into 1 question, and do NOT test the same sentence twice with the same answer or swapped blank.

            STYLE & ACCURACY:
            - Exact verbatim handout term/phrase/number/year for every correct answer (no synonyms).
            - PRIMARY STYLE (70%+ of questions): Write natural, exam-style QUESTIONS ending with "?" (e.g., which term matches a definition, what year/ratio/example applies, or short scenario). Use "___" sparingly (at most 1-2 per topic, only for a 1-3 word term/number) and 7+ word "." clues occasionally — NEVER make every question a "___" blank.
            - Never leak the exact correct answer in the question (unless blanked with "___").
            - NEVER refer to "Figure 1", "Figure 2", "Fig.", "IMG_k", or "the diagram shown". Test the actual concept, code, table value, or relationship inside [FIGURE_TEXT]/[FIGURE_VISUAL] directly.
            - SELF-CONTAINED QUESTIONS ONLY: Test concepts, rules, syntax, mechanisms, formulas, and relationships — never ask students to memorize arbitrary placeholder/sample literals or reference "the first example" unless the full input data is included in the question stem. Real-world named case studies, authors, years, and statistics are valid.

            CHOICES (STRICT):
            - EXACTLY 4 UNIQUE choices per question (count: 1, 2, 3, 4).
            - EVERY choice MUST be 1-3 words (MAX 4 words) AND all 4 choices must have similar length (never make the correct choice noticeably longer than distractors!). If an answer exceeds 4 words, rewrite the question stem instead.
            - Plausible distractors from nearby excerpt concepts (or realistic parallel years/ratios).
            - NEVER use: "True", "False", "Yes", "No", "All of the above", "None of the above".

            Return strict JSON ONLY (no Markdown):
            {"description":"1 short sentence","questions":[{"evidence":"exact short verbatim quote from excerpt","text":"question","choices":["A","B","C","D"],"correctIndex":0,"explanation":"1 crisp sentence"}]}
            """;

        var userPrompt =
            $"Subject: {subjectName}\nTopic: {group.Title}\nSUB-ITEMS (cover all in order):\n{itemChecklist}\n\nEXCERPT:\n{source}";

        var attempt = await RunSingleTopicAttemptAsync(userId, sys, userPrompt, group.Title, topicNumber, source);

        // If 0 valid came back (e.g., transient error/TF burst), retry cleanly once
        if (attempt.Questions.Count == 0 && source.Length >= 80)
        {
            Console.WriteLine($"[TOPIC {topicNumber}] retry empty (rejected {attempt.RejectedCount})");
            await Task.Delay(700);
            var retryPrompt = userPrompt + "\n\nREMINDER: Use EXACTLY 4 unique short choices (NEVER True/False/Yes/No). Every answer MUST appear verbatim in EXCERPT. Escape all double quotes inside JSON strings as \\\".";
            attempt = await RunSingleTopicAttemptAsync(userId, sys, retryPrompt, group.Title, topicNumber, source);
        }

        // Dynamic missed-facts check ONLY when a fast free model rushed/under-covered a substantial slice.
        // NOT a cap and NOT a forced target — returns empty if nothing important was actually missed.
        var checkFloor = Math.Clamp(source.Length / 150, 4, 10);
        if (attempt.Questions.Count > 0 && attempt.Questions.Count < checkFloor && source.Length >= 500)
        {
            Console.WriteLine($"[TOPIC {topicNumber}] missed-facts check (got {attempt.Questions.Count}, len={source.Length})");
            await Task.Delay(1200);

            var alreadyCovered = string.Join("\n", attempt.Questions.Select((q, i) => $"- {q.Q.Text}"));
            var gapPrompt =
                $"Subject: {subjectName}\nTopic: {group.Title}\n" +
                $"ALREADY COVERED QUESTIONS (do NOT repeat or reword these):\n{alreadyCovered}\n\n" +
                $"TASK: Check the EXCERPT below for IMPORTANT definitions, examples, mechanisms, named sources, years, ratios, causes, effects, or sub-items NOT YET covered above.\n" +
                $"Generate crisp, non-duplicate, self-contained questions ONLY for those missed CONCEPTS/RULES/REAL-WORLD FACTS (skip dummy sample literals like phone numbers, fruit names, or doc IDs unless included in the stem; 4 unique short choices, NEVER True/False, exact verbatim handout answer).\n" +
                $"Only include genuinely testable concepts, mechanisms, named sources, definitions, or rules — skip arbitrary placeholder/sample values and unshown diagrams. Return an empty questions array if nothing important was missed.\n\nEXCERPT:\n{source}";

            var gap = await RunSingleTopicAttemptAsync(userId, sys, gapPrompt, group.Title, topicNumber, source);
            if (gap.Questions.Count > 0)
            {
                var merged = new List<ValidatedQuestion>();
                var seenText = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var acceptedMeta = new List<AcceptedQuestionMeta>();

                foreach (var q in attempt.Questions.Concat(gap.Questions))
                {
                    var key = NormalizeKey(q.Q.Text);
                    if (!seenText.Add(key)) continue;

                    var tokens = ContentTokens(q.Q.Text);
                    if (ShouldSkipDuplicateOrSameLogic(q.AnsKey, tokens, q.EvidenceNorm, q.EvidenceTokens, acceptedMeta) is not null)
                        continue;

                    acceptedMeta.Add(new AcceptedQuestionMeta(q.AnsKey, tokens, q.EvidenceNorm, q.EvidenceTokens));
                    merged.Add(q);
                }

                // Re-sort strictly by exact chronological position in the excerpt
                var ordered = merged
                    .Select((q, idx) =>
                    {
                        var pos = FindAnchorMonotonic(source, q.Q.SourcePassage, 0);
                        return (q, pos: pos >= 0 ? pos : int.MaxValue / 2 + idx);
                    })
                    .OrderBy(x => x.pos)
                    .Select(x => x.q)
                    .ToList();

                Console.WriteLine($"[TOPIC {topicNumber}] after missed-facts: {attempt.Questions.Count} -> {ordered.Count}");
                return new TopicAttemptResult(ordered, attempt.Description ?? gap.Description, null, attempt.RawCount + gap.RawCount, attempt.RejectedCount + gap.RejectedCount);
            }
        }

        return attempt;
    }

    private async Task<TopicAttemptResult> RunSingleTopicAttemptAsync(
        string userId,
        string sys,
        string userPrompt,
        string topicTitle,
        int topicNumber,
        string source)
    {
        var collected = new List<ValidatedQuestion>();
        var rejected = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Reject(string reason) => rejected[reason] = rejected.TryGetValue(reason, out var c) ? c + 1 : 1;

        var res = await _router.CompleteChatJsonAsync(
            userId, sys, Array.Empty<ChatTurn>(), userPrompt, $"[t{topicNumber}] ");
        if (!res.Ok)
            return new TopicAttemptResult(collected, null, res.Error, 0, 0);

        string? desc = null;
        string? lastErr = null;
        var rawCount = 0;

        try
        {
            var json = ExtractJsonObject(res.Json);
            TopicQuizJsonDto? parsed = null;
            try
            {
                parsed = JsonSerializer.Deserialize<TopicQuizJsonDto>(json, JsonOpts);
            }
            catch
            {
                var repaired = ReviewerExportService.RepairJsonForDeserialize(json);
                try
                {
                    parsed = JsonSerializer.Deserialize<TopicQuizJsonDto>(repaired, JsonOpts);
                }
                catch
                {
                    var rescued = TryRescueTopicQuestions(repaired);
                    if (rescued.Count > 0)
                    {
                        Console.WriteLine($"[TOPIC {topicNumber}] JSON rescued {rescued.Count} valid question(s).");
                        parsed = new TopicQuizJsonDto { Questions = rescued };
                    }
                    else
                    {
                        throw;
                    }
                }
            }
            desc = parsed?.Description?.Trim();

            if (parsed?.Questions is { Count: > 0 })
            {
                rawCount = parsed.Questions.Count;
                var localSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var localAccepted = new List<AcceptedQuestionMeta>();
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
                        Reject("bc:count");
                        continue;
                    }

                    var rawIdx = Math.Clamp(raw.CorrectIndex, 0, rawChoices.Count - 1);
                    var correctText = rawChoices[rawIdx];

                    var hadBanned = false;
                    var hadDupChoice = false;
                    var distinct = new List<string>();
                    var cSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var c in rawChoices)
                    {
                        if (IsBannedChoice(c)) { hadBanned = true; continue; }
                        if (!cSeen.Add(c)) { hadDupChoice = true; continue; }
                        distinct.Add(c);
                        if (distinct.Count == 4) break;
                    }

                    if (distinct.Count != 4)
                    {
                        Reject(hadBanned ? "bc:tf" : hadDupChoice ? "bc:dup" : "bc:count");
                        continue;
                    }

                    if (distinct.Any(c => CountWords(c) > 4 || c.Length > 45))
                    {
                        Reject("longChoice");
                        continue;
                    }

                    var correctIdx = distinct.FindIndex(c => string.Equals(c, correctText, StringComparison.OrdinalIgnoreCase));
                    if (correctIdx < 0)
                    {
                        Reject("bc:miss");
                        continue;
                    }

                    var finalCorrect = distinct[correctIdx];
                    var ansKey = KeyOrRaw(finalCorrect);

                    if (ansKey.Length >= 4 && !qText.Contains("___", StringComparison.Ordinal))
                    {
                        var qKey = " " + KeyOrRaw(qText) + " ";
                        if (qKey.Contains(" " + ansKey + " ", StringComparison.Ordinal))
                        {
                            Reject("leak");
                            continue;
                        }
                    }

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

                    if (!AnswerSupportedBySource(finalCorrect, sourceNorm, sourceRawLower, sourceStemSet, evidence))
                    {
                        Reject("noAns");
                        continue;
                    }

                    var qStemTokens = ContentTokens(qText);
                    var evNorm = hasEvidence ? NormalizeKey(evidence) : "";
                    var evTokens = hasEvidence ? ContentTokens(evidence) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    if (ShouldSkipDuplicateOrSameLogic(ansKey, qStemTokens, evNorm, evTokens, localAccepted) is { } skipReason)
                    {
                        Reject(skipReason);
                        continue;
                    }

                    var exp = Clamp(CollapseWs((raw.Explanation ?? "").Trim()), QuizRules.ExplanationMax);
                    if (string.IsNullOrWhiteSpace(exp))
                        exp = hasEvidence ? Clamp(evidence, QuizRules.ExplanationMax) : $"Based on the handout section covering {topicTitle}.";

                    var (shuffled, newCorrectIdx) = ShuffleChoices(distinct, correctIdx);

                    localAccepted.Add(new AcceptedQuestionMeta(ansKey, qStemTokens, evNorm, evTokens));
                    collected.Add(new ValidatedQuestion(new QuestionInput
                    {
                        Type = QuestionType.MultipleChoice,
                        Text = qText,
                        Choices = shuffled.Select(t => new ChoiceInput { Text = t }).ToList(),
                        Correct = newCorrectIdx,
                        Answer = "",
                        Explanation = exp,
                        SourcePassage = hasEvidence ? evidence : null
                    }, ansKey, evNorm, evTokens));
                }
            }
        }
        catch (Exception ex)
        {
            lastErr = ex.Message;
            Console.WriteLine($"[TOPIC {topicNumber}] JSON parse error: {ex.Message}");
        }

        var rejCount = rejected.Values.Sum();
        var rejText = rejected.Count == 0
            ? "none"
            : string.Join(", ", rejected.Select(kv => $"{kv.Key}:{kv.Value}"));
        Console.WriteLine($"[TOPIC {topicNumber}] kept {collected.Count}/{rawCount} | rejected: {rejText}");

        return new TopicAttemptResult(collected, desc, collected.Count > 0 ? null : lastErr, rawCount, rejCount);
    }

    private static string? ShouldSkipDuplicateOrSameLogic(
        string ansKey,
        HashSet<string> stemTokens,
        string evNorm,
        HashSet<string> evTokens,
        List<AcceptedQuestionMeta> existing)
    {
        var sameSentenceCount = 0;

        foreach (var item in existing)
        {
            var sameAnswer = string.Equals(item.AnsKey, ansKey, StringComparison.OrdinalIgnoreCase);

            if (sameAnswer && stemTokens.Count > 0 && item.StemTokens.Count > 0)
            {
                if (Jaccard(stemTokens, item.StemTokens) >= 0.60)
                    return "dup";
            }

            if (evNorm.Length >= 12 && item.EvidenceNorm.Length >= 12)
            {
                var isSameSentence =
                    string.Equals(evNorm, item.EvidenceNorm, StringComparison.Ordinal) ||
                    evNorm.Contains(item.EvidenceNorm, StringComparison.Ordinal) ||
                    item.EvidenceNorm.Contains(evNorm, StringComparison.Ordinal) ||
                    (evTokens.Count >= 4 && item.EvidenceTokens.Count >= 4 && Jaccard(evTokens, item.EvidenceTokens) >= 0.72);

                if (isSameSentence)
                {
                    if (sameAnswer)
                        return "sameLogic";

                    sameSentenceCount++;
                    if (sameSentenceCount >= 2)
                        return "satSent";
                }
            }
        }

        return null;
    }

    private static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var inter = 0;
        foreach (var t in a)
            if (b.Contains(t)) inter++;
        var union = a.Count + b.Count - inter;
        return union > 0 ? (double)inter / union : 0;
    }

    private static bool IsValidQuestionText(string qText)
    {
        if (qText.Length < 14) return false;
        if (Regex.IsMatch(qText, @"\b(?:in the excerpt|in the passage|in the text above|immediately (?:before|after) the (?:description|definition|section)|introduced (?:immediately )?(?:before|after))\b", RegexOptions.IgnoreCase))
            return false;
        if (Regex.IsMatch(qText, @"^(example|definition|note|topic|summary|answer|q\d+)\s*:", RegexOptions.IgnoreCase))
            return false;
        if (Regex.IsMatch(qText, @"\b(?:IMG_\d+|(?:according to|shown in|refer to|see|in|based on)\s+fig(?:ure|\.)\s*\d+)\b", RegexOptions.IgnoreCase))
            return false;
        if (Regex.IsMatch(qText, @"\b(?:in the (?:first|second|third|fourth|initial|above|previous|next|provided)(?:\s+\w+)?\s+(?:example|diagram)|example diagram)\b", RegexOptions.IgnoreCase))
            return false;
        if (qText.EndsWith('?')) return true;
        if (qText.Contains("___", StringComparison.Ordinal)) return true;
        return qText.EndsWith('.') && CountWords(qText) >= 7;
    }

    private static bool IsBannedChoice(string c)
    {
        var low = c.Trim().TrimEnd('.').ToLowerInvariant();
        return low is "all of the above" or "none of the above" or "both a and b" or "both a & b"
            or "true" or "false" or "true or false" or "yes" or "no" or "none" or "n/a" or "a and b" or "all of these";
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
        => ReviewerExportService.StripTrailingReferencesBlock(text);

    private static List<HandoutTopicPlan> BuildFallbackPlans(string text)
    {
        var count = Math.Clamp((int)Math.Ceiling(text.Length / 1100.0), 4, 12);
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

    private static List<TopicQuestionDto> TryRescueTopicQuestions(string json)
    {
        var list = new List<TopicQuestionDto>();
        var qIdx = json.IndexOf("\"questions\"", StringComparison.OrdinalIgnoreCase);
        if (qIdx < 0) return list;
        var arrStart = json.IndexOf('[', qIdx);
        if (arrStart < 0) return list;

        var depth = 0;
        var objStart = -1;
        var inStr = false;
        var esc = false;
        for (var i = arrStart + 1; i < json.Length; i++)
        {
            var c = json[i];
            if (inStr)
            {
                if (esc) { esc = false; continue; }
                if (c == '\\') { esc = true; continue; }
                if (c == '"') inStr = false;
                continue;
            }
            if (c == '"') { inStr = true; continue; }
            if (c == '{')
            {
                if (depth == 0) objStart = i;
                depth++;
            }
            else if (c == '}' && depth > 0)
            {
                depth--;
                if (depth == 0 && objStart >= 0)
                {
                    var slice = json[objStart..(i + 1)];
                    try
                    {
                        var dto = JsonSerializer.Deserialize<TopicQuestionDto>(slice, JsonOpts);
                        if (dto is not null && !string.IsNullOrWhiteSpace(dto.Text) && dto.Choices is { Count: >= 4 })
                            list.Add(dto);
                    }
                    catch { }
                    objStart = -1;
                }
            }
            else if (c == ']' && depth == 0) break;
        }
        return list;
    }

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
        public List<OutlineTopicDto>? Items { get; set; }
        public List<OutlineTopicDto>? Topics { get; set; }
    }

    private sealed class OutlineTopicDto
    {
        public string? ParentSection { get; set; }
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