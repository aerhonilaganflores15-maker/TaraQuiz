using Microsoft.EntityFrameworkCore;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

/// <summary>
/// Reads and saves quizzes, manages Smart Review, Leitner schedules, and diagnostics.
/// Uses short-lived database scopes safe for Blazor Server interactive circuits.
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
            if (subject.Id != 0)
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

    // -----------------------------------------------------------------------
    // NEW (Batch 5): Weak Topics & Diagnostics
    // -----------------------------------------------------------------------

    public virtual async Task<List<WeakTopicInfo>> GetWeakTopicsAsync(string userId, int take = 4)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var answers = await db.AttemptAnswers
            .AsNoTracking()
            .Where(aa => aa.Attempt.UserId == userId && aa.QuestionId != null)
            .Join(db.Questions.AsNoTracking().Include(q => q.Topic).ThenInclude(t => t!.Subject),
                  aa => aa.QuestionId!.Value,
                  q => q.Id,
                  (aa, q) => new
                  {
                      TopicId = q.TopicId != null ? q.TopicId.Value : 0,
                      TopicName = q.Topic != null ? q.Topic.Name : "General",
                      SubjectName = q.Topic != null && q.Topic.Subject != null ? q.Topic.Subject.Name : "General",
                      SubjectColor = q.Topic != null && q.Topic.Subject != null ? (q.Topic.Subject.Color ?? "#0f766e") : "#0f766e",
                      aa.IsCorrect,
                      aa.Revealed,
                      QuizId = aa.Attempt.QuestionSetId
                  })
            .Where(x => x.TopicId != 0)
            .ToListAsync();

        if (answers.Count == 0) return new();

        var grouped = answers
            .GroupBy(a => a.TopicId)
            .Select(g =>
            {
                var total = g.Count();
                var correct = g.Count(x => x.IsCorrect && !x.Revealed);
                var accuracy = (int)Math.Round((double)correct * 100.0 / total);
                var first = g.First();
                var sampleQuizId = g.Select(x => x.QuizId).FirstOrDefault(id => id != null);
                return new WeakTopicInfo(
                    g.Key,
                    first.TopicName,
                    first.SubjectName,
                    first.SubjectColor,
                    accuracy,
                    total,
                    sampleQuizId);
            })
            .Where(t => t.AccuracyPct < 85)
            .OrderBy(t => t.AccuracyPct)
            .ThenByDescending(t => t.TotalAttempts)
            .Take(take)
            .ToList();

        return grouped;
    }

    // -----------------------------------------------------------------------
    // NEW (Batch 5): Exam Schedule Plans
    // -----------------------------------------------------------------------

    public virtual async Task<List<ExamPlanInfo>> GetUpcomingExamPlansAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var plans = await db.ExamPlans
            .AsNoTracking()
            .Include(ep => ep.Subject)
            .Where(ep => ep.UserId == userId && ep.IsActive)
            .OrderBy(ep => ep.ExamDate)
            .ToListAsync();

        var now = DateTime.UtcNow.Date;
        return plans.Select(p =>
        {
            var days = (int)Math.Ceiling((p.ExamDate.Date - now).TotalDays);
            return new ExamPlanInfo(
                p.Id,
                p.SubjectId,
                p.Subject != null ? p.Subject.Name : null,
                p.Subject != null ? p.Subject.Color : null,
                p.ExamDate,
                days,
                p.DailyQuestionCount);
        }).ToList();
    }

    public virtual async Task SaveExamPlanAsync(string userId, int? subjectId, DateTime examDate, int dailyCount = 5)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var existing = await db.ExamPlans
            .FirstOrDefaultAsync(ep => ep.UserId == userId && ep.SubjectId == subjectId && ep.IsActive);

        if (existing != null)
        {
            existing.ExamDate = examDate;
            existing.DailyQuestionCount = dailyCount;
        }
        else
        {
            db.ExamPlans.Add(new ExamPlan
            {
                UserId = userId,
                SubjectId = subjectId,
                ExamDate = examDate,
                DailyQuestionCount = dailyCount,
                IsActive = true
            });
        }

        await db.SaveChangesAsync();
    }

    public virtual async Task DeleteExamPlanAsync(string userId, int planId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        await db.ExamPlans
            .Where(ep => ep.Id == planId && ep.UserId == userId)
            .ExecuteDeleteAsync();
    }

    // -----------------------------------------------------------------------
    // NEW (Batch 5): Smart Review & Leitner Progression
    // -----------------------------------------------------------------------

    public virtual async Task<SmartReviewSummary> GetSmartReviewSummaryAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var now = DateTime.UtcNow;

        var scheduledDue = await db.ReviewSchedules
            .AsNoTracking()
            .CountAsync(rs => rs.UserId == userId && !rs.IsMastered && (rs.NextReviewDate == null || rs.NextReviewDate <= now));

        var recentMistakesCount = await db.AttemptAnswers
            .AsNoTracking()
            .Where(aa => aa.Attempt.UserId == userId && (!aa.IsCorrect || aa.Revealed || aa.DurationSeconds > 10) && aa.QuestionId != null)
            .Select(aa => aa.QuestionId!.Value)
            .Distinct()
            .CountAsync(qid => !db.ReviewSchedules.Any(rs => rs.UserId == userId && rs.QuestionId == qid && rs.IsMastered));

        var dueTotal = Math.Max(scheduledDue, recentMistakesCount);

        var masteredCount = await db.ReviewSchedules
            .AsNoTracking()
            .CountAsync(rs => rs.UserId == userId && rs.IsMastered);

        var nextExam = await db.ExamPlans
            .AsNoTracking()
            .Include(ep => ep.Subject)
            .Where(ep => ep.UserId == userId && ep.IsActive && ep.ExamDate.Date >= now.Date)
            .OrderBy(ep => ep.ExamDate)
            .FirstOrDefaultAsync();

        int? daysLeft = nextExam != null ? (int)Math.Ceiling((nextExam.ExamDate.Date - now.Date).TotalDays) : null;
        string? subjName = nextExam?.Subject?.Name;

        return new SmartReviewSummary(dueTotal, masteredCount, daysLeft, subjName);
    }

    public virtual async Task RecordSmartReviewAnswerAsync(string userId, int questionId, bool isCorrect, int durationSeconds)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var schedule = await db.ReviewSchedules
            .FirstOrDefaultAsync(rs => rs.UserId == userId && rs.QuestionId == questionId);

        var isFastAndCorrect = isCorrect && durationSeconds <= 10;

        if (schedule == null)
        {
            schedule = new ReviewSchedule
            {
                UserId = userId,
                QuestionId = questionId,
                BoxNumber = isFastAndCorrect ? 2 : 1,
                ConsecutiveFastCorrect = isFastAndCorrect ? 1 : 0,
                IsMastered = false,
                LastReviewedAt = DateTime.UtcNow,
                IntervalDays = isFastAndCorrect ? 3 : 1,
                NextReviewDate = DateTime.UtcNow.AddDays(isFastAndCorrect ? 3 : 1)
            };
            db.ReviewSchedules.Add(schedule);
        }
        else
        {
            schedule.LastReviewedAt = DateTime.UtcNow;
            if (isFastAndCorrect)
            {
                schedule.ConsecutiveFastCorrect++;
                if (schedule.ConsecutiveFastCorrect >= 2)
                {
                    schedule.BoxNumber = Math.Min(5, schedule.BoxNumber + 1);
                    if (schedule.BoxNumber >= 5)
                    {
                        schedule.IsMastered = true;
                    }
                }
                schedule.IntervalDays = schedule.BoxNumber switch
                {
                    1 => 1,
                    2 => 3,
                    3 => 7,
                    4 => 14,
                    _ => 30
                };
                schedule.NextReviewDate = DateTime.UtcNow.AddDays(schedule.IntervalDays);
            }
            else
            {
                schedule.ConsecutiveFastCorrect = 0;
                schedule.BoxNumber = 1;
                schedule.IntervalDays = 1;
                schedule.IsMastered = false;
                schedule.NextReviewDate = DateTime.UtcNow.AddDays(1);
            }
        }

        await db.SaveChangesAsync();
    }

    public virtual async Task<List<SmartReviewItem>> GetSmartReviewQuestionsAsync(string userId, int? subjectId = null)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var query = db.ReviewSchedules
            .Include(rs => rs.Question)
            .ThenInclude(q => q!.Choices)
            .Include(rs => rs.Question)
            .ThenInclude(q => q!.Topic)
            .ThenInclude(t => t!.Subject)
            .Where(rs => rs.UserId == userId && !rs.IsMastered);

        if (subjectId.HasValue)
        {
            query = query.Where(rs => rs.Question != null && rs.Question.Topic != null && rs.Question.Topic.SubjectId == subjectId.Value);
        }

        var list = await query.ToListAsync();

        if (!list.Any() && subjectId.HasValue)
        {
            var unfilteredQuestions = await db.Questions
                .Include(q => q.Choices)
                .Include(q => q.Topic)
                .ThenInclude(t => t!.Subject)
                .Where(q => q.Topic != null && q.Topic.SubjectId == subjectId.Value)
                .ToListAsync();

            return unfilteredQuestions.Select(q => new SmartReviewItem(
                q.Id,
                q.Text,
                q.Explanation, // Clue/Explanation
                q.Type,
                q.Choices.FirstOrDefault(c => c.IsCorrect)?.Text, // Correct answer text for identification
                q.Choices.Select(c => new SmartReviewChoice(c.Id, c.Text, c.IsCorrect)).ToList(),
                1,
                0,
                q.Topic?.Name,
                q.Topic?.Subject?.Name,
                q.Topic?.Subject?.Color
            )).ToList();
        }

        return list.Select(rs => new SmartReviewItem(
            rs.QuestionId,
            rs.Question?.Text ?? "",
            rs.Question?.Explanation,
            rs.Question?.Type ?? QuestionType.MultipleChoice,
            rs.Question?.Choices.FirstOrDefault(c => c.IsCorrect)?.Text,
            rs.Question?.Choices.Select(c => new SmartReviewChoice(c.Id, c.Text, c.IsCorrect)).ToList() ?? new(),
            rs.BoxNumber,
            0,
            rs.Question?.Topic?.Name,
            rs.Question?.Topic?.Subject?.Name,
            rs.Question?.Topic?.Subject?.Color
        )).ToList();
    }
}
/// <summary>How a user did on one quiz so far.</summary>
public sealed record AttemptSummary(int QuizId, int Count, decimal Best, DateTime? Last);