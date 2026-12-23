using System.Data;
using System.Data.Common;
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

public sealed record StreakCalendarSnapshot(
    int DisplayStreakDays,
    bool IsActiveToday,
    HashSet<DateOnly> ActiveDates);

public sealed record DailyGoalSnapshot(
    int CompletedToday,
    int Target,
    int StreakDays,
    bool IsStreakActiveToday)
{
    public int ProgressPct => Target <= 0
        ? 0
        : Math.Clamp((int)Math.Round(CompletedToday * 100.0 / Target), 0, 100);
    public bool IsReached => Target > 0 && CompletedToday >= Target;
}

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
    int BadgesXp,
    int TutorXp = 0)
{
    public int TotalXp => QuizzesXp + SmartReviewXp + DuelsXp + CreatorXp + BadgesXp + TutorXp;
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
    private const int MaxFeedStacks = 10;

    private readonly IServiceScopeFactory _scopes;
    private static readonly SemaphoreSlim SeedLock = new(1, 1);
    private static readonly SemaphoreSlim FeedTableLock = new(1, 1);
    private static readonly SemaphoreSlim StreakTableLock = new(1, 1);
    private static volatile bool _badgesSeeded;
    private static volatile bool _feedTablesReady;
    private static volatile bool _streakTablesReady;
    private static readonly SemaphoreSlim TutorXpTableLock = new(1, 1);
    private static volatile bool _tutorXpTableReady;

    public static int ComputeQuizAttemptXp(int correctCount, decimal scorePct, bool isRetry)
    {
        int baseXp = 25 + (correctCount * 3) + (scorePct >= 100m ? 30 : scorePct >= 80m ? 15 : 0);
        return isRetry ? Math.Max(1, (int)Math.Round(baseXp * 0.25)) : baseXp;
    }

    public static int ComputeRetryXp(int baseXp) =>
        Math.Max(1, (int)Math.Round(Math.Max(0, baseXp) * 0.25));

    public static async Task EnsureTutorXpTableAsync(DbConnection conn)
    {
        if (_tutorXpTableReady) return;
        await TutorXpTableLock.WaitAsync();
        try
        {
            if (_tutorXpTableReady) return;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS `TaraTutorXpEvents` (
                    `Id` BIGINT NOT NULL AUTO_INCREMENT,
                    `UserId` VARCHAR(255) NOT NULL,
                    `SessionKey` VARCHAR(128) NOT NULL,
                    `EventKey` VARCHAR(160) NOT NULL,
                    `XpEarned` INT NOT NULL,
                    `IsRetry` TINYINT(1) NOT NULL DEFAULT 0,
                    `Title` VARCHAR(200) NOT NULL DEFAULT '',
                    `CreatedAtUtc` DATETIME(6) NOT NULL,
                    PRIMARY KEY (`Id`),
                    UNIQUE KEY `UX_TaraTutorXp_User_Event` (`UserId`, `EventKey`),
                    KEY `IX_TaraTutorXp_User` (`UserId`)
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
                """;
            await cmd.ExecuteNonQueryAsync();
            _tutorXpTableReady = true;
        }
        finally
        {
            TutorXpTableLock.Release();
        }
    }

    public static async Task RecordTutorXpAsync(
        ApplicationDbContext db,
        string userId,
        string sessionKey,
        string eventKey,
        int xpEarned,
        bool isRetry,
        string title)
    {
        if (string.IsNullOrWhiteSpace(userId) || xpEarned <= 0) return;
        var conn = db.Database.GetDbConnection();
        bool openedHere = conn.State != ConnectionState.Open;
        if (openedHere) await conn.OpenAsync();
        try
        {
            await EnsureTutorXpTableAsync(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT IGNORE INTO `TaraTutorXpEvents`
                    (`UserId`, `SessionKey`, `EventKey`, `XpEarned`, `IsRetry`, `Title`, `CreatedAtUtc`)
                VALUES
                    (@uid, @sk, @ek, @xp, @retry, @title, @ts);
                """;
            AddParam(cmd, "@uid", userId);
            AddParam(cmd, "@sk", sessionKey.Length > 128 ? sessionKey[..128] : sessionKey);
            AddParam(cmd, "@ek", eventKey.Length > 160 ? eventKey[..160] : eventKey);
            AddParam(cmd, "@xp", xpEarned);
            AddParam(cmd, "@retry", isRetry ? 1 : 0);
            AddParam(cmd, "@title", title.Length > 200 ? title[..200] : title);
            AddParam(cmd, "@ts", DateTime.UtcNow);
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            if (openedHere) await conn.CloseAsync();
        }
    }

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

    private sealed record FeedCandidate(
        string EventKey,
        string Kind,
        string Icon,
        string TitleEn,
        string TitlePh,
        string DetailEn,
        string DetailPh,
        string PillText,
        string AccentTone,
        DateTime TimestampUtc);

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
    // ACTIVITY-BASED STREAK ENGINE + CALENDAR + HOMEPAGE CELEBRATION
    // ------------------------------------------------------------------
    public static DateTime ToUserLocal(DateTime utc, string? tzId)
    {
        var kinded = utc.Kind == DateTimeKind.Utc ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        if (!string.IsNullOrWhiteSpace(tzId) && !string.Equals(tzId, "UTC", StringComparison.OrdinalIgnoreCase))
        {
            try { return TimeZoneInfo.ConvertTimeFromUtc(kinded, TimeZoneInfo.FindSystemTimeZoneById(tzId)); }
            catch { }
        }
        return kinded.AddHours(8);
    }

    public static (int DisplayStreak, bool IsActiveToday) ComputeEffectiveStreak(
        int dbStreakDays, DateTime lastActivityUtc, string? tzId)
    {
        if (dbStreakDays <= 0) return (0, false);

        var todayLocal = ToUserLocal(DateTime.UtcNow, tzId).Date;
        var lastLocal = ToUserLocal(lastActivityUtc, tzId).Date;

        if (lastLocal == todayLocal) return (dbStreakDays, true);
        if (lastLocal == todayLocal.AddDays(-1)) return (dbStreakDays, false);
        return (0, false);
    }

    public static (int DisplayStreak, bool IsActiveToday) ComputeEffectiveStreakFromDates(
        IReadOnlySet<DateOnly> dates, string? tzId)
    {
        if (dates.Count == 0) return (0, false);

        var todayLocal = DateOnly.FromDateTime(ToUserLocal(DateTime.UtcNow, tzId).Date);
        bool activeToday = dates.Contains(todayLocal);
        var cursor = activeToday ? todayLocal : todayLocal.AddDays(-1);
        if (!dates.Contains(cursor))
            return (0, false);

        int streak = 0;
        while (dates.Contains(cursor))
        {
            streak++;
            cursor = cursor.AddDays(-1);
        }

        return (streak, activeToday);
    }

    private static async Task<HashSet<DateOnly>> LoadUserStreakDatesAsync(DbConnection conn, string userId)
    {
        var dates = new HashSet<DateOnly>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT `StreakDate` FROM `UserStreakDays` WHERE `UserId` = @uid;";
        AddParam(cmd, "@uid", userId);
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (!reader.IsDBNull(0))
                dates.Add(DateOnly.FromDateTime(reader.GetDateTime(0)));
        }
        return dates;
    }

    /// <summary>
    /// Called when the user finishes a quiz/exam, Smart Review, Duel, or 5+ min Reviewer reading.
    /// Increments/activates today's streak based on consecutive UserStreakDays (resetting to 1
    /// if the previous day was inactive), records today's date on the calendar, and queues the
    /// TaraOwl celebration to play when returning to Homepage.
    /// </summary>
    public async Task<StreakCheckResult> RecordStudyActivityStreakAsync(string userId, int studyUnits = 1)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new StreakCheckResult(0, 0, false, false);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null || user.IsGuestAccount)
            return new StreakCheckResult(0, 0, false, false);

        var nowUtc = DateTime.UtcNow;
        var todayDateOnly = DateOnly.FromDateTime(ToUserLocal(nowUtc, user.TimeZone).Date);
        var yesterdayDateOnly = todayDateOnly.AddDays(-1);

        int prev = user.StreakDays;
        bool justLitToday = false;
        bool isReset = false;

        var conn = db.Database.GetDbConnection();
        bool openedHere = conn.State != ConnectionState.Open;
        if (openedHere) await conn.OpenAsync();

        try
        {
            await EnsureStreakTablesAsync(conn);
            await EnsureStreakBackfillAsync(conn, db, userId, user.TimeZone, user.StreakDays, user.LastActivity);

            var existingDates = await LoadUserStreakDatesAsync(conn, userId);
            bool hadToday = existingDates.Contains(todayDateOnly);
            bool hadYesterday = existingDates.Contains(yesterdayDateOnly);
            bool hadEarlierDays = existingDates.Any(d => d < todayDateOnly);

            var unitsToAdd = Math.Max(1, studyUnits);
            using (var dayCmd = conn.CreateCommand())
            {
                dayCmd.CommandText = """
                    INSERT INTO `UserStreakDays` (`UserId`, `StreakDate`, `ActivityCount`)
                    VALUES (@uid, @dt, @units)
                    ON DUPLICATE KEY UPDATE `ActivityCount` = `ActivityCount` + @units;
                    """;
                AddParam(dayCmd, "@uid", userId);
                AddParam(dayCmd, "@dt", todayDateOnly.ToString("yyyy-MM-dd"));
                AddParam(dayCmd, "@units", unitsToAdd);
                await dayCmd.ExecuteNonQueryAsync();
            }

            existingDates.Add(todayDateOnly);
            var (newStreak, _) = ComputeEffectiveStreakFromDates(existingDates, user.TimeZone);
            if (newStreak <= 0) newStreak = 1;

            justLitToday = !hadToday;
            isReset = justLitToday && !hadYesterday && hadEarlierDays;

            user.StreakDays = newStreak;
            user.LastActivity = nowUtc;

            if (justLitToday)
            {
                using var celCmd = conn.CreateCommand();
                celCmd.CommandText = """
                    INSERT INTO `UserStreakCelebrations` (`UserId`, `PendingStreakDays`, `IsReset`, `Backfilled`, `UpdatedAtUtc`)
                    VALUES (@uid, @days, @rst, 1, @now)
                    ON DUPLICATE KEY UPDATE
                        `PendingStreakDays` = @days,
                        `IsReset` = @rst,
                        `UpdatedAtUtc` = @now;
                    """;
                AddParam(celCmd, "@uid", userId);
                AddParam(celCmd, "@days", newStreak);
                AddParam(celCmd, "@rst", isReset ? 1 : 0);
                AddParam(celCmd, "@now", nowUtc);
                await celCmd.ExecuteNonQueryAsync();
            }
        }
        finally
        {
            if (openedHere) await conn.CloseAsync();
        }

        await db.SaveChangesAsync();
        await EvaluateAndGrantBadgesAsync(db, userId);
        await SyncAndPruneFeedAsync(db, userId, isFilipino: false);

        return new StreakCheckResult(user.StreakDays, prev, justLitToday, isReset);
    }

    /// <summary>
    /// Called ONLY on Homepage (/home) by StreakCelebration.razor.
    /// Plays the celebration once if the user just unlocked/extended today's streak from an activity.
    /// </summary>
    public async Task<StreakCheckResult> ConsumePendingStreakCelebrationAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new StreakCheckResult(0, 0, false, false);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.IsGuestAccount, u.StreakDays, u.LastActivity, u.TimeZone })
            .FirstOrDefaultAsync();

        if (user is null || user.IsGuestAccount)
            return new StreakCheckResult(0, 0, false, false);

        int displayStreak = 0;

        var conn = db.Database.GetDbConnection();
        bool openedHere = conn.State != ConnectionState.Open;
        if (openedHere) await conn.OpenAsync();

        try
        {
            await EnsureStreakTablesAsync(conn);
            await EnsureStreakBackfillAsync(conn, db, userId, user.TimeZone, user.StreakDays, user.LastActivity);

            var dates = await LoadUserStreakDatesAsync(conn, userId);
            (displayStreak, _) = ComputeEffectiveStreakFromDates(dates, user.TimeZone);

            int pendingDays = 0;
            bool isReset = false;

            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = """
                    SELECT `PendingStreakDays`, `IsReset`
                    FROM `UserStreakCelebrations`
                    WHERE `UserId` = @uid
                    LIMIT 1;
                    """;
                AddParam(sel, "@uid", userId);
                using var reader = await sel.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    pendingDays = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                    isReset = !reader.IsDBNull(1) && reader.GetBoolean(1);
                }
            }

            if (pendingDays > 0)
            {
                using var clr = conn.CreateCommand();
                clr.CommandText = """
                    UPDATE `UserStreakCelebrations`
                    SET `PendingStreakDays` = 0, `IsReset` = 0, `UpdatedAtUtc` = @now
                    WHERE `UserId` = @uid;
                    """;
                AddParam(clr, "@uid", userId);
                AddParam(clr, "@now", DateTime.UtcNow);
                await clr.ExecuteNonQueryAsync();

                var shownDays = displayStreak > 0 ? displayStreak : pendingDays;
                return new StreakCheckResult(shownDays, Math.Max(0, shownDays - 1), JustIncremented: true, IsReset: isReset);
            }
        }
        finally
        {
            if (openedHere) await conn.CloseAsync();
        }

        if (user.StreakDays != displayStreak)
        {
            await db.Users
                .Where(u => u.Id == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.StreakDays, displayStreak));
        }

        return new StreakCheckResult(displayStreak, displayStreak, JustIncremented: false, IsReset: false);
    }

    public async Task<StreakCalendarSnapshot> GetStreakSnapshotAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new StreakCalendarSnapshot(0, false, new HashSet<DateOnly>());

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.IsGuestAccount, u.StreakDays, u.LastActivity, u.TimeZone })
            .FirstOrDefaultAsync();

        if (user is null || user.IsGuestAccount)
            return new StreakCalendarSnapshot(0, false, new HashSet<DateOnly>());

        HashSet<DateOnly> dates;
        var conn = db.Database.GetDbConnection();
        bool openedHere = conn.State != ConnectionState.Open;
        if (openedHere) await conn.OpenAsync();

        try
        {
            await EnsureStreakTablesAsync(conn);
            await EnsureStreakBackfillAsync(conn, db, userId, user.TimeZone, user.StreakDays, user.LastActivity);
            dates = await LoadUserStreakDatesAsync(conn, userId);
        }
        finally
        {
            if (openedHere) await conn.CloseAsync();
        }

        var (displayStreak, isActiveToday) = ComputeEffectiveStreakFromDates(dates, user.TimeZone);

        // Automatically sync/reset AspNetUsers.StreakDays in DB when inactive >= 1 day or out of sync
        if (user.StreakDays != displayStreak)
        {
            await db.Users
                .Where(u => u.Id == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.StreakDays, displayStreak));
        }

        return new StreakCalendarSnapshot(displayStreak, isActiveToday, dates);
    }

    public async Task<(bool IsGuest, bool IsActiveToday, int StreakDays)> GetReviewerStreakStatusAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return (true, false, 0);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var isGuest = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => (bool?)u.IsGuestAccount)
            .FirstOrDefaultAsync();

        if (isGuest is null || isGuest.Value)
            return (true, false, 0);

        var snap = await GetStreakSnapshotAsync(userId);
        return (false, snap.IsActiveToday, snap.DisplayStreakDays);
    }

    public async Task<DailyGoalSnapshot> GetDailyGoalSnapshotAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new DailyGoalSnapshot(0, 15, 0, false);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.IsGuestAccount, u.DailyGoalTarget, u.TimeZone })
            .FirstOrDefaultAsync();

        if (user is null || user.IsGuestAccount)
            return new DailyGoalSnapshot(0, 15, 0, false);

        int target = Math.Clamp(user.DailyGoalTarget, 5, 100);
        var todayDateOnly = DateOnly.FromDateTime(ToUserLocal(DateTime.UtcNow, user.TimeZone).Date);

        int completedToday = 0;
        var snap = await GetStreakSnapshotAsync(userId);

        var conn = db.Database.GetDbConnection();
        bool openedHere = conn.State != ConnectionState.Open;
        if (openedHere) await conn.OpenAsync();
        try
        {
            await EnsureStreakTablesAsync(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT `ActivityCount`
                FROM `UserStreakDays`
                WHERE `UserId` = @uid AND `StreakDate` = @dt
                LIMIT 1;
                """;
            AddParam(cmd, "@uid", userId);
            AddParam(cmd, "@dt", todayDateOnly.ToString("yyyy-MM-dd"));
            var val = await cmd.ExecuteScalarAsync();
            if (val is not null && val != DBNull.Value)
                completedToday = Convert.ToInt32(val);
        }
        finally
        {
            if (openedHere) await conn.CloseAsync();
        }

        return new DailyGoalSnapshot(completedToday, target, snap.DisplayStreakDays, snap.IsActiveToday);
    }

    public async Task<int> SetDailyGoalTargetAsync(string userId, int target)
    {
        int clamped = Math.Clamp(target, 5, 100);
        if (string.IsNullOrWhiteSpace(userId)) return clamped;

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Users
            .Where(u => u.Id == userId && !u.IsGuestAccount)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.DailyGoalTarget, clamped));
        return clamped;
    }

    // Legacy read-only fallback so existing callers never crash or inflate streak on login
    public async Task<StreakCheckResult> CheckLoginStreakAsync(string userId)
    {
        var snap = await GetStreakSnapshotAsync(userId);
        return new StreakCheckResult(snap.DisplayStreakDays, snap.DisplayStreakDays, false, false);
    }

    private static async Task EnsureStreakTablesAsync(DbConnection conn)
    {
        if (_streakTablesReady) return;

        await StreakTableLock.WaitAsync();
        try
        {
            if (_streakTablesReady) return;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS `UserStreakDays` (
                    `UserId` VARCHAR(255) NOT NULL,
                    `StreakDate` DATE NOT NULL,
                    `ActivityCount` INT NOT NULL DEFAULT 1,
                    PRIMARY KEY (`UserId`, `StreakDate`)
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

                CREATE TABLE IF NOT EXISTS `UserStreakCelebrations` (
                    `UserId` VARCHAR(255) NOT NULL,
                    `PendingStreakDays` INT NOT NULL DEFAULT 0,
                    `IsReset` TINYINT(1) NOT NULL DEFAULT 0,
                    `Backfilled` TINYINT(1) NOT NULL DEFAULT 0,
                    `UpdatedAtUtc` DATETIME(6) NOT NULL,
                    PRIMARY KEY (`UserId`)
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
                """;
            await cmd.ExecuteNonQueryAsync();
            _streakTablesReady = true;
        }
        finally
        {
            StreakTableLock.Release();
        }
    }

    private static async Task EnsureStreakBackfillAsync(
        DbConnection conn, ApplicationDbContext db, string userId, string? tzId, int streakDays, DateTime lastActivityUtc)
    {
        bool alreadyBackfilled = false;
        using (var chk = conn.CreateCommand())
        {
            chk.CommandText = "SELECT `Backfilled` FROM `UserStreakCelebrations` WHERE `UserId` = @uid LIMIT 1;";
            AddParam(chk, "@uid", userId);
            var val = await chk.ExecuteScalarAsync();
            if (val is not null && val != DBNull.Value && Convert.ToInt32(val) == 1)
                alreadyBackfilled = true;
        }

        if (alreadyBackfilled) return;

        var attemptDates = await db.Attempts.AsNoTracking()
            .Where(a => a.UserId == userId && a.IsCompleted && a.CompletedAt != null)
            .Select(a => a.CompletedAt!.Value)
            .ToListAsync();

        var localDates = new HashSet<DateOnly>();
        foreach (var dt in attemptDates)
            localDates.Add(DateOnly.FromDateTime(ToUserLocal(dt, tzId).Date));

        if (streakDays > 0)
        {
            var lastDay = DateOnly.FromDateTime(ToUserLocal(lastActivityUtc, tzId).Date);
            localDates.Add(lastDay);
        }

        foreach (var d in localDates)
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = """
                INSERT IGNORE INTO `UserStreakDays` (`UserId`, `StreakDate`, `ActivityCount`)
                VALUES (@uid, @dt, 1);
                """;
            AddParam(ins, "@uid", userId);
            AddParam(ins, "@dt", d.ToString("yyyy-MM-dd"));
            await ins.ExecuteNonQueryAsync();
        }

        using var up = conn.CreateCommand();
        up.CommandText = """
            INSERT INTO `UserStreakCelebrations` (`UserId`, `PendingStreakDays`, `IsReset`, `Backfilled`, `UpdatedAtUtc`)
            VALUES (@uid, 0, 0, 1, @now)
            ON DUPLICATE KEY UPDATE `Backfilled` = 1;
            """;
        AddParam(up, "@uid", userId);
        AddParam(up, "@now", DateTime.UtcNow);
        await up.ExecuteNonQueryAsync();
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
            BadgesXp: earnedIds.Count * 30,
            TutorXp: stats.TutorXp);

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

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await SyncAndPruneFeedAsync(db, userId, isFilipino);

        return summary.NewlyUnlocked;
    }

    // ------------------------------------------------------------------
    // PROFILE FEED (MAX 10 STACKS IN DB, AUTO-PRUNE 11+) & SUGGESTIONS
    // ------------------------------------------------------------------
    public async Task<ProfileFeedSnapshot> GetFeedAsync(string userId, bool isFilipino = false)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        await EnsureBadgesSeededAsync(db);
        var stats = await GatherStatsAsync(db, userId);
        await GrantMissingBadgesAsync(db, userId, stats);

        var orderedFeed = await SyncAndPruneFeedAsync(db, userId, isFilipino);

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
                u.StreakDays,
                u.LastActivity,
                u.TimeZone
            })
            .ToListAsync();

        var suggestions = new List<SuggestedLearner>();
        foreach (var pu in publicUsers)
        {
            var name = !string.IsNullOrWhiteSpace(pu.Nickname) ? pu.Nickname! : (pu.FullName ?? "Learner");
            var av = ProfileOptions.FindAvatar(pu.AvatarUrl) ?? ProfileOptions.Avatars[0];
            var (puStreak, _) = ComputeEffectiveStreak(pu.StreakDays, pu.LastActivity, pu.TimeZone);
            suggestions.Add(new SuggestedLearner(
                UserId: pu.Id,
                DisplayName: name,
                AvatarEmoji: av.Emoji,
                AvatarBg: av.Color,
                Subtitle: puStreak > 0
                    ? $"🔥 {puStreak}-day streak"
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

    private async Task<List<FeedEventItem>> SyncAndPruneFeedAsync(ApplicationDbContext db, string userId, bool isFilipino)
    {
        var conn = db.Database.GetDbConnection();
        bool openedHere = conn.State != ConnectionState.Open;
        if (openedHere) await conn.OpenAsync();

        try
        {
            await EnsureFeedTablesAsync(conn);

            bool hasWatermark = false;
            DateTime? cutoffUtc = null;
            int maxDuelRoomId = 0;
            var seenBadges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using (var wmCmd = conn.CreateCommand())
            {
                wmCmd.CommandText = """
                    SELECT `LastCutoffUtc`, `MaxDuelRoomId`, `SeenBadges`
                    FROM `ActivityFeedWatermarks`
                    WHERE `UserId` = @uid
                    LIMIT 1;
                    """;
                AddParam(wmCmd, "@uid", userId);
                using var reader = await wmCmd.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    hasWatermark = true;
                    if (!reader.IsDBNull(0))
                        cutoffUtc = DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc);
                    if (!reader.IsDBNull(1))
                        maxDuelRoomId = reader.GetInt32(1);
                    if (!reader.IsDBNull(2))
                    {
                        var raw = reader.GetString(2);
                        foreach (var b in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            seenBadges.Add(b);
                    }
                }
            }

            var existingKeys = new HashSet<string>(StringComparer.Ordinal);
            using (var keyCmd = conn.CreateCommand())
            {
                keyCmd.CommandText = "SELECT `EventKey` FROM `ActivityFeedPosts` WHERE `UserId` = @uid;";
                AddParam(keyCmd, "@uid", userId);
                using var reader = await keyCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    existingKeys.Add(reader.GetString(0));
            }

            var candidates = new List<FeedCandidate>();

            var user = await db.Users.AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new { u.StreakDays, u.LastActivity, u.TimeZone })
                .FirstOrDefaultAsync();

            var duelFallbackBase = user is not null
                ? DateTime.SpecifyKind(user.LastActivity, DateTimeKind.Utc)
                : DateTime.UtcNow;

            if (user is not null)
            {
                await EnsureStreakTablesAsync(conn);
                var streakDates = await LoadUserStreakDatesAsync(conn, userId);
                var (effStreak, activeToday) = ComputeEffectiveStreakFromDates(streakDates, user.TimeZone);
                if (effStreak > 0 && activeToday)
                {
                    var streakTime = DateTime.SpecifyKind(user.LastActivity, DateTimeKind.Utc);
                    candidates.Add(new FeedCandidate(
                        EventKey: $"streak:{effStreak}:{ToUserLocal(streakTime, user.TimeZone):yyyyMMdd}",
                        Kind: "streak",
                        Icon: "🔥",
                        TitleEn: $"Reached a {effStreak}-day study streak!",
                        TitlePh: $"Naabot ang {effStreak}-day study streak!",
                        DetailEn: "Keeping the daily fire alive on TaraQuiz!",
                        DetailPh: "Tuloy-tuloy ang apoy sa TaraQuiz!",
                        PillText: $"{effStreak}d streak",
                        AccentTone: "amber",
                        TimestampUtc: streakTime));
                }
            }

            var attempts = await db.Attempts.AsNoTracking()
                .Where(a => a.UserId == userId && a.IsCompleted && a.CompletedAt != null)
                .OrderBy(a => a.CompletedAt)
                .ThenBy(a => a.Id)
                .Select(a => new
                {
                    a.Id,
                    a.QuestionSetId,
                    a.Score,
                    CompletedAt = a.CompletedAt!.Value,
                    QuizTitle = a.QuestionSet != null ? a.QuestionSet.Title : "Quiz",
                    CorrectCount = a.Answers.Count(ans => ans.IsCorrect)
                })
                .ToListAsync();

            var seenQuizIds = new HashSet<int>();
            int runningXp = 0;
            int runningLevel = 1;
            foreach (var a in attempts)
            {
                bool isRetry = a.QuestionSetId is int qid && !seenQuizIds.Add(qid);
                int gained = ComputeQuizAttemptXp(a.CorrectCount, a.Score, isRetry);
                runningXp += gained;
                var scorePct = Math.Round(a.Score);
                var completedUtc = DateTime.SpecifyKind(a.CompletedAt, DateTimeKind.Utc);
                var retryTag = isRetry ? " · Retry 25%" : "";

                candidates.Add(new FeedCandidate(
                    EventKey: $"quiz:{a.Id}",
                    Kind: "quiz",
                    Icon: a.Score >= 100m ? "💯" : a.Score >= 80m ? "🎯" : "📘",
                    TitleEn: $"Finished \"{a.QuizTitle}\" with {scorePct}%",
                    TitlePh: $"Natapos ang \"{a.QuizTitle}\" ({scorePct}%)",
                    DetailEn: $"{a.CorrectCount} correct answers · +{gained} XP earned{retryTag}",
                    DetailPh: $"{a.CorrectCount} tamang sagot · +{gained} XP{retryTag}",
                    PillText: $"+{gained} XP",
                    AccentTone: a.Score >= 90m ? "emerald" : "teal",
                    TimestampUtc: completedUtc));

                var (newLvl, _, _, _) = ComputeLevel(runningXp);
                if (newLvl > runningLevel)
                {
                    runningLevel = newLvl;
                    candidates.Add(new FeedCandidate(
                        EventKey: $"levelup:{newLvl}",
                        Kind: "levelup",
                        Icon: "⚡",
                        TitleEn: $"Leveled up to Level {newLvl}!",
                        TitlePh: $"Nag-level up sa Level {newLvl}!",
                        DetailEn: $"{GetRankTitle(newLvl, false)} · {runningXp} XP",
                        DetailPh: $"{GetRankTitle(newLvl, true)} · {runningXp} XP",
                        PillText: $"Lv {newLvl}",
                        AccentTone: "indigo",
                        TimestampUtc: completedUtc.AddSeconds(1)));
                }
            }

            var mastered = await db.ReviewSchedules.AsNoTracking()
                .Where(rs => rs.UserId == userId && (rs.IsMastered || rs.BoxNumber >= 5) && rs.LastReviewedAt != null)
                .OrderByDescending(rs => rs.LastReviewedAt)
                .Take(MaxFeedStacks)
                .Select(rs => new
                {
                    rs.QuestionId,
                    rs.LastReviewedAt,
                    QuestionText = rs.Question.Text
                })
                .ToListAsync();

            foreach (var m in mastered)
            {
                var qText = m.QuestionText ?? "";
                var snippet = qText.Length > 58 ? qText[..58] + "…" : qText;
                var revUtc = DateTime.SpecifyKind(m.LastReviewedAt!.Value, DateTimeKind.Utc);
                candidates.Add(new FeedCandidate(
                    EventKey: $"review:{m.QuestionId}:{revUtc:yyyyMMddHHmmss}",
                    Kind: "review",
                    Icon: "💎",
                    TitleEn: "Mastered a Smart Review card!",
                    TitlePh: "Na-master sa Smart Review!",
                    DetailEn: snippet,
                    DetailPh: snippet,
                    PillText: "Box 5",
                    AccentTone: "purple",
                    TimestampUtc: revUtc));
            }

            var recentDuels = await db.DuelPlayers.AsNoTracking()
                .Where(dp => dp.UserId == userId && dp.DuelRoom.Status == "finished")
                .OrderByDescending(dp => dp.DuelRoomId)
                .Take(MaxFeedStacks)
                .Select(dp => new
                {
                    dp.DuelRoomId,
                    dp.Team,
                    dp.Score,
                    dp.DuelRoomCode,
                    dp.DuelRoom.Mode
                })
                .ToListAsync();

            int newestDuelIdSeen = maxDuelRoomId;
            for (int i = 0; i < recentDuels.Count; i++)
            {
                var d = recentDuels[i];
                if (d.DuelRoomId > newestDuelIdSeen) newestDuelIdSeen = d.DuelRoomId;

                if (hasWatermark && d.DuelRoomId <= maxDuelRoomId)
                    continue;

                bool won = d.Team == "WIN";
                bool tie = d.Team == "TIE";
                var duelTime = hasWatermark
                    ? DateTime.UtcNow.AddSeconds(-i)
                    : duelFallbackBase.AddMinutes(-(i + 2));

                candidates.Add(new FeedCandidate(
                    EventKey: $"duel:{d.DuelRoomId}",
                    Kind: "duel",
                    Icon: won ? "🏆" : tie ? "🤝" : "⚔️",
                    TitleEn: won
                        ? $"Won Duel in Room {d.DuelRoomCode}!"
                        : tie
                            ? $"Tied Duel in Room {d.DuelRoomCode}!"
                            : $"Competed in Duel Room {d.DuelRoomCode}",
                    TitlePh: won
                        ? $"Nanalo sa Duel Room {d.DuelRoomCode}!"
                        : tie
                            ? $"Tabla sa Duel Room {d.DuelRoomCode}!"
                            : $"Lumaban sa Duel Room {d.DuelRoomCode}",
                    DetailEn: $"{(d.Mode == "steal" ? "🎯 Steal" : "⚡ Race")} · {d.Score} pts",
                    DetailPh: $"{(d.Mode == "steal" ? "🎯 Steal" : "⚡ Race")} · {d.Score} pts",
                    PillText: won ? "+60 XP" : "+20 XP",
                    AccentTone: won ? "amber" : "teal",
                    TimestampUtc: duelTime));
            }

            var earnedIds = await db.UserBadges.AsNoTracking()
                .Where(ub => ub.UserId == userId)
                .Select(ub => ub.BadgeId)
                .ToListAsync();

            var badgeBaseTime = attempts.LastOrDefault()?.CompletedAt is DateTime lastAttemptAt
                ? DateTime.SpecifyKind(lastAttemptAt, DateTimeKind.Utc)
                : duelFallbackBase;

            int offset = 0;
            foreach (var bid in earnedIds)
            {
                if (hasWatermark && seenBadges.Contains(bid))
                    continue;

                var def = Catalog.FirstOrDefault(c => c.Id == bid);
                if (def is null) continue;
                offset++;

                var badgeTime = hasWatermark
                    ? DateTime.UtcNow.AddSeconds(-offset)
                    : badgeBaseTime.AddSeconds(-offset * 5);

                candidates.Add(new FeedCandidate(
                    EventKey: $"badge:{bid}",
                    Kind: "badge",
                    Icon: def.Icon,
                    TitleEn: $"Unlocked badge: {def.NameEn}!",
                    TitlePh: $"Nakuha ang badge: {def.NamePh}!",
                    DetailEn: def.DescEn,
                    DetailPh: def.DescPh,
                    PillText: "+30 XP",
                    AccentTone: "emerald",
                    TimestampUtc: badgeTime));
            }

            foreach (var bid in earnedIds)
                seenBadges.Add(bid);

            var toInsert = candidates
                .Where(c => !existingKeys.Contains(c.EventKey))
                .Where(c => !hasWatermark || cutoffUtc is null || c.TimestampUtc >= cutoffUtc.Value)
                .OrderByDescending(c => c.TimestampUtc)
                .Take(MaxFeedStacks)
                .ToList();

            foreach (var c in toInsert)
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT IGNORE INTO `ActivityFeedPosts`
                        (`UserId`, `EventKey`, `Kind`, `Icon`, `TitleEn`, `TitlePh`, `DetailEn`, `DetailPh`, `PillText`, `AccentTone`, `TimestampUtc`)
                    VALUES
                        (@uid, @key, @kind, @icon, @ten, @tph, @den, @dph, @pill, @tone, @ts);
                    """;
                AddParam(ins, "@uid", userId);
                AddParam(ins, "@key", Trunc(c.EventKey, 128));
                AddParam(ins, "@kind", Trunc(c.Kind, 32));
                AddParam(ins, "@icon", Trunc(c.Icon, 32));
                AddParam(ins, "@ten", Trunc(c.TitleEn, 250));
                AddParam(ins, "@tph", Trunc(c.TitlePh, 250));
                AddParam(ins, "@den", Trunc(c.DetailEn, 490));
                AddParam(ins, "@dph", Trunc(c.DetailPh, 490));
                AddParam(ins, "@pill", Trunc(c.PillText, 64));
                AddParam(ins, "@tone", Trunc(c.AccentTone, 32));
                AddParam(ins, "@ts", c.TimestampUtc);
                await ins.ExecuteNonQueryAsync();
            }

            using (var del = conn.CreateCommand())
            {
                del.CommandText = $"""
                    DELETE FROM `ActivityFeedPosts`
                    WHERE `UserId` = @uid
                      AND `Id` NOT IN (
                          SELECT `Id` FROM (
                              SELECT `Id`
                              FROM `ActivityFeedPosts`
                              WHERE `UserId` = @uid
                              ORDER BY `TimestampUtc` DESC, `Id` DESC
                              LIMIT {MaxFeedStacks}
                          ) AS `keep_rows`
                      );
                    """;
                AddParam(del, "@uid", userId);
                await del.ExecuteNonQueryAsync();
            }

            var result = new List<FeedEventItem>();
            DateTime? oldestKeptUtc = null;

            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = $"""
                    SELECT `Kind`, `Icon`, `TitleEn`, `TitlePh`, `DetailEn`, `DetailPh`, `PillText`, `AccentTone`, `TimestampUtc`
                    FROM `ActivityFeedPosts`
                    WHERE `UserId` = @uid
                    ORDER BY `TimestampUtc` DESC, `Id` DESC
                    LIMIT {MaxFeedStacks};
                    """;
                AddParam(sel, "@uid", userId);
                using var reader = await sel.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var ts = DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc);
                    oldestKeptUtc = ts;
                    result.Add(new FeedEventItem(
                        Kind: reader.GetString(0),
                        Icon: reader.GetString(1),
                        Title: isFilipino ? reader.GetString(3) : reader.GetString(2),
                        Detail: isFilipino ? reader.GetString(5) : reader.GetString(4),
                        TimestampUtc: ts,
                        PillText: reader.GetString(6),
                        AccentTone: reader.GetString(7)));
                }
            }

            DateTime? nextCutoff = result.Count >= MaxFeedStacks ? oldestKeptUtc : null;
            using (var up = conn.CreateCommand())
            {
                up.CommandText = """
                    INSERT INTO `ActivityFeedWatermarks` (`UserId`, `LastCutoffUtc`, `MaxDuelRoomId`, `SeenBadges`)
                    VALUES (@uid, @cut, @duel, @badges)
                    ON DUPLICATE KEY UPDATE
                        `LastCutoffUtc` = @cut,
                        `MaxDuelRoomId` = @duel,
                        `SeenBadges` = @badges;
                    """;
                AddParam(up, "@uid", userId);
                AddParam(up, "@cut", nextCutoff);
                AddParam(up, "@duel", newestDuelIdSeen);
                AddParam(up, "@badges", string.Join(",", seenBadges));
                await up.ExecuteNonQueryAsync();
            }

            return result;
        }
        finally
        {
            if (openedHere) await conn.CloseAsync();
        }
    }

    private static async Task EnsureFeedTablesAsync(DbConnection conn)
    {
        if (_feedTablesReady) return;

        await FeedTableLock.WaitAsync();
        try
        {
            if (_feedTablesReady) return;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS `ActivityFeedPosts` (
                    `Id` INT NOT NULL AUTO_INCREMENT,
                    `UserId` VARCHAR(255) NOT NULL,
                    `EventKey` VARCHAR(128) NOT NULL,
                    `Kind` VARCHAR(32) NOT NULL,
                    `Icon` VARCHAR(32) NOT NULL,
                    `TitleEn` VARCHAR(255) NOT NULL,
                    `TitlePh` VARCHAR(255) NOT NULL,
                    `DetailEn` VARCHAR(500) NOT NULL,
                    `DetailPh` VARCHAR(500) NOT NULL,
                    `PillText` VARCHAR(64) NOT NULL,
                    `AccentTone` VARCHAR(32) NOT NULL,
                    `TimestampUtc` DATETIME(6) NOT NULL,
                    PRIMARY KEY (`Id`),
                    UNIQUE KEY `UX_ActivityFeedPosts_User_Key` (`UserId`, `EventKey`),
                    KEY `IX_ActivityFeedPosts_User_Time` (`UserId`, `TimestampUtc`)
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

                CREATE TABLE IF NOT EXISTS `ActivityFeedWatermarks` (
                    `UserId` VARCHAR(255) NOT NULL,
                    `LastCutoffUtc` DATETIME(6) NULL,
                    `MaxDuelRoomId` INT NOT NULL DEFAULT 0,
                    `SeenBadges` TEXT NOT NULL,
                    PRIMARY KEY (`UserId`)
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
                """;
            await cmd.ExecuteNonQueryAsync();
            _feedTablesReady = true;
        }
        finally
        {
            FeedTableLock.Release();
        }
    }

    private static void AddParam(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static string Trunc(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..(max - 1)] + "…";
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
        >= 50 => "👑 Mythic TaraOwl",
        >= 40 => "🌟 Grand Sage",
        >= 30 => "🏆 Arena Master",
        >= 20 => "⚔️ Duel Tactician",
        >= 15 => "⚡ Quick Thinker",
        >= 10 => "📘 Study Scholar",
        >= 5 => "🦉 Curious Owl",
        _ => "🌱 Quiz Sprout"
    };

    // ------------------------------------------------------------------
    // INTERNAL DB HELPERS
    // ------------------------------------------------------------------
    private sealed class RawStats
    {
        public int TutorXp { get; set; }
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
        var uInfo = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.IsGuestAccount, u.StreakDays, u.LastActivity, u.TimeZone })
            .FirstOrDefaultAsync();

        int streak = 0;
        if (uInfo is not null && !uInfo.IsGuestAccount)
        {
            var conn = db.Database.GetDbConnection();
            bool openedHere = conn.State != ConnectionState.Open;
            if (openedHere) await conn.OpenAsync();
            try
            {
                await EnsureStreakTablesAsync(conn);
                await EnsureStreakBackfillAsync(conn, db, userId, uInfo.TimeZone, uInfo.StreakDays, uInfo.LastActivity);
                var dates = await LoadUserStreakDatesAsync(conn, userId);
                (streak, _) = ComputeEffectiveStreakFromDates(dates, uInfo.TimeZone);
            }
            finally
            {
                if (openedHere) await conn.CloseAsync();
            }

            if (uInfo.StreakDays != streak)
            {
                await db.Users
                    .Where(u => u.Id == userId)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.StreakDays, streak));
            }
        }

        var attempts = await db.Attempts.AsNoTracking()
            .Where(a => a.UserId == userId && a.IsCompleted)
            .OrderBy(a => a.CompletedAt)
            .ThenBy(a => a.Id)
            .Select(a => new
            {
                a.QuestionSetId,
                a.Score,
                Correct = a.Answers.Count(x => x.IsCorrect)
            })
            .ToListAsync();

        var seenQuizIds = new HashSet<int>();
        int quizXp = 0;
        int totalCorrect = 0;
        int high90 = 0;
        int perfect = 0;

        foreach (var a in attempts)
        {
            totalCorrect += a.Correct;
            if (a.Score >= 90m) high90++;
            if (a.Score >= 100m) perfect++;
            bool isRetry = a.QuestionSetId is int qid && !seenQuizIds.Add(qid);
            quizXp += ComputeQuizAttemptXp(a.Correct, a.Score, isRetry);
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

        int tutorXp = 0;
        try
        {
            var conn = db.Database.GetDbConnection();
            bool openedHere = conn.State != ConnectionState.Open;
            if (openedHere) await conn.OpenAsync();
            try
            {
                await EnsureTutorXpTableAsync(conn);
                using var txCmd = conn.CreateCommand();
                txCmd.CommandText = "SELECT COALESCE(SUM(`XpEarned`), 0) FROM `TaraTutorXpEvents` WHERE `UserId` = @uid;";
                AddParam(txCmd, "@uid", userId);
                var scalar = await txCmd.ExecuteScalarAsync();
                tutorXp = scalar is null or DBNull ? 0 : Convert.ToInt32(scalar);
            }
            finally
            {
                if (openedHere) await conn.CloseAsync();
            }
        }
        catch { }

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
            CreatedQuizzesCount = createdCount,
            TutorXp = tutorXp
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
}