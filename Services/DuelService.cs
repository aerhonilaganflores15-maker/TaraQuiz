using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

public enum DuelStealStage
{
    None = 0,           // Race mode
    Open = 1,           // Steal mode: anyone can buzz
    Answering = 2,      // Steal mode: first buzzer is answering
    StealOpen = 3,      // Steal mode: missed — remaining players can buzz to steal
    StealAnswering = 4, // Steal mode: stealer is answering
    Resolved = 5        // Round ended (Suspense -> Revealing -> Countdown)
}

public enum DuelRoundStep
{
    Answering = 0, // Active timer / answering
    Suspense = 1,  // ~0.75s dramatic lock-in pause before showing correct answer
    Revealing = 2, // ~0.95s clean answer & avatar reveal before countdown pops in
    Countdown = 3  // 3..2..1 notification before advancing to next question
}

public sealed record DuelQuizOption(
    int Id,
    string Title,
    string? Subject,
    string? Topic,
    int QuestionCount);

public sealed record DuelSubjectOption(
    int SubjectId,
    string SubjectName,
    string SubjectColor,
    int QuizCount,
    int McQuestionCount,
    string Source = "mine",
    string? OwnerUserId = null,
    string? OwnerName = null);

public sealed record DuelEmoteSnapshot(
    long Id,
    string UserId,
    string DisplayName,
    string AvatarEmoji,
    string Emoji,
    string? Label,
    DateTime SentAtUtc);

public sealed record DuelMissedQuestionSnapshot(
    int QuestionId,
    string Text,
    string? YourAnswerText,
    string CorrectAnswerText,
    string? Explanation);

public sealed record DuelOpenLobbySummary(
    string RoomCode,
    string HostName,
    string QuizTitle,
    string Mode,
    int MaxPlayers,
    int PlayerCount);

public sealed record DuelHistoryItem(
    int RoomId,
    string RoomCode,
    string Mode,
    int MaxPlayers,
    int PlayerCount,
    int MyScore,
    int BestScore,
    int Rank,
    string Outcome); // "win" | "loss" | "tie"

public sealed record DuelActionResult(
    bool Ok,
    string? RoomCode = null,
    string? Error = null);

public sealed record DuelChoiceSnapshot(
    int Id,
    string Text);

public sealed record DuelQuestionSnapshot(
    int QuestionId,
    string Text,
    QuestionType Type,
    string? ClueText,
    List<DuelChoiceSnapshot> Choices,
    int? CorrectChoiceId,
    string? CorrectAnswerText,
    string? Explanation);

public sealed record DuelPlayerSnapshot(
    string UserId,
    string DisplayName,
    string AvatarEmoji,
    bool Ready,
    int Score,
    bool IsHost,
    bool HasAnsweredThisRound,
    bool? AnsweredCorrectThisRound,
    int? SelectedChoiceIdThisRound,
    string? AnswerTextThisRound,
    double? AnsweredBarPct,
    int PointsEarnedThisRound,
    int CorrectCount,
    bool HasMissedThisRound,
    bool InRematchLobby,
    int Streak = 0);

public sealed record DuelRoomSnapshot(
    string RoomCode,
    string Status,              // "lobby" | "playing" | "finished"
    string Mode,                // "race" | "steal"
    int MaxPlayers,             // 2 (1v1) or 4 (Free-For-All)
    int QuizSetId,
    string QuizTitle,
    string? QuizSubject,
    string HostUserId,
    bool AmIHost,
    bool JustBecameHost,
    string? PreviousHostName,
    string MyUserId,
    bool AmIReady,
    bool IHaveMissedCurrent,
    int CurrentIndex,
    int TotalQuestions,
    int SecondsLeft,
    int PhaseTotalSeconds,
    int ElapsedMs,
    int PhaseTotalMs,
    DuelStealStage StealStage,
    DuelRoundStep RoundStep,
    string? BuzzedUserId,
    bool RoundResolved,
    int RevealSecondsLeft,
    string? RoundBanner,
    bool IHaveAnsweredCurrent,
    bool? MyCurrentIsCorrect,
    int? MySelectedChoiceId,
    string? MyTypedAnswer,
    bool CanHostStart,
    string? StartBlockerHint,
    int RematchWaitingCount,
    List<string> RematchWaitingNames,
    DuelQuestionSnapshot? CurrentQuestion,
    List<DuelPlayerSnapshot> Players,
    int DbRoomId,
    int? SubjectId,
    string? SubjectName,
    int RequestedQuestionCount,
    int MyAnsweredCount,
    List<DuelMissedQuestionSnapshot> MyMissedQuestions,
    string SubjectSource = "mine",
    string? SubjectColor = null,
    List<DuelEmoteSnapshot>? RecentEmotes = null);

internal sealed class LiveDuelChoice
{
    public int Id { get; init; }
    public string Text { get; init; } = string.Empty;
    public bool IsCorrect { get; init; }
}

internal sealed class LiveDuelQuestion
{
    public int QuestionId { get; init; }
    public string Text { get; init; } = string.Empty;
    public string? Explanation { get; init; }
    public QuestionType Type { get; init; }
    public List<LiveDuelChoice> Choices { get; init; } = new();
    public int? CorrectChoiceId { get; init; }
    public string CorrectAnswerText { get; init; } = string.Empty;
    public string? ClueText { get; init; }
}

internal sealed class LiveDuelPlayer
{
    public string UserId { get; init; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string AvatarEmoji { get; set; } = "🦉";
    public bool Ready { get; set; }
    public int Score { get; set; }
    public int CorrectCount { get; set; }
    public int Streak { get; set; }
    public bool InRematchLobby { get; set; }
}

internal sealed class RoundSubmission
{
    public int? ChoiceId { get; init; }
    public string? Text { get; init; }
    public bool IsCorrect { get; init; }
    public int PointsEarned { get; init; }
    public double BarPct { get; init; }
}

internal sealed class LiveDuelRoom
{
    public object Sync { get; } = new();
    public int DbRoomId { get; set; }
    public bool RematchRoomCreated { get; set; }
    public string RoomCode { get; init; } = string.Empty;
    public string HostUserId { get; set; } = string.Empty;
    public string? PromotedHostUserId { get; set; }
    public string? PreviousHostName { get; set; }
    public DateTime PromotedHostNoticeUtc { get; set; }

    public int MaxPlayers { get; set; } = 2; // 2 = 1v1, 4 = Free-For-All
    public string Mode { get; set; } = "race"; // "race" | "steal"
    public string Status { get; set; } = "lobby"; // "lobby" | "playing" | "finished"

    public int QuizSetId { get; set; }
    public int? SubjectId { get; set; }
    public string? SubjectName { get; set; }
    public string SubjectSource { get; set; } = "mine";
    public string SubjectColor { get; set; } = "#2F81F7";
    public int RequestedQuestionCount { get; set; } = 10;
    public string QuizTitle { get; set; } = string.Empty;
    public string? QuizSubject { get; set; }
    public List<LiveDuelQuestion> Questions { get; set; } = new();
    public int QuestionsSeenCount { get; set; }
    public Dictionary<int, Dictionary<string, (string? AnswerText, bool IsCorrect)>> MatchAnswers { get; } = new();

    public List<LiveDuelPlayer> Players { get; } = new();
    public int CurrentIndex { get; set; }
    public DateTime PhaseStartedUtc { get; set; } = DateTime.UtcNow;
    public DateTime PhaseDeadlineUtc { get; set; } = DateTime.UtcNow;
    public int PhaseTotalSeconds { get; set; } = 18;

    public DuelRoundStep RoundStep { get; set; } = DuelRoundStep.Answering;
    public DateTime StepDeadlineUtc { get; set; } = DateTime.UtcNow;

    public DuelStealStage StealStage { get; set; } = DuelStealStage.None;
    public string? BuzzedUserId { get; set; }
    public HashSet<string> MissedUserIds { get; } = new();
    public string? PendingResolveBanner { get; set; }
    public string? RoundBanner { get; set; }
    public int LastBroadcastSecond { get; set; } = -1;

    public Dictionary<string, RoundSubmission> RoundAnswers { get; } = new();
    public long EmoteSeq { get; set; }
    public List<DuelEmoteSnapshot> RecentEmotes { get; } = new();
    public Dictionary<string, DateTime> EmoteCooldownUtc { get; } = new(StringComparer.Ordinal);
    public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Singleton real-time multiplayer Duel coordinator backed by MySQL persistence.
/// Supports 1v1 and Free-For-All (up to 4 players) across Race and Steal modes.
/// </summary>
public sealed class DuelService : IDisposable
{
    private const int RaceSeconds = 18;
    private const int BuzzOpenSeconds = 14;
    private const int AnswerSeconds = 10;
    private const int StealOpenSeconds = 9;

    // Universal dramatic pacing: Answer locked -> 750ms suspense -> 950ms reveal -> 3s 3-2-1 countdown
    private const int SuspenseMs = 750;
    private const int RevealHoldMs = 950;
    private const int CountdownSeconds = 3;
    private const int MaxStoredMatchesPerUser = 5;

    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly IServiceScopeFactory _scopes;
    private readonly SocialService _social;
    private readonly ConcurrentDictionary<string, LiveDuelRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _ticker;
    private int _tickBusy;

    public event Action<string>? RoomUpdated;

    public DuelService(IServiceScopeFactory scopes, SocialService social)
    {
        _scopes = scopes;
        _social = social;
        _ticker = new Timer(_ => _ = TickRoomsAsync(), null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200));
    }

    public void Dispose() => _ticker.Dispose();

    private void NotifyRoom(string roomCode)
    {
        try { RoomUpdated?.Invoke(roomCode); }
        catch { /* ignore subscriber race during circuit teardown */ }
    }

    // -----------------------------------------------------------------------
    // Queries for Duel Hub
    // -----------------------------------------------------------------------

    public async Task<List<DuelQuizOption>> GetHostQuizzesAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.QuestionSets
            .AsNoTracking()
            .Where(q => q.CreatedByUserId == userId && q.Questions.Any())
            .OrderByDescending(q => q.Id)
            .Select(q => new DuelQuizOption(
                q.Id,
                q.Title,
                q.Topic != null ? q.Topic.Subject.Name : null,
                q.Topic != null ? q.Topic.Name : null,
                q.Questions.Count))
            .ToListAsync();
    }

