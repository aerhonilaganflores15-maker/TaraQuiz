using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class Topic
    {
        [Key]
        public int Id { get; set; }

        [Required]
        [MaxLength(100)]
        public string Name { get; set; } = string.Empty;

        [MaxLength(500)]
        public string? Description { get; set; }

        // Batch 11: Chronological topic ordering, color-coding & nested subtopics
        public int SortOrder { get; set; } = 0;

        [MaxLength(20)]
        public string? Color { get; set; }

        public int? ParentTopicId { get; set; }

        // Navigation properties
        public int SubjectId { get; set; }
        [ForeignKey("SubjectId")]
        public virtual Subject Subject { get; set; } = null!;
        public virtual ICollection<QuestionSet> QuestionSets { get; set; } = new List<QuestionSet>();
        public virtual ICollection<Question> Questions { get; set; } = new List<Question>();
    }
}