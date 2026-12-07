using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class ExamPlan
    {
        [Key]
        public int Id { get; set; }

        [Required]
        public DateTime ExamDate { get; set; }

        public int DailyQuestionCount { get; set; } = 5;

        public bool IsActive { get; set; } = true;

        // Navigation properties
        public string UserId { get; set; } = string.Empty;
        [ForeignKey("UserId")]
        public virtual ApplicationUser User { get; set; } = null!;
    }
}