    public async Task<List<DuelSubjectOption>> GetHostSubjectsAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var rows = await db.Questions
            .AsNoTracking()
            .Where(q => q.QuestionSet != null
                        && q.QuestionSet.CreatedByUserId == userId
                        && q.Topic != null
                        && q.Topic.Subject != null
                        && q.Type == QuestionType.MultipleChoice
                        && q.Choices.Count >= 2
                        && q.Choices.Any(c => c.IsCorrect))
            .Select(q => new
            {
                SubjectId = q.Topic!.SubjectId,
                SubjectName = q.Topic.Subject!.Name,
                SubjectColor = q.Topic.Subject.Color ?? "#0f766e",
                QuizId = q.QuestionSetId ?? 0
            })
            .ToListAsync();

        return rows
            .GroupBy(r => new { r.SubjectId, r.SubjectName, r.SubjectColor })
            .Select(g => new DuelSubjectOption(
                g.Key.SubjectId,
                g.Key.SubjectName,
                g.Key.SubjectColor,
                g.Select(x => x.QuizId).Where(id => id > 0).Distinct().Count(),
                g.Count()))
            .OrderByDescending(s => s.McQuestionCount)
            .ThenBy(s => s.SubjectName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<List<DuelSubjectOption>> GetCommunityDuelSubjectsAsync(string? viewerId, int take = 40)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        HashSet<string> blocked = new(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(viewerId))
        {
            var blk = await db.UserBlocks.AsNoTracking()
                .Where(b => b.BlockerId == viewerId || b.BlockedUserId == viewerId)
                .Select(b => b.BlockerId == viewerId ? b.BlockedUserId : b.BlockerId)
                .ToListAsync();
            foreach (var id in blk) blocked.Add(id);
        }

        var publicUsers = await db.Users.AsNoTracking()
            .Where(u => !u.IsGuestAccount && u.IsLibraryPublic && (viewerId == null || u.Id != viewerId))
            .Select(u => new { u.Id, u.Nickname, u.FullName, u.UserName })
            .ToListAsync();

        publicUsers = publicUsers.Where(u => !blocked.Contains(u.Id)).ToList();
        if (publicUsers.Count == 0) return new();

        var ownerMap = publicUsers.ToDictionary(u => u.Id, StringComparer.Ordinal);
        var ownerIds = publicUsers.Select(u => u.Id).ToList();

        var rows = (await db.Questions
            .AsNoTracking()
            .Where(q => q.QuestionSet != null
                        && q.QuestionSet.CreatedByUserId != null
                        && ownerIds.Contains(q.QuestionSet.CreatedByUserId)
                        && q.Topic != null
                        && q.Topic.Subject != null
                        && q.Type == QuestionType.MultipleChoice
                        && q.Choices.Count >= 2
                        && q.Choices.Any(c => c.IsCorrect))
            .Select(q => new
            {
                OwnerId = q.QuestionSet!.CreatedByUserId!,
                SetDesc = q.QuestionSet.Description,
                SubjectId = q.Topic!.SubjectId,
                SubjectName = q.Topic.Subject!.Name,
                SubjectColor = q.Topic.Subject.Color ?? "#2F81F7",
                QuizId = q.QuestionSetId ?? 0
            })
            .ToListAsync())
            .Where(r => !SocialService.IsClonedDescription(r.SetDesc))
            .ToList();

        return rows
            .GroupBy(r => new { r.OwnerId, r.SubjectId, r.SubjectName, r.SubjectColor })
            .Select(g =>
            {
                ownerMap.TryGetValue(g.Key.OwnerId, out var owner);
                var ownerName = owner is null ? "Community"
                    : (!string.IsNullOrWhiteSpace(owner.Nickname) ? owner.Nickname!
                    : !string.IsNullOrWhiteSpace(owner.FullName) ? owner.FullName!
                    : (owner.UserName ?? "Learner"));
                return new DuelSubjectOption(
                    g.Key.SubjectId,
                    g.Key.SubjectName,
                    string.IsNullOrWhiteSpace(g.Key.SubjectColor) ? "#2F81F7" : g.Key.SubjectColor,
                    g.Select(x => x.QuizId).Where(id => id > 0).Distinct().Count(),
                    g.Count(),
                    Source: "community",
                    OwnerUserId: g.Key.OwnerId,
                    OwnerName: ownerName);
            })
            .OrderByDescending(s => s.McQuestionCount)
            .ThenBy(s => s.SubjectName, StringComparer.CurrentCultureIgnoreCase)
            .Take(Math.Clamp(take, 1, 80))
            .ToList();
    }

    public List<DuelOpenLobbySummary> GetOpenLobbySummaries()
    {
        var list = new List<DuelOpenLobbySummary>();
        var cutoff = DateTime.UtcNow.AddMinutes(-45);

        foreach (var kv in _rooms)
        {
            var room = kv.Value;
            lock (room.Sync)
            {
                if (room.LastActivityUtc < cutoff) continue;
                var isJoinableLobby = room.Status == "lobby" || (room.Status == "finished" && room.RematchRoomCreated);
                if (!isJoinableLobby || room.Players.Count >= room.MaxPlayers || room.Players.Count == 0)
                    continue;

                var hostName = room.Players.FirstOrDefault(p => p.UserId == room.HostUserId)?.DisplayName
                               ?? room.Players[0].DisplayName;

                list.Add(new DuelOpenLobbySummary(
                    room.RoomCode,
                    hostName,
                    room.QuizTitle,
                    room.Mode,
                    room.MaxPlayers,
                    room.Players.Count));
            }
        }

        return list;
    }

    public async Task<List<DuelHistoryItem>> GetRecentDuelsAsync(string userId, int take = MaxStoredMatchesPerUser)
    {
        try
        {
            take = Math.Clamp(take, 1, MaxStoredMatchesPerUser);
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var myRooms = await db.DuelPlayers
                .AsNoTracking()
                .Where(dp => dp.UserId == userId && dp.DuelRoom.Status == "finished")
                .OrderByDescending(dp => dp.DuelRoomId)
                .Take(take)
                .Select(dp => new
                {
                    dp.DuelRoomId,
                    dp.DuelRoomCode,
                    dp.DuelRoom.Mode,
                    dp.DuelRoom.MaxPlayers,
                    dp.Team,
                    dp.Score
                })
                .ToListAsync();

            if (myRooms.Count == 0) return new();

            var roomIds = myRooms.Select(r => r.DuelRoomId).ToList();
            var allScores = await db.DuelPlayers
                .AsNoTracking()
                .Where(dp => roomIds.Contains(dp.DuelRoomId))
                .Select(dp => new { dp.DuelRoomId, dp.UserId, dp.Score })
                .ToListAsync();

            var result = new List<DuelHistoryItem>();
            foreach (var r in myRooms)
            {
                var peers = allScores.Where(x => x.DuelRoomId == r.DuelRoomId).ToList();
                var best = peers.Count > 0 ? peers.Max(x => x.Score) : r.Score;
                var winnersCount = peers.Count(x => x.Score == best);
                int rank = 1 + peers.Count(x => x.Score > r.Score);
                string outcome;

                if (r.Team == "WIN") outcome = "win";
                else if (r.Team == "TIE") outcome = "tie";
                else if (r.Team.StartsWith("L", StringComparison.Ordinal) && int.TryParse(r.Team[1..], out var savedRank))
                {
                    outcome = "loss";
                    rank = savedRank;
                }
                else
                {
                    outcome = r.Score == best ? (winnersCount > 1 ? "tie" : "win") : "loss";
                }

                result.Add(new DuelHistoryItem(
                    r.DuelRoomId,
                    r.DuelRoomCode,
                    r.Mode,
                    r.MaxPlayers,
                    Math.Max(1, peers.Count),
                    r.Score,
                    best,
                    rank,
                    outcome));
            }
            return result;
        }
        catch
        {
            return new();
        }
    }

    // -----------------------------------------------------------------------
    // Room Lifecycle (Create, Join, Leave, Settings, Ready, Start, Rematch)
    // -----------------------------------------------------------------------

    public async Task<DuelActionResult> CreateRoomAsync(
        string userId,
        int quizSetId,
        int maxPlayers,
        string mode,
        int? subjectId = null,
        int questionCount = 10,
        string? subjectSource = null)
    {
        maxPlayers = maxPlayers == 4 ? 4 : 2;
        mode = string.Equals(mode, "steal", StringComparison.OrdinalIgnoreCase) ? "steal" : "race";
        questionCount = Math.Clamp(questionCount, 1, 50);

        int resolvedQuizSetId = 0;
        int? resolvedSubjectId = null;
        string? resolvedSubjectName = null;
        string resolvedSubjectSource = "mine";
        string resolvedSubjectColor = "#2F81F7";
        string resolvedTitle = "Choose a Subject";
        string? resolvedQuizSubject = null;
        var questions = new List<LiveDuelQuestion>();
        int requestedCount = questionCount;

        if (quizSetId > 0)
        {
            var loaded = await LoadQuizForDuelAsync(userId, quizSetId);
            if (loaded is null)
                return new DuelActionResult(false, Error: "Please pick one of your quizzes with at least 1 question.");

            resolvedQuizSetId = loaded.Value.QuizSetId;
            resolvedTitle = loaded.Value.Title;
            resolvedQuizSubject = loaded.Value.Subject;
            questions = loaded.Value.Questions;
            requestedCount = questions.Count;
        }
        else
        {
            int? targetSubjectId = subjectId;
            string? targetSource = subjectSource;

            if (!targetSubjectId.HasValue || targetSubjectId.Value <= 0)
            {
                var mine = await GetHostSubjectsAsync(userId);
                if (mine.Count > 0)
                {
                    targetSubjectId = mine[0].SubjectId;
                    targetSource = "mine";
                }
                else
                {
                    var comm = await GetCommunityDuelSubjectsAsync(userId, 5);
                    if (comm.Count > 0)
                    {
                        targetSubjectId = comm[0].SubjectId;
                        targetSource = "community";
                    }
                }
            }

            if (targetSubjectId.HasValue && targetSubjectId.Value > 0)
            {
                var subLoaded = await LoadSubjectPoolForDuelAsync(userId, targetSubjectId.Value, questionCount, targetSource);
                if (subLoaded is not null)
                {
                    resolvedQuizSetId = 0;
                    resolvedSubjectId = subLoaded.Value.SubjectId;
                    resolvedSubjectName = subLoaded.Value.SubjectName;
                    resolvedSubjectSource = subLoaded.Value.Source;
                    resolvedSubjectColor = subLoaded.Value.SubjectColor;
                    resolvedTitle = subLoaded.Value.SubjectName;
                    resolvedQuizSubject = subLoaded.Value.SubjectName;
                    questions = subLoaded.Value.Questions;
                    requestedCount = questionCount;
                }
            }
        }

        var playerInfo = await LoadPlayerInfoAsync(userId);
        if (playerInfo is null)
            return new DuelActionResult(false, Error: "Account profile not found.");

        var code = await GenerateUniqueRoomCodeAsync();
        var dbRoomId = await CreateDbRoomAndHostAsync(
            code,
            userId,
            maxPlayers,
            mode,
            resolvedSubjectId,
            resolvedSubjectName,
            questions.Count);

        var room = new LiveDuelRoom
        {
            DbRoomId = dbRoomId,
            RoomCode = code,
            HostUserId = userId,
            MaxPlayers = maxPlayers,
            Mode = mode,
            Status = "lobby",
            QuizSetId = resolvedQuizSetId,
            SubjectId = resolvedSubjectId,
            SubjectName = resolvedSubjectName,
            SubjectSource = resolvedSubjectSource,
            SubjectColor = resolvedSubjectColor,
            RequestedQuestionCount = requestedCount,
            QuizTitle = resolvedTitle,
            QuizSubject = resolvedQuizSubject,
            Questions = questions,
            LastActivityUtc = DateTime.UtcNow
        };
        room.Players.Add(new LiveDuelPlayer
        {
            UserId = userId,
            DisplayName = playerInfo.Value.Name,
            AvatarEmoji = playerInfo.Value.AvatarEmoji,
            Ready = false,
            Score = 0,
            InRematchLobby = true
        });

        _rooms[code] = room;
        NotifyRoom(code);
        return new DuelActionResult(true, RoomCode: code);
    }

