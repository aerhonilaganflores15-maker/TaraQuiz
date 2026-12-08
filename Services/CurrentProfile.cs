using Microsoft.AspNetCore.Identity;
using TaraQuiz.Data;

namespace TaraQuiz.Services;

public sealed class ProfileInfo
{
    public string? UserId { get; init; }
    public bool IsAuthenticated { get; init; }
    public bool IsGuest { get; init; }
    public bool OnboardingCompleted { get; init; }
    public string? Nickname { get; init; }
    public string? FullName { get; init; }
    public string? Email { get; init; }
    public string? EducationLevel { get; init; }
    public string? GradeOrYear { get; init; }
    public int StreakDays { get; init; }
    public bool IsStreakActiveToday { get; init; }
    public string? AvatarUrl { get; init; }
    public bool ShowFloatingAi { get; init; } = true;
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

    public Task<ProfileInfo> GetAsync() => _task ??= LoadAsync();

    private async Task<ProfileInfo> LoadAsync()
    {
        var ctx = _http.HttpContext;
        if (ctx?.User.Identity?.IsAuthenticated == true)
        {
            var user = await _users.GetUserAsync(ctx.User);
            if (user is not null)
            {
                var (displayStreak, activeToday) = ProgressService.ComputeEffectiveStreak(
                    user.StreakDays, user.LastActivity, user.TimeZone);

                return new ProfileInfo
                {
                    UserId = user.Id,
                    IsAuthenticated = !user.IsGuestAccount,
                    IsGuest = user.IsGuestAccount,
                    OnboardingCompleted = user.OnboardingCompleted,
                    Nickname = user.Nickname,
                    FullName = user.FullName,
                    Email = user.Email,
                    EducationLevel = user.EducationLevel,
                    GradeOrYear = user.GradeOrYear,
                    StreakDays = displayStreak,
                    IsStreakActiveToday = activeToday,
                    AvatarUrl = user.AvatarUrl,
                    ShowFloatingAi = user.ShowFloatingAi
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
                GradeOrYear = guest.GradeOrYear,
                ShowFloatingAi = true
            };
    }
}