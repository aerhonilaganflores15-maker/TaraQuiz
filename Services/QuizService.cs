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
    public const int FastThresholdSeconds = 10;

    private static DateTime LocalToday => DateTime.UtcNow.AddHours(8).Date;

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
                q.Questions.Count,
                q.Questions.Any(qq => qq.SourcePassage != null && qq.SourcePassage != ""),
                q.SortOrder,
                q.Topic != null ? q.Topic.SortOrder : 0))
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
        scope.ServiceProvider.GetService<LibraryRefreshService>()?.Notify(userId);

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

        if (deleted > 0)
            scope.ServiceProvider.GetService<LibraryRefreshService>()?.Notify(userId);
        return deleted > 0;
    }

    // -----------------------------------------------------------------------
    // Weak Topics & Diagnostics (Accurate latest-state calculation per question)
    // -----------------------------------------------------------------------

    public virtual async Task<List<WeakTopicInfo>> GetWeakTopicsAsync(string userId, int take = 4)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var userQuestions = await db.Questions
            .AsNoTracking()
            .Where(q => q.QuestionSet != null && q.QuestionSet.CreatedByUserId == userId
                        && q.TopicId != null && q.Topic != null)
            .Select(q => new
            {
                QuestionId = q.Id,
                QuestionSetId = q.QuestionSetId,
                TopicId = q.TopicId!.Value,
                TopicName = q.Topic!.Name,
                SubjectId = q.Topic.SubjectId,
                SubjectName = q.Topic.Subject != null ? q.Topic.Subject.Name : "General",
                SubjectColor = q.Topic.Subject != null ? (q.Topic.Subject.Color ?? "#0f766e") : "#0f766e"
            })
            .ToListAsync();

        if (userQuestions.Count == 0) return new();

        var attemptAnswers = await db.AttemptAnswers
            .AsNoTracking()
            .Where(aa => aa.Attempt.UserId == userId && aa.Attempt.IsCompleted && aa.QuestionId != null)
            .Select(aa => new
            {
                aa.Id,
                QuestionId = aa.QuestionId!.Value,
                aa.IsCorrect,
                aa.Revealed,
                aa.DurationSeconds,
                CompletedAt = aa.Attempt.CompletedAt ?? DateTime.MinValue
            })
            .ToListAsync();

        var schedules = await db.ReviewSchedules
            .AsNoTracking()
            .Where(rs => rs.UserId == userId)
            .Select(rs => new
            {
                rs.QuestionId,
                rs.IsMastered,
                rs.LastReviewedAt,
                rs.NextReviewDate
            })
            .ToListAsync();

        var latestAnswerByQ = attemptAnswers
            .GroupBy(a => a.QuestionId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id).First());

        var scheduleByQ = schedules
            .GroupBy(s => s.QuestionId)
            .ToDictionary(g => g.Key, g => g.First());

        var now = DateTime.UtcNow;

        var evaluated = userQuestions
            .Select(q =>
            {
                var hasAns = latestAnswerByQ.TryGetValue(q.QuestionId, out var ans);
                var hasRs = scheduleByQ.TryGetValue(q.QuestionId, out var rs);

                if (!hasAns && (!hasRs || rs!.LastReviewedAt == null))
                    return (HasData: false, Score: 1.0, q);

                double score;
                if (hasRs && rs!.LastReviewedAt.HasValue && (!hasAns || rs.LastReviewedAt.Value >= ans!.CompletedAt))
                {
                    score = (rs.IsMastered || (rs.NextReviewDate.HasValue && rs.NextReviewDate.Value > now)) ? 1.0 : 0.0;
                }
                else
                {
                    if (!ans!.IsCorrect || ans.Revealed)
                        score = 0.0;
                    else if (ans.DurationSeconds > FastThresholdSeconds)
                        score = 0.5;
                    else
                        score = 1.0;
                }

                return (HasData: true, Score: score, q);
            })
            .Where(x => x.HasData)
            .ToList();

        if (evaluated.Count == 0) return new();

        var grouped = evaluated
            .GroupBy(x => x.q.TopicId)
            .Select(g =>
            {
                var total = g.Count();
                var accuracy = (int)Math.Round(g.Average(x => x.Score) * 100.0);
                var first = g.First().q;

                // Pick the active quiz in this topic that has the most weak questions (fallback to newest quiz in topic)
                var sampleQuizId = g
                    .Where(x => x.q.QuestionSetId.HasValue)
                    .GroupBy(x => x.q.QuestionSetId!.Value)
                    .OrderByDescending(qg => qg.Count(x => x.Score < 1.0))
                    .ThenByDescending(qg => qg.Key)
                    .Select(qg => (int?)qg.Key)
                    .FirstOrDefault();

                return new WeakTopicInfo(
                    g.Key,
                    first.TopicName,
                    first.SubjectName,
                    first.SubjectColor,
                    accuracy,
                    total,
                    sampleQuizId,
                    first.SubjectId);
            })
            .Where(t => t.AccuracyPct < 85)
            .OrderBy(t => t.AccuracyPct)
            .ThenByDescending(t => t.TotalAttempts)
            .ThenBy(t => t.TopicName, StringComparer.CurrentCultureIgnoreCase)
            .Take(take)
            .ToList();

        return grouped;
    }

    // -----------------------------------------------------------------------
    // Exam Schedule Plans (Synced sorting with Home & Smart Review)
    // -----------------------------------------------------------------------

    public virtual async Task<List<ExamPlanInfo>> GetUpcomingExamPlansAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var today = LocalToday;

        var plans = await db.ExamPlans
            .AsNoTracking()
            .Include(ep => ep.Subject)
            .Where(ep => ep.UserId == userId && ep.IsActive && ep.ExamDate.Date >= today)
            .OrderBy(ep => ep.ExamDate.Date)
            .ThenBy(ep => ep.Subject != null ? ep.Subject.Name : "")
            .ToListAsync();

        return plans.Select(p =>
        {
            var days = Math.Max(0, (int)(p.ExamDate.Date - today).TotalDays);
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
    // Smart Review & Leitner Progression (Synced Across Home & Review)
    // -----------------------------------------------------------------------

    public virtual async Task<List<SmartReviewSubjectInfo>> GetSmartReviewSubjectStatusesAsync(string userId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var now = DateTime.UtcNow;
        var today = LocalToday;

        var userQuestions = await db.Questions
            .AsNoTracking()
            .Where(q => q.QuestionSet != null && q.QuestionSet.CreatedByUserId == userId
                        && q.Topic != null && q.Topic.Subject != null)
            .Select(q => new
            {
                QuestionId = q.Id,
                SubjectId = q.Topic!.SubjectId,
                SubjectName = q.Topic.Subject!.Name,
                SubjectColor = q.Topic.Subject.Color ?? "#0f766e"
            })
            .ToListAsync();

        if (userQuestions.Count == 0) return new();

        var schedules = await db.ReviewSchedules
            .AsNoTracking()
            .Where(rs => rs.UserId == userId)
            .Select(rs => new
            {
                rs.QuestionId,
                rs.IsMastered,
                rs.LastReviewedAt,
                rs.NextReviewDate
            })
            .ToListAsync();

        var weakAttempts = await db.AttemptAnswers
            .AsNoTracking()
            .Where(aa => aa.Attempt.UserId == userId
                         && aa.Attempt.IsCompleted
                         && aa.QuestionId != null
                         && (!aa.IsCorrect || aa.Revealed || aa.DurationSeconds > FastThresholdSeconds))
            .Select(aa => new
            {
                QuestionId = aa.QuestionId!.Value,
                CompletedAt = aa.Attempt.CompletedAt ?? DateTime.MinValue
            })
            .ToListAsync();

        var plans = await db.ExamPlans
            .AsNoTracking()
            .Where(ep => ep.UserId == userId && ep.IsActive && ep.SubjectId != null && ep.ExamDate.Date >= today)
            .Select(ep => new { SubjectId = ep.SubjectId!.Value, ep.ExamDate })
            .ToListAsync();

        var examMap = plans
            .GroupBy(p => p.SubjectId)
            .ToDictionary(g => g.Key, g => Math.Max(0, (int)(g.Min(x => x.ExamDate.Date) - today).TotalDays));

        var scheduleByQ = schedules
            .GroupBy(s => s.QuestionId)
            .ToDictionary(g => g.Key, g => g.First());

        var latestWeakByQ = weakAttempts
            .GroupBy(w => w.QuestionId)
            .ToDictionary(g => g.Key, g => g.Max(x => x.CompletedAt));

        return userQuestions
            .GroupBy(q => new { q.SubjectId, q.SubjectName, q.SubjectColor })
            .Select(g =>
            {
                var total = g.Count();
                var due = 0;
                var reviewed = 0;

                foreach (var item in g)
                {
                    scheduleByQ.TryGetValue(item.QuestionId, out var rs);
                    var hasWeak = latestWeakByQ.TryGetValue(item.QuestionId, out var latestWeakAt);

                    var isScheduledDue = rs != null && !rs.IsMastered && (rs.NextReviewDate == null || rs.NextReviewDate <= now);
                    var isWeakUnresolved = hasWeak && (rs == null || rs.LastReviewedAt == null || latestWeakAt > rs.LastReviewedAt.Value);
                    var isDue = isScheduledDue || isWeakUnresolved;

                    if (isDue)
                    {
                        due++;
                    }
                    else if (rs != null && rs.LastReviewedAt != null)
                    {
                        reviewed++;
                    }
                }

                int? examDays = examMap.TryGetValue(g.Key.SubjectId, out var ed) ? ed : null;
                var isFinished = total > 0 && due == 0 && reviewed > 0;

                return new SmartReviewSubjectInfo(
                    g.Key.SubjectId,
                    g.Key.SubjectName,
                    g.Key.SubjectColor,
                    total,
                    due,
                    reviewed,
                    examDays,
                    isFinished);
            })
            .OrderBy(s => s.ExamDays ?? 9999)
            .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public virtual async Task<SmartReviewSummary> GetSmartReviewSummaryAsync(string userId)
    {
        var statuses = await GetSmartReviewSubjectStatusesAsync(userId);
        var plans = await GetUpcomingExamPlansAsync(userId);

        var dueTotal = statuses.Sum(s => s.DueCount);
        var reviewedTotal = statuses.Sum(s => s.ReviewedCount);

        var nextExam = plans.FirstOrDefault(p =>
            !statuses.Any(s => s.SubjectId == p.SubjectId && s.IsFinished))
            ?? plans.FirstOrDefault();

        return new SmartReviewSummary(
            dueTotal,
            reviewedTotal,
            nextExam?.DaysRemaining,
            nextExam?.SubjectName);
    }

    public virtual async Task RecordSmartReviewAnswerAsync(string userId, int questionId, bool isCorrect, int durationSeconds)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var now = DateTime.UtcNow;
        var schedule = await db.ReviewSchedules
            .FirstOrDefaultAsync(rs => rs.UserId == userId && rs.QuestionId == questionId);

        var isFastAndCorrect = isCorrect && durationSeconds <= FastThresholdSeconds;

        if (schedule == null)
        {
            schedule = new ReviewSchedule
            {
                UserId = userId,
                QuestionId = questionId,
                BoxNumber = isFastAndCorrect ? 2 : 1,
                ConsecutiveFastCorrect = isFastAndCorrect ? 1 : 0,
                IsMastered = false,
                LastReviewedAt = now,
                IntervalDays = isFastAndCorrect ? 3 : 1,
                NextReviewDate = isFastAndCorrect ? now.AddDays(3) : now
            };
            db.ReviewSchedules.Add(schedule);
        }
        else
        {
            schedule.LastReviewedAt = now;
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
                schedule.NextReviewDate = now.AddDays(schedule.IntervalDays);
            }
            else
            {
                schedule.ConsecutiveFastCorrect = 0;
                schedule.BoxNumber = 1;
                schedule.IntervalDays = 1;
                schedule.IsMastered = false;
                schedule.NextReviewDate = now;
            }
        }

        await db.SaveChangesAsync();
    }

    public virtual async Task<List<SmartReviewItem>> GetSmartReviewQuestionsAsync(
        string userId,
        int? subjectId = null,
        bool includeAllForPractice = false)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var now = DateTime.UtcNow;
        var today = LocalToday;

        var qQuery = db.Questions
            .AsNoTracking()
            .Include(q => q.Choices)
            .Include(q => q.Topic)
            .ThenInclude(t => t!.Subject)
            .Where(q => q.QuestionSet != null && q.QuestionSet.CreatedByUserId == userId);

        if (subjectId.HasValue)
        {
            qQuery = qQuery.Where(q => q.Topic != null && q.Topic.SubjectId == subjectId.Value);
        }

        var questions = await qQuery.ToListAsync();
        if (questions.Count == 0) return new();

        var qIds = questions.Select(q => q.Id).ToList();

        var schedules = await db.ReviewSchedules
            .AsNoTracking()
            .Where(rs => rs.UserId == userId && qIds.Contains(rs.QuestionId))
            .ToListAsync();

        var weakAttempts = await db.AttemptAnswers
            .AsNoTracking()
            .Where(aa => aa.Attempt.UserId == userId
                         && aa.Attempt.IsCompleted
                         && aa.QuestionId != null
                         && qIds.Contains(aa.QuestionId.Value)
                         && (!aa.IsCorrect || aa.Revealed || aa.DurationSeconds > FastThresholdSeconds))
            .Select(aa => new
            {
                QuestionId = aa.QuestionId!.Value,
                CompletedAt = aa.Attempt.CompletedAt ?? DateTime.MinValue
            })
            .ToListAsync();

        var plans = await db.ExamPlans
            .AsNoTracking()
            .Where(ep => ep.UserId == userId && ep.IsActive && ep.SubjectId != null && ep.ExamDate.Date >= today)
            .Select(ep => new { SubjectId = ep.SubjectId!.Value, ep.ExamDate })
            .ToListAsync();

        var examMap = plans
            .GroupBy(p => p.SubjectId)
            .ToDictionary(g => g.Key, g => Math.Max(0, (int)(g.Min(x => x.ExamDate.Date) - today).TotalDays));

        var scheduleByQ = schedules
            .GroupBy(s => s.QuestionId)
            .ToDictionary(g => g.Key, g => g.First());

        var latestWeakByQ = weakAttempts
            .GroupBy(w => w.QuestionId)
            .ToDictionary(g => g.Key, g => g.Max(x => x.CompletedAt));

        var evaluated = questions.Select(q =>
        {
            scheduleByQ.TryGetValue(q.Id, out var rs);
            var hasWeak = latestWeakByQ.TryGetValue(q.Id, out var latestWeakAt);

            var isScheduledDue = rs != null && !rs.IsMastered && (rs.NextReviewDate == null || rs.NextReviewDate <= now);
            var isWeakUnresolved = hasWeak && (rs == null || rs.LastReviewedAt == null || latestWeakAt > rs.LastReviewedAt.Value);
            var isDue = isScheduledDue || isWeakUnresolved;
            var isReviewedClean = rs != null && rs.LastReviewedAt != null && !isDue;
            var subjId = q.Topic?.SubjectId ?? 0;
            var examDays = examMap.TryGetValue(subjId, out var ed) ? ed : 9999;

            return new
            {
                Question = q,
                BoxNumber = rs?.BoxNumber ?? 1,
                IsDue = isDue,
                IsReviewedClean = isReviewedClean,
                ExamDays = examDays,
                SubjectName = q.Topic?.Subject?.Name ?? ""
            };
        }).ToList();

        var dueList = evaluated
            .Where(x => x.IsDue)
            .OrderBy(x => x.ExamDays)
            .ThenBy(x => x.SubjectName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(x => x.BoxNumber)
            .ThenBy(x => x.Question.Id)
            .ToList();

        List<dynamic> selected;
        if (includeAllForPractice)
        {
            selected = evaluated
                .OrderByDescending(x => x.IsDue)
                .ThenBy(x => x.ExamDays)
                .ThenBy(x => x.SubjectName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.BoxNumber)
                .ThenBy(x => x.Question.Id)
                .Cast<dynamic>()
                .ToList();
        }
        else if (dueList.Count > 0)
        {
            selected = dueList.Cast<dynamic>().ToList();
        }
        else if (subjectId.HasValue)
        {
            var isSubjectFinished = evaluated.Count > 0 && evaluated.Any(x => x.IsReviewedClean);
            if (isSubjectFinished)
            {
                // Subject is already marked as finished; Review.razor lets user revisit if desired.
                return new();
            }

            // Brand-new / unstarted subject: load all its questions so user can review immediately.
            selected = evaluated
                .OrderBy(x => x.Question.Id)
                .Cast<dynamic>()
                .ToList();
        }
        else
        {
            return new();
        }

        return selected.Select(x =>
        {
            Question q = x.Question;
            int box = x.BoxNumber;
            return new SmartReviewItem(
                q.Id,
                q.Text,
                q.Explanation,
                q.Type,
                q.Choices.FirstOrDefault(c => c.IsCorrect)?.Text,
                q.Choices.Select(c => new SmartReviewChoice(c.Id, c.Text, c.IsCorrect)).ToList(),
                box,
                0,
                q.Topic?.Name,
                q.Topic?.Subject?.Name,
                q.Topic?.Subject?.Color);
        }).ToList();
    }
    public virtual async Task<LeitnerBreakdown> GetLeitnerBreakdownAsync(string userId, int? subjectId = null)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new LeitnerBreakdown(0, 0, 0, 0, 0, 0);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var qQuery = db.Questions
            .AsNoTracking()
            .Where(q => q.QuestionSet != null && q.QuestionSet.CreatedByUserId == userId);

        if (subjectId.HasValue)
            qQuery = qQuery.Where(q => q.Topic != null && q.Topic.SubjectId == subjectId.Value);

        var qIds = await qQuery.Select(q => q.Id).ToListAsync();
        if (qIds.Count == 0)
            return new LeitnerBreakdown(0, 0, 0, 0, 0, 0);

        var schedules = await db.ReviewSchedules
            .AsNoTracking()
            .Where(rs => rs.UserId == userId && qIds.Contains(rs.QuestionId))
            .Select(rs => new { rs.QuestionId, rs.BoxNumber, rs.IsMastered, rs.LastReviewedAt })
            .ToListAsync();

        var byQ = schedules
            .GroupBy(s => s.QuestionId)
            .ToDictionary(g => g.Key, g => g.First());

        int newCount = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0;

        foreach (var qId in qIds)
        {
            if (!byQ.TryGetValue(qId, out var rs) || (rs.LastReviewedAt == null && !rs.IsMastered))
            {
                newCount++;
                continue;
            }

            if (rs.IsMastered || rs.BoxNumber >= 5)
            {
                b5++;
                continue;
            }

            switch (rs.BoxNumber)
            {
                case <= 1: b1++; break;
                case 2: b2++; break;
                case 3: b3++; break;
                default: b4++; break;
            }
        }

        return new LeitnerBreakdown(newCount, b1, b2, b3, b4, b5);
    }
}

/// <summary>How a user did on one quiz so far.</summary>
public sealed record AttemptSummary(int QuizId, int Count, decimal Best, DateTime? Last);