    public async Task<DuelActionResult> JoinRoomAsync(string rawCode, string userId)
    {
        var code = NormalizeCode(rawCode);
        if (string.IsNullOrEmpty(code))
            return new DuelActionResult(false, Error: "Enter a valid 6-character room code.");

        if (!_rooms.TryGetValue(code, out var room))
            return new DuelActionResult(false, Error: $"Room \"{code}\" was not found or has already closed.");

        var playerInfo = await LoadPlayerInfoAsync(userId);
        if (playerInfo is null)
            return new DuelActionResult(false, Error: "Account profile not found.");

        int dbRoomId;
        bool alreadyInRoom = false;

        lock (room.Sync)
        {
            room.LastActivityUtc = DateTime.UtcNow;
            dbRoomId = room.DbRoomId;

            var existing = room.Players.FirstOrDefault(p => p.UserId == userId);
            if (existing is not null)
            {
                existing.DisplayName = playerInfo.Value.Name;
                existing.AvatarEmoji = playerInfo.Value.AvatarEmoji;
                alreadyInRoom = true;
            }
            else
            {
                var canJoin = room.Status == "lobby" || (room.Status == "finished" && room.RematchRoomCreated);
                if (!canJoin)
                    return new DuelActionResult(false, Error: "This duel has already started.");

                if (room.Players.Count >= room.MaxPlayers)
                    return new DuelActionResult(false, Error: "This duel room is already full.");

                room.Players.Add(new LiveDuelPlayer
                {
                    UserId = userId,
                    DisplayName = playerInfo.Value.Name,
                    AvatarEmoji = playerInfo.Value.AvatarEmoji,
                    Ready = false,
                    Score = 0,
                    InRematchLobby = true
                });
            }
        }

        NotifyRoom(code);
        if (!alreadyInRoom)
            await UpsertDbPlayerAsync(dbRoomId, code, userId, "FFA", ready: false, score: 0);

        return new DuelActionResult(true, RoomCode: code);
    }

    public async Task LeaveRoomAsync(string rawCode, string userId)
    {
        var code = NormalizeCode(rawCode);
        if (!_rooms.TryGetValue(code, out var room)) return;

        bool removeRoom = false;
        bool shouldDeleteDbPlayer = false;
        bool matchEndedNow = false;
        int dbRoomId;
        string? newHostId = null;
        List<(string UserId, string OutcomeCode)>? finalOutcomes = null;

        lock (room.Sync)
        {
            dbRoomId = room.DbRoomId;
            var wasPreGameLobby = room.Status == "lobby" && !room.RematchRoomCreated;
            var idx = room.Players.FindIndex(p => p.UserId == userId);
            if (idx < 0) return;

            var leavingPlayer = room.Players[idx];
            shouldDeleteDbPlayer = wasPreGameLobby || (room.RematchRoomCreated && leavingPlayer.InRematchLobby);

            room.Players.RemoveAt(idx);
            room.LastActivityUtc = DateTime.UtcNow;

            if (room.Players.Count == 0)
            {
                removeRoom = true;
            }
            else
            {
                if (room.HostUserId == userId)
                {
                    // Prefer transferring host to someone waiting in the Rematch Lobby!
                    var promoted = room.Players.FirstOrDefault(p => p.InRematchLobby) ?? room.Players[0];
                    room.HostUserId = promoted.UserId;
                    room.PromotedHostUserId = promoted.UserId;
                    room.PreviousHostName = leavingPlayer.DisplayName;
                    room.PromotedHostNoticeUtc = DateTime.UtcNow;
                    newHostId = room.HostUserId;
                }

                if (room.Status == "playing")
                {
                    if (room.Players.Count < 2)
                    {
                        FinishMatchLocked(room);
                        matchEndedNow = true;
                        finalOutcomes = ComputeOutcomesLocked(room);
                    }
                    else if (room.RoundStep == DuelRoundStep.Answering)
                    {
                        if (room.Mode == "race" && room.Players.All(p => room.RoundAnswers.ContainsKey(p.UserId)))
                            StartSuspenseLocked(room, "All remaining players answered!");
                        else if (room.Mode == "steal" && room.BuzzedUserId == userId)
                            AdvanceAfterStealMissLocked(room, "Player left — steal chance!");
                    }
                }
                else if (room.Status == "finished" && room.RematchRoomCreated && room.Players.All(p => p.InRematchLobby))
                {
                    room.Status = "lobby";
                    room.RematchRoomCreated = false;
                }
            }
        }

        if (removeRoom)
            _rooms.TryRemove(code, out _);

        NotifyRoom(code);

        if (removeRoom)
        {
            if (matchEndedNow)
                await FinalizeRoomInDbAsync(dbRoomId, finalOutcomes);
        }
        else
        {
            if (shouldDeleteDbPlayer)
                await RemoveDbPlayerAsync(dbRoomId, userId);

            if (matchEndedNow)
                await FinalizeRoomInDbAsync(dbRoomId, finalOutcomes);

            if (newHostId is not null)
                await UpdateDbRoomHostAsync(dbRoomId, newHostId);
        }
    }

    public void DismissHostNotice(string rawCode, string userId)
    {
        var code = NormalizeCode(rawCode);
        if (!_rooms.TryGetValue(code, out var room)) return;
        lock (room.Sync)
        {
            if (room.PromotedHostUserId == userId)
                room.PromotedHostUserId = null;
        }
        NotifyRoom(code);
    }

    public async Task ToggleReadyAsync(string rawCode, string userId)
    {
        var code = NormalizeCode(rawCode);
        if (!_rooms.TryGetValue(code, out var room)) return;

        bool newReady = false;
        int currentScore = 0;
        int dbRoomId;

        lock (room.Sync)
        {
            var p = room.Players.FirstOrDefault(x => x.UserId == userId);
            if (p is null) return;
            var inLobbyView = room.Status == "lobby" || (room.Status == "finished" && p.InRematchLobby);
            if (!inLobbyView) return;

            p.Ready = !p.Ready;
            newReady = p.Ready;
            currentScore = p.Score;
            dbRoomId = room.DbRoomId;
            room.LastActivityUtc = DateTime.UtcNow;
        }

        NotifyRoom(code);
        await UpsertDbPlayerAsync(dbRoomId, code, userId, "FFA", newReady, currentScore);
    }

    public async Task<DuelActionResult> UpdateSettingsAsync(
        string rawCode,
        string hostUserId,
        int quizSetId,
        int maxPlayers,
        string mode,
        int? subjectId = null,
        int? questionCount = null,
        string? subjectSource = null)
    {
        var code = NormalizeCode(rawCode);
        if (!_rooms.TryGetValue(code, out var room))
            return new DuelActionResult(false, Error: "Room not found.");

        maxPlayers = maxPlayers == 4 ? 4 : 2;
        mode = string.Equals(mode, "steal", StringComparison.OrdinalIgnoreCase) ? "steal" : "race";

        int currentQuizId;
        int? currentSubjectId;
        string currentSource;
        int currentReqCount;
        lock (room.Sync)
        {
            currentQuizId = room.QuizSetId;
            currentSubjectId = room.SubjectId;
            currentSource = room.SubjectSource;
            currentReqCount = room.RequestedQuestionCount;
        }

        int targetCount = questionCount.HasValue
            ? Math.Clamp(questionCount.Value, 1, 50)
            : Math.Clamp(currentReqCount, 1, 50);
        string targetSource = string.IsNullOrWhiteSpace(subjectSource) ? currentSource : subjectSource.Trim().ToLowerInvariant();

        (int QuizSetId, string Title, string? Subject, List<LiveDuelQuestion> Questions)? reloadedQuiz = null;
        (int SubjectId, string SubjectName, string SubjectColor, string Source, List<LiveDuelQuestion> Questions)? reloadedSubject = null;

        if (subjectId.HasValue && subjectId.Value > 0)
        {
            if (currentSubjectId != subjectId.Value || currentQuizId != 0 || currentReqCount != targetCount || !string.Equals(currentSource, targetSource, StringComparison.OrdinalIgnoreCase))
            {
                reloadedSubject = await LoadSubjectPoolForDuelAsync(hostUserId, subjectId.Value, targetCount, targetSource);
                if (reloadedSubject is null)
                    return new DuelActionResult(false, Error: "Selected subject has no Multiple Choice questions.");
            }
        }
        else if (quizSetId > 0 && (quizSetId != currentQuizId || currentSubjectId.HasValue))
        {
            reloadedQuiz = await LoadQuizForDuelAsync(hostUserId, quizSetId);
            if (reloadedQuiz is null)
                return new DuelActionResult(false, Error: "Selected quiz has no questions.");
        }

        int dbRoomId;
        int? dbSubjId;
        string? dbSubjName;
        int dbQCount;

        lock (room.Sync)
        {
            var host = room.Players.FirstOrDefault(p => p.UserId == hostUserId);
            var hostInLobby = host is not null && (room.Status == "lobby" || (room.Status == "finished" && host.InRematchLobby));
            if (room.HostUserId != hostUserId || !hostInLobby)
                return new DuelActionResult(false, Error: "Only the host can change room settings in the lobby.");

            if (maxPlayers < room.Players.Count)
                return new DuelActionResult(false, Error: $"Already {room.Players.Count} players in the room — cannot shrink to {maxPlayers}.");

            room.MaxPlayers = maxPlayers;
            room.Mode = mode;
            room.LastActivityUtc = DateTime.UtcNow;
            dbRoomId = room.DbRoomId;

            if (reloadedSubject is not null)
            {
                room.QuizSetId = 0;
                room.SubjectId = reloadedSubject.Value.SubjectId;
                room.SubjectName = reloadedSubject.Value.SubjectName;
                room.SubjectSource = reloadedSubject.Value.Source;
                room.SubjectColor = reloadedSubject.Value.SubjectColor;
                room.RequestedQuestionCount = targetCount;
                room.QuizTitle = reloadedSubject.Value.SubjectName;
                room.QuizSubject = reloadedSubject.Value.SubjectName;
                room.Questions = reloadedSubject.Value.Questions;
            }
            else if (reloadedQuiz is not null)
            {
                room.QuizSetId = reloadedQuiz.Value.QuizSetId;
                room.SubjectId = null;
                room.SubjectName = null;
                room.SubjectSource = "mine";
                room.SubjectColor = "#2F81F7";
                room.RequestedQuestionCount = reloadedQuiz.Value.Questions.Count;
                room.QuizTitle = reloadedQuiz.Value.Title;
                room.QuizSubject = reloadedQuiz.Value.Subject;
                room.Questions = reloadedQuiz.Value.Questions;
            }

            dbSubjId = room.SubjectId;
            dbSubjName = room.SubjectName;
            dbQCount = room.Questions.Count;
        }

        NotifyRoom(code);
        await UpdateDbRoomSettingsAsync(dbRoomId, maxPlayers, mode, dbSubjId, dbSubjName, dbQCount);
        return new DuelActionResult(true, code);
    }

