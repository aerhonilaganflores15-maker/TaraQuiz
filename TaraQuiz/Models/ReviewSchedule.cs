using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class ReviewSchedule
    {
        [Key]
        public int Id { get; set; }

        // NEW (Batch 5): Leitner Box level (1 = Daily, 2 = 3 days, 3 = 7 days, 4 = 14 days, 5 = Mastered 30 days)
        public int BoxNumber { get; set; } = 1;

        public int IntervalDays { get; set; } = 1;

        public DateTime? LastReviewedAt { get; set; }

        public DateTime? NextReviewDate { get; set; }

        // NEW (Batch 5): Number of consecutive times answered fast (<= 15s) and correct
        public int ConsecutiveFastCorrect { get; set; } = 0;

        public bool IsMastered { get; set; } = false;

        // Navigation properties
        public string UserId { get; set; } = string.Empty;

        [ForeignKey("UserId")]
        public virtual ApplicationUser User { get; set; } = null!;

        public int QuestionId { get; set; }

        [ForeignKey("QuestionId")]
        public virtual Question Question { get; set; } = null!;
    }
}