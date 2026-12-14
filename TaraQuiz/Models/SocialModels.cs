using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using TaraQuiz.Data;

namespace TaraQuiz.Models;

public class UserFollow
{
    [Key]
    public int Id { get; set; }

    [Required, MaxLength(255)]
    public string FollowerId { get; set; } = string.Empty;

    [Required, MaxLength(255)]
    public string FollowingId { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    [ForeignKey(nameof(FollowerId))]
    public virtual ApplicationUser Follower { get; set; } = null!;

    [ForeignKey(nameof(FollowingId))]
    public virtual ApplicationUser Following { get; set; } = null!;
}

public class UserBlock
{
    [Key]
    public int Id { get; set; }

    [Required, MaxLength(255)]
    public string BlockerId { get; set; } = string.Empty;

    [Required, MaxLength(255)]
    public string BlockedUserId { get; set; } = string.Empty;

    [MaxLength(200)]
    public string? Reason { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    [ForeignKey(nameof(BlockerId))]
    public virtual ApplicationUser Blocker { get; set; } = null!;

    [ForeignKey(nameof(BlockedUserId))]
    public virtual ApplicationUser BlockedUser { get; set; } = null!;
}

public class UserChatMessage
{
    [Key]
    public int Id { get; set; }

    [Required, MaxLength(255)]
    public string SenderId { get; set; } = string.Empty;

    [Required, MaxLength(255)]
    public string RecipientId { get; set; } = string.Empty;

    [MaxLength(1000)]
    public string Body { get; set; } = string.Empty;

    [MaxLength(20)]
    public string? SharedType { get; set; } // "subject" | "reviewer" | "quiz" | null

    public int? SharedQuizSetId { get; set; }
    public int? SharedSubjectId { get; set; }
    public int? SharedReviewerId { get; set; }

    [MaxLength(160)]
    public string? SharedTitle { get; set; }

    [MaxLength(160)]
    public string? SharedSubtitle { get; set; }

    public int? SharedQuestionCount { get; set; }

    public DateTime SentAtUtc { get; set; } = DateTime.UtcNow;
    public bool IsRead { get; set; }

    [ForeignKey(nameof(SenderId))]
    public virtual ApplicationUser Sender { get; set; } = null!;

    [ForeignKey(nameof(RecipientId))]
    public virtual ApplicationUser Recipient { get; set; } = null!;
}

public class UserNotification
{
    [Key]
    public int Id { get; set; }

    [Required, MaxLength(255)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(255)]
    public string? ActorUserId { get; set; }

    [Required, MaxLength(30)]
    public string Kind { get; set; } = "info"; // "follow" | "friend" | "chat"

    [Required, MaxLength(140)]
    public string Title { get; set; } = string.Empty;

    [MaxLength(220)]
    public string? Body { get; set; }

    [MaxLength(200)]
    public string? LinkUrl { get; set; }

    public bool IsRead { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    [ForeignKey(nameof(UserId))]
    public virtual ApplicationUser User { get; set; } = null!;

    [ForeignKey(nameof(ActorUserId))]
    public virtual ApplicationUser? ActorUser { get; set; }
}

public class CoinTransaction
{
    [Key]
    public int Id { get; set; }

    [Required, MaxLength(255)]
    public string UserId { get; set; } = string.Empty;

    public int Amount { get; set; }
    public int BalanceAfter { get; set; }

    [Required, MaxLength(40)]
    public string SourceType { get; set; } = string.Empty; // "DuelWin" | "DuelParticipation" | "DuelFirstWin" | "DuelStreakBonus"

    [MaxLength(64)]
    public string? ReferenceId { get; set; }

    [MaxLength(200)]
    public string? Description { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    [ForeignKey(nameof(UserId))]
    public virtual ApplicationUser User { get; set; } = null!;
}