    public async Task<DuelActionResult> StartMatchAsync(string rawCode, string hostUserId)
    {
        var code = NormalizeCode(rawCode);
        if (!_rooms.TryGetValue(code, out var room))
            return new DuelActionResult(false, Error: "Room not found.");

        int dbRoomId;
        List<string> playerIds;

        lock (room.Sync)
        {
            if (room.HostUserId != hostUserId)
                return new DuelActionResult(false, Error: "Only the host can start the duel.");
            if (room.Status == "playing")
                return new DuelActionResult(false, Error: "Duel is already in progress.");
            if (room.Questions.Count == 0)
                return new DuelActionResult(false, Error: "This quiz has no questions.");

            var (canStart, blocker) = CheckCanStartLocked(room);
            if (!canStart)
                return new DuelActionResult(false, Error: blocker ?? "Not ready to start yet.");

            foreach (var p in room.Players)
            {
                p.Score = 0;
                p.CorrectCount = 0;
                p.Streak = 0;
                p.Ready = true;
                p.InRematchLobby = false;
            }

            room.PromotedHostUserId = null;
            room.RematchRoomCreated = false;
            room.Status = "playing";
            room.CurrentIndex = 0;
            room.QuestionsSeenCount = 0;
            room.MatchAnswers.Clear();
            room.LastActivityUtc = DateTime.UtcNow;
            BeginQuestionLocked(room);

            dbRoomId = room.DbRoomId;
            playerIds = room.Players.Select(p => p.UserId).ToList();
        }

        NotifyRoom(code);
        await UpdateDbRoomStatusAsync(dbRoomId, "playing");
        foreach (var uId in playerIds)
            await UpsertDbPlayerAsync(dbRoomId, code, uId, "FFA", ready: true, score: 0);

        return new DuelActionResult(true, code);
    }

    // -----------------------------------------------------------------------
    // Live Gameplay: Buzz (Steal) & Submit Answer (Race / Steal)
    // -----------------------------------------------------------------------

    public Task<DuelActionResult> PressBuzzAsync(string rawCode, string userId)
    {
        var code = NormalizeCode(rawCode);
        if (!_rooms.TryGetValue(code, out var room))
            return Task.FromResult(new DuelActionResult(false, Error: "Room not found."));

        lock (room.Sync)
        {
            if (room.Status != "playing" || room.Mode != "steal" || room.RoundStep != DuelRoundStep.Answering)
                return Task.FromResult(new DuelActionResult(false, Error: "Buzzer is not active right now."));

            var player = room.Players.FirstOrDefault(p => p.UserId == userId);
            if (player is null)
                return Task.FromResult(new DuelActionResult(false, Error: "You are not in this room."));

            if (room.MissedUserIds.Contains(userId))
                return Task.FromResult(new DuelActionResult(false, Error: "You already used your attempt on this question!"));

            if (room.StealStage == DuelStealStage.Open)
            {
                room.StealStage = DuelStealStage.Answering;
                room.BuzzedUserId = userId;
                room.PhaseTotalSeconds = AnswerSeconds;
                room.PhaseStartedUtc = DateTime.UtcNow;
                room.PhaseDeadlineUtc = room.PhaseStartedUtc.AddSeconds(AnswerSeconds);
                room.RoundBanner = $"⚡ {player.DisplayName} buzzed first!";
                room.LastBroadcastSecond = -1;
                room.LastActivityUtc = DateTime.UtcNow;
            }
            else if (room.StealStage == DuelStealStage.StealOpen)
            {
                room.StealStage = DuelStealStage.StealAnswering;
                room.BuzzedUserId = userId;
                room.PhaseTotalSeconds = AnswerSeconds;
                room.PhaseStartedUtc = DateTime.UtcNow;
                room.PhaseDeadlineUtc = room.PhaseStartedUtc.AddSeconds(AnswerSeconds);
                room.RoundBanner = $"🔥 {player.DisplayName} buzzed for the STEAL!";
                room.LastBroadcastSecond = -1;
                room.LastActivityUtc = DateTime.UtcNow;
            }
            else
            {
                return Task.FromResult(new DuelActionResult(false, Error: "Someone else already buzzed!"));
            }
        }

        NotifyRoom(code);
        return Task.FromResult(new DuelActionResult(true, code));
    }

    public async Task<DuelActionResult> SubmitAnswerAsync(string rawCode, string userId, int? choiceId, string? answerText)
    {
        var code = NormalizeCode(rawCode);
        if (!_rooms.TryGetValue(code, out var room))
            return new DuelActionResult(false, Error: "Room not found.");

        int dbRoomId;
        int questionId;
        bool isCorrect;
        int pointsEarned;
        int newTotalScore;
        string? trimmedText = string.IsNullOrWhiteSpace(answerText) ? null : answerText.Trim();

        lock (room.Sync)
        {
            if (room.Status != "playing" || room.RoundStep != DuelRoundStep.Answering)
                return new DuelActionResult(false, Error: "This question is no longer accepting answers.");

            var player = room.Players.FirstOrDefault(p => p.UserId == userId);
            if (player is null)
                return new DuelActionResult(false, Error: "You are not a player in this match.");

            if (room.CurrentIndex < 0 || room.CurrentIndex >= room.Questions.Count)
                return new DuelActionResult(false, Error: "Invalid question index.");

            var q = room.Questions[room.CurrentIndex];
            questionId = q.QuestionId;
            dbRoomId = room.DbRoomId;
            room.LastActivityUtc = DateTime.UtcNow;

            if (q.Type == QuestionType.Identification)
            {
                if (string.IsNullOrWhiteSpace(trimmedText))
                    return new DuelActionResult(false, Error: "Please type your answer first.");
                isCorrect = Norm(trimmedText) == Norm(q.CorrectAnswerText);
            }
            else
            {
                if (choiceId is null)
                    return new DuelActionResult(false, Error: "Please pick a choice.");
                isCorrect = q.CorrectChoiceId == choiceId.Value;
                trimmedText = q.Choices.FirstOrDefault(c => c.Id == choiceId.Value)?.Text;
            }

            if (room.Mode == "race")
            {
                if (room.RoundAnswers.ContainsKey(userId))
                    return new DuelActionResult(false, Error: "You already answered this question.");

                var remaining = Math.Max(0.0, (room.PhaseDeadlineUtc - DateTime.UtcNow).TotalSeconds);
                var fractionLeft = Math.Clamp(remaining / Math.Max(1, room.PhaseTotalSeconds), 0.0, 1.0);
                var barPct = Math.Clamp(fractionLeft * 100.0, 4.0, 96.0);

                if (isCorrect)
                {
                    var speedBonus = (int)Math.Round(50.0 * fractionLeft);
                    pointsEarned = 100 + speedBonus;
                    player.Score += pointsEarned;
                    player.CorrectCount++;
                    player.Streak++;
                }
                else
                {
                    pointsEarned = 0;
                    player.Streak = 0;
                }

                room.RoundAnswers[userId] = new RoundSubmission
                {
                    ChoiceId = choiceId,
                    Text = trimmedText,
                    IsCorrect = isCorrect,
                    PointsEarned = pointsEarned,
                    BarPct = barPct
                };

                if (room.RoundAnswers.Count >= room.Players.Count)
                    StartSuspenseLocked(room, "Everyone answered — here's the reveal!");
            }
            else // "steal"
            {
                if (room.StealStage is not (DuelStealStage.Answering or DuelStealStage.StealAnswering)
                    || room.BuzzedUserId != userId)
                {
                    return new DuelActionResult(false, Error: "It's not your turn to answer.");
                }

                var isStealAttempt = room.StealStage == DuelStealStage.StealAnswering;
                pointsEarned = isCorrect ? (isStealAttempt ? 120 : 100) : 0;

                if (isCorrect)
                {
                    player.Score += pointsEarned;
                    player.CorrectCount++;
                    player.Streak++;
                }
                else
                {
                    player.Streak = 0;
                    room.MissedUserIds.Add(userId);
                }

                room.RoundAnswers[userId] = new RoundSubmission
                {
                    ChoiceId = choiceId,
                    Text = trimmedText,
                    IsCorrect = isCorrect,
                    PointsEarned = pointsEarned,
                    BarPct = 50.0
                };

                if (isCorrect)
                {
                    var banner = isStealAttempt
                        ? $"🔥 STEAL! {player.DisplayName} got it right (+{pointsEarned} pts)!"
                        : $"🎯 {player.DisplayName} nailed it (+{pointsEarned} pts)!";
                    StartSuspenseLocked(room, banner);
                }
                else
                {
                    AdvanceAfterStealMissLocked(room, $"❌ {player.DisplayName} missed! Opponents can STEAL for +120 pts!");
                }
            }

            if (!room.MatchAnswers.TryGetValue(room.CurrentIndex, out var qAnsMap))
            {
                qAnsMap = new Dictionary<string, (string? AnswerText, bool IsCorrect)>();
                room.MatchAnswers[room.CurrentIndex] = qAnsMap;
            }
            qAnsMap[userId] = (trimmedText, isCorrect);

            newTotalScore = player.Score;
        }

        NotifyRoom(code);
        await SaveDbAnswerAndScoreAsync(dbRoomId, code, userId, questionId, choiceId, trimmedText, isCorrect, pointsEarned, newTotalScore);
        return new DuelActionResult(true, code);
    }

