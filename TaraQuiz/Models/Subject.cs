using System.ComponentModel.DataAnnotations;

namespace TaraQuiz.Models
{
    public class Subject
    {
        [Key]
        public int Id { get; set; }

        [Required]
        [MaxLength(100)]
        public string Name { get; set; } = string.Empty;

        [MaxLength(500)]
        public string? Description { get; set; }

        [MaxLength(20)]
        public string? Color { get; set; }

        // Navigation properties
        public virtual ICollection<Topic> Topics { get; set; } = new List<Topic>();

        // NEW (Batch 5): Exam plans associated with this subject
        public virtual ICollection<ExamPlan> ExamPlans { get; set; } = new List<ExamPlan>();
    }
}