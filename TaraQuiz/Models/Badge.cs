using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class Badge
    {
        [Key]
        public string Id { get; set; } = string.Empty;

        [Required]
        [MaxLength(100)]
        public string Name { get; set; } = string.Empty;

        [MaxLength(500)]
        public string? Description { get; set; }

        [MaxLength(100)]
        public string? Icon { get; set; }

        [MaxLength(500)]
        public string? Criteria { get; set; }

        // Navigation properties
        public virtual ICollection<UserBadge> UserBadges { get; set; } = new List<UserBadge>();
    }
}