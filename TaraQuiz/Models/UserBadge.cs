using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class UserBadge
    {
        [Key]
        public string UserId { get; set; } = string.Empty;

        [Key]
        public string BadgeId { get; set; } = string.Empty;

        // Navigation properties
        [ForeignKey("UserId")]
        public virtual ApplicationUser User { get; set; } = null!;

        [ForeignKey("BadgeId")]
        public virtual Badge Badge { get; set; } = null!;
    }
}