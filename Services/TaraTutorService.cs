using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

public sealed class TutorQaTurn
{
    public string Mode { get; set; } = "ask"; // eli5 | detail | ask | reteach
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class TutorCheckQuestion
{
    public string Type { get; set; } = "recall"; // recall | why | apply
    public string Text { get; set; } = "";
    public List<string> Choices { get; set; } = new();
    public List<string> WhyWrongChoices { get; set; } = new(); // index-aligned with Choices
    public int CorrectIndex { get; set; }
    public string Hint { get; set; } = "";
    public string Explanation { get; set; } = "";
    public string Evidence { get; set; } = "";
}

public sealed class TutorCallout
{
    public string Type { get; set; } = "definition"; // definition | example | code | formula | case | warning
    public string Text { get; set; } = "";
}

public sealed class TutorStepContent
{
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public TutorCallout? Callout { get; set; }
    public string Body { get; set; } = "";
    public string? CodeExample { get; set; }
    public List<string> KeyPoints { get; set; } = new();
    public string Takeaway { get; set; } = "";
    public List<TutorCheckQuestion> Quiz { get; set; } = new();
}

public sealed class TutorStep
{
    public int Index { get; set; }
    public string Title { get; set; } = "";
    public string SourceSlice { get; set; } = "";
    public bool ContentReady { get; set; }
    public bool IsLoading { get; set; }
    public string? Error { get; set; }
    public TutorStepContent? Content { get; set; }
    public bool LessonCompleted { get; set; }
    public int QuizCorrect { get; set; }
    public int QuizTotal { get; set; }
    public bool QuizCompleted { get; set; }
    public List<TutorQaTurn> QaHistory { get; set; } = new();
}

public sealed class TutorMissedItem
{
    public int StepIndex { get; set; }
    public int QuestionIndex { get; set; }
}

public sealed class TaraTutorSession
{
    internal SemaphoreSlim PersistLock { get; } = new(1, 1);
    public string Id { get; init; } = "";
    public string UserId { get; init; } = "";
    public string SubjectTitle { get; set; } = "Study Lesson";
    public string Lang { get; init; } = "en";
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
    public bool IsInitializing { get; set; } = true;
    public string StatusText { get; set; } = "Scanning your handout...";
    public string? InitError { get; set; }
    public int CurrentStep { get; set; }
    public int HighestUnlockedStep { get; set; }
    public int RunNumber { get; set; } = 1;
    public int XpEarned { get; set; }
    public int StreakCount { get; set; }
    public bool LessonFinished { get; set; }
    public bool EverCompleted { get; set; }
    public bool CompletionBonusAwardedInRun { get; set; }
    public HashSet<string> EverCorrectKeys { get; set; } = new();
    public HashSet<string> AnsweredCorrectInRun { get; set; } = new();
    public List<TutorMissedItem> MissedQueue { get; set; } = new();
    public List<TutorStep> Steps { get; } = new();
    public bool IsReady => !IsInitializing && InitError is null && Steps.Count > 0;
}

public sealed class TaraTutorService
{
    public const string TutorChatProvider = "taraquiz-tutor";
    public const int MaxIdleDays = 7;

    private const int MaxOutlineSteps = 20;
    private const int MaxStepSliceChars = 8000;
    private const int MaxQaSliceChars = 4000;

    private readonly AiProviderRouter _router;
    private readonly IServiceScopeFactory _scopes;
    private readonly ConcurrentDictionary<string, TaraTutorSession> _sessions = new();
    private readonly ConcurrentDictionary<string, byte> _hydratedUsers = new(StringComparer.Ordinal);

    public event Action<string>? OnSessionChanged;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true
    };

