using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TaraQuiz.Services;

public sealed class TutorCheckQuestion
{
    public string Text { get; set; } = "";
    public List<string> Choices { get; set; } = new();
    public int CorrectIndex { get; set; }
    public string Hint { get; set; } = "";
    public string Explanation { get; set; } = "";
}

public sealed class TutorStepContent
{
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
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
}

public sealed class TaraTutorSession
{
    public string Id { get; init; } = "";
    public string UserId { get; init; } = "";
    public string SubjectTitle { get; set; } = "Study Lesson";
    public string Lang { get; init; } = "en";
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public bool IsInitializing { get; set; } = true;
    public string StatusText { get; set; } = "Scanning your handout...";
    public string? InitError { get; set; }
    public List<TutorStep> Steps { get; } = new();
    public bool IsReady => !IsInitializing && InitError is null && Steps.Count > 0;
}

public sealed class TaraTutorService
{
    private readonly AiProviderRouter _router;
    private readonly ConcurrentDictionary<string, TaraTutorSession> _sessions = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true
    };

    public TaraTutorService(AiProviderRouter router)
    {
        _router = router;
    }

    public TaraTutorSession? GetSession(string sessionId, string? userId)
    {
        CleanupExpired();
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        if (!_sessions.TryGetValue(sessionId, out var s)) return null;
        if (!string.IsNullOrWhiteSpace(s.UserId) && !string.Equals(s.UserId, userId, StringComparison.Ordinal))
            return null;
        return s;
    }
    public List<TaraTutorSession> GetRecentSessions(string? userId, int take = 6)
    {
        CleanupExpired();
        if (string.IsNullOrWhiteSpace(userId)) return new();
        return _sessions.Values
            .Where(s => string.Equals(s.UserId, userId, StringComparison.Ordinal))
            .OrderByDescending(s => s.CreatedUtc)
            .Take(take)
            .ToList();
    }
    public string StartSession(
        string userId,
        string subjectTitle,
        string rawText,
        string lang,
        HandoutOutlineResult? precomputedOutline = null)
    {
        CleanupExpired();
        var id = Guid.NewGuid().ToString("N")[..12];
        var cleanTitle = string.IsNullOrWhiteSpace(subjectTitle) ? "Guided Study Lesson" : subjectTitle.Trim();
        var session = new TaraTutorSession
        {
            Id = id,
            UserId = userId,
            SubjectTitle = cleanTitle,
            Lang = string.Equals(lang, "ph", StringComparison.OrdinalIgnoreCase) ? "ph" : "en",
            IsInitializing = true,
            StatusText = lang == "ph" ? "Inihahanda ang lesson..." : "Preparing your lesson..."
        };
        _sessions[id] = session;
        _ = Task.Run(() => InitializeOutlineAsync(session, rawText ?? "", precomputedOutline));
        return id;
    }

    private async Task InitializeOutlineAsync(TaraTutorSession session, string rawText, HandoutOutlineResult? precomputedOutline)
    {
        try
        {
            var safety = ContentSafetyFilter.CheckInput(rawText, isDocument: true);
            if (safety != SafetyOutcome.Safe)
            {
                session.InitError = session.Lang == "ph"
                    ? "May hindi angkop na salita o instruction sa notes."
                    : "Please remove inappropriate words or unsafe instructions.";
                session.IsInitializing = false;
                return;
            }

            var text = rawText.Replace("\r\n", "\n").Trim();
            if (text.Length > 28000) text = text[..28000];

            var chunks = SplitIntoTopicSlices(text, 8);
            if (precomputedOutline is { Ok: true, Topics.Count: > 0 })
            {
                if (!string.IsNullOrWhiteSpace(precomputedOutline.SubjectName))
                    session.SubjectTitle = precomputedOutline.SubjectName;
                var preAnchors = precomputedOutline.Topics.Select(t => t.StartAnchor).ToList();
                var preSlices = SliceByAnchors(text, preAnchors, chunks);
                for (var i = 0; i < precomputedOutline.Topics.Count; i++)
                {
                    session.Steps.Add(new TutorStep
                    {
                        Index = i,
                        Title = precomputedOutline.Topics[i].Title,
                        SourceSlice = i < preSlices.Count ? preSlices[i] : chunks[Math.Min(i, chunks.Count - 1)]
                    });
                }
                session.IsInitializing = false;
                session.StatusText = "Ready";
                if (session.Steps.Count > 1)
                    await Task.WhenAll(EnsureStepLoadedAsync(session, 0), EnsureStepLoadedAsync(session, 1));
                else if (session.Steps.Count == 1)
                    await EnsureStepLoadedAsync(session, 0);
                return;
            }
            var isPh = session.Lang == "ph";
            var langName = isPh ? "Filipino/Taglish (keep code/terms exact)" : "English";

            var sys = $$"""
                You are TaraTutor, an expert academic tutor.
                Analyze the handout text and break it into 4 to 8 chronological, focused lesson topics covering the whole handout.
                Language for titles: {{langName}}.
                Respond ONLY with strict JSON:
                {
                  "subjectTitle": "short clean topic-based title (no course codes like IT2003)",
                  "topics": [
                    { "title": "concise topic title", "startPhrase": "3-6 word exact phrase where this topic starts in the handout" }
                  ]
                }
                """;

            var res = await _router.CompleteChatJsonAsync(session.UserId, sys, Array.Empty<ChatTurn>(), text, "[tutor-outline] ");
            List<string> titles = new();
            List<string> anchors = new();

            if (res.Ok)
            {
                try
                {
                    using var doc = JsonDocument.Parse(ExtractJsonObject(res.Json));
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
                            if (!string.IsNullOrWhiteSpace(t))
                            {
                                titles.Add(t);
                                anchors.Add(a ?? "");
                            }
                        }
                    }
                }
                catch { }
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

            // Preload Step 1 immediately so the student starts with zero extra wait!
            if (session.Steps.Count > 0)
                await EnsureStepLoadedAsync(session, 0);

            if (session.Steps.Count > 1)
                await Task.WhenAll(EnsureStepLoadedAsync(session, 0), EnsureStepLoadedAsync(session, 1));
            else if (session.Steps.Count == 1)
                await EnsureStepLoadedAsync(session, 0);
        }
        catch (Exception ex)
        {
            session.InitError = ex.Message;
            session.IsInitializing = false;
        }
    }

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
            var langRule = isPh
                ? "Write clear, friendly Taglish explanations (keep code, commands, syntax, and technical terms exact)."
                : "Write crisp, friendly, student-clear English explanations.";

            var sys = $$"""
                You are TaraTutor teaching ONE focused lesson step from a student's handout.
                {{langRule}}
                Produce:
                1) A concise, super clear mini-lesson (max 180 words) explaining WHY and HOW the concept works using ONLY the excerpt.
                2) A clean code/syntax or worked example if applicable (otherwise null).
                3) 3-5 tight bullet keyPoints covering exact terms/commands/operators/rules from the excerpt.
                4) One punchy takeaway line.
                5) Exactly 3 active-recall check questions testing distinct concepts in this chunk ONLY: complete grammatical questions ending with "?", NEVER leak the answer inside the question text, and EXACTLY 4 unique short 1–3 word choices each (correctIndex 0-3, helpful hint, 1 accurate explanation sentence).
                Respond ONLY with strict JSON:
                {
                  "title": "{{step.Title}}",
                  "summary": "string",
                  "codeExample": "string or null",
                  "keyPoints": ["..."],
                  "takeaway": "string",
                  "quiz": [
                    {
                      "text": "question text",
                      "choices": ["A", "B", "C", "D"],
                      "correctIndex": 0,
                      "hint": "short clue without giving away the letter",
                      "explanation": "why the answer is right"
                    }
                  ]
                }
                """;

            var slice = step.SourceSlice.Length > 4500 ? step.SourceSlice[..4500] : step.SourceSlice;
            var userPrompt = $"Lesson Topic: {step.Title} (Step {stepIndex + 1} of {session.Steps.Count})\n\nSOURCE EXCERPT:\n{slice}";
            var res = await _router.CompleteChatJsonAsync(session.UserId, sys, Array.Empty<ChatTurn>(), userPrompt, "[tutor-step] ");

            if (!res.Ok)
            {
                step.Error = res.Error ?? (isPh ? "Hindi na-load ang lesson ngayon." : "Could not load this lesson step right now.");
                return;
            }

            var content = JsonSerializer.Deserialize<TutorStepContent>(ExtractJsonObject(res.Json), JsonOpts);
            if (content is null || string.IsNullOrWhiteSpace(content.Summary))
            {
                step.Error = isPh ? "Walang nabuong lesson content — subukan ulit." : "Lesson output was incomplete — please retry.";
                return;
            }

            content.Quiz = content.Quiz
                .Where(q => !string.IsNullOrWhiteSpace(q.Text) && q.Text.TrimEnd().EndsWith('?') && q.Choices is { Count: 4 })
                .Take(3)
                .ToList();

            foreach (var q in content.Quiz)
                q.CorrectIndex = Math.Clamp(q.CorrectIndex, 0, q.Choices.Count - 1);

            step.Content = content;
            step.QuizTotal = content.Quiz.Count;
            step.ContentReady = true;
        }
        catch (Exception ex)
        {
            step.Error = ex.Message;
        }
        finally
        {
            step.IsLoading = false;
        }
    }

    public async Task<string> AskFollowUpAsync(TaraTutorSession session, TutorStep step, string mode, string? customQuestion = null)
    {
        var isPh = session.Lang == "ph";
        var langRule = isPh ? "Respond in clear, warm Taglish." : "Respond in clear, concise English.";
        var stylePrompt = mode switch
        {
            "eli5" => "Explain this topic like I'm a total beginner using one simple everyday analogy (3-4 short lines).",
            "detail" => "Give deeper intuition, common mistakes students make, and one quick extra example (short structured text).",
            _ => "Answer the student's question accurately using ONLY the lesson context (3-5 concise lines)."
        };

        var sys = $"You are TaraTutor. {langRule} {stylePrompt} Respond ONLY with JSON: {{\"answer\":\"...\"}}";
        var qText = string.IsNullOrWhiteSpace(customQuestion) ? $"Help me understand: {step.Title}" : customQuestion.Trim();
        var ctx = step.SourceSlice.Length > 2800 ? step.SourceSlice[..2800] : step.SourceSlice;
        var userPrompt = $"Topic: {step.Title}\nStudent request: {qText}\n\nExcerpt:\n{ctx}";

        var res = await _router.CompleteChatJsonAsync(session.UserId, sys, Array.Empty<ChatTurn>(), userPrompt, "[tutor-qa] ");
        if (!res.Ok)
            return isPh ? "Pasensya bud, hindi makasagot si TaraTutor ngayon. Subukan ulit!" : "Sorry, TaraTutor couldn't respond right now. Please try again.";

        try
        {
            using var doc = JsonDocument.Parse(ExtractJsonObject(res.Json));
            if (doc.RootElement.TryGetProperty("answer", out var ans) && ans.ValueKind == JsonValueKind.String)
                return ans.GetString()?.Trim() ?? "";
        }
        catch { }

        return res.Json.Trim();
    }

    private static List<string> SplitIntoTopicSlices(string text, int maxSlices)
    {
        const int target = 2000;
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

    private void CleanupExpired()
    {
        var cutoff = DateTime.UtcNow.AddHours(-6);
        foreach (var kv in _sessions)
        {
            if (kv.Value.CreatedUtc < cutoff)
                _sessions.TryRemove(kv.Key, out _);
        }
    }
}