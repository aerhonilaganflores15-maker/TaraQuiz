using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace TaraQuiz.Models
{
    public class AttemptAnswer
    {
        [Key]
        public int Id { get; set; }

        public int AttemptId { get; set; }

        [ForeignKey("AttemptId")]
        public virtual Attempt Attempt { get; set; } = null!;

        // Which question this answer belongs to
        public int? QuestionId { get; set; }

        [ForeignKey("QuestionId")]
        public virtual Question? Question { get; set; }

        public int? SelectedChoiceId { get; set; }

        [MaxLength(500)]
        public string? AnswerText { get; set; }

        public bool IsCorrect { get; set; } = false;

        // True if the player used Reveal (always counted wrong)
        public bool Revealed { get; set; } = false;

        // NEW (Batch 5): Time spent answering this specific question (in seconds)
        public int DurationSeconds { get; set; } = 0;
    }
}