    public async Task NextQuestionNowAsync(string rawCode, string hostUserId)
    {
        var code = NormalizeCode(rawCode);
        if (!_rooms.TryGetValue(code, out var room)) return;

        bool finished = false;
        int dbRoomId = 0;
        List<(string UserId, string OutcomeCode)>? finalOutcomes = null;

        lock (room.Sync)
        {
            if (room.HostUserId != hostUserId || room.Status != "playing"
                || room.RoundStep is not (DuelRoundStep.Revealing or DuelRoundStep.Countdown))
                return;

            room.CurrentIndex++;
            if (room.CurrentIndex >= room.Questions.Count)
            {
                FinishMatchLocked(room);
                finished = true;
                dbRoomId = room.DbRoomId;
                finalOutcomes = ComputeOutcomesLocked(room);
            }
            else
            {
                BeginQuestionLocked(room);
            }
        }

        NotifyRoom(code);
        if (finished)
            await FinalizeRoomInDbAsync(dbRoomId, finalOutcomes);
    }

    /// <summary>
    /// Moves ONLY the requesting player into the rematch lobby.
    /// Other players remain on the Podium until they opt in or leave.
    /// </summary>
    public async Task<DuelActionResult> RematchAsync(string rawCode, string userId)
    {
        var code = NormalizeCode(rawCode);
        if (!_rooms.TryGetValue(code, out var room))
            return new DuelActionResult(false, Error: "Room not found.");

        bool needDbRoom;
        string hostId;
        int maxPlayers;
        string mode;
        int? subjectId;
        string? subjectName;
        string subjectSource;
        int reqCount;
        int qCount;

        lock (room.Sync)
        {
            var me = room.Players.FirstOrDefault(p => p.UserId == userId);
            if (me is null)
                return new DuelActionResult(false, Error: "You are not in this room.");
            if (room.Status != "finished")
                return new DuelActionResult(false, Error: "Match is not finished yet.");
            if (me.InRematchLobby)
                return new DuelActionResult(true, code);

            needDbRoom = !room.RematchRoomCreated;
            hostId = room.HostUserId;
            maxPlayers = room.MaxPlayers;
            mode = room.Mode;
            subjectId = room.SubjectId;
            subjectName = room.SubjectName;
            subjectSource = room.SubjectSource;
            reqCount = room.RequestedQuestionCount;
            qCount = room.Questions.Count;
        }

        int createdDbId = 0;
        if (needDbRoom)
            createdDbId = await CreateDbRoomOnlyAsync(code, hostId, maxPlayers, mode, subjectId, subjectName, qCount);

        int activeDbRoomId;
        bool transitionedToLobby = false;
        lock (room.Sync)
        {
            var me = room.Players.FirstOrDefault(p => p.UserId == userId);
            if (me is null)
                return new DuelActionResult(false, Error: "You are not in this room.");

            if (!room.RematchRoomCreated && createdDbId > 0)
            {
                room.DbRoomId = createdDbId;
                room.RematchRoomCreated = true;
            }
            else if (!room.RematchRoomCreated)
            {
                room.RematchRoomCreated = true;
            }

            room.CurrentIndex = 0;
            room.RoundStep = DuelRoundStep.Answering;
            room.RoundBanner = null;
            room.PendingResolveBanner = null;
            room.BuzzedUserId = null;
            room.MissedUserIds.Clear();
            room.StealStage = DuelStealStage.None;
            room.RoundAnswers.Clear();
            room.LastActivityUtc = DateTime.UtcNow;

            me.InRematchLobby = true;
            me.Score = 0;
            me.CorrectCount = 0;
            me.Streak = 0;
            me.Ready = false;

            if (room.Players.All(p => p.InRematchLobby))
            {
                room.Status = "lobby";
                room.RematchRoomCreated = false;
                transitionedToLobby = true;
            }

            activeDbRoomId = room.DbRoomId;
        }

        if (transitionedToLobby && subjectId is int subId && subId > 0)
        {
            var freshPool = await LoadSubjectPoolForDuelAsync(hostId, subId, reqCount, subjectSource);
            if (freshPool is not null)
            {
                lock (room.Sync)
                {
                    if (room.Status == "lobby" && room.SubjectId == subId)
                        room.Questions = freshPool.Value.Questions;
                }
            }
        }

        NotifyRoom(code);
        await UpsertDbPlayerAsync(activeDbRoomId, code, userId, "FFA", ready: false, score: 0);
        return new DuelActionResult(true, code);
    }

    // -----------------------------------------------------------------------
    // Live Room Emotes & Direct Friend Challenge Invites
    // -----------------------------------------------------------------------

    public Task<DuelActionResult> SendEmoteAsync(string rawCode, string userId, string emoji, string? label = null)
    {
        var code = NormalizeCode(rawCode);
        if (string.IsNullOrEmpty(code) || !_rooms.TryGetValue(code, out var room))
            return Task.FromResult(new DuelActionResult(false, Error: "Room not found."));

        var safeEmoji = string.IsNullOrWhiteSpace(emoji) ? "\U0001F525" : emoji.Trim();
        if (safeEmoji.Length > 12) safeEmoji = safeEmoji[..12];
        var safeLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        if (safeLabel is { Length: > 24 }) safeLabel = safeLabel[..24];

        lock (room.Sync)
        {
            var player = room.Players.FirstOrDefault(p => p.UserId == userId);
            if (player is null)
                return Task.FromResult(new DuelActionResult(false, Error: "Not in room."));

            var now = DateTime.UtcNow;
            if (room.EmoteCooldownUtc.TryGetValue(userId, out var lastUtc) && (now - lastUtc).TotalMilliseconds < 350)
                return Task.FromResult(new DuelActionResult(true, code));

            room.EmoteCooldownUtc[userId] = now;
            room.LastActivityUtc = now;
            room.RecentEmotes.Add(new DuelEmoteSnapshot(
                ++room.EmoteSeq,
                player.UserId,
                player.DisplayName,
                player.AvatarEmoji,
                safeEmoji,
                safeLabel,
                now));
            if (room.RecentEmotes.Count > 16)
                room.RecentEmotes.RemoveRange(0, room.RecentEmotes.Count - 16);
        }

        NotifyRoom(code);
        return Task.FromResult(new DuelActionResult(true, code));
    }

    public async Task<int> InviteFriendsToRoomAsync(string rawCode, string senderUserId, IEnumerable<string> recipientUserIds)
    {
        var code = NormalizeCode(rawCode);
        var targets = recipientUserIds.Where(id => !string.IsNullOrWhiteSpace(id) && id != senderUserId).Distinct().ToList();
        if (string.IsNullOrEmpty(code) || targets.Count == 0) return 0;

        string quizLabel = "Live Quiz Duel";
        if (_rooms.TryGetValue(code, out var room))
        {
            lock (room.Sync)
            {
                if (!string.IsNullOrWhiteSpace(room.QuizTitle) && room.QuizTitle != "Choose a Subject")
                    quizLabel = room.QuizTitle;
            }
        }

        var senderInfo = await LoadPlayerInfoAsync(senderUserId);
        var senderName = senderInfo?.Name ?? "A friend";

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var blocked = await db.UserBlocks.AsNoTracking()
            .Where(b => (b.BlockerId == senderUserId && targets.Contains(b.BlockedUserId))
                     || (b.BlockedUserId == senderUserId && targets.Contains(b.BlockerId)))
            .Select(b => b.BlockerId == senderUserId ? b.BlockedUserId : b.BlockerId)
            .ToListAsync();
        var blkSet = blocked.ToHashSet(StringComparer.Ordinal);
        var validTargets = targets.Where(id => !blkSet.Contains(id)).ToList();
        if (validTargets.Count == 0) return 0;

        var now = DateTime.UtcNow;
        foreach (var tid in validTargets)
        {
            db.UserNotifications.Add(new UserNotification
            {
                UserId = tid,
                ActorUserId = senderUserId,
                Kind = "duel",
                Title = senderName,
                Body = $"challenged you to a duel on {quizLabel}! Room: {code}",
                LinkUrl = $"/duel/{code}",
                IsRead = false,
                CreatedAtUtc = now
            });
        }

        await db.SaveChangesAsync();
        _social.NotifyUsers(validTargets.ToArray());
        return validTargets.Count;
    }

    // -----------------------------------------------------------------------
    // Snapshot Builder (per-player status + strict suspense/reveal gating)
    // -----------------------------------------------------------------------

