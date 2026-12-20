using TaraQuiz.Models;

namespace TaraQuiz.Services;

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
    public QuestionType Type { get; set; } = QuestionType.MultipleChoice;
    public string Text { get; set; } = string.Empty;
    public string Explanation { get; set; } = string.Empty;
    public List<ChoiceInput> Choices { get; set; } = new();
    public int Correct { get; set; } = -1;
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
    public int? SubjectId { get; set; }
    public bool IsNewSubject { get; set; }
    public string NewSubjectName { get; set; } = string.Empty;
    public int? TopicId { get; set; }
    public bool IsNewTopic { get; set; }
    public string NewTopicName { get; set; } = string.Empty;
    public string Language { get; set; } = "English";
    public List<QuestionInput> Questions { get; set; } = new();
}

public sealed record QuizError(string Key, int Arg = 0);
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
    bool IsAiGenerated = false,
    int SortOrder = 0,
    int TopicSortOrder = 0);

public sealed record QuizEditLoadResult(
    bool Found,
    bool IsAiGenerated,
    string? SubjectName,
    string? TopicName,
    QuizInput? Quiz);

public sealed record ReviewerKeyPoint(string Term, string Detail);

public sealed record ReviewerFigureImage(
    string RefId,
    string Caption,
    string MimeType,
    string Base64Data);

public sealed record ReviewerSection(
    string Topic,
    string Summary,
    List<ReviewerKeyPoint> KeyPoints,
    List<string> Takeaways,
    List<ReviewerFigureImage>? Figures = null);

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

public sealed record LeitnerBreakdown(
    int NewCount,
    int Box1Count,
    int Box2Count,
    int Box3Count,
    int Box4Count,
    int Box5Count)
{
    public int TotalCount => NewCount + Box1Count + Box2Count + Box3Count + Box4Count + Box5Count;
    public int LearningCount => Box1Count + Box2Count + Box3Count + Box4Count;
    public int MasteredCount => Box5Count;
    public int Pct(int count) => TotalCount == 0 ? 0 : (int)Math.Round(count * 100.0 / TotalCount);
}