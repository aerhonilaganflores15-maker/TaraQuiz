using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

public sealed record StreakCheckResult(
    int StreakDays,
    int PreviousStreak,
    bool JustIncremented,
    bool IsReset);

public sealed record BadgeItem(
    string Id,
    string Icon,
    string Name,
    string Description,
    string Criteria,
    string Category,
    bool Unlocked,
    int CurrentProgress,
    int TargetProgress)
{
    public int ProgressPct => TargetProgress <= 0
        ? 0
        : Math.Clamp((int)Math.Round(CurrentProgress * 100.0 / TargetProgress), 0, 100);
}

public sealed record XpBreakdown(
    int QuizzesXp,
    int SmartReviewXp,
    int DuelsXp,
    int CreatorXp,
    int BadgesXp)
{
    public int TotalXp => QuizzesXp + SmartReviewXp + DuelsXp + CreatorXp + BadgesXp;
}

public sealed record ProgressSummary(
    string UserId,
    int Level,
    string RankTitle,
    int TotalXp,
    int CurrentLevelXp,
    int XpForNextLevel,
    int LevelProgressPct,
    int StreakDays,
    int QuizzesCompleted,
    double AverageScorePct,
    int TotalCorrectAnswers,
    int PerfectQuizCount,
    int SmartReviewCount,
    int MasteredCardsCount,
    int DuelsPlayed,
    int DuelWins,
    int CreatedQuizzesCount,
    XpBreakdown Breakdown,
    List<BadgeItem> Badges,
    List<BadgeItem> NewlyUnlocked);

public sealed record FeedEventItem(
    string Kind,
    string Icon,
    string Title,
    string Detail,
    DateTime TimestampUtc,
    string PillText,
    string AccentTone);

public sealed record SuggestedLearner(
    string UserId,
    string DisplayName,
    string AvatarEmoji,
    string AvatarBg,
    string Subtitle,
    bool IsPreview);

public sealed record ProfileFeedSnapshot(
    List<FeedEventItem> Events,
    List<SuggestedLearner> Suggestions);

public class ProgressService
{
    private readonly IServiceScopeFactory _scopes;
    private static readonly SemaphoreSlim SeedLock = new(1, 1);
    private static volatile bool _badgesSeeded;

    private sealed record BadgeDef(
        string Id,
        string Icon,
        string NameEn,
        string NamePh,
        string DescEn,
        string DescPh,
        string CriteriaEn,
        string CriteriaPh,
        string Category,
        int Target);