    public DuelRoomSnapshot? GetSnapshot(string rawCode, string myUserId)
    {
        var code = NormalizeCode(rawCode);
        if (string.IsNullOrEmpty(code) || !_rooms.TryGetValue(code, out var room))
            return null;

        lock (room.Sync)
        {
            var me = room.Players.FirstOrDefault(p => p.UserId == myUserId);
            if (me is null) return null;

            var now = DateTime.UtcNow;
            var phaseTotalMs = Math.Max(1000, room.PhaseTotalSeconds * 1000);
            var isAnswering = room.Status == "playing" && room.RoundStep == DuelRoundStep.Answering;
            var isRevealed = room.Status == "playing" && room.RoundStep is DuelRoundStep.Revealing or DuelRoundStep.Countdown;

            var elapsedMs = isAnswering
                ? Math.Clamp((int)(now - room.PhaseStartedUtc).TotalMilliseconds, 0, phaseTotalMs)
                : 0;

            var secondsLeft = isAnswering
                ? Math.Max(0, (int)Math.Ceiling((room.PhaseDeadlineUtc - now).TotalSeconds))
                : 0;
            var revealLeft = room.Status == "playing" && room.RoundStep == DuelRoundStep.Countdown
                ? Math.Max(1, (int)Math.Ceiling((room.StepDeadlineUtc - now).TotalSeconds))
                : 0;

            var viewStatus = room.Status == "finished" && me.InRematchLobby ? "lobby" : room.Status;
            var justBecameHost = room.HostUserId == myUserId
                && room.PromotedHostUserId == myUserId
                && (now - room.PromotedHostNoticeUtc).TotalSeconds <= 15;

            room.RoundAnswers.TryGetValue(myUserId, out var mySub);

            DuelQuestionSnapshot? qSnap = null;
            if (room.Status == "playing" && room.CurrentIndex >= 0 && room.CurrentIndex < room.Questions.Count)
            {
                var q = room.Questions[room.CurrentIndex];
                qSnap = new DuelQuestionSnapshot(
                    q.QuestionId,
                    q.Text,
                    q.Type,
                    q.ClueText,
                    q.Choices.Select(c => new DuelChoiceSnapshot(c.Id, c.Text)).ToList(),
                    isRevealed ? q.CorrectChoiceId : null,
                    isRevealed ? q.CorrectAnswerText : null,
                    isRevealed ? q.Explanation : null);
            }

            var (canStart, blocker) = CheckCanStartLocked(room);
            var waitingRematch = room.Status == "finished"
                ? room.Players.Where(p => p.InRematchLobby).Select(p => p.DisplayName).ToList()
                : new List<string>();

            var players = room.Players.Select(p =>
            {
                var hasSub = room.RoundAnswers.TryGetValue(p.UserId, out var sub);

                // During Suspense: only expose player's OWN choiceId (so their pick stays highlighted) without green/red or opponents' picks!
                // During Steal missed-guess: show the missed wrong choice so stealers see what's eliminated!
                // During Revealing/Countdown: full transparency for everyone!
                var showCorrectness = hasSub && (isRevealed || (room.Mode == "steal" && !sub!.IsCorrect));
                var showChoice = hasSub && (isRevealed || p.UserId == myUserId || (room.Mode == "steal" && !sub!.IsCorrect));

                return new DuelPlayerSnapshot(
                    p.UserId,
                    p.DisplayName,
                    p.AvatarEmoji,
                    p.Ready,
                    p.Score,
                    p.UserId == room.HostUserId,
                    hasSub,
                    showCorrectness ? sub!.IsCorrect : null,
                    showChoice ? sub!.ChoiceId : null,
                    isRevealed || (room.Mode == "steal" && hasSub && !sub!.IsCorrect) ? sub!.Text : null,
                    hasSub ? sub!.BarPct : null,
                    isRevealed ? sub!.PointsEarned : 0,
                    p.CorrectCount,
                    room.MissedUserIds.Contains(p.UserId),
                    room.Status == "lobby" || p.InRematchLobby,
                    p.Streak);
            }).ToList();

            int myAnsweredCount = room.MatchAnswers.Values.Count(m => m.ContainsKey(myUserId));
            var myMissed = new List<DuelMissedQuestionSnapshot>();
            if (viewStatus == "finished")
            {
                int seenCount = Math.Min(room.Questions.Count, room.QuestionsSeenCount);
                for (int idx = 0; idx < seenCount; idx++)
                {
                    var mq = room.Questions[idx];
                    (string? AnswerText, bool IsCorrect) myAns = default;
                    bool hasAns = room.MatchAnswers.TryGetValue(idx, out var ansMap)
                                  && ansMap.TryGetValue(myUserId, out myAns);
                    if (!hasAns || !myAns.IsCorrect)
                    {
                        myMissed.Add(new DuelMissedQuestionSnapshot(
                            mq.QuestionId,
                            mq.Text,
                            hasAns ? myAns.AnswerText : null,
                            mq.CorrectAnswerText,
                            mq.Explanation));
                    }
                }
            }

            return new DuelRoomSnapshot(
                room.RoomCode,
                viewStatus,
                room.Mode,
                room.MaxPlayers,
                room.QuizSetId,
                room.QuizTitle,
                room.QuizSubject,
                room.HostUserId,
                myUserId == room.HostUserId,
                justBecameHost,
                justBecameHost ? room.PreviousHostName : null,
                myUserId,
                me.Ready,
                room.MissedUserIds.Contains(myUserId),
                room.CurrentIndex,
                room.Questions.Count,
                secondsLeft,
                room.PhaseTotalSeconds,
                elapsedMs,
                phaseTotalMs,
                room.StealStage,
                room.RoundStep,
                room.BuzzedUserId,
                isRevealed,
                revealLeft,
                room.RoundBanner,
                mySub is not null,
                isRevealed ? mySub?.IsCorrect : null,
                mySub?.ChoiceId,
                mySub?.Text,
                canStart,
                blocker,
                waitingRematch.Count,
                waitingRematch,
                qSnap,
                players,
                room.DbRoomId,
                room.SubjectId,
                room.SubjectName,
                room.RequestedQuestionCount,
                myAnsweredCount,
                myMissed,
                room.SubjectSource,
                room.SubjectColor,
                room.RecentEmotes.Where(e => (now - e.SentAtUtc).TotalSeconds <= 12).ToList());
        }
    }

    // -----------------------------------------------------------------------
    // Background Pacing & Timer Loop (200ms resolution)
    // -----------------------------------------------------------------------

    private async Task TickRoomsAsync()
    {
        if (Interlocked.Exchange(ref _tickBusy, 1) == 1) return;

        try
        {
            var now = DateTime.UtcNow;
            var toNotify = new List<string>();
            var finishedRooms = new List<(int DbRoomId, List<(string UserId, string OutcomeCode)> Outcomes)>();
            var staleCutoff = now.AddHours(-2);

            foreach (var kv in _rooms)
            {
                var room = kv.Value;
                bool notify = false;

                lock (room.Sync)
                {
                    if (room.LastActivityUtc < staleCutoff)
                    {
                        _rooms.TryRemove(kv.Key, out _);
                        continue;
                    }

                    if (room.Status != "playing") continue;

                    switch (room.RoundStep)
                    {
                        case DuelRoundStep.Answering:
                            if (now >= room.PhaseDeadlineUtc)
                            {
                                if (room.Mode == "race")
                                {
                                    StartSuspenseLocked(room, "⏰ Time's up!");
                                    notify = true;
                                }
                                else if (room.StealStage == DuelStealStage.Open)
                                {
                                    StartSuspenseLocked(room, "⏰ Nobody buzzed in time!");
                                    notify = true;
                                }
                                else if (room.StealStage is DuelStealStage.Answering or DuelStealStage.StealAnswering)
                                {
                                    var timedOutName = "Player";
                                    if (!string.IsNullOrEmpty(room.BuzzedUserId))
                                    {
                                        room.MissedUserIds.Add(room.BuzzedUserId);
                                        timedOutName = room.Players.FirstOrDefault(p => p.UserId == room.BuzzedUserId)?.DisplayName ?? "Player";
                                    }
                                    AdvanceAfterStealMissLocked(room, $"⏰ {timedOutName} ran out of time! Opponents can STEAL!");
                                    notify = true;
                                }
                                else
                                {
                                    StartSuspenseLocked(room, "⏰ Nobody stole the question!");
                                    notify = true;
                                }
                            }
                            else
                            {
                                var sec = Math.Max(0, (int)Math.Ceiling((room.PhaseDeadlineUtc - now).TotalSeconds));
                                if (sec != room.LastBroadcastSecond)
                                {
                                    room.LastBroadcastSecond = sec;
                                    notify = true;
                                }
                            }
                            break;

                        case DuelRoundStep.Suspense:
                            if (now >= room.StepDeadlineUtc)
                            {
                                room.RoundStep = DuelRoundStep.Revealing;
                                room.RoundBanner = room.PendingResolveBanner;
                                room.StepDeadlineUtc = now.AddMilliseconds(RevealHoldMs);
                                room.LastBroadcastSecond = -1;
                                notify = true;
                            }
                            break;

                        case DuelRoundStep.Revealing:
                            if (now >= room.StepDeadlineUtc)
                            {
                                room.RoundStep = DuelRoundStep.Countdown;
                                room.StepDeadlineUtc = now.AddSeconds(CountdownSeconds);
                                room.LastBroadcastSecond = CountdownSeconds;
                                notify = true;
                            }
                            break;

                        case DuelRoundStep.Countdown:
                            if (now >= room.StepDeadlineUtc)
                            {
                                room.CurrentIndex++;
                                if (room.CurrentIndex >= room.Questions.Count)
                                {
                                    FinishMatchLocked(room);
                                    finishedRooms.Add((room.DbRoomId, ComputeOutcomesLocked(room)));
                                }
                                else
                                {
                                    BeginQuestionLocked(room);
                                }
                                notify = true;
                            }
                            else
                            {
                                var sec = Math.Max(1, (int)Math.Ceiling((room.StepDeadlineUtc - now).TotalSeconds));
                                if (sec != room.LastBroadcastSecond)
                                {
                                    room.LastBroadcastSecond = sec;
                                    notify = true;
                                }
                            }
                            break;
                    }
                }

                if (notify) toNotify.Add(kv.Key);
            }

            foreach (var code in toNotify)
                NotifyRoom(code);

            foreach (var (dbId, outcomes) in finishedRooms)
                await FinalizeRoomInDbAsync(dbId, outcomes);
        }
        finally
        {
            Interlocked.Exchange(ref _tickBusy, 0);
        }
    }

    // -----------------------------------------------------------------------
    // State Helpers (must be called under lock (room.Sync))
    // -----------------------------------------------------------------------

    private static (bool CanStart, string? Blocker) CheckCanStartLocked(LiveDuelRoom room)
    {
        if (room.Questions.Count == 0)
            return (false, "Pick a subject with Multiple Choice questions first.");

        if (room.Players.Count < 2)
            return (false, "Add an opponent to play.");

        if (room.Status == "finished")
        {
            var stillOnPodium = room.Players.Where(p => !p.InRematchLobby).ToList();
            if (stillOnPodium.Count > 0)
                return (false, $"Waiting for {stillOnPodium[0].DisplayName} to click Rematch (or leave).");
        }

        var unreadyNonHost = room.Players.Where(p => p.UserId != room.HostUserId && !p.Ready).ToList();
        if (unreadyNonHost.Count > 0)
            return (false, $"Waiting for {unreadyNonHost[0].DisplayName} to mark Ready.");

        return (true, null);
    }

