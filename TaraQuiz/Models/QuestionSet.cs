using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class QuestionSet
    {
        [Key]
        public int Id { get; set; }

        [Required]
        [MaxLength(150)]
        public string Title { get; set; } = string.Empty;

        [MaxLength(500)]
        public string? Description { get; set; }

        public bool IsPrivate { get; set; } = true;

        [MaxLength(8)]
        public string? ShareCode { get; set; }

        // Batch 11: Chronological order & link back to source handout
        public int SortOrder { get; set; } = 0;
        public int? SourceDocumentId { get; set; }

        // Navigation properties
        public string? CreatedByUserId { get; set; }
        [ForeignKey("CreatedByUserId")]
        public virtual ApplicationUser? CreatedByUser { get; set; }

        public int? TopicId { get; set; }
        [ForeignKey("TopicId")]
        public virtual Topic? Topic { get; set; }

        public virtual ICollection<Question> Questions { get; set; } = new List<Question>();
    }
}