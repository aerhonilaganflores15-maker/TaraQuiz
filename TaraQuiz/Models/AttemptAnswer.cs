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

        // NEW (Batch 3): which question this answer belongs to
        public int? QuestionId { get; set; }

        public int? SelectedChoiceId { get; set; }

        [MaxLength(500)]
        public string? AnswerText { get; set; }

        public bool IsCorrect { get; set; } = false;

        // NEW (Batch 3): true if the player used Reveal (always counted wrong)
        public bool Revealed { get; set; } = false;
    }
}