    private static readonly BadgeDef[] Catalog =
    {
        // Quizzes
        new("quiz_1",  "🐣", "First Flight",      "Unang Lipad",
            "Completed your very first quiz!", "Natapos mo ang una mong quiz!",
            "Complete 1 quiz", "Tapusin ang 1 quiz", "Quizzes", 1),
        new("quiz_5",  "📘", "Quiz Regular",      "Regular sa Quiz",
            "Building a steady quiz habit!", "Tuloy-tuloy na ang pag-aaral!",
            "Complete 5 quizzes", "Tapusin ang 5 quiz", "Quizzes", 5),
        new("quiz_15", "📚", "Study Grinder",     "Masipag Mag-review",
            "Fifteen quizzes conquered!", "Labinlimang quiz na ang natapos!",
            "Complete 15 quizzes", "Tapusin ang 15 quiz", "Quizzes", 15),
        new("quiz_30", "🎓", "Quiz Veteran",      "Beterano sa Quiz",
            "Thirty quizzes completed like a pro!", "Tatlumpung quiz na ang na-complete!",
            "Complete 30 quizzes", "Tapusin ang 30 quiz", "Quizzes", 30),
        new("quiz_50", "🏛️", "Century Scholar",   "Iskolar ng TaraQuiz",
            "Fifty quizzes finished — true dedication!", "Limampung quiz na ang natapos!",
            "Complete 50 quizzes", "Tapusin ang 50 quiz", "Quizzes", 50),

        // Accuracy
        new("acc_90",    "🎯", "Sharp Shooter",  "Asintado",
            "Scored 90% or higher on a quiz.", "Nakakuha ng 90% pataas sa quiz.",
            "Score 90%+ on a quiz", "Makakuha ng 90%+ sa quiz", "Accuracy", 1),
        new("acc_100",   "💯", "Perfectionist",  "Perpekto",
            "Aced a quiz with a 100% score!", "Naka-100% perfect score sa quiz!",
            "Score 100% on a quiz", "Makakuha ng 100% sa quiz", "Accuracy", 1),
        new("acc_100_3", "🌟", "Triple Ace",     "Tatlong Perpekto",
            "Scored 100% on three quizzes!", "Tatlong quiz na ang na-perfect!",
            "Score 100% on 3 quizzes", "3 quiz na 100% score", "Accuracy", 3),
        new("ans_100",   "✍️", "Hundred Club",   "Isang Daan",
            "Answered 100 questions correctly!", "Nakapagtama ng 100 tanong!",
            "100 correct answers", "100 tamang sagot", "Accuracy", 100),

        // Streaks
        new("streak_1",  "✨", "Day One Spark",       "Unang Siklab",
            "Started your daily TaraQuiz streak!", "Sinimulan ang araw-araw na streak!",
            "Reach a 1-day streak", "Umabot sa 1-day streak", "Streak", 1),
        new("streak_3",  "🔥", "3-Day Flame",         "Tatlong Araw na Apoy",
            "Kept the fire burning for 3 days straight!", "Tuloy-tuloy ng 3 araw!",
            "Reach a 3-day streak", "Umabot sa 3-day streak", "Streak", 3),
        new("streak_7",  "🌋", "7-Day Firestorm",     "Isang Linggong Apoy",
            "A full week of daily logins!", "Isang buong linggong tuloy-tuloy!",
            "Reach a 7-day streak", "Umabot sa 7-day streak", "Streak", 7),
        new("streak_14", "⚡", "14-Day Unstoppable",  "Dalawang Linggong Lakas",
            "Two straight weeks without missing a beat!", "Dalawang linggong walang mintis!",
            "Reach a 14-day streak", "Umabot sa 14-day streak", "Streak", 14),
        new("streak_30", "☄️", "30-Day Legend",       "Alamat ng Streak",
            "Thirty legendary days of consistency!", "Tatlumpung araw na walang patid!",
            "Reach a 30-day streak", "Umabot sa 30-day streak", "Streak", 30),

        // Smart Review
        new("rev_5",         "🧠", "Memory Apprentice",   "Sanay sa Memorya",
            "Reviewed 5 cards in Smart Review.", "Nakapag-review ng 5 cards sa Smart Review.",
            "Review 5 Smart Review cards", "Mag-review ng 5 cards", "Smart Review", 5),
        new("rev_master_10", "💎", "Memory Builder",      "Matibay ang Memorya",
            "Mastered 10 Smart Review cards!", "Na-master ang 10 cards sa Smart Review!",
            "Master 10 cards", "Mag-master ng 10 cards", "Smart Review", 10),
        new("rev_master_25", "🔮", "Leitner Grandmaster", "Grandmaster ng Review",
            "Mastered 25 Smart Review cards!", "Na-master ang 25 cards sa Smart Review!",
            "Master 25 cards", "Mag-master ng 25 cards", "Smart Review", 25),

        // Duels
        new("duel_play_5", "🥊", "Arena Contender", "Manlalaro sa Arena",
            "Fought in 5 live Duel matches!", "Lumaban sa 5 live Duel matches!",
            "Play 5 Duels", "Maglaro ng 5 Duels", "Duels", 5),
        new("duel_win_1",  "⚔️", "First Victory",   "Unang Panalo",
            "Claimed your first live Duel win!", "Nakuha ang una mong panalo sa Duel!",
            "Win 1 Duel", "Manalo ng 1 Duel", "Duels", 1),
        new("duel_win_5",  "🏆", "Arena Champion",  "Kampeon ng Arena",
            "Won 5 live Duel matches!", "Nanalo ng 5 live Duel matches!",
            "Win 5 Duels", "Manalo ng 5 Duels", "Duels", 5),

        // Creator
        new("create_1", "🛠️", "Quiz Crafter",      "Tagagawa ng Quiz",
            "Created your first custom quiz!", "Gumawa ng una mong sariling quiz!",
            "Create 1 quiz", "Gumawa ng 1 quiz", "Creator", 1),
        new("create_5", "🏗️", "Library Architect", "Arkitekto ng Library",
            "Built 5 custom or AI quizzes!", "Nakagawa ng 5 quiz sa library!",
            "Create 5 quizzes", "Gumawa ng 5 quiz", "Creator", 5)
    };

