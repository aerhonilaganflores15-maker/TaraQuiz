using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class DuelPlayer
    {
        [Key]
        public int Id { get; set; }

        [MaxLength(450)]
        public string UserId { get; set; } = string.Empty;

        [MaxLength(10)]
        public string Team { get; set; } = string.Empty;

        public bool Ready { get; set; } = false;

        public int Score { get; set; } = 0;

        // Navigation properties
        [ForeignKey("UserId")]
        public virtual ApplicationUser User { get; set; } = null!;

        [MaxLength(10)]
        public string DuelRoomCode { get; set; } = string.Empty;

        public int DuelRoomId { get; set; }
        [ForeignKey("DuelRoomId")]
        public virtual DuelRoom DuelRoom { get; set; } = null!;
    }
}