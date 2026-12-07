using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class ReviewSchedule
    {
        [Key]
        public int Id { get; set; }

        public int IntervalDays { get; set; } = 1;

        // Navigation properties
        public string UserId { get; set; } = string.Empty;
        [ForeignKey("UserId")]
        public virtual ApplicationUser User { get; set; } = null!;

        public int QuestionId { get; set; }
        [ForeignKey("QuestionId")]
        public virtual Question Question { get; set; } = null!;
    }
}