using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

public sealed record ChatShortcut(string Label, string Href, string Kind, bool IsDownload = false); // "subject" | "quiz"
public sealed record ChatActionChip(string Label, string Prompt);
public sealed record ChatSourceRef(string Title, string Url, string Domain);

public sealed class InlineQuizQuestion
{
    public string Type { get; set; } = "mc"; // "mc" | "id"
    public string Question { get; set; } = "";
    public List<string> Choices { get; set; } = new();
    public int CorrectIndex { get; set; }
    public string Answer { get; set; } = "";
    public List<string> Alternatives { get; set; } = new();
    public string Explanation { get; set; } = "";
    public int? SelectedIndex { get; set; }
    public string TypedAnswer { get; set; } = "";
    public bool IsAnswered { get; set; }
    public bool IsCorrect { get; set; }
    public int HintLevel { get; set; }
}

public sealed class InlineQuizData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Title { get; set; } = "Practice Quiz";
    public string Mode { get; set; } = "both"; // "multiple_choice" | "identification" | "both"
    public int CurrentIndex { get; set; }
    public bool ShowResults { get; set; }
    public List<InlineQuizQuestion> Questions { get; set; } = new();

    public int AnsweredCount => Questions.Count(q => q.IsAnswered);
    public int CorrectCount => Questions.Count(q => q.IsAnswered && q.IsCorrect);

    public void ShuffleChoicesBalanced()
    {
        var rng = Random.Shared;
        var lastSlot = -1;
        var pool = new List<int>();

        foreach (var q in Questions)
        {
            if (q.Type != "mc" || q.Choices.Count != 4) continue;
            var correctText = q.Choices[Math.Clamp(q.CorrectIndex, 0, 3)];
            var distractors = q.Choices
                .Where((_, idx) => idx != Math.Clamp(q.CorrectIndex, 0, 3))
                .ToList();

            // Shuffle distractors
            for (var i = distractors.Count - 1; i > 0; i--)
            {
                var j = rng.Next(i + 1);
                (distractors[i], distractors[j]) = (distractors[j], distractors[i]);
            }

            // Pick balanced target slot (A/B/C/D) avoiding back-to-back repeats
            if (pool.Count == 0)
            {
                pool.AddRange(new[] { 0, 1, 2, 3 });
                for (var i = pool.Count - 1; i > 0; i--)
                {
                    var j = rng.Next(i + 1);
                    (pool[i], pool[j]) = (pool[j], pool[i]);
                }
            }

            var pickIdx = pool.FindIndex(s => s != lastSlot);
            if (pickIdx < 0) pickIdx = 0;
            var targetSlot = pool[pickIdx];
            pool.RemoveAt(pickIdx);
            lastSlot = targetSlot;

            var reordered = new List<string>(4);
            var dIdx = 0;
            for (var slot = 0; slot < 4; slot++)
                reordered.Add(slot == targetSlot ? correctText : distractors[dIdx++]);

            q.Choices = reordered;
            q.CorrectIndex = targetSlot;
            q.Answer = correctText;
        }
    }

    public void Reset()
    {
        CurrentIndex = 0;
        ShowResults = false;
        foreach (var q in Questions)
        {
            q.SelectedIndex = null;
            q.TypedAnswer = "";
            q.IsAnswered = false;
            q.IsCorrect = false;
            q.HintLevel = 0;
        }

        // Re-shuffle question order + A/B/C/D on Retry
        var rng = Random.Shared;
        for (var i = Questions.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (Questions[i], Questions[j]) = (Questions[j], Questions[i]);
        }
        ShuffleChoicesBalanced();
    }
}

public sealed record StudyChatThreadSummary(
    string ChatId,
    string Title,
    string? SubjectContext,
    int MessageCount,
    DateTime LastActivityUtc);

public sealed class StudyChatMessage
{
    public string Role { get; set; } = "assistant"; // "user" | "assistant"
    public string Text { get; set; } = "";
    public List<ChatShortcut> Shortcuts { get; set; } = new();
    public List<ChatActionChip> Actions { get; set; } = new();
    public List<ChatSourceRef> Sources { get; set; } = new();
    public InlineQuizData? InlineQuiz { get; set; }
    public bool AskQuizFormat { get; set; }
    public bool AskReviewerDepth { get; set; }
}

public sealed class StudyChatSession
{
    public string ChatId { get; set; } = "";
    public string ThreadTitle { get; set; } = "";
    public string? SubjectContext { get; set; }
    public string? LinkedJobId { get; set; }
    public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;

    public List<StudyChatMessage> Messages { get; } = new();
    public int GuestMessagesUsed { get; set; }

    public string? PendingQuizTopic { get; set; }
    public string? PendingQuizSubject { get; set; }
    public int PendingQuizCount { get; set; } = 10;

    public string? PendingReviewerTopic { get; set; }
    public string? PendingReviewerSubject { get; set; }
    public string? PendingReviewerTitle { get; set; }

    public int RequestVersion { get; set; }
    public CancellationTokenSource? PendingCts { get; set; }

    public bool IsHomeExpanded { get; private set; }

    public event Action? OnChanged;
    public event Func<string, Task>? OnPromptRequested;

    public Task RequestPromptAsync(string prompt) =>
        OnPromptRequested is null ? Task.CompletedTask : OnPromptRequested.Invoke(prompt);

    public void SetHomeExpanded(bool expanded)
    {
        if (IsHomeExpanded == expanded) return;
        IsHomeExpanded = expanded;
        OnChanged?.Invoke();
    }

    public void CancelPendingRequest()
    {
        RequestVersion++;
        try { PendingCts?.Cancel(); PendingCts?.Dispose(); } catch { }
        PendingCts = null;
    }

    public void Notify() => OnChanged?.Invoke();

    public void Clear()
    {
        CancelPendingRequest();
        ChatId = "";
        ThreadTitle = "";
        SubjectContext = null;
        LinkedJobId = null;
        LastActivityUtc = DateTime.UtcNow;
        Messages.Clear();
        PendingQuizTopic = null;
        PendingQuizSubject = null;
        PendingQuizCount = 10;
        PendingReviewerTopic = null;
        PendingReviewerSubject = null;
        PendingReviewerTitle = null;
        OnChanged?.Invoke();
    }
}

