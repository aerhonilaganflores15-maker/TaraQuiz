using TaraQuiz.Models;

namespace TaraQuiz.Services;

// ---------------------------------------------------------------------------
// Form models (plain objects, no database types), so the form stays simple.
// ---------------------------------------------------------------------------

public sealed class ChoiceInput
{
    public Guid Key { get; } = Guid.NewGuid();
    public string Text { get; set; } = string.Empty;
}

public sealed class QuestionInput
{
    public Guid Key { get; } = Guid.NewGuid();
    public int? Id { get; set; }
    public string? SourcePassage { get; set; }

    /// <summary>MultipleChoice or Identification.</summary>
    public QuestionType Type { get; set; } = QuestionType.MultipleChoice;
    public string Text { get; set; } = string.Empty;
    public string Explanation { get; set; } = string.Empty;

    // Multiple choice
    public List<ChoiceInput> Choices { get; set; } = new();

    /// <summary>Position of the correct choice in <see cref="Choices"/>, or -1 if none is picked yet.</summary>
    public int Correct { get; set; } = -1;

    // Identification
    public string Answer { get; set; } = string.Empty;

    public static QuestionInput NewMultipleChoice() => new()
    {
        Type = QuestionType.MultipleChoice,
        Choices = Enumerable.Range(0, 4).Select(_ => new ChoiceInput()).ToList()
    };

    public static QuestionInput NewIdentification() => new() { Type = QuestionType.Identification };
}

public sealed class QuizInput
{
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    // Subject: pick one you already use, or type a new one
    public int? SubjectId { get; set; }
    public bool IsNewSubject { get; set; }
    public string NewSubjectName { get; set; } = string.Empty;

    // Topic: same idea (a new subject always gets a new topic)
    public int? TopicId { get; set; }
    public bool IsNewTopic { get; set; }
    public string NewTopicName { get; set; } = string.Empty;

    /// <summary>"English" or "Filipino" (saved in Question.Language).</summary>
    public string Language { get; set; } = "English";

    public List<QuestionInput> Questions { get; set; } = new();
}

/// <summary>A problem found in the form. Key is a text key in Strings.cs. Arg fills {0} (question number or limit).</summary>
public sealed record QuizError(string Key, int Arg = 0);

// ---------------------------------------------------------------------------
// Small read-only results for the pages
// ---------------------------------------------------------------------------

public sealed record SubjectOption(int Id, string Name);
public sealed record TopicOption(int Id, string Name);

public sealed record LibraryItem(
    int Id,
    string Title,
    string? Description,
    string? TopicName,
    string? SubjectName,
    string? SubjectColor,
    int QuestionCount,
    bool IsAiGenerated = false);

public sealed record QuizEditLoadResult(
    bool Found,
    bool IsAiGenerated,
    string? SubjectName,
    string? TopicName,
    QuizInput? Quiz);

// ---------------------------------------------------------------------------
// AI Reviewer Export DTOs (Batch 8)
// ---------------------------------------------------------------------------

public sealed record ReviewerKeyPoint(string Term, string Detail);

public sealed record ReviewerSection(
    string Topic,
    string Summary,
    List<ReviewerKeyPoint> KeyPoints,
    List<string> Takeaways);

public sealed record ReviewerExportResult(
    bool Ok,
    string? Token,
    string SubjectName,
    string Title,
    string Overview,
    List<ReviewerSection> Sections,
    int UsedToday,
    int DailyLimit,
    string? Error);

// ---------------------------------------------------------------------------
// Smart Review, Weak Topics, & Exam Schedule Records
// ---------------------------------------------------------------------------

public sealed record WeakTopicInfo(
    int TopicId,
    string TopicName,
    string SubjectName,
    string SubjectColor,
    int AccuracyPct,
    int TotalAttempts,
    int? SampleQuizId,
    int? SubjectId = null);

public sealed record ExamPlanInfo(
    int Id,
    int? SubjectId,
    string? SubjectName,
    string? SubjectColor,
    DateTime ExamDate,
    int DaysRemaining,
    int DailyQuestionCount);

public sealed record SmartReviewSummary(
    int DueCount,
    int TotalMastered,
    int? UrgentExamDays,
    string? UrgentSubjectName);

public sealed record SmartReviewSubjectInfo(
    int SubjectId,
    string Name,
    string Color,
    int TotalQuestions,
    int DueCount,
    int ReviewedCount,
    int? ExamDays,
    bool IsFinished);

public sealed record SmartReviewChoice(
    int Id,
    string Text,
    bool IsCorrect);

public sealed record SmartReviewItem(
    int QuestionId,
    string QuestionText,
    string? Explanation,
    QuestionType Type,
    string? CorrectAnswerText,
    List<SmartReviewChoice> Choices,
    int BoxNumber,
    int DurationSeconds,
    string? TopicName,
    string? SubjectName,
    string? SubjectColor);

// ---------------------------------------------------------------------------
// Saved Reviewers Hub DTOs (Batch 8C)
// ---------------------------------------------------------------------------

public sealed record SavedReviewerSummary(
    int Id,
    string Title,
    string SubjectName,
    string SubjectColor,
    string SourceType,
    string Language,
    string DetailLevel,
    int SectionCount,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record SavedReviewerDetail(
    int Id,
    string Title,
    string SubjectName,
    string SubjectColor,
    string SourceType,
    string Language,
    string DetailLevel,
    string Overview,
    List<ReviewerSection> Sections,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record ReviewerGenerateResult(
    bool Ok,
    int? ReviewerId,
    SavedReviewerDetail? Reviewer,
    int UsedToday,
    int DailyLimit,
    string? Error);