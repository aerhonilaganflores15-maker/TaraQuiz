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
    public int DailyGoalTarget { get; init; } = 15;
    public bool EmailRemindersEnabled { get; init; }
    public bool IsLibraryPublic { get; init; }
    public int TaraCoins { get; init; }
    public string EquippedFrameKey { get; init; } = "common";
    public int DailyGoalMinutes { get; init; } = 15;
    public string ThemePreference { get; init; } = "system";
}

public sealed class CurrentProfile
{
    private readonly IHttpContextAccessor _http;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ProgressService _progress;
    private Task<ProfileInfo>? _task;

    public CurrentProfile(
        IHttpContextAccessor http,
        UserManager<ApplicationUser> users,
        ProgressService progress)
    {
        _http = http;
        _users = users;
        _progress = progress;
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
                int displayStreak = 0;
                bool activeToday = false;
                if (!user.IsGuestAccount)
                {
                    var snap = await _progress.GetStreakSnapshotAsync(user.Id);
                    displayStreak = snap.DisplayStreakDays;
                    activeToday = snap.IsActiveToday;
                }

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
                    ShowFloatingAi = user.ShowFloatingAi,
                    DailyGoalTarget = Math.Clamp(user.DailyGoalTarget, 5, 100),
                    EmailRemindersEnabled = user.EmailRemindersEnabled,
                    IsLibraryPublic = user.IsLibraryPublic,
                    TaraCoins = user.TaraCoins,
                    EquippedFrameKey = string.IsNullOrWhiteSpace(user.EquippedFrameKey) ? "common" : user.EquippedFrameKey,
                    DailyGoalMinutes = user.DailyGoalMinutes is 5 or 15 or 30 or 60 ? user.DailyGoalMinutes : 15,
                    ThemePreference = string.IsNullOrWhiteSpace(user.ThemePreference) ? "system" : user.ThemePreference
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
                ShowFloatingAi = true,
                EquippedFrameKey = "common"
            };
    }
}