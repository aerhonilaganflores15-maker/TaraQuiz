using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class Attempt
    {
        [Key]
        public int Id { get; set; }

        [Column(TypeName = "decimal(5,2)")]
        public decimal Score { get; set; }

        public int TimeSpentSeconds { get; set; }

        public DateTime? CompletedAt { get; set; }

        public bool IsCompleted { get; set; } = false;

        // Navigation properties
        public string UserId { get; set; } = string.Empty;
        [ForeignKey("UserId")]
        public virtual ApplicationUser User { get; set; } = null!;

        public int? QuestionSetId { get; set; }
        [ForeignKey("QuestionSetId")]
        public virtual QuestionSet? QuestionSet { get; set; }

        public virtual ICollection<AttemptAnswer> Answers { get; set; } = new List<AttemptAnswer>();
    }
}