    private static void BeginQuestionLocked(LiveDuelRoom room)
    {
        room.QuestionsSeenCount = Math.Max(room.QuestionsSeenCount, room.CurrentIndex + 1);
        room.RoundAnswers.Clear();
        room.MissedUserIds.Clear();
        room.RoundStep = DuelRoundStep.Answering;
        room.RoundBanner = null;
        room.PendingResolveBanner = null;
        room.BuzzedUserId = null;
        room.PhaseStartedUtc = DateTime.UtcNow;
        room.LastBroadcastSecond = -1;

        if (room.Mode == "steal")
        {
            room.StealStage = DuelStealStage.Open;
            room.PhaseTotalSeconds = BuzzOpenSeconds;
            room.PhaseDeadlineUtc = room.PhaseStartedUtc.AddSeconds(BuzzOpenSeconds);
        }
        else
        {
            room.StealStage = DuelStealStage.None;
            room.PhaseTotalSeconds = RaceSeconds;
            room.PhaseDeadlineUtc = room.PhaseStartedUtc.AddSeconds(RaceSeconds);
        }
    }

    private static void AdvanceAfterStealMissLocked(LiveDuelRoom room, string stealBanner)
    {
        var remainingEligible = room.Players.Any(p => !room.MissedUserIds.Contains(p.UserId));
        if (!remainingEligible)
        {
            StartSuspenseLocked(room, "Nobody got this question!");
            return;
        }

        room.BuzzedUserId = null;
        room.StealStage = DuelStealStage.StealOpen;
        room.PhaseTotalSeconds = StealOpenSeconds;
        room.PhaseStartedUtc = DateTime.UtcNow;
        room.PhaseDeadlineUtc = room.PhaseStartedUtc.AddSeconds(StealOpenSeconds);
        room.LastBroadcastSecond = -1;
        room.RoundBanner = stealBanner;
    }

    private static void StartSuspenseLocked(LiveDuelRoom room, string resolveBanner)
    {
        room.RoundStep = DuelRoundStep.Suspense;
        room.PendingResolveBanner = resolveBanner;
        room.RoundBanner = "🔒 Locking in answers...";
        room.BuzzedUserId = null;
        if (room.Mode == "steal")
            room.StealStage = DuelStealStage.Resolved;
        room.StepDeadlineUtc = DateTime.UtcNow.AddMilliseconds(SuspenseMs);
        room.LastBroadcastSecond = -1;
    }

    private static void FinishMatchLocked(LiveDuelRoom room)
    {
        room.Status = "finished";
        room.RematchRoomCreated = false;
        room.RoundStep = DuelRoundStep.Answering;
        room.BuzzedUserId = null;
        room.LastActivityUtc = DateTime.UtcNow;
        foreach (var p in room.Players)
            p.InRematchLobby = false;
    }

    private static List<(string UserId, string OutcomeCode)> ComputeOutcomesLocked(LiveDuelRoom room)
    {
        var maxScore = room.Players.Count > 0 ? room.Players.Max(p => p.Score) : 0;
        var winners = room.Players.Count(p => p.Score == maxScore);

        return room.Players.Select(p =>
        {
            if (p.Score == maxScore)
                return (p.UserId, winners > 1 ? "TIE" : "WIN");
            var rank = 1 + room.Players.Count(other => other.Score > p.Score);
            return (p.UserId, $"L{rank}");
        }).ToList();
    }

    // -----------------------------------------------------------------------
    // Clue & Normalization
    // -----------------------------------------------------------------------

