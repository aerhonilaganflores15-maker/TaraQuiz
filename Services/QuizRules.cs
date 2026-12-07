using System.Text;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

/// <summary>Every rule about a quiz in one place (the form and the database code both use it).</summary>
public static class QuizRules
{
    public const int MaxQuestions = 50;
    public const int MaxChoices = 6;
    public const int MinChoices = 2;

    public const int TitleMax = 150;
    public const int DescriptionMax = 500;
    public const int NameMax = 100;          // subject and topic names
    public const int QuestionMax = 500;
    public const int ChoiceMax = 500;
    public const int AnswerMax = 150;
    public const int ExplanationMax = 1000;

    /// <summary>
    /// Clue for an identification question: the first letter of every word stays, the other letters become "_".
    /// "banana rider" gives "b_____ r____". Spaces, dashes and other symbols are kept as they are.
    /// </summary>
    public static string Clue(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return string.Empty;

        var sb = new StringBuilder();
        var wordStart = true;

        foreach (var ch in answer.Trim())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(wordStart ? ch : '_');
                wordStart = false;
            }
            else
            {
                sb.Append(ch);
                if (char.IsWhiteSpace(ch) || ch == '-') wordStart = true;
            }
        }

        return sb.ToString();
    }

    /// <summary>Returns the first problem found, or null when the quiz is ready to save.</summary>
    public static QuizError? Validate(QuizInput quiz)
    {
        var title = quiz.Title.Trim();
        if (title.Length == 0 || title.Length > TitleMax) return new("create.err.title");
        if (quiz.Description.Trim().Length > DescriptionMax) return new("create.err.long", DescriptionMax);

        if (quiz.IsNewSubject)
        {
            var name = quiz.NewSubjectName.Trim();
            if (name.Length == 0) return new("create.err.subject");
            if (name.Length > NameMax) return new("create.err.long", NameMax);
        }
        else if (quiz.SubjectId is null)
        {
            return new("create.err.subject");
        }

        if (quiz.IsNewSubject || quiz.IsNewTopic)
        {
            var name = quiz.NewTopicName.Trim();
            if (name.Length == 0) return new("create.err.topic");
            if (name.Length > NameMax) return new("create.err.long", NameMax);
        }
        else if (quiz.TopicId is null)
        {
            return new("create.err.topic");
        }

        if (quiz.Questions.Count == 0) return new("create.err.noq");
        if (quiz.Questions.Count > MaxQuestions) return new("create.err.toomany", MaxQuestions);

        for (var i = 0; i < quiz.Questions.Count; i++)
        {
            var n = i + 1;
            var q = quiz.Questions[i];

            var text = q.Text.Trim();
            if (text.Length == 0) return new("create.err.qtext", n);
            if (text.Length > QuestionMax) return new("create.err.long", QuestionMax);
            if (q.Explanation.Trim().Length > ExplanationMax) return new("create.err.long", ExplanationMax);

            if (q.Type == QuestionType.Identification)
            {
                var answer = q.Answer.Trim();
                if (answer.Length == 0 || !answer.Any(char.IsLetterOrDigit)) return new("create.err.answer", n);
                if (answer.Length > AnswerMax) return new("create.err.long", AnswerMax);
            }
            else if (q.Type == QuestionType.MultipleChoice)
            {
                if (q.Choices.Count > MaxChoices) return new("create.err.maxchoices", MaxChoices);

                var filled = q.Choices.Where(c => !string.IsNullOrWhiteSpace(c.Text)).ToList();
                if (filled.Count < MinChoices) return new("create.err.choices", n);
                if (filled.Any(c => c.Text.Trim().Length > ChoiceMax)) return new("create.err.long", ChoiceMax);

                var distinct = filled.Select(c => c.Text.Trim().ToLowerInvariant()).Distinct().Count();
                if (distinct != filled.Count) return new("create.err.dup", n);

                if (q.Correct < 0 || q.Correct >= q.Choices.Count ||
                    string.IsNullOrWhiteSpace(q.Choices[q.Correct].Text))
                    return new("create.err.correct", n);
            }
            else
            {
                return new("create.err.save");   // other types are not supported in the form yet
            }
        }

        return null;
    }
}
