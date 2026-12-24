using System.Net;
using Microsoft.EntityFrameworkCore;
using TaraQuiz.Data;

namespace TaraQuiz.Services;

public sealed class StudyReminderService : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _config;
    private readonly ILogger<StudyReminderService> _logger;

    public StudyReminderService(
        IServiceScopeFactory scopes,
        IConfiguration config,
        ILogger<StudyReminderService> logger)
    {
        _scopes = scopes;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await RunCycleAsync(stoppingToken);

        using var timer = new PeriodicTimer(Interval);
        while (!stoppingToken.IsCancellationRequested &&
               await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunCycleAsync(stoppingToken);
        }
    }

    private async Task RunCycleAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config["Email:Host"]))
            return;

        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var emailSender = scope.ServiceProvider.GetRequiredService<EmailSender>();
            var progress = scope.ServiceProvider.GetRequiredService<ProgressService>();
            var quizzes = scope.ServiceProvider.GetRequiredService<QuizService>();

            var candidates = await db.Users
                .AsNoTracking()
                .Where(u => u.EmailRemindersEnabled
                            && !u.IsGuestAccount
                            && u.Email != null
                            && u.Email != "")
                .Select(u => new
                {
                    u.Id,
                    u.Email,
                    u.Nickname,
                    u.FullName,
                    u.PreferredLanguage,
                    u.TimeZone,
                    u.LastReminderSentUtc
                })
                .OrderBy(u => u.LastReminderSentUtc)
                .ThenBy(u => u.Id)
                .Take(100)
                .ToListAsync(ct);

            if (candidates.Count == 0) return;

            var nowUtc = DateTime.UtcNow;

            foreach (var u in candidates)
            {
                if (ct.IsCancellationRequested) break;

                var localNow = ProgressService.ToUserLocal(nowUtc, u.TimeZone);
                if (localNow.Hour < 18 || localNow.Hour >= 22)
                    continue;

                if (u.LastReminderSentUtc.HasValue)
                {
                    var lastSentLocalDate = ProgressService.ToUserLocal(u.LastReminderSentUtc.Value, u.TimeZone).Date;
                    if (lastSentLocalDate >= localNow.Date)
                        continue;
                }

                var snap = await progress.GetStreakSnapshotAsync(u.Id);
                var goal = await progress.GetDailyGoalSnapshotAsync(u.Id);
                var reviewSummary = await quizzes.GetSmartReviewSummaryAsync(u.Id);

                if (snap.IsActiveToday && goal.IsReached && reviewSummary.DueCount == 0)
                    continue;

                var isPh = string.Equals(Localizer.Normalize(u.PreferredLanguage), "ph", StringComparison.OrdinalIgnoreCase);
                var displayName = !string.IsNullOrWhiteSpace(u.Nickname) ? u.Nickname! : (u.FullName ?? "Learner");

                var subject = isPh
                    ? (snap.DisplayStreakDays > 0 && !snap.IsActiveToday
                        ? $"🔥 Ituloy ang {snap.DisplayStreakDays}-day streak mo sa TaraQuiz!"
                        : "🦉 Oras na para sa mabilisang study session sa TaraQuiz!")
                    : (snap.DisplayStreakDays > 0 && !snap.IsActiveToday
                        ? $"🔥 Keep your {snap.DisplayStreakDays}-day TaraQuiz streak alive!"
                        : "🦉 Time for a quick TaraQuiz study session!");

                var html = BuildReminderEmail(displayName, snap, goal, reviewSummary.DueCount, isPh);
                var sent = await emailSender.SendAsync(u.Email!, subject, html);
                if (sent)
                {
                    await db.Users
                        .Where(x => x.Id == u.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastReminderSentUtc, nowUtc), ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "StudyReminderService cycle failed safely.");
        }
    }

    private static string BuildReminderEmail(
        string name,
        StreakCalendarSnapshot streak,
        DailyGoalSnapshot goal,
        int dueCount,
        bool isPh)
    {
        var safeName = WebUtility.HtmlEncode(name);
        var title = isPh
            ? $"Kumusta, {safeName}! Handa na ba ang 5-minute study mo?"
            : $"Hey {safeName}! Ready for a quick 5-minute study session?";

        string body;
        if (streak.DisplayStreakDays > 0 && !streak.IsActiveToday)
        {
            body = isPh
                ? $"Hindi pa active ang <strong>{streak.DisplayStreakDays}-day streak</strong> mo today! Mag-sagot ng isang quiz, Smart Review, o magbasa ng reviewer nang 5 minuto para hindi maputol."
                : $"Your <strong>{streak.DisplayStreakDays}-day streak</strong> isn't lit yet today! Finish one quick quiz, Smart Review, or read a reviewer for 5 minutes to keep it alive.";
        }
        else if (dueCount > 0)
        {
            body = isPh
                ? $"Mayroon kang <strong>{dueCount} cards</strong> na naka-schedule sa Smart Review ngayon ({goal.CompletedToday}/{goal.Target} sa daily goal mo)."
                : $"You have <strong>{dueCount} Smart Review cards</strong> due right now ({goal.CompletedToday}/{goal.Target} toward today's study goal).";
        }
        else
        {
            body = isPh
                ? $"Naka-{goal.CompletedToday}/{goal.Target} items ka na sa daily study goal mo today. Tara, tapusin na natin!"
                : $"You're at {goal.CompletedToday}/{goal.Target} items on today's study goal. Jump back in whenever you're ready!";
        }

        var cta = isPh ? "Magbukas ng TaraQuiz" : "Open TaraQuiz";
        var footerNote = isPh
            ? "Natatanggap mo ito dahil naka-on ang Email Study Reminders sa Settings mo."
            : "You're receiving this because Email Study Reminders are enabled in your Settings.";

        return $@"
<!DOCTYPE html>
<html lang=""{(isPh ? "tl" : "en")}"">
<head><meta charset=""UTF-8"" /><meta name=""viewport"" content=""width=device-width, initial-scale=1.0"" /></head>
<body style=""margin:0;padding:0;background-color:#f4faf8;font-family:'Segoe UI',Arial,sans-serif;color:#102a2a;"">
  <table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""background-color:#f4faf8;padding:32px 16px;"">
    <tr><td align=""center"">
      <table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""max-width:520px;background-color:#ffffff;border:1px solid #dcebe7;border-radius:24px;overflow:hidden;"">
        <tr><td style=""height:6px;background:linear-gradient(90deg,#0f766e,#f97316);font-size:0;line-height:0;"">&nbsp;</td></tr>
        <tr><td style=""padding:32px 28px 28px;text-align:center;"">
          <div style=""font-size:24px;font-weight:900;margin-bottom:14px;"">🦉 Tara<span style=""color:#f97316;"">Quiz</span></div>
          <h1 style=""margin:0 0 12px;font-size:20px;font-weight:800;line-height:1.35;"">{title}</h1>
          <p style=""margin:0 0 22px;font-size:15px;line-height:1.6;color:#475569;"">{body}</p>
          <div style=""display:inline-block;padding:10px 18px;border-radius:14px;background-color:#fff7ed;border:1px solid #fed7aa;color:#c2410c;font-weight:800;font-size:14px;"">
            🔥 {streak.DisplayStreakDays} {(isPh ? "araw na streak" : "day streak")} &nbsp;·&nbsp; 🎯 {goal.CompletedToday}/{goal.Target} today
          </div>
          <p style=""margin:22px 0 0;font-size:13px;font-weight:700;color:#0f766e;"">{cta} →</p>
        </td></tr>
        <tr><td style=""background-color:#f4faf8;border-top:1px solid #dcebe7;padding:14px 20px;font-size:12px;color:#64748b;text-align:center;"">{footerNote}</td></tr>
      </table>
    </td></tr>
  </table>
</body>
</html>";
    }
}