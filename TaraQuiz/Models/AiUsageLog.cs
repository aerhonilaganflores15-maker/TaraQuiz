using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class AiUsageLog
    {
        [Key]
        public int Id { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [MaxLength(50)]
        public string Provider { get; set; } = string.Empty;

        [MaxLength(100)]
        public string Model { get; set; } = string.Empty;

        [Column(TypeName = "int")]
        public int TokensUsed { get; set; }

        [Column(TypeName = "decimal(10,6)")]
        public decimal Cost { get; set; }

        // Navigation properties
        public string? UserId { get; set; }
        [ForeignKey("UserId")]
        public virtual ApplicationUser? User { get; set; }
    }
}