    private static string BuildInitialClue(string answer)
    {
        var trimmed = (answer ?? "").Trim();
        var sb = new StringBuilder();
        var pos = 0;

        foreach (var ch in trimmed)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(pos == 0 ? ch : '_');
                pos++;
            }
            else
            {
                sb.Append(ch);
                if (char.IsWhiteSpace(ch) || ch == '-') pos = 0;
            }
        }
        return sb.ToString();
    }

    private static string Norm(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder();
        foreach (var ch in s.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }
        return string.Join(' ', sb.ToString().ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string NormalizeCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return new string(raw.Trim().ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
    }

    // -----------------------------------------------------------------------
    // Database Load, Persistence & Rolling 5-Match Auto-Pruning
    // -----------------------------------------------------------------------

    private async Task<(int QuizSetId, string Title, string? Subject, List<LiveDuelQuestion> Questions)?> LoadQuizForDuelAsync(
        string hostUserId, int quizSetId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var qs = await db.QuestionSets
            .AsNoTracking()
            .Include(x => x.Topic).ThenInclude(t => t!.Subject)
            .Include(x => x.Questions).ThenInclude(q => q.Choices)
            .FirstOrDefaultAsync(x => x.Id == quizSetId && x.CreatedByUserId == hostUserId);

        if (qs is null) return null;

        var questions = new List<LiveDuelQuestion>();
        foreach (var q in qs.Questions.OrderBy(x => x.Id))
        {
            var correct = q.Choices.FirstOrDefault(c => c.IsCorrect);
            if (correct is null) continue;

            var choices = q.Type == QuestionType.Identification
                ? new List<LiveDuelChoice>()
                : q.Choices.OrderBy(c => c.Id)
                    .Select(c => new LiveDuelChoice { Id = c.Id, Text = c.Text, IsCorrect = c.IsCorrect })
                    .ToList();

            if (q.Type != QuestionType.Identification && choices.Count < 2)
                continue;

            questions.Add(new LiveDuelQuestion
            {
                QuestionId = q.Id,
                Text = q.Text,
                Explanation = q.Explanation,
                Type = q.Type == QuestionType.Identification ? QuestionType.Identification : QuestionType.MultipleChoice,
                Choices = choices,
                CorrectChoiceId = correct.Id,
                CorrectAnswerText = correct.Text,
                ClueText = q.Type == QuestionType.Identification ? BuildInitialClue(correct.Text) : null
            });
        }

        if (questions.Count == 0) return null;
        return (qs.Id, qs.Title, qs.Topic?.Subject?.Name, questions);
    }

    private async Task<(int SubjectId, string SubjectName, string SubjectColor, string Source, List<LiveDuelQuestion> Questions)?> LoadSubjectPoolForDuelAsync(
        string hostUserId, int subjectId, int questionCount, string? preferredSource = null)
    {
        questionCount = Math.Clamp(questionCount, 1, 50);
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var subjMeta = await db.Subjects
            .AsNoTracking()
            .Where(s => s.Id == subjectId)
            .Select(s => new { s.Name, s.Color })
            .FirstOrDefaultAsync();

        if (subjMeta is null || string.IsNullOrWhiteSpace(subjMeta.Name)) return null;
        var subjectName = subjMeta.Name;
        var subjectColor = string.IsNullOrWhiteSpace(subjMeta.Color) ? "#2F81F7" : subjMeta.Color!;
        var resolvedSource = string.Equals(preferredSource, "community", StringComparison.OrdinalIgnoreCase) ? "community" : "mine";

        List<Question> mcQuestions = new();

        if (resolvedSource != "community")
        {
            mcQuestions = await db.Questions
                .AsNoTracking()
                .Include(q => q.Choices)
                .Where(q => q.QuestionSet != null
                            && q.QuestionSet.CreatedByUserId == hostUserId
                            && q.Topic != null
                            && q.Topic.SubjectId == subjectId
                            && q.Type == QuestionType.MultipleChoice)
                .ToListAsync();
        }

        if (mcQuestions.Count == 0)
        {
            var publicOwnerIds = await db.Users
                .AsNoTracking()
                .Where(u => !u.IsGuestAccount && u.IsLibraryPublic)
                .Select(u => u.Id)
                .ToListAsync();

            if (publicOwnerIds.Count > 0)
            {
                var rawComm = await db.Questions
                    .AsNoTracking()
                    .Include(q => q.Choices)
                    .Include(q => q.QuestionSet)
                    .Where(q => q.QuestionSet != null
                                && q.QuestionSet.CreatedByUserId != null
                                && publicOwnerIds.Contains(q.QuestionSet.CreatedByUserId)
                                && q.Topic != null
                                && q.Topic.SubjectId == subjectId
                                && q.Type == QuestionType.MultipleChoice)
                    .ToListAsync();

                mcQuestions = rawComm
                    .Where(q => q.QuestionSet is not null && !SocialService.IsClonedDescription(q.QuestionSet.Description))
                    .ToList();

                if (mcQuestions.Count > 0)
                    resolvedSource = "community";
            }
        }

        var valid = new List<LiveDuelQuestion>();
        foreach (var q in mcQuestions)
        {
            var correct = q.Choices.FirstOrDefault(c => c.IsCorrect);
            if (correct is null) continue;

            var choices = q.Choices
                .OrderBy(c => c.Id)
                .Select(c => new LiveDuelChoice { Id = c.Id, Text = c.Text, IsCorrect = c.IsCorrect })
                .ToList();
            if (choices.Count < 2) continue;

            valid.Add(new LiveDuelQuestion
            {
                QuestionId = q.Id,
                Text = q.Text,
                Explanation = q.Explanation,
                Type = QuestionType.MultipleChoice,
                Choices = choices,
                CorrectChoiceId = correct.Id,
                CorrectAnswerText = correct.Text,
                ClueText = null
            });
        }

        if (valid.Count == 0) return null;

        for (int i = valid.Count - 1; i > 0; i--)
        {
            int j = Random.Shared.Next(i + 1);
            (valid[i], valid[j]) = (valid[j], valid[i]);
        }

        return (subjectId, subjectName, subjectColor, resolvedSource, valid.Take(Math.Min(questionCount, valid.Count)).ToList());
    }

    private async Task<(string Name, string AvatarEmoji)?> LoadPlayerInfoAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var u = await db.Users.AsNoTracking()
            .Where(x => x.Id == userId)
            .Select(x => new { x.Nickname, x.FullName, x.UserName, x.AvatarUrl })
            .FirstOrDefaultAsync();

        if (u is null) return null;

        var name = !string.IsNullOrWhiteSpace(u.Nickname) ? u.Nickname!
                 : !string.IsNullOrWhiteSpace(u.FullName) ? u.FullName!
                 : (u.UserName ?? "Player");
        var emoji = ProfileOptions.FindAvatar(u.AvatarUrl)?.Emoji ?? "🦉";
        return (name, emoji);
    }

    private async Task<string> GenerateUniqueRoomCodeAsync()
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        for (int attempt = 0; attempt < 20; attempt++)
        {
            var chars = new char[6];
            for (int i = 0; i < chars.Length; i++)
                chars[i] = CodeAlphabet[Random.Shared.Next(CodeAlphabet.Length)];

            var code = new string(chars);
            if (_rooms.ContainsKey(code)) continue;

            var existsOpen = await db.DuelRooms.AsNoTracking()
                .AnyAsync(r => r.RoomCode == code && r.Status != "finished");
            if (!existsOpen) return code;
        }
        return Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
    }

    private async Task<int> CreateDbRoomAndHostAsync(
        string code,
        string hostUserId,
        int maxPlayers,
        string mode,
        int? subjectId = null,
        string? subjectName = null,
        int questionCount = 10)
    {
        var roomId = await CreateDbRoomOnlyAsync(code, hostUserId, maxPlayers, mode, subjectId, subjectName, questionCount);
        if (roomId > 0)
            await UpsertDbPlayerAsync(roomId, code, hostUserId, "FFA", ready: false, score: 0);
        return roomId;
    }

    private async Task<int> CreateDbRoomOnlyAsync(
        string code,
        string hostUserId,
        int maxPlayers,
        string mode,
        int? subjectId = null,
        string? subjectName = null,
        int questionCount = 10)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var entity = new DuelRoom
            {
                RoomCode = code,
                HostUserId = hostUserId,
                MaxPlayers = maxPlayers,
                Mode = mode,
                Status = "lobby",
                SubjectId = subjectId,
                SubjectName = subjectName,
                QuestionCount = Math.Max(1, questionCount),
                CreatedAtUtc = DateTime.UtcNow
            };
            db.DuelRooms.Add(entity);
            SetShadowPropIfMapped(db, entity, "HostUserId1", hostUserId);
            await db.SaveChangesAsync();
            return entity.Id;
        }
        catch
        {
            return 0;
        }
    }

    private async Task UpsertDbPlayerAsync(int dbRoomId, string code, string userId, string team, bool ready, int score)
    {
        if (dbRoomId <= 0) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var existing = await db.DuelPlayers
                .FirstOrDefaultAsync(p => p.DuelRoomId == dbRoomId && p.UserId == userId);

            if (existing is not null)
            {
                existing.Team = team;
                existing.Ready = ready;
                existing.Score = score;
            }
            else
            {
                var dp = new DuelPlayer
                {
                    UserId = userId,
                    DuelRoomId = dbRoomId,
                    DuelRoomCode = code,
                    Team = team,
                    Ready = ready,
                    Score = score
                };
                db.DuelPlayers.Add(dp);
                SetShadowPropIfMapped(db, dp, "UserId1", userId);
                SetShadowPropIfMapped(db, dp, "DuelRoomId1", dbRoomId);
            }
            await db.SaveChangesAsync();
        }
        catch { }
    }

    private async Task RemoveDbPlayerAsync(int dbRoomId, string userId)
    {
        if (dbRoomId <= 0) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.DuelPlayers
                .Where(p => p.DuelRoomId == dbRoomId && p.UserId == userId)
                .ExecuteDeleteAsync();
        }
        catch { }
    }

    private async Task UpdateDbRoomStatusAsync(int dbRoomId, string status)
    {
        if (dbRoomId <= 0) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var r = await db.DuelRooms.FirstOrDefaultAsync(x => x.Id == dbRoomId);
            if (r is not null)
            {
                r.Status = status;
                await db.SaveChangesAsync();
            }
        }
        catch { }
    }

    /// <summary>
    /// Marks DuelRoom finished, stamps each participant's final Outcome into DuelPlayer.Team,
    /// and auto-prunes finished records past each user's 5 newest matches.
    /// </summary>
    private async Task FinalizeRoomInDbAsync(int dbRoomId, List<(string UserId, string OutcomeCode)>? outcomes)
    {
        if (dbRoomId <= 0) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var r = await db.DuelRooms.FirstOrDefaultAsync(x => x.Id == dbRoomId);
            if (r is not null)
                r.Status = "finished";

            if (outcomes is { Count: > 0 })
            {
                var dps = await db.DuelPlayers.Where(dp => dp.DuelRoomId == dbRoomId).ToListAsync();
                foreach (var dp in dps)
                {
                    var match = outcomes.FirstOrDefault(o => o.UserId == dp.UserId);
                    if (!string.IsNullOrEmpty(match.OutcomeCode))
                        dp.Team = match.OutcomeCode;
                }
            }

            await db.SaveChangesAsync();

            // Auto-prune 6th+ oldest finished matches for each participant
            if (outcomes is { Count: > 0 })
            {
                foreach (var (userId, _) in outcomes)
                {
                    var oldRoomIds = await db.DuelPlayers
                        .AsNoTracking()
                        .Where(dp => dp.UserId == userId && dp.DuelRoom.Status == "finished")
                        .OrderByDescending(dp => dp.DuelRoomId)
                        .Skip(MaxStoredMatchesPerUser)
                        .Select(dp => dp.DuelRoomId)
                        .ToListAsync();

                    if (oldRoomIds.Count > 0)
                    {
                        await db.DuelAnswers
                            .Where(da => da.UserId == userId && oldRoomIds.Contains(da.DuelRoomId))
                            .ExecuteDeleteAsync();

                        await db.DuelPlayers
                            .Where(dp => dp.UserId == userId && oldRoomIds.Contains(dp.DuelRoomId))
                            .ExecuteDeleteAsync();

                        // Clean up orphaned rooms older than 24h so today's DailyDuelRoomLimit host count stays accurate
                        var roomPruneCutoff = DateTime.UtcNow.AddHours(-24);
                        foreach (var oldId in oldRoomIds)
                        {
                            var stillUsed = await db.DuelPlayers.AsNoTracking().AnyAsync(dp => dp.DuelRoomId == oldId);
                            if (!stillUsed)
                                await db.DuelRooms.Where(dr => dr.Id == oldId && dr.CreatedAtUtc < roomPruneCutoff).ExecuteDeleteAsync();
                        }
                    }
                }
            }
        }
        catch { }
    }

    private async Task UpdateDbRoomHostAsync(int dbRoomId, string hostUserId)
    {
        if (dbRoomId <= 0) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var r = await db.DuelRooms.FirstOrDefaultAsync(x => x.Id == dbRoomId);
            if (r is not null)
            {
                r.HostUserId = hostUserId;
                SetShadowPropIfMapped(db, r, "HostUserId1", hostUserId);
                await db.SaveChangesAsync();
            }
        }
        catch { }
    }

    private async Task UpdateDbRoomSettingsAsync(
        int dbRoomId,
        int maxPlayers,
        string mode,
        int? subjectId = null,
        string? subjectName = null,
        int? questionCount = null)
    {
        if (dbRoomId <= 0) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var r = await db.DuelRooms.FirstOrDefaultAsync(x => x.Id == dbRoomId);
            if (r is not null)
            {
                r.MaxPlayers = maxPlayers;
                r.Mode = mode;
                r.SubjectId = subjectId;
                r.SubjectName = subjectName;
                if (questionCount.HasValue && questionCount.Value > 0)
                    r.QuestionCount = questionCount.Value;
                await db.SaveChangesAsync();
            }
        }
        catch { }
    }

    public async Task<int> SaveMissedQuestionsToSmartReviewAsync(string userId, IEnumerable<int> questionIds)
    {
        if (string.IsNullOrWhiteSpace(userId)) return 0;
        var ids = questionIds.Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0) return 0;

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var validIds = await db.Questions.AsNoTracking()
            .Where(q => ids.Contains(q.Id))
            .Select(q => q.Id)
            .ToListAsync();

        if (validIds.Count == 0) return 0;

        var existing = await db.ReviewSchedules
            .Where(rs => rs.UserId == userId && validIds.Contains(rs.QuestionId))
            .ToListAsync();

        var existingByQ = existing
            .GroupBy(rs => rs.QuestionId)
            .ToDictionary(g => g.Key, g => g.First());

        var now = DateTime.UtcNow;

        foreach (var qId in validIds)
        {
            if (existingByQ.TryGetValue(qId, out var rs))
            {
                rs.BoxNumber = 1;
                rs.ConsecutiveFastCorrect = 0;
                rs.IntervalDays = 1;
                rs.IsMastered = false;
                rs.LastReviewedAt = now;
                rs.NextReviewDate = now;
            }
            else
            {
                var created = new ReviewSchedule
                {
                    UserId = userId,
                    QuestionId = qId,
                    BoxNumber = 1,
                    ConsecutiveFastCorrect = 0,
                    IntervalDays = 1,
                    IsMastered = false,
                    LastReviewedAt = now,
                    NextReviewDate = now
                };
                db.ReviewSchedules.Add(created);
                SetShadowPropIfMapped(db, created, "UserId1", userId);
                SetShadowPropIfMapped(db, created, "QuestionId1", qId);
            }
        }

        await db.SaveChangesAsync();
        return validIds.Count;
    }

    private async Task SaveDbAnswerAndScoreAsync(
        int dbRoomId, string code, string userId, int questionId,
        int? choiceId, string? text, bool isCorrect, int pointsEarned, int newTotalScore)
    {
        if (dbRoomId <= 0) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var ans = await db.DuelAnswers
                .FirstOrDefaultAsync(a => a.UserId == userId && a.DuelRoomId == dbRoomId && a.QuestionId == questionId);

            if (ans is null)
            {
                ans = new DuelAnswer
                {
                    UserId = userId,
                    DuelRoomId = dbRoomId,
                    QuestionId = questionId,
                    DuelRoomCode = code,
                    SelectedChoiceId = choiceId,
                    AnswerText = text,
                    IsCorrect = isCorrect,
                    PointsEarned = pointsEarned
                };
                db.DuelAnswers.Add(ans);
                SetShadowPropIfMapped(db, ans, "DuelRoomId1", dbRoomId);
                SetShadowPropIfMapped(db, ans, "QuestionId1", questionId);
            }
            else
            {
                ans.SelectedChoiceId = choiceId;
                ans.AnswerText = text;
                ans.IsCorrect = isCorrect;
                ans.PointsEarned = pointsEarned;
            }

            var dp = await db.DuelPlayers
                .FirstOrDefaultAsync(p => p.UserId == userId && p.DuelRoomId == dbRoomId);
            if (dp is not null)
                dp.Score = newTotalScore;

            await db.SaveChangesAsync();
        }
        catch { }
    }

    private static void SetShadowPropIfMapped(ApplicationDbContext db, object entity, string propName, object value)
    {
        var entry = db.Entry(entity);
        if (entry.Metadata.FindProperty(propName) is not null)
            entry.Property(propName).CurrentValue = value;
    }
}