using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TaraQuiz.Services;

public sealed record ChatShortcut(string Label, string Href, string Kind, bool IsDownload = false); // "subject" | "quiz"

public sealed class StudyChatMessage
{
    public string Role { get; set; } = "assistant"; // "user" | "assistant"
    public string Text { get; set; } = "";
    public List<ChatShortcut> Shortcuts { get; set; } = new();
    public bool AskQuizFormat { get; set; }
    public bool AskReviewerDepth { get; set; }
}

public sealed class StudyChatSession
{
    public List<StudyChatMessage> Messages { get; } = new();
    public int GuestMessagesUsed { get; set; }

    public string? PendingQuizTopic { get; set; }
    public string? PendingQuizSubject { get; set; }
    public int PendingQuizCount { get; set; } = 10;

    public string? PendingReviewerTopic { get; set; }
    public string? PendingReviewerSubject { get; set; }
    public string? PendingReviewerTitle { get; set; }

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

    public void Notify() => OnChanged?.Invoke();

    public void Clear()
    {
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

    private readonly AiProviderRouter _router;
    private readonly AiQuizGeneratorService _generator;
    private readonly QuizService _quizzes;
    private readonly ReviewerExportService _reviewers;
    private readonly IOptionsMonitor<AiSettings> _options;
    private readonly StudyChatSession _session;

    public StudyChatService(
        AiProviderRouter router,
        AiQuizGeneratorService generator,
        QuizService quizzes,
        ReviewerExportService reviewers,
        IOptionsMonitor<AiSettings> options,
        StudyChatSession session)
    {
        _router = router;
        _generator = generator;
        _quizzes = quizzes;
        _reviewers = reviewers;
        _options = options;
        _session = session;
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

        _session.Messages.Add(new StudyChatMessage { Role = "user", Text = text });
        _session.Notify();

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
            return;
        }

        // Pre-flight Online Manila Daily Quota Check (Zero AI calls when exhausted)
        var (used, limit, isGuest, untilReset) = await GetDailyUsageStatusAsync(userId, isAuthenticated);
        if (used >= limit)
        {
            AppendExhaustedReply(lang, used, limit, isGuest, untilReset);
            return;
        }

        if (string.IsNullOrEmpty(userId))
            _session.GuestMessagesUsed++;

        var library = !string.IsNullOrEmpty(userId)
            ? await _quizzes.GetLibraryAsync(userId)
            : new List<LibraryItem>();

        var reviewers = !string.IsNullOrEmpty(userId)
            ? await _reviewers.GetAllAsync(userId)
            : new List<SavedReviewerSummary>();

        var subjects = library.Select(i => i.SubjectName ?? "")
            .Concat(reviewers.Select(r => r.SubjectName ?? ""))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var librarySummary = library.Count == 0
            ? "No quizzes yet."
            : string.Join("\n", library.Take(30).Select(i =>
                $"- QuizId:{i.Id} | Title:\"{i.Title}\" | Subject:\"{i.SubjectName}\" | Topic:\"{i.TopicName}\" ({i.QuestionCount}q)"));

        var reviewerSummary = reviewers.Count == 0
            ? "No saved reviewers yet."
            : string.Join("\n", reviewers.Take(30).Select(r =>
                $"- ReviewerId:{r.Id} | Title:\"{r.Title}\" | Subject:\"{r.SubjectName}\" ({r.SectionCount} sections, {r.DetailLevel})"));

        var history = _session.Messages
            .Take(Math.Max(0, _session.Messages.Count - 1))
            .TakeLast(8)
            .Select(m => new ChatTurn(m.Role, m.Text))
            .ToList();

        var pendingQuizNote = string.IsNullOrWhiteSpace(_session.PendingQuizTopic)
            ? ""
            : $"\nPENDING QUIZ REQUEST: topic=\"{_session.PendingQuizTopic}\", subject=\"{_session.PendingQuizSubject}\", count={_session.PendingQuizCount}. If user answers Multiple Choice / Identification / Both, set intent=\"create_quiz\" with their chosen questionType!";

        var pendingRevNote = string.IsNullOrWhiteSpace(_session.PendingReviewerTopic)
            ? ""
            : $"\nPENDING REVIEWER REQUEST: topic=\"{_session.PendingReviewerTopic}\", subject=\"{_session.PendingReviewerSubject}\", title=\"{_session.PendingReviewerTitle}\". If user answers Concise or Detailed, set intent=\"create_reviewer\" with detailLevel=\"concise\" or \"detailed\" and keep the topic/subject/title!";

        var sys = $$"""
            You are TaraOwl, the friendly AI study buddy inside TaraQuiz.
            STRICT RULES (Layer 2 Guardrails):
            1. ONLY help with studying, explaining school concepts, student motivation, finding saved quizzes/reviewers, creating study quizzes, and creating/expanding study reviewers.
            2. Politely refuse ANY off-topic request and steer back to studying.
            3. Match the user's language (English or Tagalog/Taglish; fallback UI lang: {{lang}}). Keep replies warm, clear, and concise (2-4 short sentences).
            4. QUIZ vs REVIEWER DISTINCTION (CRITICAL):
               - NEVER convert a reviewer / study guide / handout / summary request into a quiz!
               - ADDING CONTENT / UPDATING AN EXISTING REVIEWER:
                 * If user asks to add contents, expand, append, or update an EXISTING saved reviewer from USER SAVED REVIEWERS below (e.g. "add contents on my reviewer named...", "dagdagan ang reviewer ko sa..."), set intent="update_reviewer", set "targetReviewerId" to its exact ReviewerId, and put what they want added in "reviewerRequest.topic" and its title in "reviewerRequest.title". NEVER create a duplicate reviewer when they ask to add to an existing one!
               - CREATING A NEW REVIEWER:
                 * If no topic is given yet (e.g. "I want to create a reviewer"), set intent="chat" and ask what topic/subject they want reviewed.
                 * If they give a NEW topic WITHOUT specifying Concise or Detailed, set intent="ask_reviewer_depth" and fill "reviewerRequest" (detailLevel="unspecified").
                 * If they ALREADY specified Concise or Detailed (or answered your depth prompt), set intent="create_reviewer" with detailLevel="concise" or "detailed".
               - CREATING A QUIZ:
                 * If they did NOT specify Multiple Choice, Identification, or Both, set intent="ask_quiz_type" and fill "quizRequest".
                 * If they ALREADY specified the type, set intent="create_quiz" and fill "quizRequest".
            5. SEARCHING SAVED ITEMS:
               - Use intent="search_library" for saved quizzes/subjects, or intent="search_reviewers" for saved reviewers.
            {{pendingQuizNote}}{{pendingRevNote}}

            USER SUBJECTS: {{string.Join(", ", subjects)}}
            USER QUIZZES:
            {{librarySummary}}
            USER SAVED REVIEWERS:
            {{reviewerSummary}}

            Return STRICT JSON only:
            {
              "reply": "string",
              "intent": "chat" | "search_library" | "search_reviewers" | "ask_quiz_type" | "create_quiz" | "ask_reviewer_depth" | "create_reviewer" | "update_reviewer",
              "targetReviewerId": 0,
              "matchedSubjects": ["string"],
              "matchedQuizIds": [1],
              "matchedReviewerIds": [1],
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

        var res = await _router.CompleteChatJsonAsync(userId, sys, history, text, "[chat] ", ct);
        if (!res.Ok)
        {
            _session.Messages.Add(new StudyChatMessage
            {
                Role = "assistant",
                Text = Strings.Get("chat.err.ai", lang)
            });
            _session.Notify();
            return;
        }

        ChatJson? parsed = null;
        try { parsed = JsonSerializer.Deserialize<ChatJson>(res.Json, JsonOpts); } catch { }

        if (parsed is null)
        {
            var safeText = ContentSafetyFilter.CheckOutput(res.Json, lang);
            _session.Messages.Add(new StudyChatMessage { Role = "assistant", Text = safeText });
            _session.Notify();
            return;
        }

        var replyText = ContentSafetyFilter.CheckOutput(parsed.Reply, lang);
        var intent = (parsed.Intent ?? "chat").ToLowerInvariant();

        // Guard: if user asked to add/update an existing reviewer, ALWAYS merge into the existing one (no duplicate!)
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

            await UpdateReviewerIntoChatAsync(userId, isAuthenticated, lang, matchedForUpdate.Id, addPrompt, depthOverride, ct);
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
                AskReviewerDepth = true
            });
            _session.Notify();
            return;
        }

        // Create Reviewer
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
                : _session.PendingReviewerTitle;
            var rDepth = string.Equals(parsed.ReviewerRequest.DetailLevel, "detailed", StringComparison.OrdinalIgnoreCase)
                ? "detailed"
                : "concise";

            await CreateReviewerIntoChatAsync(userId, isAuthenticated, lang, rTopic, rSubj, rTitle, rDepth, ct);
            return;
        }

        // Ask Quiz Format
        if (intent == "ask_quiz_type" && parsed.QuizRequest is not null)
        {
            _session.PendingReviewerTopic = null;
            _session.PendingReviewerSubject = null;
            _session.PendingReviewerTitle = null;

            _session.PendingQuizTopic = parsed.QuizRequest.Topic;
            _session.PendingQuizSubject = parsed.QuizRequest.Subject;
            _session.PendingQuizCount = Math.Clamp(parsed.QuizRequest.QuestionCount, 8, 15);

            _session.Messages.Add(new StudyChatMessage
            {
                Role = "assistant",
                Text = replyText,
                AskQuizFormat = true
            });
            _session.Notify();
            return;
        }

        // Create Quiz
        if (intent == "create_quiz" && parsed.QuizRequest is not null)
        {
            var qTopic = !string.IsNullOrWhiteSpace(parsed.QuizRequest.Topic)
                ? parsed.QuizRequest.Topic
                : (_session.PendingQuizTopic ?? text);
            var qSubj = !string.IsNullOrWhiteSpace(parsed.QuizRequest.Subject)
                ? parsed.QuizRequest.Subject
                : _session.PendingQuizSubject;
            var qCount = parsed.QuizRequest.QuestionCount > 0
                ? Math.Clamp(parsed.QuizRequest.QuestionCount, 8, 15)
                : _session.PendingQuizCount;
            var qMode = parsed.QuizRequest.QuestionType ?? "both";

            await CreateQuizIntoChatAsync(userId, isAuthenticated, lang, qTopic, qSubj, qMode, qCount, ct);
            return;
        }

        var shortcuts = BuildVerifiedShortcuts(parsed, library, reviewers, subjects, lang);
        _session.Messages.Add(new StudyChatMessage
        {
            Role = "assistant",
            Text = replyText,
            Shortcuts = shortcuts
        });
        _session.Notify();
    }

    public async Task SelectQuizFormatAsync(
        string? userId,
        bool isAuthenticated,
        string lang,
        string questionMode,
        CancellationToken ct = default)
    {
        var label = questionMode switch
        {
            "multiple_choice" => Strings.Get("ai.qmode.mc", lang),
            "identification" => Strings.Get("ai.qmode.id", lang),
            _ => Strings.Get("ai.qmode.both", lang)
        };

        _session.Messages.Add(new StudyChatMessage { Role = "user", Text = label });
        _session.Notify();

        var topic = _session.PendingQuizTopic ?? "General Study";
        var subj = _session.PendingQuizSubject;
        var count = _session.PendingQuizCount > 0 ? _session.PendingQuizCount : 10;

        await CreateQuizIntoChatAsync(userId, isAuthenticated, lang, topic, subj, questionMode, count, ct);
    }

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
        var subj = _session.PendingReviewerSubject;
        var title = _session.PendingReviewerTitle;

        await CreateReviewerIntoChatAsync(
            userId, isAuthenticated, lang, topic, subj, title, isDetailed ? "detailed" : "concise", ct);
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

    private async Task CreateQuizIntoChatAsync(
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

        if (string.IsNullOrEmpty(userId))
        {
            AppendNeedLoginReply(lang, isReviewer: false);
            return;
        }

        var (used, limit, isGuest, untilReset) = await GetDailyUsageStatusAsync(userId, isAuthenticated);
        if (used >= limit)
        {
            AppendExhaustedReply(lang, used, limit, isGuest, untilReset);
            return;
        }

        var (qCount, qLimit) = await _quizzes.GetQuizQuotaAsync(userId);
        if (qLimit is int gl && qCount >= gl)
        {
            _session.Messages.Add(new StudyChatMessage
            {
                Role = "assistant",
                Text = string.Format(Strings.Get("chat.guest.quizlimit", lang), gl),
                Shortcuts = new List<ChatShortcut>
                {
                    new(Strings.Get("layout.signup", lang), "/auth?mode=signup", "quiz"),
                    new(Strings.Get("layout.login", lang), "/auth?mode=signin", "subject")
                }
            });
            _session.Notify();
            return;
        }

        var result = await _generator.GenerateTopicQuizFromChatAsync(
            userId, topic, subject, questionMode, count, lang, ct);

        if (!result.Ok)
        {
            var errMsg = result.Error == "GUEST_QUIZ_LIMIT"
                ? string.Format(Strings.Get("chat.guest.quizlimit", lang), QuizService.GuestMaxQuizzes)
                : (result.Error ?? Strings.Get("chat.err.ai", lang));
            var errShortcuts = result.Error == "GUEST_QUIZ_LIMIT"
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

        var msg = string.Format(
            Strings.Get("chat.quiz.created", lang),
            result.Title ?? topic,
            result.QuestionCount,
            result.SubjectName ?? "Library");

        var shortcuts = new List<ChatShortcut>
        {
            new($"▶ {Strings.Get("chat.quiz.playnow", lang)}", $"/play/{result.QuizId}", "quiz"),
            new($"📁 {result.SubjectName}", $"/library?subject={Uri.EscapeDataString(result.SubjectName ?? "")}", "subject")
        };

        _session.Messages.Add(new StudyChatMessage
        {
            Role = "assistant",
            Text = msg,
            Shortcuts = shortcuts
        });
        _session.Notify();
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
            new($"📚 {Strings.Get("layout.library", lang)}", "/library", "subject"),
            new($"📖 {Strings.Get("layout.reviewers", lang)}", "/reviewers", "quiz")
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
            new(isPh ? "📖 Buksan ang Reviewer" : "📖 Open Reviewer", $"/reviewers?open={reviewerId}", "quiz"),
            new("📄 Download PDF", $"/reviewers/export/{reviewerId}?format=pdf", "subject", IsDownload: true),
            new($"📚 {Strings.Get("layout.reviewers", lang)}", "/reviewers", "subject")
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

        // Match saved reviewer title directly mentioned inside user's message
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
        var intent = (parsed.Intent ?? "").ToLowerInvariant();

        if (parsed.MatchedReviewerIds is not null)
        {
            foreach (var rid in parsed.MatchedReviewerIds)
            {
                var rev = reviewers.FirstOrDefault(r => r.Id == rid);
                if (rev is null) continue;

                var href = $"/reviewers?open={rev.Id}";
                if (seenHref.Add(href))
                    list.Add(new($"📖 {rev.Title}", href, "quiz"));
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
                        var rHref = $"/reviewers?open={r.Id}";
                        if (seenHref.Add(rHref))
                            list.Add(new($"📖 {r.Title}", rHref, "quiz"));
                    }
                }
                else
                {
                    var href = $"/library?subject={Uri.EscapeDataString(match)}";
                    if (seenHref.Add(href))
                        list.Add(new($"📁 {match}", href, "subject"));
                }
            }
        }

        if (parsed.MatchedQuizIds is not null)
        {
            foreach (var qid in parsed.MatchedQuizIds)
            {
                var item = library.FirstOrDefault(i => i.Id == qid);
                if (item is null) continue;

                var href = $"/play/{item.Id}";
                if (seenHref.Add(href))
                    list.Add(new($"▶ {item.Title}", href, "quiz"));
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
                list.Add(new(Strings.Get("rev.new", lang), "/create-reviewer", "quiz"));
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

    private sealed class ChatJson
    {
        public string? Reply { get; set; }
        public string? Intent { get; set; }
        public int? TargetReviewerId { get; set; }
        public List<string>? MatchedSubjects { get; set; }
        public List<int>? MatchedQuizIds { get; set; }
        public List<int>? MatchedReviewerIds { get; set; }
        public QuizReqJson? QuizRequest { get; set; }
        public ReviewerReqJson? ReviewerRequest { get; set; }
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