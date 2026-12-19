using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public enum QuestionType
    {
        MultipleChoice,
        TrueFalse,
        Identification,
        Flashcard,
        // Batch 11: Appended at end to preserve existing numeric enum values
        TypedAnswer,
        ClozeHighlight,
        OrderSequence
    }

    public enum DifficultyLevel
    {
        Easy,
        Medium,
        Hard
    }

    public class Question
    {
        [Key]
        public int Id { get; set; }

        [Required]
        [MaxLength(500)]
        public string Text { get; set; } = string.Empty;

        [MaxLength(1000)]
        public string? Explanation { get; set; }

        [MaxLength(20)]
        public string Difficulty { get; set; } = "Medium";

        [MaxLength(20)]
        public string Language { get; set; } = "English";

        [MaxLength(30)]
        public QuestionType Type { get; set; }

        [MaxLength(500)]
        public string? SourcePassage { get; set; }

        // Batch 11: Mode metadata, source page anchor & instant pre-baked explanation
        public string? MetadataJson { get; set; }
        public int? SourcePageNumber { get; set; }
        public string? PreBakedExplanationJson { get; set; }

        // Navigation properties
        public virtual QuestionSet? QuestionSet { get; set; }
        public int? QuestionSetId { get; set; }
        public virtual Topic? Topic { get; set; }
        public int? TopicId { get; set; }
        public virtual ICollection<Choice> Choices { get; set; } = new List<Choice>();
    }
}