using System.ComponentModel.DataAnnotations;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class Document
    {
        [Key]
        public int Id { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [Required]
        [MaxLength(255)]
        public string FileName { get; set; } = string.Empty;

        [Required]
        [MaxLength(255)]
        public string OriginalFileName { get; set; } = string.Empty;

        [MaxLength(100)]
        public string? ContentType { get; set; }

        [Required]
        [MaxLength(500)]
        public string FilePath { get; set; } = string.Empty;

        public string? ExtractedText { get; set; }

        // Batch 11: Split-screen "View Source" drawer metadata
        [MaxLength(500)]
        public string? StoredSourcePath { get; set; }
        public string? SourcePagesJson { get; set; }

        [MaxLength(450)]
        public string? UploadedByUserId { get; set; }

        // Navigation properties
        public virtual ApplicationUser? UploadedByUser { get; set; }
    }
}