public sealed class StudyChatService
{
    public const int GuestChatLimit = 10;
    public const string OwlChatProvider = "taraquiz-owlchat";
    private const int MaxStoredMessages = 40;
    private const int HistoryWindow = 20;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] UpdateCueWords =
    {
        "add content", "add contents", "add more", "add to", "append",
        "expand", "update my reviewer", "modify my reviewer", "edit my reviewer",
        "dagdag", "dagdagan", "idagdag", "palawakin", "dugtungan"
    };

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "that", "this", "with", "from", "what", "when", "where", "which", "who",
        "how", "why", "are", "was", "were", "have", "has", "had", "not", "but", "can", "will", "would",
        "could", "should", "about", "into", "your", "you", "they", "them", "their", "our", "does", "did",
        "ang", "mga", "ung", "yung", "yun", "nito", "dito", "niya", "nila", "namin", "natin", "ko", "mo",
        "ako", "ikaw", "siya", "tayo", "kami", "kayo", "sila", "para", "lang", "din", "rin", "daw", "raw",
        "ba", "pa", "na", "sa", "ng", "ni", "kay", "at", "o", "kung", "pag", "kapag", "ano", "sino", "saan",
        "bakit", "paano", "kailan", "alin", "mga", "diba", "di", "hindi", "oo", "wala", "may", "meron",
        "nga", "naman", "talaga", "yung", "ito", "iyan", "iyon", "eh", "kasi", "pero", "tapos", "pls",
        "please", "explain", "tell", "give", "show", "make", "create", "quiz", "reviewer", "example",
        "gets", "know", "mean", "meaning", "tama", "mali", "dun", "yan", "yon", "moko", "ako"
    };

    private readonly AiProviderRouter _router;
    private readonly QuizService _quizzes;
    private readonly ReviewerExportService _reviewers;
    private readonly IOptionsMonitor<AiSettings> _options;
    private readonly StudyChatSession _session;
    private readonly IServiceScopeFactory _scopes;
    private readonly WebSearchService _webSearch;

    public StudyChatService(
        AiProviderRouter router,
        QuizService quizzes,
        ReviewerExportService reviewers,
        IOptionsMonitor<AiSettings> options,
        StudyChatSession session,
        IServiceScopeFactory scopes,
        WebSearchService webSearch)
    {
        _router = router;
        _quizzes = quizzes;
        _reviewers = reviewers;
        _options = options;
        _session = session;
        _scopes = scopes;
        _webSearch = webSearch;
    }

    public void StartNewThread(string? subjectContext = null)
    {
        _session.Clear();
        _session.SubjectContext = string.IsNullOrWhiteSpace(subjectContext) ? null : subjectContext.Trim();
        _session.Notify();
    }

    public async Task OpenOrCreateThreadForJobAsync(string? userId, string jobId, string subjectTitle)
    {
        var linkedId = $"job-{jobId}";
        if (!string.IsNullOrWhiteSpace(userId))
        {
            var opened = await OpenThreadAsync(userId, linkedId);
            if (opened)
            {
                _session.LinkedJobId = jobId;
                if (string.IsNullOrWhiteSpace(_session.SubjectContext))
                    _session.SubjectContext = subjectTitle;
                _session.Notify();
                return;
            }
        }

        _session.Clear();
        _session.ChatId = linkedId;
        _session.LinkedJobId = jobId;
        _session.ThreadTitle = string.IsNullOrWhiteSpace(subjectTitle) ? "Study Chat" : subjectTitle.Trim();
        _session.SubjectContext = string.IsNullOrWhiteSpace(subjectTitle) ? null : subjectTitle.Trim();
        _session.Notify();
    }

    public async Task<List<StudyChatThreadSummary>> GetRecentThreadsAsync(string? userId, int take = 30)
    {
        if (string.IsNullOrWhiteSpace(userId)) return new();
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-7);
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var rows = await db.AiJobs.AsNoTracking()
                .Where(a => a.Provider == OwlChatProvider && a.CreatedByUserId == userId && a.CreatedAt >= cutoff)
                .OrderByDescending(a => a.CreatedAt)
                .Take(Math.Clamp(take, 1, 60))
                .Select(a => new { a.Model, a.ProgressMessage, a.ResponseJson, a.CreatedAt })
                .ToListAsync();

            var list = new List<StudyChatThreadSummary>(rows.Count);
            foreach (var r in rows)
            {
                if (string.IsNullOrWhiteSpace(r.Model)) continue;
                var msgCount = 0;
                string? subj = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(r.ResponseJson))
                    {
                        var payload = JsonSerializer.Deserialize<PersistedChatPayload>(r.ResponseJson, JsonOpts);
                        if (payload is not null)
                        {
                            msgCount = payload.Messages?.Count ?? 0;
                            subj = payload.SubjectContext;
                        }
                    }
                }
                catch { }

                var title = string.IsNullOrWhiteSpace(r.ProgressMessage) ? "TaraOwl Chat" : r.ProgressMessage!;
                list.Add(new StudyChatThreadSummary(r.Model, title, subj, msgCount, r.CreatedAt));
            }
            return list;
        }
        catch
        {
            return new();
        }
    }

    public async Task<bool> OpenThreadAsync(string? userId, string chatId)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(chatId)) return false;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var row = await db.AiJobs.FirstOrDefaultAsync(a =>
                a.Provider == OwlChatProvider && a.CreatedByUserId == userId && a.Model == chatId);
            if (row is null || string.IsNullOrWhiteSpace(row.ResponseJson)) return false;

            var payload = JsonSerializer.Deserialize<PersistedChatPayload>(row.ResponseJson, JsonOpts);
            if (payload is null) return false;

            var now = DateTime.UtcNow;
            row.CreatedAt = now;
            await db.SaveChangesAsync();

            _session.Clear();
            _session.ChatId = row.Model;
            _session.ThreadTitle = string.IsNullOrWhiteSpace(row.ProgressMessage) ? "TaraOwl Chat" : row.ProgressMessage!;
            _session.SubjectContext = payload.SubjectContext;
            _session.LinkedJobId = payload.LinkedJobId ?? (row.Model.StartsWith("job-", StringComparison.Ordinal) ? row.Model[4..] : null);
            _session.LastActivityUtc = now;
            _session.PendingQuizTopic = payload.PendingQuizTopic;
            _session.PendingQuizSubject = payload.PendingQuizSubject;
            _session.PendingQuizCount = payload.PendingQuizCount > 0 ? payload.PendingQuizCount : 10;
            _session.PendingReviewerTopic = payload.PendingReviewerTopic;
            _session.PendingReviewerSubject = payload.PendingReviewerSubject;
            _session.PendingReviewerTitle = payload.PendingReviewerTitle;
            if (payload.Messages is not null)
            {
                foreach (var m in payload.Messages)
                {
                    if (string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                        m.Text = SanitizeAssistantReply(m.Text);
                }
                _session.Messages.AddRange(payload.Messages);
            }

            _session.Notify();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task DeleteThreadAsync(string userId, string chatId)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(chatId)) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.AiJobs
                .Where(a => a.Provider == OwlChatProvider && a.CreatedByUserId == userId && a.Model == chatId)
                .ExecuteDeleteAsync();

            if (string.Equals(_session.ChatId, chatId, StringComparison.Ordinal))
                _session.Clear();
        }
        catch { }
    }

    public async Task<(int UsedToday, int Limit, bool IsGuest, TimeSpan UntilReset)> GetDailyUsageStatusAsync(
        string? userId, bool isAuthenticated)
    {
        if (string.IsNullOrEmpty(userId))
        {
            var guestCap = Math.Max(1, _options.CurrentValue.GuestDailyAiCallLimit);
            var (_, _, untilReset) = await _router.GetManilaTodayWindowAsync();
            return (_session.GuestMessagesUsed, guestCap, true, untilReset);
        }

        return await _router.GetDailyAiCallStatusAsync(userId);
    }

    public async Task<(int UsedToday, int Limit)> GetDailyUsageAsync(string? userId, bool isAuthenticated)
    {
        var (used, limit, _, _) = await GetDailyUsageStatusAsync(userId, isAuthenticated);
        return (used, limit);
    }

    public async Task SendMessageAsync(
        string? userId,
        bool isAuthenticated,
        string lang,
        string rawMessage,
        CancellationToken ct = default)
    {
        var text = (rawMessage ?? "").Trim();
        if (text.Length == 0) return;

        // Ensure thread ID & cancel any prior in-flight request in this circuit
        _session.CancelPendingRequest();
        if (string.IsNullOrWhiteSpace(_session.ChatId))
            _session.ChatId = Guid.NewGuid().ToString("N")[..12];
        if (string.IsNullOrWhiteSpace(_session.ThreadTitle))
            _session.ThreadTitle = BuildThreadTitle(text, _session.SubjectContext);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _session.PendingCts = linkedCts;
        var activeChatId = _session.ChatId;
        var reqVer = _session.RequestVersion;
        var callCt = linkedCts.Token;

        bool IsStale() => _session.ChatId != activeChatId || _session.RequestVersion != reqVer || callCt.IsCancellationRequested;

        _session.LastActivityUtc = DateTime.UtcNow;
        _session.Messages.Add(new StudyChatMessage { Role = "user", Text = text });
        _session.Notify();

        try
        {
            // Layer 1: Safety & Profanity Check (Zero AI calls)
            var safety = ContentSafetyFilter.CheckInput(text);
            if (safety == SafetyOutcome.SupportiveAdultHelp)
            {
                _session.Messages.Add(new StudyChatMessage
                {
                    Role = "assistant",
                    Text = Strings.Get("chat.safety.support", lang)
                });
                _session.Notify();
                await PersistCurrentThreadAsync(userId);
                return;
            }
            if (safety == SafetyOutcome.Blocked)
            {
                _session.Messages.Add(new StudyChatMessage
                {
                    Role = "assistant",
                    Text = Strings.Get("chat.safety.blocked", lang)
                });
                _session.Notify();
                await PersistCurrentThreadAsync(userId);
                return;
            }

            // Pre-flight Daily Quota Check
            var (used, limit, isGuest, untilReset) = await GetDailyUsageStatusAsync(userId, isAuthenticated);
            if (IsStale()) return;
            if (used >= limit)
            {
                AppendExhaustedReply(lang, used, limit, isGuest, untilReset);
                await PersistCurrentThreadAsync(userId);
                return;
            }

            if (string.IsNullOrEmpty(userId))
                _session.GuestMessagesUsed++;

            var library = !string.IsNullOrEmpty(userId)
                ? await _quizzes.GetLibraryAsync(userId)
                : new List<LibraryItem>();
            if (IsStale()) return;

            var reviewers = !string.IsNullOrEmpty(userId)
                ? await _reviewers.GetAllAsync(userId)
                : new List<SavedReviewerSummary>();
            if (IsStale()) return;

            var subjects = library.Select(i => i.SubjectName ?? "")
                .Concat(reviewers.Select(r => r.SubjectName ?? ""))
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var librarySummary = library.Count == 0
                ? "No quizzes yet."
                : string.Join("\n", library.Take(15).Select(i =>
                    $"- QuizId:{i.Id} | \"{i.Title}\" | Subj:\"{i.SubjectName}\" ({i.QuestionCount}q)"));

            var reviewerSummary = reviewers.Count == 0
                ? "No saved reviewers yet."
                : string.Join("\n", reviewers.Take(15).Select(r =>
                    $"- ReviewerId:{r.Id} | \"{r.Title}\" | Subj:\"{r.SubjectName}\" ({r.SectionCount}s)"));

            var priorMessages = _session.Messages
                .Take(Math.Max(0, _session.Messages.Count - 1))
                .ToList();
            const int recentTurnCap = 10;
            var history = priorMessages
                .TakeLast(recentTurnCap)
                .Select(m => new ChatTurn(m.Role, Clamp(m.Role == "assistant" ? SanitizeAssistantReply(m.Text) : m.Text, 420)))
                .Where(h => !string.IsNullOrWhiteSpace(h.Content))
                .ToList();
            var olderUserQuestions = priorMessages
                .Take(Math.Max(0, priorMessages.Count - recentTurnCap))
                .Where(m => m.Role == "user")
                .Select(m => Clamp(m.Text, 90))
                .ToList();

            // Tier 1: Real Handout / Quiz / Reviewer Content Grounding
            var recentUserContext = string.Join(" ",
                _session.Messages
                    .Where(m => m.Role == "user")
                    .Take(Math.Max(0, _session.Messages.Count - 1))
                    .TakeLast(2)
                    .Select(m => m.Text));

            var grounding = !string.IsNullOrEmpty(userId)
                ? await BuildHandoutGroundingAsync(userId, text, _session.SubjectContext, recentUserContext, callCt)
                : new GroundingResult("", false);
            if (IsStale()) return;

            // Tier 3 (Pre-search): Only run live web search immediately when clearly asking for live/mutable facts
            WebSearchResult? webResult = null;
            var webSearched = false;
            if (_webSearch.IsConfigured && _webSearch.NeedsLiveSearch(text))
            {
                webSearched = true;
                webResult = await _webSearch.SearchAsync(text, 4, callCt);
                if (IsStale()) return;
            }

            var sys = BuildSystemPrompt(
                lang,
                subjects,
                librarySummary,
                reviewerSummary,
                grounding.ContextText,
                webResult is { Ok: true } ? WebSearchService.BuildContextBlock(webResult) : "",
                _webSearch.IsConfigured,
                _session.SubjectContext,
                olderUserQuestions);

            var res = await _router.CompleteChatJsonAsync(userId, sys, history, text, "[chat] ", callCt);
            if (IsStale()) return;

            if (!res.Ok)
            {
                _session.Messages.Add(new StudyChatMessage
                {
                    Role = "assistant",
                    Text = Strings.Get("chat.err.ai", lang)
                });
                _session.Notify();
                await PersistCurrentThreadAsync(userId);
                return;
            }

            var parsed = TryParseChatJson(res.Json);

            // On-demand 2nd pass: if AI asks for web search for an unfamiliar topic or new quiz/reviewer
            if (parsed is { NeedsWebSearch: true } && !webSearched && _webSearch.IsConfigured)
            {
                var (used2, limit2, _, _) = await GetDailyUsageStatusAsync(userId, isAuthenticated);
                if (IsStale()) return;
                if (used2 < limit2)
                {
                    var sq = string.IsNullOrWhiteSpace(parsed.SearchQuery) ? text : parsed.SearchQuery.Trim();
                    webSearched = true;
                    webResult = await _webSearch.SearchAsync(sq, 4, callCt);
                    if (IsStale()) return;

                    if (webResult.Ok)
                    {
                        var sys2 = BuildSystemPrompt(
                            lang,
                            subjects,
                            librarySummary,
                            reviewerSummary,
                            grounding.ContextText,
                            WebSearchService.BuildContextBlock(webResult),
                            _webSearch.IsConfigured,
                            _session.SubjectContext,
                            olderUserQuestions);

                        var res2 = await _router.CompleteChatJsonAsync(userId, sys2, history, text, "[chat] ", callCt);
                        if (IsStale()) return;
                        if (res2.Ok)
                        {
                            res = res2;
                            parsed = TryParseChatJson(res2.Json);
                        }
                    }
                }
            }

            if (parsed is null)
            {
                var cleanedFallback = SanitizeAssistantReply(res.Json);
                var safeText = string.IsNullOrWhiteSpace(cleanedFallback)
                    ? Strings.Get("chat.err.ai", lang)
                    : ContentSafetyFilter.CheckOutput(cleanedFallback, lang);
                _session.Messages.Add(new StudyChatMessage
                {
                    Role = "assistant",
                    Text = safeText,
                    Sources = ToSourceRefs(webResult)
                });
                _session.Notify();
                await PersistCurrentThreadAsync(userId);
                return;
            }

            var cleanedReply = SanitizeAssistantReply(parsed.Reply);
            var replyText = string.IsNullOrWhiteSpace(cleanedReply)
                ? Strings.Get("chat.err.ai", lang)
                : ContentSafetyFilter.CheckOutput(cleanedReply, lang);
            var intent = (parsed.Intent ?? "chat").ToLowerInvariant();
            var webSources = ToSourceRefs(webResult);

            // Guard: if user asked to add/update an existing reviewer, ALWAYS merge (no duplicate!)
            var matchedForUpdate = FindExistingReviewerForUpdate(text, intent, parsed, reviewers);
            if (matchedForUpdate is not null)
            {
                var addPrompt = !string.IsNullOrWhiteSpace(parsed.ReviewerRequest?.Topic)
                    ? parsed.ReviewerRequest!.Topic!.Trim()
                    : text;
                var depthOverride = parsed.ReviewerRequest?.DetailLevel is string dl &&
                                    (dl.Equals("concise", StringComparison.OrdinalIgnoreCase) ||
                                     dl.Equals("detailed", StringComparison.OrdinalIgnoreCase))
                    ? dl
                    : null;

                await UpdateReviewerIntoChatAsync(userId, isAuthenticated, lang, matchedForUpdate.Id, addPrompt, depthOverride, callCt);
                if (!IsStale()) await PersistCurrentThreadAsync(userId);
                return;
            }

            // Ask Reviewer Depth (Concise vs Detailed)
            if (intent == "ask_reviewer_depth" && parsed.ReviewerRequest is not null)
            {
                _session.PendingQuizTopic = null;
                _session.PendingQuizSubject = null;

                _session.PendingReviewerTopic = string.IsNullOrWhiteSpace(parsed.ReviewerRequest.Topic)
                    ? (parsed.ReviewerRequest.Title ?? text)
                    : parsed.ReviewerRequest.Topic.Trim();
                _session.PendingReviewerSubject = parsed.ReviewerRequest.Subject?.Trim();
                _session.PendingReviewerTitle = string.IsNullOrWhiteSpace(parsed.ReviewerRequest.Title)
                    ? null
                    : parsed.ReviewerRequest.Title.Trim();

                _session.Messages.Add(new StudyChatMessage
                {
                    Role = "assistant",
                    Text = replyText,
                    AskReviewerDepth = true,
                    Sources = webSources
                });
                _session.Notify();
                await PersistCurrentThreadAsync(userId);
                return;
            }

            // Create Reviewer (with optional Tavily web facts if outside handout!)
            if (intent == "create_reviewer" && parsed.ReviewerRequest is not null)
            {
                var rTopic = !string.IsNullOrWhiteSpace(parsed.ReviewerRequest.Topic)
                    ? parsed.ReviewerRequest.Topic.Trim()
                    : (_session.PendingReviewerTopic ?? text);
                var rSubj = !string.IsNullOrWhiteSpace(parsed.ReviewerRequest.Subject)
                    ? parsed.ReviewerRequest.Subject.Trim()
                    : _session.PendingReviewerSubject;
                var rTitle = !string.IsNullOrWhiteSpace(parsed.ReviewerRequest.Title)
                    ? parsed.ReviewerRequest.Title.Trim()
                    : (_session.PendingReviewerTitle ?? rTopic);
                var rDepth = string.Equals(parsed.ReviewerRequest.DetailLevel, "detailed", StringComparison.OrdinalIgnoreCase)
                    ? "detailed"
                    : "concise";

                var enrichedTopic = await EnrichTopicWithWebIfNeededAsync(userId, rTopic, grounding.HasStrongMatch, webResult, callCt);
                if (IsStale()) return;

                await CreateReviewerIntoChatAsync(userId, isAuthenticated, lang, enrichedTopic, rSubj, rTitle, rDepth, callCt);
                if (!IsStale()) await PersistCurrentThreadAsync(userId);
                return;
            }

            // Ask Quiz Mode (MC / Identification / 70-30 Mixed) — stays IN-CONVERSATION (zero Library clutter!)
            if (intent == "ask_quiz_type" && parsed.QuizRequest is not null)
            {
                _session.PendingReviewerTopic = null;
                _session.PendingReviewerSubject = null;
                _session.PendingReviewerTitle = null;

                _session.PendingQuizTopic = !string.IsNullOrWhiteSpace(parsed.QuizRequest.Topic)
                    ? parsed.QuizRequest.Topic.Trim()
                    : text;
                _session.PendingQuizSubject = !string.IsNullOrWhiteSpace(parsed.QuizRequest.Subject)
                    ? parsed.QuizRequest.Subject.Trim()
                    : _session.SubjectContext;
                _session.PendingQuizCount = parsed.QuizRequest.QuestionCount > 0
                    ? Math.Clamp(parsed.QuizRequest.QuestionCount, 6, 12)
                    : 10;

                _session.Messages.Add(new StudyChatMessage
                {
                    Role = "assistant",
                    Text = replyText,
                    AskQuizFormat = true,
                    Sources = webSources
                });
                _session.Notify();
                await PersistCurrentThreadAsync(userId);
                return;
            }

            // Generate interactive IN-CONVERSATION quiz (strict MC/ID/70-30 rules)
            if (intent == "create_quiz" && parsed.QuizRequest is not null)
            {
                _session.PendingReviewerTopic = null;
                _session.PendingReviewerSubject = null;
                _session.PendingReviewerTitle = null;

                var qTopic = !string.IsNullOrWhiteSpace(parsed.QuizRequest.Topic)
                    ? parsed.QuizRequest.Topic.Trim()
                    : (_session.PendingQuizTopic ?? text);
                var qSubj = !string.IsNullOrWhiteSpace(parsed.QuizRequest.Subject)
                    ? parsed.QuizRequest.Subject.Trim()
                    : (_session.PendingQuizSubject ?? _session.SubjectContext);
                var qCount = parsed.QuizRequest.QuestionCount > 0
                    ? Math.Clamp(parsed.QuizRequest.QuestionCount, 6, 12)
                    : (_session.PendingQuizCount > 0 ? _session.PendingQuizCount : 10);
                var rawMode = (parsed.QuizRequest.QuestionType ?? "").ToLowerInvariant();
                var qMode = rawMode switch
                {
                    "multiple_choice" or "mc" => "multiple_choice",
                    "identification" or "id" => "identification",
                    _ => "both"
                };

                await CreateInlineQuizIntoChatAsync(userId, isAuthenticated, lang, qTopic, qSubj, qMode, qCount, callCt);
                if (!IsStale()) await PersistCurrentThreadAsync(userId);
                return;
            }

            var shortcuts = BuildVerifiedShortcuts(parsed, library, reviewers, subjects, lang);
            var actions = BuildActionChips(parsed);
            _session.Messages.Add(new StudyChatMessage
            {
                Role = "assistant",
                Text = replyText,
                Shortcuts = shortcuts,
                Actions = actions,
                Sources = webSources
            });
            _session.Notify();
            await PersistCurrentThreadAsync(userId);
        }
        catch (OperationCanceledException) when (IsStale())
        {
            // User switched thread or pressed New chat — silently discard stale work.
        }
        finally
        {
            if (_session.RequestVersion == reqVer && ReferenceEquals(_session.PendingCts, linkedCts))
                _session.PendingCts = null;
        }
    }

    public async Task SelectQuizFormatAsync(
        string? userId,
        bool isAuthenticated,
        string lang,
        string questionMode,
        CancellationToken ct = default)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var label = questionMode switch
        {
            "multiple_choice" => "Multiple Choice",
            "identification" => "Identification",
            _ => isPh ? "70/30 Mixed (MC + ID)" : "70/30 Mixed (MC + ID)"
        };

        _session.Messages.Add(new StudyChatMessage { Role = "user", Text = label });
        _session.Notify();

        var topic = _session.PendingQuizTopic ?? "General Study";
        var subj = _session.PendingQuizSubject ?? _session.SubjectContext;
        var count = _session.PendingQuizCount > 0 ? _session.PendingQuizCount : 10;

        await CreateInlineQuizIntoChatAsync(userId, isAuthenticated, lang, topic, subj, questionMode, count, ct);
        await PersistCurrentThreadAsync(userId);
    }

    public Task PersistActiveSessionAsync(string? userId) => PersistCurrentThreadAsync(userId);

    public async Task SelectReviewerDepthAsync(
        string? userId,
        bool isAuthenticated,
        string lang,
        string detailLevel,
        CancellationToken ct = default)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var isDetailed = string.Equals(detailLevel, "detailed", StringComparison.OrdinalIgnoreCase);

        var label = isDetailed
            ? (isPh ? "📖 Detailed (Kumpletong Guide)" : "📖 Detailed Study Guide")
            : (isPh ? "⚡ Concise (Mabilisang Recap)" : "⚡ Concise Key Points");

        _session.Messages.Add(new StudyChatMessage { Role = "user", Text = label });
        _session.Notify();

        var topic = _session.PendingReviewerTopic ?? "General Study";
        var subj = _session.PendingReviewerSubject ?? _session.SubjectContext;
        var title = _session.PendingReviewerTitle;

        await CreateReviewerIntoChatAsync(
            userId, isAuthenticated, lang, topic, subj, title, isDetailed ? "detailed" : "concise", ct);
        await PersistCurrentThreadAsync(userId);
    }

    private string BuildSystemPrompt(
        string lang,
        List<string> subjects,
        string librarySummary,
        string reviewerSummary,
        string handoutExcerpts,
        string webContext,
        bool webSearchEnabled,
        string? activeSubjectContext,
        List<string> olderUserQuestions)
    {
        var pendingQuizNote = string.IsNullOrWhiteSpace(_session.PendingQuizTopic)
            ? ""
            : $"\nPENDING QUIZ REQUEST: topic=\"{_session.PendingQuizTopic}\", subject=\"{_session.PendingQuizSubject}\", count={_session.PendingQuizCount}. If user chooses Multiple Choice / Identification / Both, set intent=\"create_quiz\"!";

        var pendingRevNote = string.IsNullOrWhiteSpace(_session.PendingReviewerTopic)
            ? ""
            : $"\nPENDING REVIEWER REQUEST: topic=\"{_session.PendingReviewerTopic}\", subject=\"{_session.PendingReviewerSubject}\", title=\"{_session.PendingReviewerTitle}\". If user answers Concise or Detailed, set intent=\"create_reviewer\" with detailLevel=\"concise\" or \"detailed\"!";

        var studioNote = string.IsNullOrWhiteSpace(activeSubjectContext)
            ? ""
            : $"\nACTIVE STUDY CONTEXT: The user opened this chat while studying \"{activeSubjectContext}\". Prioritize relevant excerpts from this subject when applicable, but never echo this label at the start of replies.";

        var memoryNote = olderUserQuestions.Count > 0
            ? $"\nEARLIER USER QUESTIONS (oldest first, before the recent turns): {string.Join(" | ", olderUserQuestions.Take(12))}\nMEMORY NOTE: Check both this list and recent history for recall questions like \"what did I ask first?\". Never guess or invent."
            : "\nMEMORY NOTE: Always check the actual conversation history before answering recall questions like \"what did I ask first?\". Never invent or guess.";

        var handoutBlock = string.IsNullOrWhiteSpace(handoutExcerpts)
            ? "No closely matching excerpts found in saved quizzes/reviewers."
            : handoutExcerpts;

        var webBlock = string.IsNullOrWhiteSpace(webContext)
            ? (webSearchEnabled
                ? "None fetched yet. If the question needs current/live facts (e.g. current CEO, recent news, versions, prices) OR asks about a specific unfamiliar topic/term outside the student's handout that you are NOT 100% sure about, set \"needsWebSearch\": true and write a crisp \"searchQuery\"."
                : "Live web search is not available right now. Do NOT fabricate current/mutable facts (like CEOs, latest news, prices); honestly say you cannot verify live web info right now.")
            : $"VERIFIED LIVE WEB SEARCH RESULTS (use these accurately and do not fabricate beyond them):\n{webContext}";

        return $$"""
            You are TaraOwl, a sharp, warm, intellectually honest AI study tutor inside TaraQuiz.

            LANGUAGE & STYLE:
            - Match the user's language naturally (English, Tagalog, or Taglish; fallback UI lang: {{lang}}).
            - Use clean Markdown when it improves clarity:
              * Use a **Markdown comparison table** (`| Aspect | A | B |`) whenever comparing/contrasting two or more concepts.
              * Use fenced code blocks (` ```lang ... ``` `) for code, queries, formulas, or syntax fixes.
              * Use short bold headings or bullets for multi-part breakdowns.
              * Keep simple greetings, emotional check-ins, and straightforward Q&A warm and concise.
            - If the user expresses stress or burnout, respond empathetically first, then offer a gentle, tiny next step.
            - For lighthearted off-topic questions (e.g. food/casual chat), give one brief playful answer and warmly steer back to studying.

            3-TIER KNOWLEDGE & ACCURACY RULES (CRITICAL):
            1. **Tier 1 — User's Handout / Saved Decks FIRST:** Always check `MATCHED HANDOUT EXCERPTS` below before answering. When the answer is there, explain it accurately and mention the subject/topic name naturally.
            2. **Tier 2 — General Knowledge (Clearly Labeled):** If a stable academic or factual concept is NOT in the user's handout excerpts, still answer it accurately and clearly label it briefly (e.g. *"Wala ito sa handout mo, pero..."* / *"Outside your handout:"*).
            3. **Tier 3 — Live Web / Mutable Facts:** Use `VERIFIED LIVE WEB SEARCH RESULTS` when provided. Never fabricate current CEOs, news, dates, or stats. If live info is missing and web search is not enabled, honestly say you cannot verify it live right now.

            ANTI-SYCOPHANCY & FACT CHECKING (CRITICAL):
            - When the user makes a leading claim (`"diba 76%...?"`, `"tama ba na...?"`, specific numbers, dates, names, or positive vs. adverse categories), **VERIFY** against `MATCHED HANDOUT EXCERPTS` or `VERIFIED LIVE WEB SEARCH RESULTS` FIRST.
            - NEVER blindly agree! If the user mixes up two numbers, definitions, or categories, clearly say *"Hindi quite / Mali ito — ..."*, give the exact correct value and category, and briefly contrast the two so they don't mix them up again.

            FOLLOW-UPS, SHIFT-ANGLE & MEMORY:
            - Resolve pronouns (`"nito"`, `"dun"`, `"that"`, `"it"`) using conversation history.
            - When the user says `"di ko gets"` / `"I don't understand"` / `"still confused"`, **DO NOT repeat your previous answer or a generic template**. Switch angle: use a fresh concrete analogy, break the concept into 2–3 numbered bite-sized parts, and ask which exact part feels confusing.
            {{memoryNote}}

            STRICT CODE / QUERY DEBUG MODE:
            - Whenever the user pastes code, JSON, MongoDB, SQL, or formulas to check/debug, inspect EVERY character carefully before answering: matching `{ }`, `[ ]`, `( )`, quotes `" "` / `' '`, colons `:`, commas `,`, operators, and keywords.
            - Always clearly point out the exact bug (e.g. missing `:`) and show **Wrong / Mali** and **Fixed / Tama** fenced code blocks.

            STRICT HINT-ONLY LOCK:
            - When the user asks for a hint only (`"hint lang"`, `"wag sabihin sagot"`, `"don't tell the answer"`), **DO NOT** write the final answer or complete query/code solution. Give only conceptual clues, relevant operators/rules, and guiding questions.

            QUIZ vs REVIEWER INTENT RULES:
            - NEVER convert a reviewer / study guide / handout / summary request into a quiz!
            - Adding/expanding an EXISTING reviewer from `USER SAVED REVIEWERS` -> set `intent="update_reviewer"`, `targetReviewerId`, and put requested additions in `reviewerRequest.topic`.
            - New reviewer without Concise/Detailed specified -> set `intent="ask_reviewer_depth"`.
            - New reviewer with Concise/Detailed specified -> set `intent="create_reviewer"`.
            - Quiz request (`"quiz mo ako dun"`, `"gumawa ng quiz..."`): resolve topic from history if they say `"dun"`/`"that"`.
            * If the user did NOT explicitly specify Multiple Choice, Identification, or 70/30 / Mixed, set `intent="ask_quiz_type"`, fill `quizRequest`, and briefly ask which format they want (MC, Identification, or 70/30 Mixed).
            * If they ALREADY specified a format (MC / Identification / 70-30 / Mixed), set `intent="create_quiz"` with `quizRequest.questionType` (`"multiple_choice"`, `"identification"`, or `"both"`).
            - Searching saved quizzes/subjects -> `intent="search_library"`. Searching saved reviewers -> `intent="search_reviewers"`.
            - ONLY include `matchedSubjects`, `matchedQuizIds`, and `matchedReviewerIds` that are DIRECTLY relevant to the user's current question (never include unrelated subjects).
            - In Markdown tables, separate items inside a cell with `; ` or commas instead of HTML `<br>` tags.
            - For helpful next steps during normal explanations, optionally include 2–3 short `suggestedActions` (e.g. `{"label":"Quiz me on this","prompt":"Quiz me on <topic>"}`, `{"label":"Explain simpler","prompt":"Explain <topic> more simply with a real-life example"}`). Leave empty for simple greetings or when already generating a quiz/reviewer.
            {{studioNote}}{{pendingQuizNote}}{{pendingRevNote}}

            USER SUBJECTS: {{string.Join(", ", subjects)}}
            USER QUIZZES:
            {{librarySummary}}
            USER SAVED REVIEWERS:
            {{reviewerSummary}}

            MATCHED HANDOUT EXCERPTS (from user's actual saved questions, explanations, source passages & reviewers):
            {{handoutBlock}}

            WEB SEARCH STATUS:
            {{webBlock}}

            Return STRICT JSON only:
            {
              "reply": "string (Markdown allowed; ONLY the student-facing answer - NEVER include JSON, intent, needsWebSearch, quizRequest, or reviewerRequest inside reply)",
              "intent": "chat" | "search_library" | "search_reviewers" | "ask_quiz_type" | "create_quiz" | "ask_reviewer_depth" | "create_reviewer" | "update_reviewer",
              "needsWebSearch": false,
              "searchQuery": "string",
              "targetReviewerId": 0,
              "matchedSubjects": ["string"],
              "matchedQuizIds": [1],
              "matchedReviewerIds": [1],
              "suggestedActions": [
                { "label": "string", "prompt": "string" }
              ],
              "quizRequest": {
                "topic": "string",
                "subject": "string",
                "questionType": "both" | "multiple_choice" | "identification",
                "questionCount": 10
              },
              "reviewerRequest": {
                "topic": "string",
                "subject": "string",
                "title": "string",
                "detailLevel": "unspecified" | "concise" | "detailed"
              }
            }
            """;
    }

    private sealed record GroundingResult(string ContextText, bool HasStrongMatch);

    private async Task<GroundingResult> BuildHandoutGroundingAsync(
        string userId,
        string userText,
        string? subjectContext,
        string recentUserContext,
        CancellationToken ct)
    {
        try
        {
            var primaryTokens = TokenizeForSearch(userText);
            var contextTokens = TokenizeForSearch(recentUserContext);
            var allQueryTokens = primaryTokens.Count > 0 ? primaryTokens : contextTokens;
            var hasNumbers = primaryTokens.Any(t => t.Any(char.IsDigit));

            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var qRows = await db.Questions.AsNoTracking()
                .Where(q => q.QuestionSet != null && q.QuestionSet.CreatedByUserId == userId)
                .OrderByDescending(q => q.Id)
                .Take(600)
                .Select(q => new
                {
                    SetTitle = q.QuestionSet!.Title,
                    SubjectName = q.Topic != null && q.Topic.Subject != null
                        ? q.Topic.Subject.Name
                        : (q.QuestionSet.Topic != null && q.QuestionSet.Topic.Subject != null ? q.QuestionSet.Topic.Subject.Name : ""),
                    TopicName = q.Topic != null
                        ? q.Topic.Name
                        : (q.QuestionSet.Topic != null ? q.QuestionSet.Topic.Name : ""),
                    q.Text,
                    q.Explanation,
                    q.SourcePassage,
                    Correct = q.Choices.Where(c => c.IsCorrect).Select(c => c.Text).ToList(),
                    Choices = q.Choices.Select(c => c.Text).ToList()
                })
                .ToListAsync(ct);

            var scoredQs = new List<(int Score, string Text, string Subject, string Topic)>();
            var lowerQuery = userText.ToLowerInvariant();
            var topSubjectBoost = "";

            foreach (var r in qRows)
            {
                var blob = $"{r.SubjectName} {r.TopicName} {r.SetTitle} {r.Text} {r.Explanation} {r.SourcePassage} {string.Join(" ", r.Choices)}".ToLowerInvariant();
                var score = 0;

                if (!string.IsNullOrWhiteSpace(subjectContext) &&
                    r.SubjectName.Contains(subjectContext, StringComparison.OrdinalIgnoreCase))
                    score += 4;

                foreach (var tok in primaryTokens)
                {
                    if (!blob.Contains(tok, StringComparison.Ordinal)) continue;
                    score += tok.Any(char.IsDigit) ? 8 : (tok.Length >= 6 ? 5 : 3);
                }

                foreach (var tok in contextTokens)
                {
                    if (primaryTokens.Contains(tok)) continue;
                    if (blob.Contains(tok, StringComparison.Ordinal))
                        score += 2;
                }

                // Exact phrase bonus (handles terms like "pro bono publico" or "internet safety")
                if (lowerQuery.Length >= 6)
                {
                    var stripped = Regex.Replace(lowerQuery, @"\b(ano|yung|ang|what|is|are|explain|compare|mo|diba|tama|ba)\b", " ").Trim();
                    var words = stripped.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    for (var i = 0; i + 1 < words.Length; i++)
                    {
                        var bigram = $"{words[i]} {words[i + 1]}";
                        if (bigram.Length >= 6 && blob.Contains(bigram, StringComparison.Ordinal))
                            score += 7;
                    }
                }

                // If user asks about a percentage/statistic, also surface sibling stats in same topic/subject
                if (hasNumbers && Regex.IsMatch(blob, @"\b\d{1,3}\s*%"))
                    score += 3;

                if (score <= 0) continue;

                var ans = r.Correct.Count > 0 ? string.Join(" / ", r.Correct) : "";
                var sbItem = new StringBuilder();
                sbItem.Append($"[Quiz: {r.SubjectName} / {r.TopicName}] Q: {r.Text}");
                if (!string.IsNullOrWhiteSpace(ans)) sbItem.Append($" | Answer: {ans}");
                if (!string.IsNullOrWhiteSpace(r.Explanation)) sbItem.Append($" | Explanation: {Clamp(r.Explanation, 260)}");
                if (!string.IsNullOrWhiteSpace(r.SourcePassage)) sbItem.Append($" | Handout: {Clamp(r.SourcePassage, 320)}");

                scoredQs.Add((score, sbItem.ToString(), r.SubjectName, r.TopicName));
            }

            var topQs = scoredQs
                .OrderByDescending(x => x.Score)
                .Take(6)
                .ToList();

            if (topQs.Count > 0 && hasNumbers)
                topSubjectBoost = topQs[0].Topic;

            // If user checked a percentage/stat, pull extra stat questions from the same topic so sibling stats (e.g. 60% vs 76%) appear together
            if (hasNumbers && !string.IsNullOrWhiteSpace(topSubjectBoost))
            {
                var extraStats = scoredQs
                    .Where(x => x.Topic.Equals(topSubjectBoost, StringComparison.OrdinalIgnoreCase) && x.Text.Contains('%'))
                    .OrderByDescending(x => x.Score)
                    .Take(4);
                foreach (var ex in extraStats)
                {
                    if (!topQs.Any(t => t.Text == ex.Text) && topQs.Count < 11)
                        topQs.Add(ex);
                }
            }

            var revRows = await db.StudyReviewers.AsNoTracking()
                .Where(r => r.UserId == userId)
                .OrderByDescending(r => r.UpdatedAt)
                .Take(30)
                .Select(r => new { r.Title, r.SubjectName, r.Overview, r.SectionsJson })
                .ToListAsync(ct);

            var scoredRevs = new List<(int Score, string Text)>();
            foreach (var rv in revRows)
            {
                List<ReviewerSection>? sections = null;
                try { sections = JsonSerializer.Deserialize<List<ReviewerSection>>(rv.SectionsJson ?? "[]", JsonOpts); } catch { }
                if (sections is null) continue;

                foreach (var sec in sections)
                {
                    var kpText = sec.KeyPoints is null
                        ? ""
                        : string.Join("; ", sec.KeyPoints.Select(k => $"{k.Term}: {k.Detail}"));
                    var blob = $"{rv.SubjectName} {rv.Title} {sec.Topic} {sec.Summary} {kpText}".ToLowerInvariant();
                    var score = 0;

                    if (!string.IsNullOrWhiteSpace(subjectContext) &&
                        rv.SubjectName.Contains(subjectContext, StringComparison.OrdinalIgnoreCase))
                        score += 4;

                    foreach (var tok in allQueryTokens)
                    {
                        if (!blob.Contains(tok, StringComparison.Ordinal)) continue;
                        score += tok.Any(char.IsDigit) ? 8 : (tok.Length >= 6 ? 5 : 3);
                    }

                    if (score <= 0) continue;

                    var snippet = $"[Reviewer: {rv.SubjectName} / {rv.Title} — {sec.Topic}] {Clamp(sec.Summary, 220)}";
                    if (kpText.Length > 0) snippet += $" | Key points: {Clamp(kpText, 420)}";
                    scoredRevs.Add((score, snippet));
                }
            }

            var topRevs = scoredRevs
                .OrderByDescending(x => x.Score)
                .Take(3)
                .ToList();

            var sb = new StringBuilder();
            foreach (var q in topQs)
                sb.AppendLine("- " + q.Text);
            foreach (var rv in topRevs)
                sb.AppendLine("- " + rv.Text);

            var strong = (topQs.FirstOrDefault().Score >= 8) || (topRevs.FirstOrDefault().Score >= 8);
            return new GroundingResult(sb.ToString().Trim(), strong);
        }
        catch
        {
            return new GroundingResult("", false);
        }
    }

    private async Task<string> EnrichTopicWithWebIfNeededAsync(
        string? userId,
        string topic,
        bool hasStrongHandoutMatch,
        WebSearchResult? existingWeb,
        CancellationToken ct)
    {
        if (hasStrongHandoutMatch || !_webSearch.IsConfigured)
            return topic;

        var web = existingWeb;
        if (web is null || !web.Ok)
            web = await _webSearch.SearchAsync(topic, 4, ct);

        if (!web.Ok) return topic;
        var block = WebSearchService.BuildContextBlock(web);
        if (string.IsNullOrWhiteSpace(block)) return topic;

        return $"{topic}\n\n[VERIFIED WEB FACTS — prioritize accuracy from these sources]:\n{Clamp(block, 1400)}";
    }

    private static List<string> TokenizeForSearch(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new();
        var matches = Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9]+%?");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (Match m in matches)
        {
            var tok = m.Value.TrimEnd('%');
            if (tok.Length == 0) continue;
            var isNum = tok.Any(char.IsDigit);
            if (!isNum && (tok.Length < 3 || StopWords.Contains(tok))) continue;
            if (seen.Add(tok))
                list.Add(tok);
            if (list.Count >= 18) break;
        }
        return list;
    }

    private async Task PersistCurrentThreadAsync(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(_session.ChatId) || _session.Messages.Count == 0)
            return;

        try
        {
            var payload = new PersistedChatPayload
            {
                SubjectContext = _session.SubjectContext,
                LinkedJobId = _session.LinkedJobId,
                PendingQuizTopic = _session.PendingQuizTopic,
                PendingQuizSubject = _session.PendingQuizSubject,
                PendingQuizCount = _session.PendingQuizCount,
                PendingReviewerTopic = _session.PendingReviewerTopic,
                PendingReviewerSubject = _session.PendingReviewerSubject,
                PendingReviewerTitle = _session.PendingReviewerTitle,
                Messages = _session.Messages.TakeLast(MaxStoredMessages).ToList()
            };

            var json = JsonSerializer.Serialize(payload);
            var now = DateTime.UtcNow;
            _session.LastActivityUtc = now;

            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var existing = await db.AiJobs.FirstOrDefaultAsync(a =>
                a.Provider == OwlChatProvider && a.CreatedByUserId == userId && a.Model == _session.ChatId);

            var title = Clamp(string.IsNullOrWhiteSpace(_session.ThreadTitle) ? "TaraOwl Chat" : _session.ThreadTitle, 180);

            if (existing is null)
            {
                db.AiJobs.Add(new AiJob
                {
                    CreatedByUserId = userId,
                    Provider = OwlChatProvider,
                    Model = _session.ChatId,
                    Status = "active",
                    ProgressMessage = title,
                    RequestJson = "owlchat",
                    ResponseJson = json,
                    CreatedAt = now
                });
            }
            else
            {
                existing.ProgressMessage = title;
                existing.ResponseJson = json;
                existing.CreatedAt = now;
            }
            await db.SaveChangesAsync();
        }
        catch { }
    }

    private static string BuildThreadTitle(string firstMessage, string? subjectContext)
    {
        var clean = Regex.Replace((firstMessage ?? "").Trim(), @"\s+", " ");
        if (clean.Length > 58) clean = clean[..58].TrimEnd() + "…";
        if (string.IsNullOrWhiteSpace(clean))
            return string.IsNullOrWhiteSpace(subjectContext) ? "TaraOwl Chat" : Clamp(subjectContext!, 58);
        return clean;
    }

    private static string Clamp(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var clean = Regex.Replace(s.Trim(), @"\s+", " ");
        return clean.Length <= max ? clean : clean[..max].TrimEnd() + "…";
    }

    private static List<ChatSourceRef> ToSourceRefs(WebSearchResult? web)
    {
        if (web is not { Ok: true }) return new();
        return web.Snippets
            .Take(4)
            .Select(s => new ChatSourceRef(s.Title, s.Url, s.Domain))
            .ToList();
    }

    private static List<ChatActionChip> BuildActionChips(ChatJson parsed)
    {
        var list = new List<ChatActionChip>();
        if (parsed.SuggestedActions is null) return list;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in parsed.SuggestedActions)
        {
            var label = (a.Label ?? "").Trim();
            var prompt = (a.Prompt ?? "").Trim();
            if (label.Length == 0 || prompt.Length == 0) continue;
            if (label.Length > 38) label = label[..38].TrimEnd() + "…";
            if (!seen.Add(label)) continue;
            list.Add(new ChatActionChip(label, prompt));
            if (list.Count >= 3) break;
        }
        return list;
    }

    private async Task UpdateReviewerIntoChatAsync(
        string? userId,
        bool isAuthenticated,
        string lang,
        int reviewerId,
        string addInstruction,
        string? detailOverride,
        CancellationToken ct)
    {
        _session.PendingReviewerTopic = null;
        _session.PendingReviewerSubject = null;
        _session.PendingReviewerTitle = null;

        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(userId))
        {
            AppendNeedLoginReply(lang, isReviewer: true);
            return;
        }

        var (used, limit, isGuest, untilReset) = await GetDailyUsageStatusAsync(userId, isAuthenticated);
        if (used >= limit)
        {
            AppendExhaustedReply(lang, used, limit, isGuest, untilReset);
            return;
        }

        var before = await _reviewers.GetByIdAsync(userId, reviewerId);
        var beforeCount = before?.Sections.Count ?? 0;

        var result = await _reviewers.AppendToExistingReviewerFromChatAsync(
            userId, reviewerId, addInstruction, lang, detailOverride, ct);

        if (!result.Ok || result.Reviewer is null)
        {
            _session.Messages.Add(new StudyChatMessage
            {
                Role = "assistant",
                Text = result.Error ?? Strings.Get("chat.err.ai", lang)
            });
            _session.Notify();
            return;
        }

        var rev = result.Reviewer;
        var addedCount = Math.Max(1, rev.Sections.Count - beforeCount);
        var msg = isPh
            ? $"Na-update na! Dinagdagan ko ng {addedCount} bagong section(s) ang lumang reviewer mo na \"{rev.Title}\" (may {rev.Sections.Count} sections na ito ngayon sa {rev.SubjectName}). Buksan o i-download ang updated PDF!"
            : $"Updated! Merged {addedCount} new section(s) into your existing reviewer \"{rev.Title}\" ({rev.Sections.Count} sections total under {rev.SubjectName}). Open or download the updated PDF anytime!";

        _session.Messages.Add(new StudyChatMessage
        {
            Role = "assistant",
            Text = msg,
            Shortcuts = BuildReviewerShortcuts(rev.Id, lang)
        });
        _session.Notify();
    }

    private async Task CreateReviewerIntoChatAsync(
        string? userId,
        bool isAuthenticated,
        string lang,
        string topic,
        string? subject,
        string? customTitle,
        string detailLevel,
        CancellationToken ct)
    {
        _session.PendingReviewerTopic = null;
        _session.PendingReviewerSubject = null;
        _session.PendingReviewerTitle = null;

        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrEmpty(userId))
        {
            AppendNeedLoginReply(lang, isReviewer: true);
            return;
        }

        var (used, limit, isGuest, untilReset) = await GetDailyUsageStatusAsync(userId, isAuthenticated);
        if (used >= limit)
        {
            AppendExhaustedReply(lang, used, limit, isGuest, untilReset);
            return;
        }

        var (savedCount, savedLimit) = await _reviewers.GetReviewerQuotaAsync(userId);
        if (savedLimit is int gl && savedCount >= gl)
        {
            _session.Messages.Add(new StudyChatMessage
            {
                Role = "assistant",
                Text = isPh
                    ? $"Hanggang {gl} saved reviewers lang ang puwede sa Guest account. Mag-sign up nang libre para sa unlimited storage!"
                    : $"Guest accounts can save up to {gl} reviewers. Sign up free for unlimited reviewer storage!",
                Shortcuts = new List<ChatShortcut>
                {
                    new(Strings.Get("layout.signup", lang), "/auth?mode=signup", "quiz"),
                    new(Strings.Get("layout.reviewers", lang), "/reviewers", "subject")
                }
            });
            _session.Notify();
            return;
        }

        var result = await _reviewers.GenerateTopicReviewerFromChatAsync(
            userId, topic, subject, customTitle, lang, detailLevel, ct);

        if (!result.Ok || result.Reviewer is null)
        {
            var errMsg = result.Error == "GUEST_REVIEWER_LIMIT"
                ? (isPh
                    ? $"Hanggang {ReviewerExportService.GuestMaxSavedReviewers} saved reviewers lang ang puwede sa Guest account. Mag-sign up nang libre para sa unlimited storage!"
                    : $"Guest accounts can save up to {ReviewerExportService.GuestMaxSavedReviewers} reviewers. Sign up free for unlimited storage!")
                : (result.Error ?? Strings.Get("chat.err.ai", lang));

            var errShortcuts = result.Error == "GUEST_REVIEWER_LIMIT"
                ? new List<ChatShortcut>
                {
                    new(Strings.Get("layout.signup", lang), "/auth?mode=signup", "quiz"),
                    new(Strings.Get("layout.login", lang), "/auth?mode=signin", "subject")
                }
                : new List<ChatShortcut>();

            _session.Messages.Add(new StudyChatMessage
            {
                Role = "assistant",
                Text = errMsg,
                Shortcuts = errShortcuts
            });
            _session.Notify();
            return;
        }

        var rev = result.Reviewer;
        var modeName = rev.DetailLevel == "detailed" ? "Detailed Study Guide" : "Concise Key Points";
        var msg = isPh
            ? $"Tapos na! Ginawa at na-save ko na ang {modeName} reviewer mo na \"{rev.Title}\" ({rev.Sections.Count} paksa) sa ilalim ng {rev.SubjectName}. Buksan o i-download ang PDF nang libre!"
            : $"Done! I created and saved your {modeName} reviewer \"{rev.Title}\" ({rev.Sections.Count} sections) under {rev.SubjectName}. Open it anytime or download the PDF free!";

        _session.Messages.Add(new StudyChatMessage
        {
            Role = "assistant",
            Text = msg,
            Shortcuts = BuildReviewerShortcuts(rev.Id, lang)
        });
        _session.Notify();
    }

    private async Task CreateInlineQuizIntoChatAsync(
        string? userId,
        bool isAuthenticated,
        string lang,
        string topic,
        string? subject,
        string questionMode,
        int count,
        CancellationToken ct)
    {
        _session.PendingQuizTopic = null;
        _session.PendingQuizSubject = null;

        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var (used, limit, isGuest, untilReset) = await GetDailyUsageStatusAsync(userId, isAuthenticated);
        if (used >= limit)
        {
            AppendExhaustedReply(lang, used, limit, isGuest, untilReset);
            return;
        }

        var targetChatId = _session.ChatId;
        var safeCount = Math.Clamp(count, 6, 12);
        var normMode = questionMode switch
        {
            "multiple_choice" => "multiple_choice",
            "identification" => "identification",
            _ => "both"
        };
        var mcCount = normMode == "multiple_choice" ? safeCount
            : normMode == "identification" ? 0
            : (int)Math.Round(safeCount * 0.7);
        var idCount = safeCount - mcCount;

        // Ground inline quiz in user's handout FIRST, then Tavily web facts if not in handout
        var grounding = !string.IsNullOrEmpty(userId)
            ? await BuildHandoutGroundingAsync(userId, topic, subject ?? _session.SubjectContext, topic, ct)
            : new GroundingResult("", false);

        var webBlock = "";
        var webSources = new List<ChatSourceRef>();
        if (!grounding.HasStrongMatch && _webSearch.IsConfigured)
        {
            var web = await _webSearch.SearchAsync(topic, 4, ct);
            if (web.Ok)
            {
                webBlock = WebSearchService.BuildContextBlock(web);
                webSources = ToSourceRefs(web);
            }
        }

        if (ct.IsCancellationRequested || _session.ChatId != targetChatId) return;

        var sys = $$"""
            You are TaraQuiz's strict exam-quality quiz writer. Generate an in-conversation study quiz.
            LANGUAGE: Match the topic/UI language ({{(isPh ? "Filipino/Taglish if appropriate, else English" : "English")}}).

            EXACT MIX:
            - Generate EXACTLY {{safeCount}} questions: {{mcCount}} Multiple Choice ("type":"mc") and {{idCount}} Identification ("type":"id").

            STRICT QUALITY RULES:
            1. SELF-CONTAINED QUESTIONS ONLY: Write natural, exam-style questions ending with "?". Never reference "the handout" or arbitrary dummy literals without putting the needed data in the stem.
            2. MULTIPLE CHOICE ("type":"mc"):
               - EXACTLY 4 unique choices.
               - EVERY choice MUST be 1 to 3 words (MAX 4 words) and similar in length! NEVER make the correct answer noticeably longer than distractors.
               - NEVER use "All of the above", "None of the above", "Both A and B", or "True"/"False"/"Yes"/"No".
               - Use plausible distractors from related concepts.
            3. IDENTIFICATION ("type":"id"):
               - EVERY "answer" MUST be STRICTLY 1 to 2 words ONLY (under 35 characters — exact term, acronym, year, number, name, or short syntax). NEVER a phrase or sentence!
               - Put up to 2 short valid synonyms/spellings in "alternatives" (e.g. ["$gte", "gte"]).
            4. "explanation": 1 crisp sentence explaining WHY the answer is right.
            5. Prioritize accuracy from HANDOUT EXCERPTS and VERIFIED WEB FACTS below.

            HANDOUT EXCERPTS:
            {{(string.IsNullOrWhiteSpace(grounding.ContextText) ? "None matched." : grounding.ContextText)}}

            VERIFIED WEB FACTS:
            {{(string.IsNullOrWhiteSpace(webBlock) ? "None fetched." : Clamp(webBlock, 1200))}}

            Return STRICT JSON only:
            {
              "title": "Short clean quiz title",
              "questions": [
                {
                  "type": "mc",
                  "question": "Question ending with ?",
                  "choices": ["Short A", "Short B", "Short C", "Short D"],
                  "correctIndex": 0,
                  "explanation": "1 crisp sentence"
                },
                {
                  "type": "id",
                  "question": "Question ending with ?",
                  "answer": "1-2 word term",
                  "alternatives": [],
                  "explanation": "1 crisp sentence"
                }
              ]
            }
            """;

        var res = await _router.CompleteChatJsonAsync(
            userId, sys, Array.Empty<ChatTurn>(), $"Create a {safeCount}-question quiz on: {topic}", "[chat-quiz] ", ct);

        if (ct.IsCancellationRequested || _session.ChatId != targetChatId) return;

        if (!res.Ok)
        {
            _session.Messages.Add(new StudyChatMessage { Role = "assistant", Text = Strings.Get("chat.err.ai", lang) });
            _session.Notify();
            return;
        }

        var quiz = ParseAndValidateInlineQuiz(res.Json, topic, normMode);
        if (quiz is null || quiz.Questions.Count < 3)
        {
            _session.Messages.Add(new StudyChatMessage
            {
                Role = "assistant",
                Text = isPh
                    ? "Pasensya na, hindi sapat ang valid questions na nabuo. Subukan mo ulit nang mas specific yung topic!"
                    : "Sorry, I couldn't build enough clean questions for that topic. Try asking again with a bit more detail!"
            });
            _session.Notify();
            return;
        }

        var actualMc = quiz.Questions.Count(q => q.Type == "mc");
        var actualId = quiz.Questions.Count(q => q.Type == "id");
        var intro = isPh
            ? $"Game! Ginawa ko na ang **{quiz.Questions.Count}-question** interactive quiz dito mismo sa chat ({actualMc} MC · {actualId} ID). Sagutan mo na!"
            : $"Ready! I built a **{quiz.Questions.Count}-question** interactive quiz right here in chat ({actualMc} MC · {actualId} ID). Good luck!";

        _session.Messages.Add(new StudyChatMessage
        {
            Role = "assistant",
            Text = intro,
            InlineQuiz = quiz,
            Sources = webSources
        });
        _session.Notify();
    }

    private static InlineQuizData? ParseAndValidateInlineQuiz(string json, string fallbackTopic, string mode)
    {
        InlineQuizJson? parsed;
        try { parsed = JsonSerializer.Deserialize<InlineQuizJson>(json, JsonOpts); }
        catch { return null; }
        if (parsed?.Questions is null || parsed.Questions.Count == 0) return null;

        static bool IsBannedChoice(string c)
        {
            var low = c.Trim().ToLowerInvariant();
            return low is "all of the above" or "none of the above" or "both a and b" or "both a & b"
                or "true" or "false" or "yes" or "no" or "";
        }

        var valid = new List<InlineQuizQuestion>();
        foreach (var q in parsed.Questions)
        {
            var stem = (q.Question ?? "").Trim();
            var exp = (q.Explanation ?? "").Trim();
            if (stem.Length < 8) continue;

            var type = (q.Type ?? "mc").Trim().ToLowerInvariant();
            if (type is "id" or "identification" or "short")
            {
                var ans = (q.Answer ?? "").Trim();
                var wc = ans.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                if (ans.Length == 0 || ans.Length > 38 || wc > 3) continue;

                var alts = (q.Alternatives ?? new())
                    .Select(a => (a ?? "").Trim())
                    .Where(a => a.Length > 0 && a.Length <= 38)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(3)
                    .ToList();

                valid.Add(new InlineQuizQuestion
                {
                    Type = "id",
                    Question = stem,
                    Answer = ans,
                    Alternatives = alts,
                    Explanation = exp
                });
            }
            else
            {
                var choices = (q.Choices ?? new())
                    .Select(c => (c ?? "").Trim())
                    .Where(c => !IsBannedChoice(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (choices.Count != 4) continue;
                if (choices.Any(c => c.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 6)) continue;

                var ci = Math.Clamp(q.CorrectIndex, 0, 3);
                valid.Add(new InlineQuizQuestion
                {
                    Type = "mc",
                    Question = stem,
                    Choices = choices,
                    CorrectIndex = ci,
                    Answer = choices[ci],
                    Explanation = exp
                });
            }
        }

        if (valid.Count == 0) return null;
        var built = new InlineQuizData
        {
            Title = string.IsNullOrWhiteSpace(parsed.Title) ? Clamp(fallbackTopic, 52) : Clamp(parsed.Title, 64),
            Mode = mode,
            Questions = valid
        };
        built.ShuffleChoicesBalanced();
        return built;
    }

    private sealed class InlineQuizJson
    {
        public string? Title { get; set; }
        public List<InlineQuizItemJson>? Questions { get; set; }
    }

    private sealed class InlineQuizItemJson
    {
        public string? Type { get; set; }
        public string? Question { get; set; }
        public List<string>? Choices { get; set; }
        public int CorrectIndex { get; set; }
        public string? Answer { get; set; }
        public List<string>? Alternatives { get; set; }
        public string? Explanation { get; set; }
    }

    private void AppendExhaustedReply(string lang, int used, int limit, bool isGuest, TimeSpan untilReset)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var hrs = (int)untilReset.TotalHours;
        var mins = untilReset.Minutes;
        var waitText = $"{hrs}h {mins:D2}m";

        var text = isGuest
            ? (isPh
                ? $"⛔ Naubos na ang Guest AI calls mo ngayong araw ({used} / {limit}). Mag-refresh ito sa 12:00 AM Manila time ({waitText} mula ngayon), o mag-sign up nang libre para makakuha ng mas mataas na limit!"
                : $"⛔ Guest AI calls exhausted for today ({used} / {limit}). Come back tomorrow after 12:00 AM Manila time (in {waitText}), or sign up free for a higher daily limit!")
            : (isPh
                ? $"⛔ Naubos na ang AI calls mo ngayong araw ({used} / {limit}). Come back tomorrow — mag-re-refresh ito sa 12:00 AM Manila time ({waitText} mula ngayon). Habang naghihintay, puwede ka pa ring mag-review sa Library at Reviewers mo!"
                : $"⛔ AI calls exhausted for today ({used} / {limit}). Come back tomorrow — your limit refreshes at 12:00 AM Manila time (in {waitText}). Meanwhile, you can still study your saved quizzes & reviewers!");

        var shortcuts = new List<ChatShortcut>
        {
            new(Strings.Get("layout.library", lang), "/library", "subject")
        };
        if (isGuest)
            shortcuts.Add(new(Strings.Get("layout.signup", lang), "/auth?mode=signup", "quiz"));

        _session.Messages.Add(new StudyChatMessage
        {
            Role = "assistant",
            Text = text,
            Shortcuts = shortcuts
        });
        _session.Notify();
    }

    private void AppendNeedLoginReply(string lang, bool isReviewer)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        var text = isReviewer
            ? (isPh
                ? "Gumawa ng libreng account o mag-sign in para mai-save ko direkta ang reviewer sa Reviewers page mo!"
                : "Create a free account or sign in so I can save your study reviewer directly!")
            : Strings.Get("chat.guest.needlogin", lang);

        _session.Messages.Add(new StudyChatMessage
        {
            Role = "assistant",
            Text = text,
            Shortcuts = new List<ChatShortcut>
            {
                new(Strings.Get("layout.login", lang), "/auth?mode=signin", "subject"),
                new(Strings.Get("layout.signup", lang), "/auth?mode=signup", "quiz")
            }
        });
        _session.Notify();
    }

    private static List<ChatShortcut> BuildReviewerShortcuts(int reviewerId, string lang)
    {
        var isPh = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase);
        return new List<ChatShortcut>
        {
            new(isPh ? "Buksan ang Reviewer" : "Open Reviewer", $"/reviewers?open={reviewerId}", "quiz"),
            new("Download PDF", $"/reviewers/export/{reviewerId}?format=pdf", "subject", IsDownload: true),
            new(Strings.Get("layout.library", lang), "/library", "subject")
        };
    }

    private static SavedReviewerSummary? FindExistingReviewerForUpdate(
        string userMessage,
        string intent,
        ChatJson parsed,
        List<SavedReviewerSummary> reviewers)
    {
        if (reviewers.Count == 0) return null;

        if (intent == "update_reviewer")
        {
            if (parsed.TargetReviewerId is int tid && tid > 0)
            {
                var byId = reviewers.FirstOrDefault(r => r.Id == tid);
                if (byId is not null) return byId;
            }
        }

        var lowerMsg = userMessage.ToLowerInvariant();
        var hasUpdateCue = intent == "update_reviewer" ||
                           UpdateCueWords.Any(c => lowerMsg.Contains(c, StringComparison.Ordinal));
        if (!hasUpdateCue) return null;

        var candidateTitle = (parsed.ReviewerRequest?.Title ?? "").Trim();
        if (!string.IsNullOrEmpty(candidateTitle))
        {
            var exact = reviewers.FirstOrDefault(r => r.Title.Equals(candidateTitle, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
        }

        return reviewers
            .OrderByDescending(r => r.Title.Length)
            .FirstOrDefault(r => r.Title.Length >= 3 &&
                                 userMessage.Contains(r.Title, StringComparison.OrdinalIgnoreCase));
    }

    private static List<ChatShortcut> BuildVerifiedShortcuts(
        ChatJson parsed,
        List<LibraryItem> library,
        List<SavedReviewerSummary> reviewers,
        List<string> subjects,
        string lang)
    {
        var list = new List<ChatShortcut>();
        var seenHref = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenLabel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var intent = (parsed.Intent ?? "").ToLowerInvariant();

        bool TryAdd(string label, string rawTitle, string href, string kind)
        {
            var normLbl = (rawTitle ?? "").Trim();
            if (normLbl.Length == 0 || !seenHref.Add(href) || !seenLabel.Add(normLbl)) return false;
            list.Add(new(label, href, kind));
            return true;
        }

        if (parsed.MatchedReviewerIds is not null)
        {
            foreach (var rid in parsed.MatchedReviewerIds)
            {
                var rev = reviewers.FirstOrDefault(r => r.Id == rid);
                if (rev is null) continue;

                TryAdd($"📖 {rev.Title}", rev.Title, $"/reviewers?open={rev.Id}", "quiz");
            }
        }

        if (parsed.MatchedSubjects is not null)
        {
            foreach (var rawSub in parsed.MatchedSubjects)
            {
                var match = subjects.FirstOrDefault(s =>
                    s.Equals(rawSub, StringComparison.OrdinalIgnoreCase) ||
                    s.Contains(rawSub, StringComparison.OrdinalIgnoreCase));
                if (match is null) continue;

                if (intent == "search_reviewers")
                {
                    foreach (var r in reviewers.Where(r => r.SubjectName.Equals(match, StringComparison.OrdinalIgnoreCase)).Take(2))
                    {
                        TryAdd($"📖 {r.Title}", r.Title, $"/reviewers?open={r.Id}", "quiz");
                    }
                }
                else
                {
                    TryAdd(match, match, $"/library?subject={Uri.EscapeDataString(match)}", "subject");
                }
            }
        }

        if (parsed.MatchedQuizIds is not null)
        {
            foreach (var qid in parsed.MatchedQuizIds)
            {
                var item = library.FirstOrDefault(i => i.Id == qid);
                if (item is null) continue;

                TryAdd($"▶ {item.Title}", item.Title, $"/play/{item.Id}", "quiz");
            }
        }

        if (list.Count == 0 && intent == "search_reviewers")
        {
            foreach (var r in reviewers.Take(3))
            {
                var href = $"/reviewers?open={r.Id}";
                if (seenHref.Add(href))
                    list.Add(new($"📖 {r.Title}", href, "quiz"));
            }
            if (reviewers.Count == 0)
                list.Add(new(Strings.Get("rev.new", lang), "/home?focus=1", "quiz"));
            else
                list.Add(new($"📚 {Strings.Get("layout.reviewers", lang)}", "/reviewers", "subject"));
        }
        else if (list.Count == 0 && intent == "search_library" && subjects.Count > 0)
        {
            foreach (var s in subjects.Take(3))
            {
                var href = $"/library?subject={Uri.EscapeDataString(s)}";
                if (seenHref.Add(href))
                    list.Add(new($"📁 {s}", href, "subject"));
            }
            list.Add(new($"📚 {Strings.Get("layout.library", lang)}", "/library", "subject"));
        }

        return list.Take(5).ToList();
    }

    private static bool LooksLikeOwlEnvelope(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        var hasIntent = s.Contains("\"intent\"", StringComparison.OrdinalIgnoreCase);
        var hasOther =
            s.Contains("\"needsWebSearch\"", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("\"quizRequest\"", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("\"reviewerRequest\"", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("\"matchedSubjects\"", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("\"matchedQuizIds\"", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("\"matchedReviewerIds\"", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("\"suggestedActions\"", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("\"reply\"", StringComparison.OrdinalIgnoreCase);
        return hasIntent && hasOther;
    }

    private static string? TryExtractReplyString(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim();
        if (t.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(t);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("reply", out var rp) &&
                    rp.ValueKind == JsonValueKind.String)
                    return rp.GetString();
            }
            catch { }
        }
        var first = t.IndexOf('{');
        var last = t.LastIndexOf('}');
        if (first >= 0 && last > first)
        {
            var slice = t[first..(last + 1)];
            if (LooksLikeOwlEnvelope(slice))
            {
                try
                {
                    using var doc = JsonDocument.Parse(slice);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("reply", out var rp) &&
                        rp.ValueKind == JsonValueKind.String)
                        return rp.GetString();
                }
                catch { }
            }
        }
        var m = Regex.Match(t, @"""reply""\s*:\s*""((?:\\.|[^""\\])*)(?:""|$)", RegexOptions.Singleline);
        if (m.Success)
        {
            var body = m.Groups[1].Value;
            try { return JsonSerializer.Deserialize<string>("\"" + body + "\""); }
            catch
            {
                return body
                    .Replace("\\r\\n", "\n")
                    .Replace("\\n", "\n")
                    .Replace("\\t", "\t")
                    .Replace("\\\"", "\"")
                    .Replace("\\\\", "\\");
            }
        }
        return null;
    }

    private static ChatJson? TryParseChatJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim();
        try
        {
            var direct = JsonSerializer.Deserialize<ChatJson>(t, JsonOpts);
            if (direct is not null && (direct.Reply is not null || direct.Intent is not null))
                return direct;
        }
        catch { }
        var fence = Regex.Match(t, @"```(?:json)?\s*\r?\n([\s\S]*?)```", RegexOptions.IgnoreCase);
        if (fence.Success)
        {
            try
            {
                var fromFence = JsonSerializer.Deserialize<ChatJson>(fence.Groups[1].Value.Trim(), JsonOpts);
                if (fromFence is not null && (fromFence.Reply is not null || fromFence.Intent is not null))
                    return fromFence;
            }
            catch { }
        }
        var first = t.IndexOf('{');
        var last = t.LastIndexOf('}');
        if (first >= 0 && last > first)
        {
            var slice = t[first..(last + 1)];
            try
            {
                var fromSlice = JsonSerializer.Deserialize<ChatJson>(slice, JsonOpts);
                if (fromSlice is not null && (fromSlice.Reply is not null || fromSlice.Intent is not null))
                    return fromSlice;
            }
            catch { }
        }
        return null;
    }

    public static string SanitizeAssistantReply(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var t = Regex.Replace(raw.Replace("\r\n", "\n"), @"<think>[\s\S]*?</think>", "", RegexOptions.IgnoreCase).Trim();
        for (var pass = 0; pass < 3; pass++)
        {
            var changed = false;
            var trimmed = t.Trim();
            if ((trimmed.StartsWith('{') || trimmed.StartsWith("```")) && LooksLikeOwlEnvelope(trimmed))
            {
                var inner = trimmed;
                if (inner.StartsWith("```"))
                {
                    var fm = Regex.Match(inner, @"^```(?:json)?\s*\n([\s\S]*?)(?:```|$)", RegexOptions.IgnoreCase);
                    if (fm.Success) inner = fm.Groups[1].Value.Trim();
                }
                var extracted = TryExtractReplyString(inner);
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    t = extracted.Trim();
                    changed = true;
                    continue;
                }
                return "";
            }
            var strippedFence = Regex.Replace(t, @"```[a-zA-Z0-9_+-]*\s*\n([\s\S]*?)(?:```|$)", m =>
                LooksLikeOwlEnvelope(m.Groups[1].Value) ? "" : m.Value);
            if (strippedFence != t)
            {
                t = strippedFence.Trim();
                changed = true;
            }
            var searchFrom = 0;
            while (searchFrom < t.Length)
            {
                var bIdx = t.IndexOf('{', searchFrom);
                if (bIdx < 0) break;
                var tail = t[bIdx..];
                var headProbe = tail.Length > 120 ? tail[..120] : tail;
                var isEnvelopeStart = Regex.IsMatch(
                    headProbe,
                    @"^\{\s*""(?:reply|intent|needsWebSearch|searchQuery|quizRequest|reviewerRequest|suggestedActions)""\s*:",
                    RegexOptions.IgnoreCase) && LooksLikeOwlEnvelope(tail);
                if (isEnvelopeStart)
                {
                    var before = t[..bIdx].TrimEnd();
                    if (before.Length > 0)
                        t = before;
                    else
                    {
                        var ext = TryExtractReplyString(tail);
                        t = !string.IsNullOrWhiteSpace(ext) ? ext.Trim() : "";
                    }
                    changed = true;
                    break;
                }
                searchFrom = bIdx + 1;
            }
            if (!changed) break;
        }
        return Regex.Replace(t, @"\n{3,}", "\n\n").Trim();
    }

    private sealed class PersistedChatPayload
    {
        public string? SubjectContext { get; set; }
        public string? LinkedJobId { get; set; }
        public string? PendingQuizTopic { get; set; }
        public string? PendingQuizSubject { get; set; }
        public int PendingQuizCount { get; set; } = 10;
        public string? PendingReviewerTopic { get; set; }
        public string? PendingReviewerSubject { get; set; }
        public string? PendingReviewerTitle { get; set; }
        public List<StudyChatMessage>? Messages { get; set; }
    }

    private sealed class ChatJson
    {
        public string? Reply { get; set; }
        public string? Intent { get; set; }
        public bool NeedsWebSearch { get; set; }
        public string? SearchQuery { get; set; }
        public int? TargetReviewerId { get; set; }
        public List<string>? MatchedSubjects { get; set; }
        public List<int>? MatchedQuizIds { get; set; }
        public List<int>? MatchedReviewerIds { get; set; }
        public List<ActionChipJson>? SuggestedActions { get; set; }
        public QuizReqJson? QuizRequest { get; set; }
        public ReviewerReqJson? ReviewerRequest { get; set; }
    }

    private sealed class ActionChipJson
    {
        public string? Label { get; set; }
        public string? Prompt { get; set; }
    }

    private sealed class QuizReqJson
    {
        public string? Topic { get; set; }
        public string? Subject { get; set; }
        public string? QuestionType { get; set; }
        public int QuestionCount { get; set; } = 10;
    }

    private sealed class ReviewerReqJson
    {
        public string? Topic { get; set; }
        public string? Subject { get; set; }
        public string? Title { get; set; }
        public string? DetailLevel { get; set; }
    }
}