using Microsoft.EntityFrameworkCore;
using TaraQuiz.Data;

namespace TaraQuiz.Services;

public sealed class GuestCleanupService : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private static readonly TimeSpan IdleMaxAge = TimeSpan.FromHours(24);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<GuestCleanupService> _logger;

    public GuestCleanupService(IServiceScopeFactory scopes, ILogger<GuestCleanupService> logger)
    {
        _scopes = scopes;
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

        await PurgeExpiredGuestsAsync(stoppingToken);
        await PurgeExpiredRecentChatsAsync(stoppingToken);
        using var timer = new PeriodicTimer(Interval);
        while (!stoppingToken.IsCancellationRequested &&
               await timer.WaitForNextTickAsync(stoppingToken))
        {
            await PurgeExpiredGuestsAsync(stoppingToken);
            await PurgeExpiredRecentChatsAsync(stoppingToken);
        }
    }

    private async Task PurgeExpiredRecentChatsAsync(CancellationToken ct)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-7);
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var removed = await db.AiJobs
                .Where(j => (j.Provider == "taraquiz-chat" || j.Provider == "taraquiz-tutor" || j.Provider == "taraquiz-owlchat") && j.CreatedAt < cutoff)
                .ExecuteDeleteAsync(ct);
            if (removed > 0)
                _logger.LogInformation("GuestCleanupService removed {Count} expired recent chat(s) (>7d idle).", removed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Recent chat cleanup cycle failed safely.");
        }
    }

    private async Task PurgeExpiredGuestsAsync(CancellationToken ct)
    {
        try
        {
            var cutoff = DateTime.UtcNow - IdleMaxAge;
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var expiredIds = await db.Users
                .AsNoTracking()
                .Where(u => u.IsGuestAccount && u.LastActivity < cutoff)
                .OrderBy(u => u.LastActivity)
                .Select(u => u.Id)
                .Take(50)
                .ToListAsync(ct);

            if (expiredIds.Count == 0) return;

            // Delete SetNull / nested dependents cleanly in FK-safe order first
            await db.Attempts
                .Where(a => a.UserId != null && expiredIds.Contains(a.UserId))
                .ExecuteDeleteAsync(ct);

            await db.QuestionSets
                .Where(qs => qs.CreatedByUserId != null && expiredIds.Contains(qs.CreatedByUserId))
                .ExecuteDeleteAsync(ct);

            await db.Documents
                .Where(d => d.UploadedByUserId != null && expiredIds.Contains(d.UploadedByUserId))
                .ExecuteDeleteAsync(ct);

            await db.AiJobs
                .Where(j => j.CreatedByUserId != null && expiredIds.Contains(j.CreatedByUserId))
                .ExecuteDeleteAsync(ct);

            var removed = await db.Users
                .Where(u => expiredIds.Contains(u.Id))
                .ExecuteDeleteAsync(ct);

            if (removed > 0)
                _logger.LogInformation("GuestCleanupService removed {Count} expired guest account(s).", removed);
        }
        catch (OperationCanceledException)
        {
            // App shutting down
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GuestCleanupService cycle failed safely.");
        }
    }
}