using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TaraQuiz.Data;

namespace TaraQuiz.Services;

public sealed record AvatarOption(string Key, string Emoji, string Color);
public sealed record CountryOption(string Code, string Name);

/// <summary>Avatars and countries people can pick on the Edit profile page.</summary>
public static class ProfileOptions
{
    // Avatars are presets for now. The key is saved in ApplicationUser.AvatarUrl as "preset:owl".
    public static readonly AvatarOption[] Avatars =
    {
        new("owl", "🦉", "#e6f4f1"), new("fox", "🦊", "#fff1e6"), new("panda", "🐼", "#eef2f7"),
        new("tiger", "🐯", "#fff6db"), new("lion", "🦁", "#fdf0d5"), new("frog", "🐸", "#e7f7e3"),
        new("octopus", "🐙", "#fbe8f1"), new("unicorn", "🦄", "#f1e8fb"), new("penguin", "🐧", "#e6f0fb"),
        new("koala", "🐨", "#ececec"), new("rabbit", "🐰", "#fde9ec"), new("bear", "🐻", "#f4e8dd")
    };

    public const string AvatarPrefix = "preset:";
    public static string ToStoredAvatar(string key) => AvatarPrefix + key;

    /// <summary>Turns the saved text ("preset:fox") into an avatar, or null if there is none.</summary>
    public static AvatarOption? FindAvatar(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        var key = stored.StartsWith(AvatarPrefix) ? stored[AvatarPrefix.Length..] : stored;
        return Avatars.FirstOrDefault(a => a.Key == key);
    }

    // Philippines first, then A to Z.
    public static readonly CountryOption[] Countries = new CountryOption[]
    {
        new("AR", "Argentina"), new("AU", "Australia"), new("BH", "Bahrain"), new("BR", "Brazil"),
        new("CA", "Canada"), new("CN", "China"), new("DK", "Denmark"), new("EG", "Egypt"),
        new("FR", "France"), new("DE", "Germany"), new("HK", "Hong Kong"), new("IN", "India"),
        new("ID", "Indonesia"), new("IE", "Ireland"), new("IL", "Israel"), new("IT", "Italy"),
        new("JP", "Japan"), new("KE", "Kenya"), new("KR", "South Korea"), new("KW", "Kuwait"),
        new("MY", "Malaysia"), new("MX", "Mexico"), new("NL", "Netherlands"), new("NZ", "New Zealand"),
        new("NG", "Nigeria"), new("NO", "Norway"), new("OM", "Oman"), new("QA", "Qatar"),
        new("SA", "Saudi Arabia"), new("SG", "Singapore"), new("ZA", "South Africa"), new("ES", "Spain"),
        new("SE", "Sweden"), new("CH", "Switzerland"), new("TW", "Taiwan"), new("TH", "Thailand"),
        new("TR", "Türkiye"), new("AE", "United Arab Emirates"), new("GB", "United Kingdom"),
        new("US", "United States"), new("VN", "Vietnam")
    }
    .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
    .Prepend(new CountryOption("PH", "Philippines"))
    .ToArray();

    public static CountryOption? FindCountry(string? code) =>
        string.IsNullOrWhiteSpace(code) ? null : Countries.FirstOrDefault(c => c.Code == code.ToUpperInvariant());
}

public sealed record ProfileView(
    string UserId, string? Nickname, string? FullName, string? Level, string? Grade,
    string? Country, string? Avatar, bool IsPrivate,
    bool IsLibraryPublic = false, int TaraCoins = 0, string EquippedFrameKey = "common");

public sealed record CompletedQuiz(int QuizId, string Title, string? Subject, string? Topic, int Count, decimal Best, DateTime? Last);
public sealed record HistoryRow(int AttemptId, string? QuizTitle, decimal Score, int Seconds, DateTime? CompletedAt, int Correct, int Total, int? QuizId = null);

/// <summary>What the Edit profile form sends.</summary>
public sealed record ProfileChanges(string? Nickname, string? Level, string? Grade, string? Country, string? Avatar, bool IsPrivate);

public enum ProfileSaveResult { Ok, NicknameShort, NicknameChars, NicknameTaken, Level, Grade, Country, Avatar, Failed }

/// <summary>
/// Reads and saves profile data. It opens its own short database scope for each call,
/// so it is safe to use from a live (Blazor Server) component as well as from normal pages.
/// </summary>
public class ProfileService
{
    private readonly IServiceScopeFactory _scopes;
    public ProfileService(IServiceScopeFactory scopes) => _scopes = scopes;

