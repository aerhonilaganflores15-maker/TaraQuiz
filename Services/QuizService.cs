using Microsoft.EntityFrameworkCore;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

/// <summary>
/// Reads and saves quizzes. It opens its own short database scope for each call,
/// so it is safe to use from a live (Blazor Server) component as well as from normal pages.
/// </summary>
public class QuizService
{
    public const int GuestMaxQuizzes = 5;

    public virtual async Task<(int Count, int? Limit)> GetQuizQuotaAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var isGuest = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.IsGuestAccount)
            .FirstOrDefaultAsync();
        var count = await db.QuestionSets.AsNoTracking()
            .CountAsync(q => q.CreatedByUserId == userId);
        return (count, isGuest ? GuestMaxQuizzes : null);
    }
    // Colors given to a new subject, one after the other
    private static readonly string[] Palette =
        { "#0f766e", "#f97316", "#2563eb", "#9333ea", "#dc2626", "#ca8a04", "#0891b2", "#16a34a" };

    private readonly IServiceScopeFactory _scopes;

    public QuizService(IServiceScopeFactory scopes) => _scopes = scopes;

    private static string? Clean(string? text)
    {
        var t = text?.Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }

    /// <summary>Subjects this user already has quizzes in (used by the Create form).</summary>
    public virtual async Task<List<SubjectOption>> GetSubjectsAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        return await db.Subjects
            .AsNoTracking()
            .Where(s => s.Topics.Any(t => t.QuestionSets.Any(q => q.CreatedByUserId == userId)))
            .OrderBy(s => s.Name)
            .Select(s => new SubjectOption(s.Id, s.Name))
            .ToListAsync();
    }

    /// <summary>Topics of a subject that this user already has quizzes in.</summary>
    public virtual async Task<List<TopicOption>> GetTopicsAsync(string userId, int subjectId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        return await db.Topics
            .AsNoTracking()
            .Where(t => t.SubjectId == subjectId && t.QuestionSets.Any(q => q.CreatedByUserId == userId))
            .OrderBy(t => t.Name)
            .Select(t => new TopicOption(t.Id, t.Name))
            .ToListAsync();
    }

    /// <summary>All quizzes made by this user, newest first.</summary>
    public virtual async Task<List<LibraryItem>> GetLibraryAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        return await db.QuestionSets
            .AsNoTracking()
            .Where(q => q.CreatedByUserId == userId)
            .OrderByDescending(q => q.Id)
            .Select(q => new LibraryItem(
                q.Id,
                q.Title,
                q.Description,
                q.Topic != null ? q.Topic.Name : null,
                q.Topic != null ? q.Topic.Subject.Name : null,
                q.Topic != null ? q.Topic.Subject.Color : null,
                q.Questions.Count))
            .ToListAsync();
    }

    /// <summary>For each quiz this user has finished: how many times, best score and last time (used by the Library).</summary>
    public virtual async Task<Dictionary<int, AttemptSummary>> GetAttemptSummariesAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var rows = await db.Attempts
            .AsNoTracking()
            .Where(a => a.UserId == userId && a.IsCompleted && a.QuestionSetId != null)
            .GroupBy(a => a.QuestionSetId!.Value)
            .Select(g => new { QuizId = g.Key, Count = g.Count(), Best = g.Max(a => a.Score), Last = g.Max(a => a.CompletedAt) })
            .ToListAsync();

        return rows.ToDictionary(r => r.QuizId, r => new AttemptSummary(r.QuizId, r.Count, r.Best, r.Last));
    }

    /// <summary>Saves a new quiz with its questions and choices in one go. Returns the new quiz id.</summary>
    public virtual async Task<int> SaveAsync(string userId, QuizInput input)
    {

        var problem = QuizRules.Validate(input);
        if (problem is not null)
            throw new InvalidOperationException($"Quiz is not valid: {problem.Key}");

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var isGuest = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.IsGuestAccount)
            .FirstOrDefaultAsync();
        if (isGuest)
        {
            var existingCount = await db.QuestionSets.CountAsync(q => q.CreatedByUserId == userId);
            if (existingCount >= GuestMaxQuizzes)
                throw new InvalidOperationException("GUEST_QUIZ_LIMIT");
        }
        // ----- subject -----
        Subject subject;
        if (input.IsNewSubject)
        {
            var name = input.NewSubjectName.Trim();
            var found = await db.Subjects.FirstOrDefaultAsync(s => s.Name == name);
            if (found is null)
            {
                var count = await db.Subjects.CountAsync();
                found = new Subject { Name = name, Color = Palette[count % Palette.Length] };
            }
            subject = found;
        }
        else
        {
            var id = input.SubjectId!.Value;
            subject = await db.Subjects.FirstOrDefaultAsync(s =>
                          s.Id == id && s.Topics.Any(t => t.QuestionSets.Any(q => q.CreatedByUserId == userId)))
                      ?? throw new InvalidOperationException("Unknown subject.");
        }

        // ----- topic -----
        Topic topic;
        if (input.IsNewSubject || input.IsNewTopic)
        {
            var name = input.NewTopicName.Trim();
            Topic? found = null;

            if (subject.Id != 0)   // the subject is already in the database
                found = await db.Topics.FirstOrDefaultAsync(t => t.SubjectId == subject.Id && t.Name == name);

            topic = found ?? new Topic { Name = name, Subject = subject };
        }
        else
        {
            var id = input.TopicId!.Value;
            topic = await db.Topics.FirstOrDefaultAsync(t =>
                        t.Id == id && t.SubjectId == subject.Id &&
                        t.QuestionSets.Any(q => q.CreatedByUserId == userId))
                    ?? throw new InvalidOperationException("Unknown topic.");
        }

        // ----- quiz, questions, choices -----
        var language = input.Language == "Filipino" ? "Filipino" : "English";

        var set = new QuestionSet
        {
            Title = input.Title.Trim(),
            Description = Clean(input.Description),
            IsPrivate = true,
            CreatedByUserId = userId,
            Topic = topic
        };

        foreach (var q in input.Questions)
        {
            var cleanPassage = Clean(q.SourcePassage);
            if (cleanPassage is { Length: > 500 })
                cleanPassage = cleanPassage[..500];

            var question = new Question
            {
                Text = q.Text.Trim(),
                Explanation = Clean(q.Explanation),
                Difficulty = "Medium",
                Language = language,
                Type = q.Type,
                SourcePassage = cleanPassage,
                Topic = topic
            };

            if (q.Type == QuestionType.Identification)
            {
                question.Choices.Add(new Choice { Text = q.Answer.Trim(), IsCorrect = true });
            }
            else
            {
                for (var i = 0; i < q.Choices.Count; i++)
                {
                    if (string.IsNullOrWhiteSpace(q.Choices[i].Text)) continue;
                    question.Choices.Add(new Choice { Text = q.Choices[i].Text.Trim(), IsCorrect = i == q.Correct });
                }
            }

            set.Questions.Add(question);
        }

        db.QuestionSets.Add(set);
        await db.SaveChangesAsync();
        return set.Id;
    }

    /// <summary>Deletes one of the user's own quizzes (its questions and choices go with it). Returns true if one was deleted.</summary>
    public virtual async Task<bool> DeleteAsync(string userId, int quizId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var deleted = await db.QuestionSets
            .Where(q => q.Id == quizId && q.CreatedByUserId == userId)
            .ExecuteDeleteAsync();

        return deleted > 0;
    }
}

/// <summary>How a user did on one quiz so far.</summary>
public sealed record AttemptSummary(int QuizId, int Count, decimal Best, DateTime? Last);