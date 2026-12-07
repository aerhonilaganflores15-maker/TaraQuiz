using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class AiJob
    {
        [Key]
        public int Id { get; set; }

        [MaxLength(200)]
        public string? ProgressMessage { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [MaxLength(50)]
        public string Provider { get; set; } = string.Empty;

        [MaxLength(100)]
        public string Model { get; set; } = string.Empty;

        [MaxLength(30)]
        public string Status { get; set; } = "pending";

        public string? RequestJson { get; set; }

        public string? ResponseJson { get; set; }

        // Navigation properties
        public string? CreatedByUserId { get; set; }
        [ForeignKey("CreatedByUserId")]
        public virtual ApplicationUser? CreatedByUser { get; set; }
    }
}