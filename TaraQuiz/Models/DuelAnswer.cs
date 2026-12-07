using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models
{
    public class DuelAnswer
    {
        [Key]
        public int Id { get; set; }

        [MaxLength(450)]
        public string UserId { get; set; } = string.Empty;

        [MaxLength(10)]
        public string DuelRoomCode { get; set; } = string.Empty;

        public int DuelRoomId { get; set; }
        [ForeignKey("DuelRoomId")]
        public virtual DuelRoom DuelRoom { get; set; } = null!;

        public int QuestionId { get; set; }
        [ForeignKey("QuestionId")]
        public virtual Question Question { get; set; } = null!;

        public int? SelectedChoiceId { get; set; }

        [MaxLength(500)]
        public string? AnswerText { get; set; }

        public bool IsCorrect { get; set; } = false;

        public int? PointsEarned { get; set; }
    }
}