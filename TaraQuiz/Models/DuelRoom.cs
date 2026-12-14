using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class DuelRoom
    {
        [Key]
        public int Id { get; set; }

        [Required]
        [MaxLength(10)]
        public string RoomCode { get; set; } = string.Empty;

        [MaxLength(450)]
        public string? HostUserId { get; set; }

        public int MaxPlayers { get; set; } = 2;

        [MaxLength(30)]
        public string Mode { get; set; } = "race"; // "race" or "steal"

        [MaxLength(30)]
        public string Status { get; set; } = "lobby"; // "lobby", "playing", "finished"

        // Batch 10: Subject-based custom duels & daily cap tracking
        public int? SubjectId { get; set; }

        [MaxLength(100)]
        public string? SubjectName { get; set; }

        public int QuestionCount { get; set; } = 10;

        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

        // Navigation properties
        public virtual ApplicationUser? HostUser { get; set; }
        public virtual ICollection<DuelPlayer> Players { get; set; } = new List<DuelPlayer>();
        public virtual ICollection<DuelAnswer> Answers { get; set; } = new List<DuelAnswer>();
    }
}