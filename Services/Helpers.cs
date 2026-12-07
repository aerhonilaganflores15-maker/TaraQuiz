using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace TaraQuiz.Services;

public static class UrlHelpers
{
    /// <summary>Only allows links that stay inside our own site (for example "/home").</summary>
    public static string Safe(string? url, string fallback)
    {
        if (string.IsNullOrWhiteSpace(url)) return fallback;
        if (!url.StartsWith('/')) return fallback;
        if (url.StartsWith("//") || url.StartsWith("/\\")) return fallback;
        return url;
    }
}

/// <summary>The choices in the onboarding questions, plus the cleaning of what the browser sends back.</summary>
public static class OnboardingOptions
{
    public static readonly string[] Levels = { "elementary", "highschool", "college", "other" };
    public static readonly string[] Purposes = { "school", "exam", "hobby", "boredom", "teach" };
    public static readonly string[] Interests =
        { "math", "science", "english", "filipino", "history", "it", "languages", "arts", "health", "business", "games" };
    public static readonly string[] Referrals = { "friend", "teacher", "social", "search", "other" };

    public static IEnumerable<string> GradesFor(string level) => level switch
    {
        "elementary" => Enumerable.Range(1, 6).Select(n => "g" + n),
        "highschool" => Enumerable.Range(7, 6).Select(n => "g" + n),
        "college" => Enumerable.Range(1, 5).Select(n => "y" + n),
        _ => Enumerable.Empty<string>()
    };

    private static readonly Regex NicknamePattern = new(@"^[\p{L}\p{N} ._-]{3,20}$", RegexOptions.Compiled);
    private static readonly Regex ManySpaces = new(@"\s+", RegexOptions.Compiled);

    public static string? CleanNickname(string? value)
    {
        var v = ManySpaces.Replace((value ?? "").Trim(), " ");
        return NicknamePattern.IsMatch(v) ? v : null;
    }

    public static string? CleanLevel(string? value) =>
        value is not null && Levels.Contains(value) ? value : null;

    public static string? CleanGrade(string? level, string? grade) =>
        level is not null && grade is not null && GradesFor(level).Contains(grade) ? grade : null;

    public static string? CleanList(string? csv, string[] allowed)
    {
        if (string.IsNullOrWhiteSpace(csv)) return null;

        var picked = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => allowed.Contains(x))
            .Distinct()
            .ToArray();

        return picked.Length == 0 ? null : string.Join(",", picked);
    }

    public static string? CleanReferral(string? value) =>
        value is not null && Referrals.Contains(value) ? value : null;
}

/// <summary>What a guest (no account) told us in the onboarding. It is kept in a cookie, not in the database.</summary>
public sealed class GuestProfile
{
    public string? Nickname { get; set; }
    public string? EducationLevel { get; set; }
    public string? GradeOrYear { get; set; }
    public string? Purposes { get; set; }
    public string? Interests { get; set; }
    public string? Referral { get; set; }
}

public static class GuestCookie
{
    public const string Name = "tq_guest";

    public static GuestProfile? Read(HttpContext? ctx)
    {
        var raw = ctx?.Request.Cookies[Name];
        if (string.IsNullOrWhiteSpace(raw)) return null;

        try
        {
            var json = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(raw));
            var guest = JsonSerializer.Deserialize<GuestProfile>(json);

            // The cookie lives in the browser, so clean it again before trusting it.
            var nickname = OnboardingOptions.CleanNickname(guest?.Nickname);
            if (guest is null || nickname is null) return null;

            var level = OnboardingOptions.CleanLevel(guest.EducationLevel);
            return new GuestProfile
            {
                Nickname = nickname,
                EducationLevel = level,
                GradeOrYear = OnboardingOptions.CleanGrade(level, guest.GradeOrYear),
                Purposes = OnboardingOptions.CleanList(guest.Purposes, OnboardingOptions.Purposes),
                Interests = OnboardingOptions.CleanList(guest.Interests, OnboardingOptions.Interests),
                Referral = OnboardingOptions.CleanReferral(guest.Referral)
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static void Write(HttpContext ctx, GuestProfile guest)
    {
        var json = JsonSerializer.Serialize(guest);
        ctx.Response.Cookies.Append(Name, WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(json)), new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            SameSite = SameSiteMode.Lax,
            Secure = ctx.Request.IsHttps
        });
    }

    public static void Clear(HttpContext ctx) => ctx.Response.Cookies.Delete(Name);
}