    public ProgressService(IServiceScopeFactory scopes) => _scopes = scopes;

    // ------------------------------------------------------------------
    // LOGIN / DASHBOARD STREAK ENGINE
    // ------------------------------------------------------------------
    public async Task<StreakCheckResult> CheckLoginStreakAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new StreakCheckResult(0, 0, false, false);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null || user.IsGuestAccount)
            return new StreakCheckResult(0, 0, false, false);

        var tz = ResolveZone(user.TimeZone);
        var nowUtc = DateTime.UtcNow;
        var todayLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz).Date;
        var lastUtc = DateTime.SpecifyKind(user.LastActivity, DateTimeKind.Utc);
        var lastLocal = TimeZoneInfo.ConvertTimeFromUtc(lastUtc, tz).Date;

        int prev = user.StreakDays;

        // First-ever login or streak was 0 -> start at 1 Day Streak!
        if (user.StreakDays <= 0)
        {
            user.StreakDays = 1;
            user.LastActivity = nowUtc;
            await db.SaveChangesAsync();
            await EvaluateAndGrantBadgesAsync(db, userId);
            return new StreakCheckResult(1, prev, JustIncremented: true, IsReset: false);
        }

        if (lastLocal == todayLocal)
        {
            // Already claimed today's login streak -> no animation replay
            return new StreakCheckResult(user.StreakDays, prev, JustIncremented: false, IsReset: false);
        }

        if (lastLocal == todayLocal.AddDays(-1))
        {
            // Consecutive day at/after midnight reset!
            user.StreakDays += 1;
            user.LastActivity = nowUtc;
            await db.SaveChangesAsync();
            await EvaluateAndGrantBadgesAsync(db, userId);
            return new StreakCheckResult(user.StreakDays, prev, JustIncremented: true, IsReset: false);
        }

        // Missed at least one full day -> reset to 1 Day Streak!
        user.StreakDays = 1;
        user.LastActivity = nowUtc;
        await db.SaveChangesAsync();
        await EvaluateAndGrantBadgesAsync(db, userId);
        return new StreakCheckResult(1, prev, JustIncremented: true, IsReset: true);
    }

    // ------------------------------------------------------------------
    // XP, HIGHER LEVELS & BADGE EVALUATION
    // ------------------------------------------------------------------
    public async Task<ProgressSummary> GetSummaryAsync(string userId, bool isFilipino = false)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        await EnsureBadgesSeededAsync(db);

        var stats = await GatherStatsAsync(db, userId);
        var newlyUnlockedIds = await GrantMissingBadgesAsync(db, userId, stats);

        var earnedIds = await db.UserBadges.AsNoTracking()
            .Where(ub => ub.UserId == userId)
            .Select(ub => ub.BadgeId)
            .ToHashSetAsync();

        var breakdown = new XpBreakdown(
            QuizzesXp: stats.QuizXp,
            SmartReviewXp: stats.SmartReviewCount * 8 + stats.MasteredCardsCount * 20,
            DuelsXp: stats.DuelsXp,
            CreatorXp: stats.CreatedQuizzesCount * 25,
            BadgesXp: earnedIds.Count * 30);

        var (level, curXp, nextXp, pct) = ComputeLevel(breakdown.TotalXp);

        var badgeItems = Catalog.Select(def =>
        {
            var cur = GetCurrentMetric(def.Id, stats);
            var unlocked = earnedIds.Contains(def.Id) || cur >= def.Target;
            return new BadgeItem(
                Id: def.Id,
                Icon: def.Icon,
                Name: isFilipino ? def.NamePh : def.NameEn,
                Description: isFilipino ? def.DescPh : def.DescEn,
                Criteria: isFilipino ? def.CriteriaPh : def.CriteriaEn,
                Category: def.Category,
                Unlocked: unlocked,
                CurrentProgress: unlocked ? def.Target : Math.Min(cur, def.Target),
                TargetProgress: def.Target);
        }).ToList();

        var newBadgeItems = badgeItems.Where(b => newlyUnlockedIds.Contains(b.Id)).ToList();

        return new ProgressSummary(
            UserId: userId,
            Level: level,
            RankTitle: GetRankTitle(level, isFilipino),
            TotalXp: breakdown.TotalXp,
            CurrentLevelXp: curXp,
            XpForNextLevel: nextXp,
            LevelProgressPct: pct,
            StreakDays: stats.StreakDays,
            QuizzesCompleted: stats.QuizzesCompleted,
            AverageScorePct: stats.AverageScorePct,
            TotalCorrectAnswers: stats.TotalCorrectAnswers,
            PerfectQuizCount: stats.PerfectQuizCount,
            SmartReviewCount: stats.SmartReviewCount,
            MasteredCardsCount: stats.MasteredCardsCount,
            DuelsPlayed: stats.DuelsPlayed,
            DuelWins: stats.DuelWins,
            CreatedQuizzesCount: stats.CreatedQuizzesCount,
            Breakdown: breakdown,
            Badges: badgeItems,
            NewlyUnlocked: newBadgeItems);
    }

    public async Task<List<BadgeItem>> EvaluateBadgesAsync(string userId, bool isFilipino = false)
    {
        if (string.IsNullOrWhiteSpace(userId)) return new();
        var summary = await GetSummaryAsync(userId, isFilipino);
        return summary.NewlyUnlocked;
    }

    // ------------------------------------------------------------------
    // PROFILE FEED & SUGGESTIONS ("People You May Know")
    // ------------------------------------------------------------------
    public async Task<ProfileFeedSnapshot> GetFeedAsync(string userId, bool isFilipino = false)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        await EnsureBadgesSeededAsync(db);
        var stats = await GatherStatsAsync(db, userId);
        await GrantMissingBadgesAsync(db, userId, stats);

        var events = new List<FeedEventItem>();

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.StreakDays, u.LastActivity })
            .FirstOrDefaultAsync();

        // 1. Streak activity post
        if (user is not null && user.StreakDays > 0)
        {
            events.Add(new FeedEventItem(
                Kind: "streak",
                Icon: "🔥",
                Title: isFilipino
                    ? $"Naabot ang {user.StreakDays}-day login streak!"
                    : $"Reached a {user.StreakDays}-day login streak!",
                Detail: isFilipino
                    ? "Tuloy-tuloy ang apoy sa TaraQuiz!"
                    : "Keeping the daily fire alive on TaraQuiz!",
                TimestampUtc: DateTime.SpecifyKind(user.LastActivity, DateTimeKind.Utc),
                PillText: $"{user.StreakDays}d streak",
                AccentTone: "amber"));
        }

        // 2. Quiz completions + chronological level-ups
        var attempts = await db.Attempts.AsNoTracking()
            .Where(a => a.UserId == userId && a.IsCompleted && a.CompletedAt != null)
            .OrderBy(a => a.CompletedAt)
            .Select(a => new
            {
                a.Id,
                Score = a.Score,
                CompletedAt = a.CompletedAt!.Value,
                QuizTitle = a.QuestionSet != null ? a.QuestionSet.Title : "Quiz",
                CorrectCount = a.Answers.Count(ans => ans.IsCorrect)
            })
            .ToListAsync();

        int runningXp = 0;
        int runningLevel = 1;

        foreach (var a in attempts)
        {
            int gained = 25 + (a.CorrectCount * 3) + (a.Score >= 100m ? 30 : a.Score >= 80m ? 15 : 0);
            runningXp += gained;

            var scorePct = Math.Round(a.Score);
            events.Add(new FeedEventItem(
                Kind: "quiz",
                Icon: a.Score >= 100m ? "💯" : a.Score >= 80m ? "🎯" : "📘",
                Title: isFilipino
                    ? $"Natapos ang \"{a.QuizTitle}\" ({scorePct}%)"
                    : $"Finished \"{a.QuizTitle}\" with {scorePct}%",
                Detail: isFilipino
                    ? $"{a.CorrectCount} tamang sagot · +{gained} XP"
                    : $"{a.CorrectCount} correct answers · +{gained} XP earned",
                TimestampUtc: DateTime.SpecifyKind(a.CompletedAt, DateTimeKind.Utc),
                PillText: $"+{gained} XP",
                AccentTone: a.Score >= 90m ? "emerald" : "teal"));

            var (newLvl, _, _, _) = ComputeLevel(runningXp);
            if (newLvl > runningLevel)
            {
                runningLevel = newLvl;
                events.Add(new FeedEventItem(
                    Kind: "levelup",
                    Icon: "⚡",
                    Title: isFilipino
                        ? $"Nag-level up sa Level {newLvl}!"
                        : $"Leveled up to Level {newLvl}!",
                    Detail: $"{GetRankTitle(newLvl, isFilipino)} · {runningXp} XP",
                    TimestampUtc: DateTime.SpecifyKind(a.CompletedAt.AddSeconds(1), DateTimeKind.Utc),
                    PillText: $"Lv {newLvl}",
                    AccentTone: "indigo"));
            }
        }

        // 3. Smart Review mastered cards
        var mastered = await db.ReviewSchedules.AsNoTracking()
            .Where(rs => rs.UserId == userId && (rs.IsMastered || rs.BoxNumber >= 5) && rs.LastReviewedAt != null)
            .OrderByDescending(rs => rs.LastReviewedAt)
            .Take(6)
            .Select(rs => new
            {
                rs.LastReviewedAt,
                QuestionText = rs.Question.QuestionText
            })
            .ToListAsync();

        foreach (var m in mastered)
        {
            var snippet = m.QuestionText.Length > 58 ? m.QuestionText[..58] + "…" : m.QuestionText;
            events.Add(new FeedEventItem(
                Kind: "review",
                Icon: "💎",
                Title: isFilipino ? "Na-master sa Smart Review!" : "Mastered a Smart Review card!",
                Detail: snippet,
                TimestampUtc: DateTime.SpecifyKind(m.LastReviewedAt!.Value, DateTimeKind.Utc),
                PillText: "Box 5",
                AccentTone: "purple"));
        }

        // 4. Duel highlights
        var recentDuels = await db.DuelPlayers.AsNoTracking()
            .Where(dp => dp.UserId == userId && dp.DuelRoom.Status == "finished")
            .OrderByDescending(dp => dp.Id)
            .Take(5)
            .Select(dp => new
            {
                dp.Team,
                dp.Score,
                dp.DuelRoomCode,
                dp.DuelRoom.Mode
            })
            .ToListAsync();

        var duelFallbackTime = user is not null
            ? DateTime.SpecifyKind(user.LastActivity, DateTimeKind.Utc)
            : DateTime.UtcNow;

        for (int i = 0; i < recentDuels.Count; i++)
        {
            var d = recentDuels[i];
            bool won = d.Team == "WIN";
            bool tie = d.Team == "TIE";
            events.Add(new FeedEventItem(
                Kind: "duel",
                Icon: won ? "🏆" : tie ? "🤝" : "⚔️",
                Title: won
                    ? (isFilipino ? $"Nanalo sa Duel Room {d.DuelRoomCode}!" : $"Won Duel in Room {d.DuelRoomCode}!")
                    : tie
                        ? (isFilipino ? $"Tabla sa Duel Room {d.DuelRoomCode}!" : $"Tied Duel in Room {d.DuelRoomCode}!")
                        : (isFilipino ? $"Lumaban sa Duel Room {d.DuelRoomCode}" : $"Competed in Duel Room {d.DuelRoomCode}"),
                Detail: $"{(d.Mode == "steal" ? "🎯 Steal" : "⚡ Race")} · {d.Score} pts",
                TimestampUtc: duelFallbackTime.AddMinutes(-(i + 2)),
                PillText: won ? "+60 XP" : "+20 XP",
                AccentTone: won ? "amber" : "teal"));
        }

        // 5. Earned badges feed posts
        var earnedIds = await db.UserBadges.AsNoTracking()
            .Where(ub => ub.UserId == userId)
            .Select(ub => ub.BadgeId)
            .ToListAsync();

        var badgeBaseTime = attempts.LastOrDefault()?.CompletedAt ?? duelFallbackTime;
        int offset = 0;
        foreach (var bid in earnedIds)
        {
            var def = Catalog.FirstOrDefault(c => c.Id == bid);
            if (def is null) continue;
            offset++;
            events.Add(new FeedEventItem(
                Kind: "badge",
                Icon: def.Icon,
                Title: isFilipino
                    ? $"Nakuha ang badge: {def.NamePh}!"
                    : $"Unlocked badge: {def.NameEn}!",
                Detail: isFilipino ? def.DescPh : def.DescEn,
                TimestampUtc: DateTime.SpecifyKind(badgeBaseTime.AddSeconds(-offset * 5), DateTimeKind.Utc),
                PillText: "+30 XP",
                AccentTone: "emerald"));
        }

        var orderedFeed = events
            .OrderByDescending(e => e.TimestampUtc)
            .Take(25)
            .ToList();

        // 6. People You May Know (real public non-guest accounts + preview cards up to 4)
        var publicUsers = await db.Users.AsNoTracking()
            .Where(u => u.Id != userId && !u.IsGuestAccount && !u.IsProfilePrivate)
            .OrderByDescending(u => u.StreakDays)
            .Take(4)
            .Select(u => new
            {
                u.Id,
                u.Nickname,
                u.FullName,
                u.AvatarUrl,
                u.EducationLevel,
                u.StreakDays
            })
            .ToListAsync();

        var suggestions = new List<SuggestedLearner>();
        foreach (var pu in publicUsers)
        {
            var name = !string.IsNullOrWhiteSpace(pu.Nickname) ? pu.Nickname! : (pu.FullName ?? "Learner");
            var av = ProfileOptions.FindAvatar(pu.AvatarUrl) ?? ProfileOptions.Avatars[0];
            suggestions.Add(new SuggestedLearner(
                UserId: pu.Id,
                DisplayName: name,
                AvatarEmoji: av.Emoji,
                AvatarBg: av.Color,
                Subtitle: pu.StreakDays > 0
                    ? (isFilipino ? $"🔥 {pu.StreakDays}-day streak" : $"🔥 {pu.StreakDays}-day streak")
                    : (isFilipino ? "Aktibong learner" : "Active learner"),
                IsPreview: false));
        }

        if (suggestions.Count < 3)
        {
            var previews = new[]
            {
                new SuggestedLearner("preview-1", "TaraScholar", "🦊", "#fff1e6", isFilipino ? "⚡ Race Mode fan · Preview" : "⚡ Race Mode fan · Preview", true),
                new SuggestedLearner("preview-2", "QuizNinjaPH", "🐼", "#eef2f7", isFilipino ? "🎯 Steal Duelist · Preview" : "🎯 Steal Duelist · Preview", true),
                new SuggestedLearner("preview-3", "StudyOwl99",  "🦄", "#f1e8fb", isFilipino ? "💎 Memory Builder · Preview" : "💎 Memory Builder · Preview", true)
            };
            foreach (var p in previews)
            {
                if (suggestions.Count >= 4) break;
                suggestions.Add(p);
            }
        }

        return new ProfileFeedSnapshot(orderedFeed, suggestions);
    }

    // ------------------------------------------------------------------
    // LEVEL MATH (Levels 1 -> 100+)
    // ------------------------------------------------------------------
    public static int XpForNextStep(int level) => 100 + Math.Max(0, level - 1) * 50;

    public static (int Level, int CurrentLevelXp, int XpForNextLevel, int Pct) ComputeLevel(int totalXp)
    {
        int xpLeft = Math.Max(0, totalXp);
        int level = 1;

        while (level < 100)
        {
            int step = XpForNextStep(level);
            if (xpLeft < step)
            {
                int pct = (int)Math.Clamp(Math.Round(xpLeft * 100.0 / step), 0, 100);
                return (level, xpLeft, step, pct);
            }
            xpLeft -= step;
            level++;
        }

        return (100, xpLeft, XpForNextStep(100), 100);
    }

    public static string GetRankTitle(int level, bool isFilipino) => level switch
    {
        >= 50 => isFilipino ? "👑 Mythic TaraOwl" : "👑 Mythic TaraOwl",
        >= 40 => isFilipino ? "🌟 Grand Sage" : "🌟 Grand Sage",
        >= 30 => isFilipino ? "🏆 Arena Master" : "🏆 Arena Master",
        >= 20 => isFilipino ? "⚔️ Duel Tactician" : "⚔️ Duel Tactician",
        >= 15 => isFilipino ? "⚡ Quick Thinker" : "⚡ Quick Thinker",
        >= 10 => isFilipino ? "📘 Study Scholar" : "📘 Study Scholar",
        >= 5 => isFilipino ? "🦉 Curious Owl" : "🦉 Curious Owl",
        _ => isFilipino ? "🌱 Quiz Sprout" : "🌱 Quiz Sprout"
    };

    // ------------------------------------------------------------------
    // INTERNAL DB HELPERS
    // ------------------------------------------------------------------
    private sealed class RawStats
    {
        public int StreakDays { get; set; }
        public int QuizzesCompleted { get; set; }
        public double AverageScorePct { get; set; }
        public int TotalCorrectAnswers { get; set; }
        public int HighScore90Count { get; set; }
        public int PerfectQuizCount { get; set; }
        public int QuizXp { get; set; }
        public int SmartReviewCount { get; set; }
        public int MasteredCardsCount { get; set; }
        public int DuelsPlayed { get; set; }
        public int DuelWins { get; set; }
        public int DuelsXp { get; set; }
        public int CreatedQuizzesCount { get; set; }
    }

    private static async Task<RawStats> GatherStatsAsync(ApplicationDbContext db, string userId)
    {
        var streak = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.StreakDays)
            .FirstOrDefaultAsync();

        var attempts = await db.Attempts.AsNoTracking()
            .Where(a => a.UserId == userId && a.IsCompleted)
            .Select(a => new
            {
                a.Score,
                Correct = a.Answers.Count(x => x.IsCorrect)
            })
            .ToListAsync();

        int quizXp = 0;
        int totalCorrect = 0;
        int high90 = 0;
        int perfect = 0;
        foreach (var a in attempts)
        {
            totalCorrect += a.Correct;
            if (a.Score >= 90m) high90++;
            if (a.Score >= 100m) perfect++;
            quizXp += 25 + (a.Correct * 3) + (a.Score >= 100m ? 30 : a.Score >= 80m ? 15 : 0);
        }

        double avg = attempts.Count == 0 ? 0 : Math.Round(attempts.Average(a => (double)a.Score), 1);

        var reviews = await db.ReviewSchedules.AsNoTracking()
            .Where(rs => rs.UserId == userId)
            .Select(rs => new { rs.IsMastered, rs.BoxNumber })
            .ToListAsync();

        int mastered = reviews.Count(r => r.IsMastered || r.BoxNumber >= 5);

        var duels = await db.DuelPlayers.AsNoTracking()
            .Where(dp => dp.UserId == userId && dp.DuelRoom.Status == "finished")
            .Select(dp => new { dp.Team, dp.Score })
            .ToListAsync();

        int duelWins = duels.Count(d => d.Team == "WIN");
        int duelTies = duels.Count(d => d.Team == "TIE");
        int duelsXp = duels.Count * 20 + duelWins * 40 + duelTies * 20 + duels.Sum(d => Math.Max(0, d.Score / 50));

        int createdCount = await db.QuestionSets.AsNoTracking()
            .CountAsync(q => q.CreatedByUserId == userId);

        return new RawStats
        {
            StreakDays = streak,
            QuizzesCompleted = attempts.Count,
            AverageScorePct = avg,
            TotalCorrectAnswers = totalCorrect,
            HighScore90Count = high90,
            PerfectQuizCount = perfect,
            QuizXp = quizXp,
            SmartReviewCount = reviews.Count,
            MasteredCardsCount = mastered,
            DuelsPlayed = duels.Count,
            DuelWins = duelWins,
            DuelsXp = duelsXp,
            CreatedQuizzesCount = createdCount
        };
    }

    private static int GetCurrentMetric(string badgeId, RawStats s) => badgeId switch
    {
        "quiz_1" or "quiz_5" or "quiz_15" or "quiz_30" or "quiz_50" => s.QuizzesCompleted,
        "acc_90" => s.HighScore90Count,
        "acc_100" or "acc_100_3" => s.PerfectQuizCount,
        "ans_100" => s.TotalCorrectAnswers,
        "streak_1" or "streak_3" or "streak_7" or "streak_14" or "streak_30" => s.StreakDays,
        "rev_5" => s.SmartReviewCount,
        "rev_master_10" or "rev_master_25" => s.MasteredCardsCount,
        "duel_play_5" => s.DuelsPlayed,
        "duel_win_1" or "duel_win_5" => s.DuelWins,
        "create_1" or "create_5" => s.CreatedQuizzesCount,
        _ => 0
    };

    private static async Task EnsureBadgesSeededAsync(ApplicationDbContext db)
    {
        if (_badgesSeeded) return;
        await SeedLock.WaitAsync();
        try
        {
            if (_badgesSeeded) return;
            var existingIds = await db.Badges.AsNoTracking()
                .Select(b => b.Id)
                .ToHashSetAsync();

            bool added = false;
            foreach (var def in Catalog)
            {
                if (!existingIds.Contains(def.Id))
                {
                    db.Badges.Add(new Badge
                    {
                        Id = def.Id,
                        Name = def.NameEn,
                        Description = def.DescEn,
                        Icon = def.Icon,
                        Criteria = def.CriteriaEn
                    });
                    added = true;
                }
            }

            if (added) await db.SaveChangesAsync();
            _badgesSeeded = true;
        }
        finally
        {
            SeedLock.Release();
        }
    }

    private static async Task EvaluateAndGrantBadgesAsync(ApplicationDbContext db, string userId)
    {
        await EnsureBadgesSeededAsync(db);
        var stats = await GatherStatsAsync(db, userId);
        await GrantMissingBadgesAsync(db, userId, stats);
    }

    private static async Task<HashSet<string>> GrantMissingBadgesAsync(ApplicationDbContext db, string userId, RawStats stats)
    {
        var existing = await db.UserBadges.AsNoTracking()
            .Where(ub => ub.UserId == userId)
            .Select(ub => ub.BadgeId)
            .ToHashSetAsync();

        var newlyUnlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var def in Catalog)
        {
            if (existing.Contains(def.Id)) continue;
            if (GetCurrentMetric(def.Id, stats) < def.Target) continue;

            var ub = new UserBadge
            {
                UserId = userId,
                BadgeId = def.Id
            };
            var entry = db.UserBadges.Add(ub);
            SetShadowPropIfMapped(entry, "UserId1", userId);
            SetShadowPropIfMapped(entry, "BadgeId1", def.Id);
            newlyUnlocked.Add(def.Id);
        }

        if (newlyUnlocked.Count > 0)
            await db.SaveChangesAsync();

        return newlyUnlocked;
    }

    private static void SetShadowPropIfMapped<TEntity>(EntityEntry<TEntity> entry, string propName, object value)
        where TEntity : class
    {
        if (entry.Metadata.FindProperty(propName) is not null)
            entry.Property(propName).CurrentValue = value;
    }

    private static TimeZoneInfo ResolveZone(string? tzId)
    {
        if (!string.IsNullOrWhiteSpace(tzId) && !string.Equals(tzId, "UTC", StringComparison.OrdinalIgnoreCase))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(tzId); }
            catch { }
        }
        return TimeZoneInfo.Local;
    }
}