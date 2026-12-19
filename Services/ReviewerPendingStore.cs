using System.Collections.Concurrent;

namespace TaraQuiz.Services;

public sealed class ReviewerPendingJob
{
    public string JobId { get; init; } = "";
    public string UserId { get; init; } = "";
    public string Title { get; init; } = "Editorial Reviewer";
    public bool IsDone { get; set; }
    public int? ReviewerId { get; set; }
    public string? Error { get; set; }
}

public sealed class ReviewerPendingStore
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ConcurrentDictionary<string, ReviewerPendingJob> _jobs = new();

    public ReviewerPendingStore(IServiceScopeFactory scopes) => _scopes = scopes;

    public string StartJob(
        string userId,
        string sourceType,
        string title,
        string subject,
        string rawText,
        string lang,
        string detailLevel,
        IReadOnlyList<PdfEmbeddedImage>? pdfImages)
    {
        var jobId = Guid.NewGuid().ToString("N")[..12];
        var job = new ReviewerPendingJob { JobId = jobId, UserId = userId, Title = string.IsNullOrWhiteSpace(title) ? "Editorial Reviewer" : title };
        _jobs[jobId] = job;

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var revSvc = scope.ServiceProvider.GetRequiredService<ReviewerExportService>();
                var res = await revSvc.GenerateFromNotesAsync(userId, sourceType, title, subject, rawText, lang, detailLevel, pdfImages);
                if (res.Ok && res.ReviewerId is int id)
                    job.ReviewerId = id;
                else
                    job.Error = res.Error ?? "Could not generate reviewer.";
            }
            catch
            {
                job.Error = "Could not generate reviewer.";
            }
            finally
            {
                job.IsDone = true;
            }
        });

        return jobId;
    }

    public ReviewerPendingJob? Get(string jobId, string userId)
        => _jobs.TryGetValue(jobId, out var job) && job.UserId == userId ? job : null;

    public void Remove(string jobId) => _jobs.TryRemove(jobId, out _);
}