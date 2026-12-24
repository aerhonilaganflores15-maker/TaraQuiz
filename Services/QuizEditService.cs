using Microsoft.EntityFrameworkCore;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

/// <summary>
/// Handles Hybrid Quiz Editing (full edit for manual quizzes, metadata-only for AI/uploaded quizzes)
/// and quiz duplication inside the Library.
/// </summary>
public sealed class QuizEditService
{
    private static readonly string[] Palette =
        { "#0f766e", "#f97316", "#2563eb", "#9333ea", "#dc2626", "#ca8a04", "#0891b2", "#16a34a" };

    private readonly IServiceScopeFactory _scopes;

    public QuizEditService(IServiceScopeFactory scopes) => _scopes = scopes;

    public async Task<QuizEditLoadResult> GetForEditAsync(string userId, int quizId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var set = await db.QuestionSets
            .AsNoTracking()
            .Include(s => s.Topic)
                .ThenInclude(t => t!.Subject)
            .Include(s => s.Questions)
                .ThenInclude(q => q.Choices)
            .FirstOrDefaultAsync(s => s.Id == quizId && s.CreatedByUserId == userId);

        if (set is null)
            return new(false, false, null, null, null);

        var orderedQuestions = set.Questions.OrderBy(q => q.Id).ToList();
        var isAi = orderedQuestions.Any(q => !string.IsNullOrWhiteSpace(q.SourcePassage));
        var firstLang = orderedQuestions.Select(q => q.Language).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));

        var quiz = new QuizInput
        {
            Title = set.Title,
            Description = set.Description ?? string.Empty,
            SubjectId = set.Topic?.SubjectId,
            TopicId = set.TopicId,
            Language = firstLang == "Filipino" ? "Filipino" : "English",
            Questions = orderedQuestions.Select(q =>
            {
                var orderedChoices = q.Choices.OrderBy(c => c.Id).ToList();
                var qi = new QuestionInput
                {
                    Id = q.Id,
                    SourcePassage = q.SourcePassage,
                    Type = q.Type,
                    Text = q.Text,
                    Explanation = q.Explanation ?? string.Empty
                };

                if (q.Type == QuestionType.Identification || q.Type == QuestionType.Flashcard)
                {
                    qi.Answer = orderedChoices.FirstOrDefault(c => c.IsCorrect)?.Text
                                ?? orderedChoices.FirstOrDefault()?.Text
                                ?? string.Empty;
                }
                else
                {
                    qi.Choices = orderedChoices.Select(c => new ChoiceInput { Text = c.Text }).ToList();
                    while (qi.Choices.Count < QuizRules.MinChoices)
                        qi.Choices.Add(new ChoiceInput());
                    qi.Correct = orderedChoices.FindIndex(c => c.IsCorrect);
                }

                return qi;
            }).ToList()
        };

        return new(true, isAi, set.Topic?.Subject?.Name, set.Topic?.Name, quiz);
    }

    public async Task<QuizError?> UpdateAsync(string userId, int quizId, QuizInput input)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var set = await db.QuestionSets
            .Include(s => s.Questions)
                .ThenInclude(q => q.Choices)
            .FirstOrDefaultAsync(s => s.Id == quizId && s.CreatedByUserId == userId);

        if (set is null)
            return new("create.err.save");

        var isAi = set.Questions.Any(q => !string.IsNullOrWhiteSpace(q.SourcePassage));

        if (isAi)
        {
            var metaErr = ValidateMetadataOnly(input);
            if (metaErr is not null) return metaErr;
        }
        else
        {
            var fullErr = QuizRules.Validate(input);
            if (fullErr is not null) return fullErr;
        }

        // Resolve Subject
        Subject subject;
        if (input.IsNewSubject)
        {
            var sName = input.NewSubjectName.Trim();
            var found = await db.Subjects.FirstOrDefaultAsync(s => s.Name == sName);
            if (found is null)
            {
                var count = await db.Subjects.CountAsync();
                found = new Subject { Name = sName, Color = Palette[count % Palette.Length] };
                db.Subjects.Add(found);
            }
            subject = found;
        }
        else
        {
            var sid = input.SubjectId!.Value;
            subject = await db.Subjects.FirstOrDefaultAsync(s =>
                          s.Id == sid && s.Topics.Any(t => t.QuestionSets.Any(q => q.CreatedByUserId == userId)))
                      ?? throw new InvalidOperationException("Unknown subject.");
        }

        // Resolve Topic
        Topic topic;
        if (input.IsNewSubject || input.IsNewTopic)
        {
            var tName = input.NewTopicName.Trim();
            Topic? foundTopic = null;
            if (subject.Id != 0)
                foundTopic = await db.Topics.FirstOrDefaultAsync(t => t.SubjectId == subject.Id && t.Name == tName);

            topic = foundTopic ?? new Topic { Name = tName, Subject = subject };
            if (foundTopic is null)
                db.Topics.Add(topic);
        }
        else
        {
            var tid = input.TopicId!.Value;
            topic = await db.Topics.FirstOrDefaultAsync(t =>
                        t.Id == tid && t.SubjectId == subject.Id &&
                        t.QuestionSets.Any(q => q.CreatedByUserId == userId))
                    ?? throw new InvalidOperationException("Unknown topic.");
        }

        var language = input.Language == "Filipino" ? "Filipino" : "English";
        set.Title = input.Title.Trim();
        set.Description = Clean(input.Description);
        set.Topic = topic;

        if (isAi)
        {
            // Keep AI-sourced questions/choices locked; update Topic & Language metadata only
            foreach (var existing in set.Questions)
            {
                existing.Topic = topic;
                existing.Language = language;
            }
        }
        else
        {
            var existingById = set.Questions.ToDictionary(q => q.Id);
            var keepIds = input.Questions.Where(q => q.Id.HasValue).Select(q => q.Id!.Value).ToHashSet();

            var toRemove = set.Questions.Where(q => !keepIds.Contains(q.Id)).ToList();
            foreach (var rem in toRemove)
            {
                db.Choices.RemoveRange(rem.Choices);
                db.Questions.Remove(rem);
            }

            foreach (var qi in input.Questions)
            {
                if (qi.Id.HasValue && existingById.TryGetValue(qi.Id.Value, out var existing))
                {
                    existing.Text = qi.Text.Trim();
                    existing.Explanation = Clean(qi.Explanation);
                    existing.Language = language;
                    existing.Type = qi.Type;
                    existing.Topic = topic;

                    db.Choices.RemoveRange(existing.Choices);
                    existing.Choices.Clear();
                    AddChoicesFromInput(existing, qi);
                }
                else
                {
                    var added = new Question
                    {
                        Text = qi.Text.Trim(),
                        Explanation = Clean(qi.Explanation),
                        Difficulty = "Medium",
                        Language = language,
                        Type = qi.Type,
                        Topic = topic
                    };
                    AddChoicesFromInput(added, qi);
                    set.Questions.Add(added);
                }
            }
        }

        await db.SaveChangesAsync();
        return null;
    }

    public async Task<string?> UpdateMetadataAsync(
        string userId, int quizId, string title, string? description, string subjectName, string topicName)
    {
        var cleanTitle = (title ?? "").Trim();
        var cleanSubj = (subjectName ?? "").Trim();
        var cleanTopic = (topicName ?? "").Trim();

        if (cleanTitle.Length == 0) return "Title is required.";
        if (cleanTitle.Length > 140) return "Title is too long (max 140 chars).";
        if (cleanSubj.Length == 0) return "Subject is required.";
        if (cleanTopic.Length == 0) cleanTopic = cleanTitle;

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var set = await db.QuestionSets
            .Include(s => s.Topic)
            .FirstOrDefaultAsync(s => s.Id == quizId && s.CreatedByUserId == userId);

        if (set is null) return "Quiz not found.";

        var subject = await db.Subjects.FirstOrDefaultAsync(s => s.Name == cleanSubj);
        if (subject is null)
        {
            var count = await db.Subjects.CountAsync();
            subject = new Subject { Name = cleanSubj, Color = Palette[count % Palette.Length] };
            db.Subjects.Add(subject);
        }

        Topic? topic = null;
        if (subject.Id != 0)
            topic = await db.Topics.FirstOrDefaultAsync(t => t.SubjectId == subject.Id && t.Name == cleanTopic);

        if (topic is null)
        {
            topic = new Topic { Name = cleanTopic, Subject = subject };
            db.Topics.Add(topic);
        }

        set.Title = cleanTitle;
        set.Description = Clean(description);
        set.Topic = topic;

        await db.SaveChangesAsync();
        return null;
    }

    public async Task<(bool Ok, int NewQuizId, string? ErrorKey)> DuplicateAsync(string userId, int quizId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var isGuest = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.IsGuestAccount)
            .FirstOrDefaultAsync();

        if (isGuest)
        {
            var count = await db.QuestionSets.CountAsync(q => q.CreatedByUserId == userId);
            if (count >= QuizService.GuestMaxQuizzes)
                return (false, 0, "create.guest.limit");
        }

        var src = await db.QuestionSets
            .AsNoTracking()
            .Include(s => s.Questions)
                .ThenInclude(q => q.Choices)
            .FirstOrDefaultAsync(s => s.Id == quizId && s.CreatedByUserId == userId);

        if (src is null)
            return (false, 0, "create.err.save");

        const string suffix = " (Copy)";
        var baseTitle = src.Title.Trim();
        var newTitle = baseTitle.Length + suffix.Length > QuizRules.TitleMax
            ? baseTitle[..(QuizRules.TitleMax - suffix.Length)] + suffix
            : baseTitle + suffix;

        var clone = new QuestionSet
        {
            Title = newTitle,
            Description = src.Description,
            IsPrivate = true,
            CreatedByUserId = userId,
            TopicId = src.TopicId
        };

        foreach (var q in src.Questions.OrderBy(x => x.Id))
        {
            var cq = new Question
            {
                Text = q.Text,
                Explanation = q.Explanation,
                Difficulty = q.Difficulty,
                Language = q.Language,
                Type = q.Type,
                SourcePassage = q.SourcePassage,
                TopicId = q.TopicId
            };
            foreach (var c in q.Choices.OrderBy(x => x.Id))
            {
                cq.Choices.Add(new Choice
                {
                    Text = c.Text,
                    IsCorrect = c.IsCorrect
                });
            }
            clone.Questions.Add(cq);
        }

        db.QuestionSets.Add(clone);
        await db.SaveChangesAsync();
        return (true, clone.Id, null);
    }

    private static QuizError? ValidateMetadataOnly(QuizInput quiz)
    {
        var title = quiz.Title.Trim();
        if (title.Length == 0 || title.Length > QuizRules.TitleMax) return new("create.err.title");
        if (quiz.Description.Trim().Length > QuizRules.DescriptionMax) return new("create.err.long", QuizRules.DescriptionMax);
        if (quiz.IsNewSubject)
        {
            var s = quiz.NewSubjectName.Trim();
            if (s.Length == 0) return new("create.err.subject");
            if (s.Length > QuizRules.NameMax) return new("create.err.long", QuizRules.NameMax);
        }
        else if (quiz.SubjectId is null)
        {
            return new("create.err.subject");
        }

        if (quiz.IsNewSubject || quiz.IsNewTopic)
        {
            var t = quiz.NewTopicName.Trim();
            if (t.Length == 0) return new("create.err.topic");
            if (t.Length > QuizRules.NameMax) return new("create.err.long", QuizRules.NameMax);
        }
        else if (quiz.TopicId is null)
        {
            return new("create.err.topic");
        }

        return null;
    }

    private static void AddChoicesFromInput(Question target, QuestionInput qi)
    {
        if (qi.Type == QuestionType.Identification)
        {
            target.Choices.Add(new Choice { Text = qi.Answer.Trim(), IsCorrect = true });
            return;
        }

        for (var i = 0; i < qi.Choices.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(qi.Choices[i].Text)) continue;
            target.Choices.Add(new Choice
            {
                Text = qi.Choices[i].Text.Trim(),
                IsCorrect = i == qi.Correct
            });
        }
    }

    private static string? Clean(string? text)
    {
        var t = text?.Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }
}