    public virtual async Task<ProfileView?> GetProfileAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var u = await db.Users.AsNoTracking()
            .Where(x => x.Id == userId)
            .Select(x => new
            {
                x.Id,
                x.Nickname,
                x.FullName,
                x.EducationLevel,
                x.GradeOrYear,
                x.Country,
                x.AvatarUrl,
                x.IsProfilePrivate,
                x.IsLibraryPublic,
                x.TaraCoins,
                x.EquippedFrameKey
            })
            .FirstOrDefaultAsync();
        return u is null
            ? null
            : new ProfileView(
                u.Id, u.Nickname, u.FullName, u.EducationLevel, u.GradeOrYear, u.Country, u.AvatarUrl,
                u.IsProfilePrivate, u.IsLibraryPublic, u.TaraCoins,
                string.IsNullOrWhiteSpace(u.EquippedFrameKey) ? "common" : u.EquippedFrameKey);
    }

    /// <summary>The user's own quizzes that they finished at least once.</summary>
    public virtual async Task<List<CompletedQuiz>> GetCompletedAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var groups = await db.Attempts.AsNoTracking()
            .Where(a => a.UserId == userId && a.IsCompleted && a.QuestionSetId != null)
            .GroupBy(a => a.QuestionSetId!.Value)
            .Select(g => new { QuizId = g.Key, Count = g.Count(), Best = g.Max(a => a.Score), Last = g.Max(a => a.CompletedAt) })
            .ToListAsync();

        var ids = groups.Select(g => g.QuizId).ToList();
        var sets = await db.QuestionSets.AsNoTracking()
            .Where(q => ids.Contains(q.Id) && q.CreatedByUserId == userId)
            .Select(q => new
            {
                q.Id,
                q.Title,
                Topic = q.Topic != null ? q.Topic.Name : null,
                Subject = q.Topic != null ? q.Topic.Subject.Name : null
            })
            .ToListAsync();

        return groups
            .Join(sets, g => g.QuizId, s => s.Id,
                (g, s) => new CompletedQuiz(s.Id, s.Title, s.Subject, s.Topic, g.Count, g.Best, g.Last))
            .OrderByDescending(x => x.Last)
            .ToList();
    }

    /// <summary>Newest attempts first, plus the total number of finished attempts.</summary>
    public virtual async Task<(List<HistoryRow> Rows, int Total)> GetHistoryAsync(string userId, int take)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var query = db.Attempts.AsNoTracking().Where(a => a.UserId == userId && a.IsCompleted);
        var total = await query.CountAsync();

        var rows = await query
            .OrderByDescending(a => a.Id)
            .Take(take)
            .Select(a => new
            {
                a.Id,
                QuizId = a.QuestionSet != null ? (int?)a.QuestionSet.Id : null,
                Title = a.QuestionSet != null ? a.QuestionSet.Title : null,
                a.Score,
                a.TimeSpentSeconds,
                a.CompletedAt,
                Correct = a.Answers.Count(x => x.IsCorrect && !x.Revealed),
                Total = a.Answers.Count()
            })
            .ToListAsync();

        return (rows.Select(r => new HistoryRow(r.Id, r.Title, r.Score, r.TimeSpentSeconds, r.CompletedAt, r.Correct, r.Total, r.QuizId)).ToList(), total);
    }

    /// <summary>Checks every rule again on the server, then saves the new profile details.</summary>
    public virtual async Task<ProfileSaveResult> UpdateAsync(string userId, ProfileChanges input)
    {
        // nickname: same rules as the onboarding
        var nick = Regex.Replace((input.Nickname ?? "").Trim(), @"\s+", " ");
        if (nick.Length < 3 || nick.Length > 20) return ProfileSaveResult.NicknameShort;
        if (!Regex.IsMatch(nick, @"^[\p{L}\p{N} ._-]+$")) return ProfileSaveResult.NicknameChars;

        // level and grade: the grade must belong to the level (high school = Grade 7-12, college = first to fifth year)
        var level = input.Level ?? "";
        if (!OnboardingOptions.Levels.Contains(level)) return ProfileSaveResult.Level;

        string? grade = null;
        if (level != "other")
        {
            grade = input.Grade;
            if (grade is null || !OnboardingOptions.GradesFor(level).Contains(grade)) return ProfileSaveResult.Grade;
        }

        // country (optional) and avatar (optional)
        string? country = null;
        if (!string.IsNullOrWhiteSpace(input.Country))
        {
            var found = ProfileOptions.FindCountry(input.Country);
            if (found is null) return ProfileSaveResult.Country;
            country = found.Code;
        }

        string? avatar = null;
        if (!string.IsNullOrWhiteSpace(input.Avatar))
        {
            var found = ProfileOptions.FindAvatar(input.Avatar);
            if (found is null) return ProfileSaveResult.Avatar;
            avatar = ProfileOptions.ToStoredAvatar(found.Key);
        }

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null) return ProfileSaveResult.Failed;

        if (await db.Users.AnyAsync(u => u.Nickname == nick && u.Id != userId))
            return ProfileSaveResult.NicknameTaken;

        user.Nickname = nick;
        user.EducationLevel = level;
        user.GradeOrYear = grade;
        user.Country = country;
        user.AvatarUrl = avatar;
        user.IsProfilePrivate = input.IsPrivate;

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            return ProfileSaveResult.NicknameTaken;   // the unique index on Nickname caught a race
        }

        return ProfileSaveResult.Ok;
    }
}