    private static readonly HashSet<string> AllowedCalloutTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "definition", "example", "code", "formula", "case", "warning"
    };

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "that", "this", "with", "from", "are", "was", "were", "have", "has", "had",
        "not", "but", "you", "your", "can", "will", "into", "than", "then", "them", "they", "their",
        "what", "when", "where", "which", "who", "whom", "whose", "why", "how", "does", "did", "its",
        "our", "out", "one", "two", "all", "any", "also", "been", "being", "about", "after", "before",
        "under", "over", "more", "most", "some", "such", "only", "very", "used", "using", "use",
        "ang", "mga", "sa", "ng", "ni", "na", "at", "ay", "kung", "para", "ito", "iyan", "yung",
        "isang", "may", "mga", "hindi", "lang", "din", "rin", "pero", "kasi", "dahil", "kapag", "pag"
    };

    public TaraTutorService(AiProviderRouter router, IServiceScopeFactory scopes)
    {
        _router = router;
        _scopes = scopes;
    }

    private void Signal(string userId)
    {
        if (!string.IsNullOrWhiteSpace(userId))
            OnSessionChanged?.Invoke(userId);
    }

    // -----------------------------------------------------------------------
    // Read / Hydrate / Persist / Delete (7-day idle cleanup, zero hard cap)
    // -----------------------------------------------------------------------

    public TaraTutorSession? GetSession(string sessionId, string? userId)
    {
        CleanupExpiredInMemory();
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        if (!_sessions.TryGetValue(sessionId, out var s)) return null;
        if (!string.IsNullOrWhiteSpace(s.UserId) && !string.Equals(s.UserId, userId, StringComparison.Ordinal))
            return null;
        return s;
    }

    public async Task<TaraTutorSession?> GetSessionAsync(string sessionId, string? userId)
    {
        await HydrateUserSessionsAsync(userId);
        return GetSession(sessionId, userId);
    }

    public List<TaraTutorSession> GetRecentSessions(string? userId, int take = int.MaxValue)
    {
        CleanupExpiredInMemory();
        if (string.IsNullOrWhiteSpace(userId)) return new();
        var query = _sessions.Values
            .Where(s => string.Equals(s.UserId, userId, StringComparison.Ordinal))
            .OrderByDescending(s => s.LastActivityUtc);
        return take < int.MaxValue ? query.Take(Math.Max(1, take)).ToList() : query.ToList();
    }

    public async Task<List<TaraTutorSession>> GetRecentSessionsAsync(string? userId)
    {
        await HydrateUserSessionsAsync(userId);
        return GetRecentSessions(userId);
    }

    public void RemoveSessionInMemory(string sessionId, string userId)
    {
        _sessions.TryRemove(sessionId, out _);
        Signal(userId);
    }

    public void RestoreSessionInMemory(TaraTutorSession session)
    {
        _sessions[session.Id] = session;
        Signal(session.UserId);
    }

    public async Task DeleteSessionAsync(string userId, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(sessionId)) return;
        _sessions.TryRemove(sessionId, out _);
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.AiJobs
                .Where(a => a.Provider == TutorChatProvider && a.Model == sessionId && a.CreatedByUserId == userId)
                .ExecuteDeleteAsync();
        }
        catch { }
        Signal(userId);
    }

    public async Task TouchAndPersistAsync(TaraTutorSession session)
    {
        session.LastActivityUtc = DateTime.UtcNow;
        await PersistSessionAsync(session);
        Signal(session.UserId);
    }

    private async Task HydrateUserSessionsAsync(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        if (!_hydratedUsers.TryAdd(userId, 1)) return;
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-MaxIdleDays);
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            // Delete expired (>7 days idle) TaraTutor recent chats for this user
            await db.AiJobs
                .Where(a => a.Provider == TutorChatProvider && a.CreatedByUserId == userId && a.CreatedAt < cutoff)
                .ExecuteDeleteAsync();

            var rows = await db.AiJobs.AsNoTracking()
                .Where(a => a.Provider == TutorChatProvider && a.CreatedByUserId == userId)
                .OrderByDescending(a => a.CreatedAt)
                .ToListAsync();

            foreach (var row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.Model) || _sessions.ContainsKey(row.Model)) continue;
                var snap = string.IsNullOrWhiteSpace(row.ResponseJson)
                    ? null
                    : JsonSerializer.Deserialize<PersistedTutorSnapshot>(row.ResponseJson, JsonOpts);
                if (snap is null) continue;

                var session = new TaraTutorSession
                {
                    Id = row.Model,
                    UserId = userId,
                    SubjectTitle = !string.IsNullOrWhiteSpace(snap.SubjectTitle)
                        ? snap.SubjectTitle
                        : (row.ProgressMessage ?? "Study Lesson"),
                    Lang = string.Equals(snap.Lang, "ph", StringComparison.OrdinalIgnoreCase) ? "ph" : "en",
                    CreatedUtc = snap.CreatedUtc == default ? row.CreatedAt : snap.CreatedUtc,
                    LastActivityUtc = row.CreatedAt,
                    IsInitializing = false,
                    StatusText = row.Status == "failed" ? "Failed" : "Ready",
                    InitError = snap.InitError,
                    CurrentStep = snap.CurrentStep,
                    HighestUnlockedStep = snap.HighestUnlockedStep,
                    RunNumber = snap.RunNumber <= 0 ? 1 : snap.RunNumber,
                    XpEarned = snap.XpEarned,
                    StreakCount = snap.StreakCount,
                    LessonFinished = snap.LessonFinished,
                    EverCompleted = snap.EverCompleted,
                    CompletionBonusAwardedInRun = snap.CompletionBonusAwardedInRun,
                    EverCorrectKeys = snap.EverCorrectKeys is { Count: > 0 } ? new HashSet<string>(snap.EverCorrectKeys) : new HashSet<string>(),
                    AnsweredCorrectInRun = snap.AnsweredCorrectInRun is { Count: > 0 } ? new HashSet<string>(snap.AnsweredCorrectInRun) : new HashSet<string>(),
                    MissedQueue = snap.MissedQueue ?? new List<TutorMissedItem>()
                };

                if (snap.Steps is { Count: > 0 })
                {
                    foreach (var st in snap.Steps.OrderBy(x => x.Index))
                    {
                        st.IsLoading = false;
                        st.QaHistory ??= new List<TutorQaTurn>();
                        session.Steps.Add(st);
                    }
                }

                // Back-compat for older sessions saved before HighestUnlockedStep existed
                if (session.Steps.Count > 0 && session.HighestUnlockedStep == 0)
                {
                    var firstTodo = session.Steps.FindIndex(s => !s.LessonCompleted);
                    session.HighestUnlockedStep = firstTodo < 0 ? session.Steps.Count - 1 : firstTodo;
                    session.CurrentStep = Math.Clamp(session.CurrentStep, 0, session.HighestUnlockedStep);
                }

                if (session.Steps.Count == 0 && string.IsNullOrWhiteSpace(session.InitError))
                    session.InitError = session.Lang == "ph"
                        ? "Hindi na-save ang lesson steps — gumawa na lang ng bago."
                        : "Lesson steps were not saved — please start a fresh lesson.";

                _sessions[session.Id] = session;
            }
        }
        catch
        {
            _hydratedUsers.TryRemove(userId, out _);
        }
    }

    public async Task PersistSessionAsync(TaraTutorSession session)
    {
        if (string.IsNullOrWhiteSpace(session.UserId) || string.IsNullOrWhiteSpace(session.Id)) return;
        await session.PersistLock.WaitAsync();
        try
        {
            if (!_sessions.ContainsKey(session.Id)) return;
            var status = session.IsInitializing
                ? "running"
                : (!string.IsNullOrWhiteSpace(session.InitError) ? "failed" : (session.LessonFinished ? "completed" : "active"));

            var snap = new PersistedTutorSnapshot
            {
                SubjectTitle = session.SubjectTitle,
                Lang = session.Lang,
                CreatedUtc = session.CreatedUtc,
                InitError = session.InitError,
                CurrentStep = session.CurrentStep,
                HighestUnlockedStep = session.HighestUnlockedStep,
                RunNumber = session.RunNumber,
                XpEarned = session.XpEarned,
                StreakCount = session.StreakCount,
                LessonFinished = session.LessonFinished,
                EverCompleted = session.EverCompleted,
                CompletionBonusAwardedInRun = session.CompletionBonusAwardedInRun,
                EverCorrectKeys = session.EverCorrectKeys.ToList(),
                AnsweredCorrectInRun = session.AnsweredCorrectInRun.ToList(),
                MissedQueue = session.MissedQueue.ToList(),
                Steps = session.Steps.ToList()
            };

            var json = JsonSerializer.Serialize(snap);
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var existing = await db.AiJobs.FirstOrDefaultAsync(a =>
                a.Provider == TutorChatProvider && a.Model == session.Id && a.CreatedByUserId == session.UserId);

            if (existing is null)
            {
                db.AiJobs.Add(new AiJob
                {
                    CreatedByUserId = session.UserId,
                    Provider = TutorChatProvider,
                    Model = session.Id,
                    Status = status,
                    ProgressMessage = Clamp(session.SubjectTitle, 200),
                    RequestJson = "tutor",
                    ResponseJson = json,
                    CreatedAt = session.LastActivityUtc
                });
            }
            else
            {
                existing.Status = status;
                existing.ProgressMessage = Clamp(session.SubjectTitle, 200);
                existing.ResponseJson = json;
                existing.CreatedAt = session.LastActivityUtc;
            }
            await db.SaveChangesAsync();
        }
        catch { }
        finally
        {
            session.PersistLock.Release();
        }
    }

    private void CleanupExpiredInMemory()
    {
        var cutoff = DateTime.UtcNow.AddDays(-MaxIdleDays);
        foreach (var kv in _sessions)
        {
            if (kv.Value.LastActivityUtc < cutoff)
                _sessions.TryRemove(kv.Key, out _);
        }
    }

    // -----------------------------------------------------------------------
    // Session Start & Outline (Vision OCR + StripTrailingReferencesBlock)
    // -----------------------------------------------------------------------

    public string StartSession(
        string userId,
        string subjectTitle,
        string rawText,
        string lang,
        IReadOnlyList<PdfEmbeddedImage>? pdfImages = null,
        HandoutOutlineResult? precomputedOutline = null)
    {
        CleanupExpiredInMemory();
        var id = Guid.NewGuid().ToString("N")[..12];
        var now = DateTime.UtcNow;
        var cleanTitle = string.IsNullOrWhiteSpace(subjectTitle) ? "Guided Study Lesson" : subjectTitle.Trim();
        var session = new TaraTutorSession
        {
            Id = id,
            UserId = userId,
            SubjectTitle = cleanTitle,
            Lang = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase) ? "ph" : "en",
            CreatedUtc = now,
            LastActivityUtc = now,
            IsInitializing = true,
            StatusText = lang == "ph" ? "Inihahanda ang lesson..." : "Preparing your lesson..."
        };
        _sessions[id] = session;
        Signal(userId);
        _ = Task.Run(() => PersistSessionAsync(session));
        _ = Task.Run(() => InitializeOutlineAsync(session, rawText ?? "", pdfImages, precomputedOutline));
        return id;
    }

    private async Task InitializeOutlineAsync(
        TaraTutorSession session,
        string rawText,
        IReadOnlyList<PdfEmbeddedImage>? pdfImages,
        HandoutOutlineResult? precomputedOutline)
    {
        try
        {
            var isPh = session.Lang == "ph";
            var safety = ContentSafetyFilter.CheckInput(rawText, isDocument: true);
            if (safety != SafetyOutcome.Safe)
            {
                session.InitError = isPh
                    ? "May hindi angkop na salita o instruction sa notes."
                    : "Please remove inappropriate words or unsafe instructions.";
                session.IsInitializing = false;
                await TouchAndPersistAsync(session);
                return;
            }

            var text = rawText.Replace("\r\n", "\n").Trim();

            // Merge Vision OCR transcriptions FIRST so diagrams/code/tables stay inline
            if (pdfImages is { Count: > 0 })
            {
                session.StatusText = isPh ? "Binabasa ang mga diagram at table..." : "Reading diagrams and tables...";
                Signal(session.UserId);
                var visionItems = await _router.TranscribePdfImagesAsync(session.UserId, pdfImages, session.Lang);
                if (visionItems.Count > 0)
                    text = PdfTextExtractor.MergeVisionTranscriptions(text, visionItems);
            }

            // Shared content-based bibliography strip (keeps [FIGURE_TEXT] diagrams!)
            text = ReviewerExportService.StripTrailingReferencesBlock(text);
            if (text.Length < 40)
            {
                session.InitError = isPh
                    ? "Walang sapat na mabasang text mula sa handout."
                    : "Not enough readable study text found in this handout.";
                session.IsInitializing = false;
                await TouchAndPersistAsync(session);
                return;
            }

            session.StatusText = isPh ? "Hinahati sa bite-sized steps..." : "Planning bite-sized lesson steps...";
            Signal(session.UserId);

            var chunks = SplitIntoTopicSlices(text, MaxOutlineSteps);
            var langName = isPh ? "Taglish/Filipino (keep code, names & technical terms exact)" : "English";

            var outlineSys = $$"""
                You are TaraTutor, an expert tutor who plans short, focused lessons.

                Read the WHOLE handout in order and split it into lesson steps.

                CHUNKING RULES:
                - One step = one idea a student can learn in about one minute (about 60 to 180 words of handout text).
                - Usually one heading or subheading = one step.
                - SPLIT a heading when it holds two or more separate ideas, procedures, or a long list of different items.
                - MERGE a heading into its neighbor when it is only an intro line or has fewer than about 40 words.
                - Keep a term together with its own definition, example, and exception. Never split them.
                - Follow the handout order. Cover everything. Skip bibliography/references lists with URLs/citations, headers, footers, course codes, and learning-outcome lists.
                - Keep a concept heading named "References" if it defines a real concept/model inside the handout.
                - A 3 to 5 page handout usually gives 8 to 14 steps. Use as many as the content needs, maximum {{MaxOutlineSteps}}.

                Titles are in {{langName}}, 2 to 6 words, using the handout's own wording.
                "startPhrase" is 3 to 7 words copied character for character from where the step begins.

                Respond ONLY with strict JSON:
                {
                  "subjectTitle": "short topic-based title, no course codes",
                  "topics": [ { "title": "step title", "startPhrase": "exact phrase from the handout" } ]
                }
                """;

            var outlineInput = text.Length > 48000 ? text[..48000] : text;
            var res = await _router.CompleteChatJsonAsync(session.UserId, outlineSys, Array.Empty<ChatTurn>(), outlineInput, "[tutor-outline] ");

            List<string> titles = new();
            List<string> anchors = new();

            if (res.Ok)
            {
                try
                {
                    var repaired = ReviewerExportService.RepairJsonForDeserialize(ExtractJsonObject(res.Json));
                    using var doc = JsonDocument.Parse(repaired);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("subjectTitle", out var st) && st.ValueKind == JsonValueKind.String)
                    {
                        var detected = st.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(detected) && !Regex.IsMatch(detected, @"^[A-Z]{2,6}\s*\d{2,5}$"))
                            session.SubjectTitle = detected;
                    }
                    if (root.TryGetProperty("topics", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in arr.EnumerateArray())
                        {
                            var t = el.TryGetProperty("title", out var tp) ? tp.GetString()?.Trim() : null;
                            var a = el.TryGetProperty("startPhrase", out var ap) ? ap.GetString()?.Trim() : "";
                            if (string.IsNullOrWhiteSpace(t)) continue;
                            t = StripLeadingSectionNum(t);
                            if (IsPureBibliographyTopic(t)) continue;
                            titles.Add(t);
                            anchors.Add(a ?? "");
                            if (titles.Count >= MaxOutlineSteps) break;
                        }
                    }
                }
                catch { }
            }

            // Fallback to precomputed quiz outline if tutor outline call failed
            if (titles.Count == 0 && precomputedOutline is { Ok: true, Topics.Count: > 0 })
            {
                if (!string.IsNullOrWhiteSpace(precomputedOutline.SubjectName))
                    session.SubjectTitle = precomputedOutline.SubjectName;
                foreach (var pt in precomputedOutline.Topics.Take(MaxOutlineSteps))
                {
                    var t = StripLeadingSectionNum(pt.Title.Trim());
                    if (string.IsNullOrWhiteSpace(t) || IsPureBibliographyTopic(t)) continue;
                    titles.Add(t);
                    anchors.Add(pt.StartAnchor ?? "");
                }
            }

            if (titles.Count == 0)
            {
                for (var i = 0; i < chunks.Count; i++)
                {
                    session.Steps.Add(new TutorStep
                    {
                        Index = i,
                        Title = $"Topic {i + 1}",
                        SourceSlice = chunks[i]
                    });
                }
            }
            else
            {
                var slices = SliceByAnchors(text, anchors, chunks);
                for (var i = 0; i < titles.Count; i++)
                {
                    session.Steps.Add(new TutorStep
                    {
                        Index = i,
                        Title = titles[i],
                        SourceSlice = i < slices.Count ? slices[i] : chunks[Math.Min(i, chunks.Count - 1)]
                    });
                }
            }

            session.IsInitializing = false;
            session.StatusText = "Ready";
            Console.WriteLine($"[TUTOR OUTLINE] \"{session.SubjectTitle}\" | {session.Steps.Count} steps");
            await TouchAndPersistAsync(session);

            // Preload Step 0 and Step 1 cleanly in parallel (fixed duplicate Step 0 call!)
            if (session.Steps.Count > 1)
                await Task.WhenAll(EnsureStepLoadedAsync(session, 0), EnsureStepLoadedAsync(session, 1));
            else if (session.Steps.Count == 1)
                await EnsureStepLoadedAsync(session, 0);
        }
        catch (Exception ex)
        {
            session.InitError = ex.Message;
            session.IsInitializing = false;
            await TouchAndPersistAsync(session);
        }
    }

    // -----------------------------------------------------------------------
    // Lesson Step Generation (Claude v2 + Pure-Text Diagrams + Validators)
    // -----------------------------------------------------------------------

    public async Task EnsureStepLoadedAsync(TaraTutorSession session, int stepIndex)
    {
        if (stepIndex < 0 || stepIndex >= session.Steps.Count) return;
        var step = session.Steps[stepIndex];
        if (step.ContentReady || step.IsLoading) return;

        step.IsLoading = true;
        step.Error = null;
        try
        {
            var isPh = session.Lang == "ph";
            var langRule = BuildLangRule(isPh);
            var cardWords = isPh ? "70 to 135" : "60 to 110";
            var prevTitle = stepIndex > 0 ? session.Steps[stepIndex - 1].Title : "(none — this is the first step)";
            var slice = step.SourceSlice.Length > MaxStepSliceChars
                ? step.SourceSlice[..MaxStepSliceChars]
                : step.SourceSlice;

            var sys = $$"""
                You are TaraTutor teaching ONE step of a lesson from a student's handout.
                {{langRule}}
                STEP: {{step.Title}}
                PREVIOUS STEP: {{prevTitle}}

                SOURCE RULE: Teach and test ONLY what the excerpt says. No outside facts. If the excerpt is thin, write a shorter lesson instead of adding filler. You may use ONE small everyday scenario to apply an idea, as long as it adds no new facts.
                PURE-TEXT RULE: Never write "Figure 1", "Figure 2", "Figure N", or "IMG_k". Inline any transcribed diagram/code/table content directly inside the callout or codeExample.

                THE LESSON CARD ({{cardWords}} words in total, readable on one phone screen):
                1. "summary": 1 or 2 sentences that open with the point of the idea (the problem it solves or why it matters), with key terms in **bold**. No "In this lesson", no restating the title. Link to PREVIOUS STEP only if the handout itself connects them.
                2. "callout": the one thing to remember or picture. Pick the type that fits:
                   "definition" (exact handout definition), "example" (handout example, keep proper names), "code" (syntax), "formula" (with variables explained), "case" (patient, legal, or historical situation from the handout), or "warning" (exception or common mistake stated in the handout).
                3. "body": 1 to 3 short sentences explaining HOW it works or WHY it matters, different from summary.
                4. "codeExample": clean code/syntax or worked solution if the excerpt has one, otherwise null.
                5. "keyPoints": 2 to 4 short exact facts (terms, names, numbers, rules).
                6. "takeaway": one punchy line.

                SHAPE BY SUBJECT (use what the excerpt supports):
                - IT/code: purpose, syntax, output or effect, usual mistake.
                - Nursing/medicine: what it is, signs or action, priority, safety warning.
                - Law: rule, elements or conditions, exception, how it applies.
                - Math/science: intuition, formula, worked steps, where students slip.
                - History/social: who or what, cause, effect, why it mattered.

                CHECK QUESTIONS (after the card):
                - 1 question for a small step, 2 for a normal step, 3 for a dense step. Never pad.
                - Order: first "recall" (term/fact), then "why" (reason/consequence), then "apply" (new mini situation).
                - Each tests a different idea that the card or keyPoints actually taught.
                - Complete questions ending with "?". NEVER write "according to the material", "in the excerpt", "in the passage", or "immediately before/after". NEVER put the answer inside the question.
                - 1 "correct" plus EXACTLY 3 distinct "distractors". "recall" options: 1 to 4 words. "why" and "apply" options: up to 12 words.
                - Similar length & form across all 4 options. Realistic confusions only. No "all of the above", "none of the above", or True/False.
                - "whyWrong": one short sentence per distractor explaining why it does not fit without naming the correct answer.
                - "hint": a clue pointing to the reasoning, without the answer words.
                - "explanation": one sentence on why the correct answer is right.
                - "evidence": 4 to 15 exact words copied verbatim from the excerpt proving the answer.

                Respond ONLY with strict JSON:
                {
                  "title": "{{step.Title}}",
                  "summary": "string",
                  "callout": { "type": "definition|example|code|formula|case|warning", "text": "string" },
                  "body": "string",
                  "codeExample": "string or null",
                  "keyPoints": ["..."],
                  "takeaway": "string",
                  "quiz": [
                    {
                      "type": "recall|why|apply",
                      "text": "question?",
                      "correct": "right answer",
                      "distractors": [ { "text": "wrong answer", "whyWrong": "string" } ],
                      "hint": "string",
                      "explanation": "string",
                      "evidence": "exact words from the excerpt"
                    }
                  ]
                }
                """;

            var userPrompt = $"Lesson Topic: {step.Title} (Step {stepIndex + 1} of {session.Steps.Count})\n\nEXCERPT:\n{slice}";

            TutorStepContent? parsed = null;
            string? lastErr = null;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var prompt = attempt == 0
                    ? userPrompt
                    : userPrompt + "\n\nREMINDER: Return STRICT valid JSON only. Escape all inner quotes inside strings as \\\". Ensure every quiz item has 1 correct and 3 distinct distractors with verbatim evidence from EXCERPT.";

                var res = await _router.CompleteChatJsonAsync(session.UserId, sys, Array.Empty<ChatTurn>(), prompt, "[tutor-step] ");
                if (!res.Ok)
                {
                    lastErr = res.Error;
                    continue;
                }

                parsed = ParseAndValidateStep(res.Json, step.Title, slice, isPh);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.Summary))
                    break;
            }

            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Summary))
            {
                step.Error = lastErr ?? (isPh ? "Walang nabuong lesson content — subukan ulit." : "Lesson output was incomplete — please retry.");
                return;
            }

            step.Content = parsed;
            step.QuizTotal = parsed.Quiz.Count;
            step.ContentReady = true;
            await TouchAndPersistAsync(session);
        }
        catch (Exception ex)
        {
            step.Error = ex.Message;
        }
        finally
        {
            step.IsLoading = false;
            Signal(session.UserId);
        }
    }

    // -----------------------------------------------------------------------
    // Follow-Up Q&A ([tutor-qa]) + Adaptive 2nd-Miss Re-Teach ([tutor-reteach])
    // -----------------------------------------------------------------------

    public async Task<string> AskFollowUpAsync(TaraTutorSession session, TutorStep step, string mode, string? customQuestion = null)
    {
        var isPh = session.Lang == "ph";
        var langRule = BuildLangRule(isPh);
        var stylePrompt = mode switch
        {
            "eli5" => isPh
                ? "Explain it to a total beginner with ONE everyday analogy, then one sentence connecting the analogy back to the real term. Maximum 75 words."
                : "Explain it to a total beginner with ONE everyday analogy, then one sentence connecting the analogy back to the real term. Maximum 60 words.",
            "detail" => isPh
                ? "Go one level deeper: 2 to 4 short bullets about how it works, limits, or a mistake to avoid, then one new example. Maximum 135 words. Label any example not in the handout with \"Illustration:\"."
                : "Go one level deeper: 2 to 4 short bullets about how it works, limits, or a mistake to avoid, then one new example. Maximum 110 words. Label any example not in the handout with \"Illustration:\".",
            _ => "Answer the student's question directly in the first sentence. Maximum 5 short lines."
        };

        var notInHandoutPhrase = isPh ? "Wala ito sa handout mo" : "Your handout does not cover this";
        var sys = $"You are TaraTutor. {langRule} {stylePrompt} " +
                  $"Use the lesson excerpt as your source. Do not repeat sentences from the lesson card or earlier answers. " +
                  $"If the student sends only a brief casual reply or confirmation (like \"ok\", \"thanks\", \"got it\", or \"wala naman\"), reply warmly in 1 short sentence without saying \"{notInHandoutPhrase}\". " +
                  $"If the excerpt does not answer the question, say \"{notInHandoutPhrase}\", then you may add general knowledge in 1 or 2 sentences clearly starting with \"Outside your handout:\". If unsure, say so. " +
                  "Never write \"Figure 1\", \"Figure 2\", or \"IMG_k\". " +
                  "Respond ONLY with JSON: {\"answer\":\"...\"}";

        var qText = mode switch
        {
            "eli5" => isPh ? "Ipaliwanag ito nang super simple (ELI5)" : "Explain like I'm 5",
            "detail" => isPh ? "Mas detalyadong paliwanag" : "Give me more detail",
            _ => string.IsNullOrWhiteSpace(customQuestion) ? $"Help me understand: {step.Title}" : customQuestion.Trim()
        };

        var ctx = step.SourceSlice.Length > MaxQaSliceChars ? step.SourceSlice[..MaxQaSliceChars] : step.SourceSlice;
        var prior = step.QaHistory.Count > 0
            ? "\n\nEarlier Q&A (do not repeat verbatim):\n" + string.Join("\n", step.QaHistory.TakeLast(3).Select(t => $"- {t.Answer}"))
            : "";
        var userPrompt = $"Topic: {step.Title}\nStudent request: {qText}\n\nExcerpt:\n{ctx}{prior}";

        var res = await _router.CompleteChatJsonAsync(session.UserId, sys, Array.Empty<ChatTurn>(), userPrompt, "[tutor-qa] ");
        if (!res.Ok)
            return isPh ? "Pasensya bud, hindi makasagot si TaraTutor ngayon. Subukan ulit!" : "Sorry, TaraTutor couldn't respond right now. Please try again.";

        var reply = ExtractAnswerField(res.Json);
        if (!string.IsNullOrWhiteSpace(reply))
        {
            step.QaHistory.Add(new TutorQaTurn
            {
                Mode = string.IsNullOrWhiteSpace(mode) ? "ask" : mode,
                Question = qText,
                Answer = reply,
                CreatedUtc = DateTime.UtcNow
            });
            await TouchAndPersistAsync(session);
        }
        return reply;
    }

    public async Task<string> ReteachAsync(
        TaraTutorSession session,
        TutorStep step,
        TutorCheckQuestion question,
        IReadOnlyList<string> wrongPicks,
        IReadOnlyList<string> previousExplanations,
        string angle)
    {
        var isPh = session.Lang == "ph";
        var langRule = BuildLangRule(isPh);
        var maxWords = isPh ? 65 : 50;
        var correctText = question.CorrectIndex >= 0 && question.CorrectIndex < question.Choices.Count
            ? question.Choices[question.CorrectIndex]
            : "";
        var ctx = step.SourceSlice.Length > MaxQaSliceChars ? step.SourceSlice[..MaxQaSliceChars] : step.SourceSlice;

        var sys = $$"""
            You are TaraTutor. {{langRule}}
            A student missed the same question twice. Help them get it WITHOUT giving the answer away.

            - Name the likely confusion in one kind sentence. No "wrong again", no empty praise.
            - Re-explain ONLY that confusion using the given ANGLE, in at most {{maxWords}} words.
              "contrast" = put the picked idea and the needed idea side by side without naming which is the answer.
              "example" = a small concrete situation.
              "steps" = break the reasoning into 2 or 3 steps.
              "analogy" = one everyday comparison.
            - Do not reuse wording from the earlier explanations.
            - End with one easier guiding question. Do NOT state or reveal the correct answer.
            Respond ONLY with JSON: {"answer":"..."}
            """;

        var userPrompt =
            $"QUESTION: {question.Text}\n" +
            $"OPTIONS THEY PICKED (wrong): {string.Join(" | ", wrongPicks)}\n" +
            $"CORRECT ANSWER (for you only — DO NOT REVEAL): {correctText}\n" +
            $"EXPLANATIONS ALREADY SHOWN: {string.Join(" | ", previousExplanations)}\n" +
            $"ANGLE TO USE: {angle}\n" +
            $"EXCERPT:\n{ctx}";

        var res = await _router.CompleteChatJsonAsync(session.UserId, sys, Array.Empty<ChatTurn>(), userPrompt, "[tutor-reteach] ");
        if (!res.Ok)
            return isPh
                ? "Tingnan ulit yung callout box sa itaas — ano ang pangunahing pagkakaiba ng napili mo sa hinihingi ng tanong?"
                : "Re-read the callout box above — what is the key difference between your pick and what the question asks for?";

        return ExtractAnswerField(res.Json);
    }

    // -----------------------------------------------------------------------
    // Parsing, Grounding Verification & C# Choice Shuffling
    // -----------------------------------------------------------------------

    private TutorStepContent? ParseAndValidateStep(string rawJson, string fallbackTitle, string sourceSlice, bool isPh)
    {
        try
        {
            var repaired = ReviewerExportService.RepairJsonForDeserialize(ExtractJsonObject(rawJson));
            var dto = JsonSerializer.Deserialize<RawTutorStepDto>(repaired, JsonOpts);
            if (dto is null) return null;

            var summary = StripFigureLabels((dto.Summary ?? "").Trim());
            if (string.IsNullOrWhiteSpace(summary)) return null;

            TutorCallout? callout = null;
            if (dto.Callout is not null && !string.IsNullOrWhiteSpace(dto.Callout.Text))
            {
                var cType = (dto.Callout.Type ?? "definition").Trim().ToLowerInvariant();
                if (!AllowedCalloutTypes.Contains(cType)) cType = "definition";
                callout = new TutorCallout
                {
                    Type = cType,
                    Text = StripFigureLabels(dto.Callout.Text.Trim())
                };
            }

            var keyPoints = (dto.KeyPoints ?? new List<string>())
                .Select(k => StripFigureLabels((k ?? "").Trim()))
                .Where(k => k.Length > 0 && !IsCitationLine(k))
                .Take(4)
                .ToList();

            var content = new TutorStepContent
            {
                Title = string.IsNullOrWhiteSpace(dto.Title) ? fallbackTitle : StripLeadingSectionNum(dto.Title.Trim()),
                Summary = summary,
                Callout = callout,
                Body = StripFigureLabels((dto.Body ?? "").Trim()),
                CodeExample = string.IsNullOrWhiteSpace(dto.CodeExample) ? null : dto.CodeExample.Trim(),
                KeyPoints = keyPoints,
                Takeaway = StripFigureLabels((dto.Takeaway ?? "").Trim()),
                Quiz = new List<TutorCheckQuestion>()
            };

            var sourceRawLower = CollapseWs(sourceSlice.ToLowerInvariant());
            var sourceNorm = NormalizeKey(sourceSlice);
            var sourceStems = ContentTokens(sourceSlice).Select(StemToken).ToHashSet(StringComparer.Ordinal);
            var fallbackWhyWrong = isPh
                ? "Hindi ito tugma sa tinatanong — balikan sandali yung card sa itaas."
                : "That doesn't quite match what the question asks — check the lesson card above.";

            var seenQ = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var qDto in dto.Quiz ?? new List<RawTutorQuizDto>())
            {
                var qText = (qDto.Text ?? "").Trim();
                if (!IsValidTutorQuestion(qText)) continue;
                var qKey = NormalizeKey(qText);
                if (!seenQ.Add(qKey)) continue;

                var correct = (qDto.Correct ?? "").Trim();
                if (string.IsNullOrWhiteSpace(correct) || IsBannedChoice(correct)) continue;

                // Reject obvious answer leaks inside stem
                if (correct.Length >= 4 && NormalizeKey(qText).Contains(NormalizeKey(correct), StringComparison.Ordinal))
                    continue;

                // Collect 3 unique non-banned distractors
                var uniqueDistractors = new List<(string Text, string WhyWrong)>();
                var seenChoices = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { NormalizeChoice(correct) };
                foreach (var d in qDto.Distractors ?? new List<RawDistractorDto>())
                {
                    var dText = (d.Text ?? "").Trim();
                    if (string.IsNullOrWhiteSpace(dText) || IsBannedChoice(dText)) continue;
                    if (!seenChoices.Add(NormalizeChoice(dText))) continue;
                    var why = string.IsNullOrWhiteSpace(d.WhyWrong) ? fallbackWhyWrong : d.WhyWrong.Trim();
                    uniqueDistractors.Add((dText, why));
                    if (uniqueDistractors.Count == 3) break;
                }
                if (uniqueDistractors.Count < 3) continue;

                // Grounding check against excerpt (allow if evidence is valid OR explanation is skipped only when empty)
                var evidence = (qDto.Evidence ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(evidence) &&
                    !EvidenceFoundInSource(evidence, sourceNorm, sourceRawLower, sourceStems))
                {
                    continue;
                }

                var qType = (qDto.Type ?? "recall").Trim().ToLowerInvariant();
                if (qType is not ("recall" or "why" or "apply")) qType = "recall";

                // Shuffle options strictly in C# (no positional AI bias)
                var pool = uniqueDistractors
                    .Select(d => (Text: d.Text, WhyWrong: d.WhyWrong, IsCorrect: false))
                    .Append((Text: correct, WhyWrong: "", IsCorrect: true))
                    .OrderBy(_ => Random.Shared.Next())
                    .ToList();

                content.Quiz.Add(new TutorCheckQuestion
                {
                    Type = qType,
                    Text = qText,
                    Choices = pool.Select(p => p.Text).ToList(),
                    WhyWrongChoices = pool.Select(p => p.WhyWrong).ToList(),
                    CorrectIndex = pool.FindIndex(p => p.IsCorrect),
                    Hint = string.IsNullOrWhiteSpace(qDto.Hint) ? "" : qDto.Hint.Trim(),
                    Explanation = string.IsNullOrWhiteSpace(qDto.Explanation) ? "" : qDto.Explanation.Trim(),
                    Evidence = evidence
                });

                if (content.Quiz.Count >= 3) break;
            }

            return content;
        }
        catch
        {
            return null;
        }
    }

    // -----------------------------------------------------------------------
    // Helpers (100% Universal)
    // -----------------------------------------------------------------------

    private static string BuildLangRule(bool isPh) => isPh
        ? "Speak in natural, simple Taglish, like a friendly classmate. Keep technical terms, names, numbers, code, and official wording exact from the handout."
        : "Speak in plain, friendly English with short sentences. Keep technical terms, names, numbers, and code exact from the handout.";

    private static string ExtractAnswerField(string raw)
    {
        try
        {
            var repaired = ReviewerExportService.RepairJsonForDeserialize(ExtractJsonObject(raw));
            using var doc = JsonDocument.Parse(repaired);
            if (doc.RootElement.TryGetProperty("answer", out var ans) && ans.ValueKind == JsonValueKind.String)
                return StripFigureLabels(ans.GetString()?.Trim() ?? "");
        }
        catch { }
        return StripFigureLabels(raw.Trim());
    }

    private static bool IsValidTutorQuestion(string qText)
    {
        if (qText.Length < 14 || !qText.EndsWith('?')) return false;
        if (Regex.IsMatch(qText, @"\b(?:IMG_\d+|fig(?:ure)?\.?\s*\d+|example diagram)\b", RegexOptions.IgnoreCase))
            return false;
        if (Regex.IsMatch(qText, @"\b(?:in the excerpt|in the passage|in the text above|according to the (?:material|excerpt|passage|text|handout)|immediately (?:before|after) the (?:description|definition|section)|introduced (?:immediately )?(?:before|after))\b", RegexOptions.IgnoreCase))
            return false;
        if (Regex.IsMatch(qText, @"\bin the (?:first|second|third|fourth|initial|above|previous|next|provided)(?:\s+\w+)?\s+(?:example|diagram)\b", RegexOptions.IgnoreCase))
            return false;
        return true;
    }

    private static bool IsBannedChoice(string c)
    {
        var low = c.Trim().TrimEnd('.').ToLowerInvariant();
        return low is "all of the above" or "none of the above" or "both a and b" or "both a & b"
            or "true" or "false" or "true or false" or "yes" or "no" or "none" or "n/a" or "a and b" or "all of these";
    }

    private static bool IsPureBibliographyTopic(string topic)
    {
        var t = StripLeadingSectionNum(topic).Trim().ToLowerInvariant();
        return t is "bibliography" or "works cited" or "reference list" or "further reading" or "mga sanggunian";
    }

    private static bool IsCitationLine(string line)
    {
        return Regex.IsMatch(line, @"(?i)(?:retrieved\s+(?:on|from)|\(n\.d\.\)|https?://|doi:|isbn|\[web\s+article\])");
    }

    private static string StripLeadingSectionNum(string s)
    {
        return Regex.Replace(s.Trim(), @"^(?:[A-Z]\.\s+|\d+[\.\)]\s*)", "").Trim();
    }

    private static string StripFigureLabels(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return s;
        return Regex.Replace(s, @"\s*\(?\bIMG_\d+\b\)?", "", RegexOptions.IgnoreCase).Trim();
    }

    private static string NormalizeChoice(string s)
        => CollapseWs(s.Trim().TrimEnd('.', ',').ToLowerInvariant());

    private static string CollapseWs(string s)
        => Regex.Replace(s, @"\s+", " ").Trim();

    private static string NormalizeKey(string s)
        => Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();

    private static bool NoLetters(string s)
        => !s.Any(char.IsLetter);

    private static List<string> ContentTokens(string s)
    {
        var parts = Regex.Split(s.ToLowerInvariant(), @"[^a-z0-9]+");
        var list = new List<string>();
        foreach (var p in parts)
        {
            if (p.Length < 3 || StopWords.Contains(p)) continue;
            list.Add(p);
        }
        return list;
    }

    private static string StemToken(string t)
    {
        if (t.Length > 5 && t.EndsWith("ing", StringComparison.Ordinal)) return t[..^3];
        if (t.Length > 4 && t.EndsWith("ed", StringComparison.Ordinal)) return t[..^2];
        if (t.Length > 4 && t.EndsWith("es", StringComparison.Ordinal)) return t[..^2];
        if (t.Length > 3 && t.EndsWith('s')) return t[..^1];
        return t;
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

    private static string Clamp(string s, int max)
        => s.Length <= max ? s : s[..max];

    private static List<string> SplitIntoTopicSlices(string text, int maxSlices)
    {
        var target = Math.Max(1200, (int)Math.Ceiling(text.Length / (double)Math.Max(1, maxSlices)));
        var slices = new List<string>();
        var pos = 0;
        while (pos < text.Length && slices.Count < maxSlices)
        {
            if (text.Length - pos <= target || slices.Count == maxSlices - 1)
            {
                var tail = text[pos..].Trim();
                if (!string.IsNullOrWhiteSpace(tail)) slices.Add(tail);
                break;
            }
            var end = Math.Min(text.Length - 1, pos + target);
            var split = text.LastIndexOf("\n\n", end, Math.Min(target / 2, end - pos), StringComparison.Ordinal);
            if (split <= pos) split = text.LastIndexOf('\n', end, Math.Min(target / 2, end - pos));
            if (split <= pos) split = end;
            var piece = text[pos..split].Trim();
            if (!string.IsNullOrWhiteSpace(piece)) slices.Add(piece);
            pos = split;
            while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
        }
        return slices.Count > 0 ? slices : new List<string> { text };
    }

    private static List<string> SliceByAnchors(string text, List<string> anchors, List<string> fallbackChunks)
    {
        var starts = new List<int>();
        var searchFrom = 0;
        foreach (var anchor in anchors)
        {
            var idx = !string.IsNullOrWhiteSpace(anchor) && anchor.Length >= 4
                ? text.IndexOf(anchor.Trim(), searchFrom, StringComparison.OrdinalIgnoreCase)
                : -1;
            if (idx >= 0)
            {
                starts.Add(idx);
                searchFrom = idx + 1;
            }
            else
            {
                starts.Add(-1);
            }
        }
        if (starts.Count(s => s >= 0) < Math.Max(2, anchors.Count / 2))
            return fallbackChunks;

        var valid = new List<(int pos, int i)>();
        for (var i = 0; i < starts.Count; i++)
            if (starts[i] >= 0) valid.Add((starts[i], i));

        var result = new string[anchors.Count];
        for (var k = 0; k < valid.Count; k++)
        {
            var s = k == 0 ? 0 : valid[k].pos;
            var e = k == valid.Count - 1 ? text.Length : valid[k + 1].pos;
            var slice = text[s..e].Trim();
            result[valid[k].i] = slice.Length > 0 ? slice : fallbackChunks[Math.Min(valid[k].i, fallbackChunks.Count - 1)];
        }
        for (var i = 0; i < result.Length; i++)
            result[i] ??= fallbackChunks[Math.Min(i, fallbackChunks.Count - 1)];
        return result.ToList();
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
    public async Task<(int XpDelta, bool IsRetry, bool AlreadyCounted)> AwardCheckXpAsync(
        TaraTutorSession session, int stepIndex, int qIndex, int baseXp)
    {
        var qKey = $"{stepIndex}:{qIndex}";
        if (!session.AnsweredCorrectInRun.Add(qKey))
            return (0, true, true);

        bool isRetry = !session.EverCorrectKeys.Add(qKey);
        int xp = isRetry ? ProgressService.ComputeRetryXp(baseXp) : baseXp;
        session.XpEarned += xp;

        if (!string.IsNullOrWhiteSpace(session.UserId))
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var eventKey = $"{session.Id}:r{session.RunNumber}:s{stepIndex}:q{qIndex}";
                await ProgressService.RecordTutorXpAsync(db, session.UserId, session.Id, eventKey, xp, isRetry, session.SubjectTitle);
            }
            catch { }
        }

        await TouchAndPersistAsync(session);
        return (xp, isRetry, false);
    }

    public async Task<(int XpDelta, bool IsRetry)> AwardLessonCompleteBonusAsync(TaraTutorSession session)
    {
        if (session.CompletionBonusAwardedInRun || session.Steps.Count == 0 || !session.Steps.All(s => s.LessonCompleted))
            return (0, session.EverCompleted);

        bool isRetry = session.EverCompleted;
        session.EverCompleted = true;
        session.CompletionBonusAwardedInRun = true;
        int bonus = isRetry ? ProgressService.ComputeRetryXp(50) : 50;
        session.XpEarned += bonus;

        if (!string.IsNullOrWhiteSpace(session.UserId))
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var eventKey = $"{session.Id}:r{session.RunNumber}:complete";
                await ProgressService.RecordTutorXpAsync(db, session.UserId, session.Id, eventKey, bonus, isRetry, session.SubjectTitle);
            }
            catch { }
        }

        await TouchAndPersistAsync(session);
        return (bonus, isRetry);
    }

    public async Task RestartSessionAsync(TaraTutorSession session)
    {
        session.RunNumber = Math.Max(1, session.RunNumber) + 1;
        session.CurrentStep = 0;
        session.HighestUnlockedStep = 0;
        session.XpEarned = 0;
        session.StreakCount = 0;
        session.LessonFinished = false;
        session.CompletionBonusAwardedInRun = false;
        session.MissedQueue.Clear();
        session.AnsweredCorrectInRun.Clear();
        foreach (var s in session.Steps)
        {
            s.LessonCompleted = false;
            s.QuizCompleted = false;
            s.QuizCorrect = 0;
            s.QaHistory.Clear(); // Reset ELI5 / More detail / Ask history; keep cached step.Content!
        }
        await TouchAndPersistAsync(session);
    }
    // Internal serialization DTOs
    private sealed class PersistedTutorSnapshot
    {
        public string SubjectTitle { get; set; } = "";
        public string Lang { get; set; } = "en";
        public DateTime CreatedUtc { get; set; }
        public string? InitError { get; set; }
        public int CurrentStep { get; set; }
        public int HighestUnlockedStep { get; set; }
        public int RunNumber { get; set; } = 1;
        public int XpEarned { get; set; }
        public int StreakCount { get; set; }
        public bool LessonFinished { get; set; }
        public bool EverCompleted { get; set; }
        public bool CompletionBonusAwardedInRun { get; set; }
        public List<string>? EverCorrectKeys { get; set; }
        public List<string>? AnsweredCorrectInRun { get; set; }
        public List<TutorMissedItem>? MissedQueue { get; set; }
        public List<TutorStep>? Steps { get; set; }
    }

    private sealed class RawTutorStepDto
    {
        public string? Title { get; set; }
        public string? Summary { get; set; }
        public RawCalloutDto? Callout { get; set; }
        public string? Body { get; set; }
        public string? CodeExample { get; set; }
        public List<string>? KeyPoints { get; set; }
        public string? Takeaway { get; set; }
        public List<RawTutorQuizDto>? Quiz { get; set; }
    }

    private sealed class RawCalloutDto
    {
        public string? Type { get; set; }
        public string? Text { get; set; }
    }

    private sealed class RawTutorQuizDto
    {
        public string? Type { get; set; }
        public string? Text { get; set; }
        public string? Correct { get; set; }
        public List<RawDistractorDto>? Distractors { get; set; }
        public string? Hint { get; set; }
        public string? Explanation { get; set; }
        public string? Evidence { get; set; }
    }

    private sealed class RawDistractorDto
    {
        public string? Text { get; set; }
        public string? WhyWrong { get; set; }
    }
}