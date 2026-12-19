using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class StudyReviewer
    {
        [Key]
        public int Id { get; set; }

        [Required]
        [MaxLength(180)]
        public string Title { get; set; } = string.Empty;

        [MaxLength(120)]
        public string SubjectName { get; set; } = string.Empty;

        [MaxLength(20)]
        public string SubjectColor { get; set; } = "#0f766e";

        /// <summary>"Subject", "Pdf", or "Paste"</summary>
        [Required]
        [MaxLength(20)]
        public string SourceType { get; set; } = "Subject";

        /// <summary>"en" or "ph"</summary>
        [MaxLength(10)]
        public string Language { get; set; } = "en";

        /// <summary>"concise" or "detailed"</summary>
        [MaxLength(20)]
        public string DetailLevel { get; set; } = "concise";

        public string Overview { get; set; } = string.Empty;

        public string SectionsJson { get; set; } = "[]";

        // Batch 11: Image Occlusion masks, inline tutor notes, keyword highlights & source doc link
        public string ImageOcclusionsJson { get; set; } = "[]";
        public string TutorNotesJson { get; set; } = "[]";
        public string HighlightsJson { get; set; } = "[]";
        public int? SourceDocumentId { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        [Required]
        public string UserId { get; set; } = string.Empty;

        [ForeignKey(nameof(UserId))]
        public virtual ApplicationUser? User { get; set; }
    }
}