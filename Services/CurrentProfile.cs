using Microsoft.AspNetCore.Identity;
using TaraQuiz.Data;

namespace TaraQuiz.Services;

/// <summary>What the pages need to know about the person using the site right now.</summary>
public sealed class ProfileInfo
{
    /// <summary>Signed in with an account.</summary>
    public bool IsAuthenticated { get; init; }

    /// <summary>No account, but finished the onboarding as a guest.</summary>
    public bool IsGuest { get; init; }

    public bool OnboardingCompleted { get; init; }
    public string? Nickname { get; init; }
    public string? FullName { get; init; }
    public string? Email { get; init; }
    public string? EducationLevel { get; init; }
    public string? GradeOrYear { get; init; }
    public int StreakDays { get; init; }
    public string? AvatarUrl { get; init; }
}

public sealed class CurrentProfile
{
    private readonly IHttpContextAccessor _http;
    private readonly UserManager<ApplicationUser> _users;
    private Task<ProfileInfo>? _task;

    public CurrentProfile(IHttpContextAccessor http, UserManager<ApplicationUser> users)
    {
        _http = http;
        _users = users;
    }

    // Iisang query lang kahit sabay-sabay tumawag ang layout at page.
    public Task<ProfileInfo> GetAsync() => _task ??= LoadAsync();

    private async Task<ProfileInfo> LoadAsync()
    {
        var ctx = _http.HttpContext;

        if (ctx?.User.Identity?.IsAuthenticated == true)
        {
            var user = await _users.GetUserAsync(ctx.User);
            if (user is not null)
            {
                return new ProfileInfo
                {
                    IsAuthenticated = true,
                    OnboardingCompleted = user.OnboardingCompleted,
                    Nickname = user.Nickname,
                    FullName = user.FullName,
                    Email = user.Email,
                    EducationLevel = user.EducationLevel,
                    GradeOrYear = user.GradeOrYear,
                    StreakDays = user.StreakDays,
                    AvatarUrl = user.AvatarUrl
                };
            }
        }

        var guest = GuestCookie.Read(ctx);
        return guest is null
            ? new ProfileInfo()
            : new ProfileInfo
            {
                IsGuest = true,
                OnboardingCompleted = true,
                Nickname = guest.Nickname,
                EducationLevel = guest.EducationLevel,
                GradeOrYear = guest.GradeOrYear
            };
    }
}