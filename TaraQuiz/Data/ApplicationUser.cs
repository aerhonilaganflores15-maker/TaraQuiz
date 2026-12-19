using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using TaraQuiz.Models;

namespace TaraQuiz.Data
{
    // Add profile data for application user
    [Index(nameof(Nickname), IsUnique = true)]
    public class ApplicationUser : IdentityUser
    {
        public string? FullName { get; set; }
        public string? AvatarUrl { get; set; }
        public string? PreferredLanguage { get; set; } = "English";
        public string? TimeZone { get; set; } = "UTC";
        public int StreakDays { get; set; } = 0;
        public DateTime LastActivity { get; set; } = DateTime.UtcNow;

        // Onboarding answers (asked once, right after the first sign up)
        [MaxLength(30)] public string? Nickname { get; set; }
        [MaxLength(20)] public string? EducationLevel { get; set; }   // elementary, highschool, college, other
        [MaxLength(10)] public string? GradeOrYear { get; set; }      // g1..g12 or y1..y5
        [MaxLength(200)] public string? Purposes { get; set; }        // for example: school,exam
        [MaxLength(300)] public string? Interests { get; set; }       // for example: math,history
        [MaxLength(30)] public string? Referral { get; set; }         // how they found TaraQuiz
        public bool OnboardingCompleted { get; set; }

        // Profile (Batch 3)
        [MaxLength(2)] public string? Country { get; set; }           // ISO code, for example PH (optional)
        public bool IsProfilePrivate { get; set; } = true;            // private: nobody can search or see the profile
        public bool ShowFloatingAi { get; set; } = true;
        public bool IsGuestAccount { get; set; } = false;

        // Batch 9B: Daily Study Goal & Email Study Reminders
        public int DailyGoalTarget { get; set; } = 15;
        public bool EmailRemindersEnabled { get; set; } = false;
        public DateTime? LastReminderSentUtc { get; set; }

        // Batch 10: Public Library, TaraCoins & Avatar Frame
        public bool IsLibraryPublic { get; set; } = false;
        public int TaraCoins { get; set; } = 0;
        [MaxLength(30)] public string EquippedFrameKey { get; set; } = "common";

        // Batch 11: Modern Workspace preferences
        public int DailyGoalMinutes { get; set; } = 15;
        [MaxLength(12)] public string ThemePreference { get; set; } = "system";

        // Navigation properties
        public virtual ICollection<Attempt> Attempts { get; set; } = new List<Attempt>();
        public virtual ICollection<ReviewSchedule> ReviewSchedules { get; set; } = new List<ReviewSchedule>();
        public virtual ICollection<ExamPlan> ExamPlans { get; set; } = new List<ExamPlan>();
        public virtual ICollection<UserBadge> EarnedBadges { get; set; } = new List<UserBadge>();
        public virtual ICollection<Report> Reports { get; set; } = new List<Report>();
        public virtual ICollection<AiJob> AiJobs { get; set; } = new List<AiJob>();
        public virtual ICollection<AiUsageLog> AiUsageLogs { get; set; } = new List<AiUsageLog>();
        public virtual ICollection<DuelPlayer> DuelPlayers { get; set; } = new List<DuelPlayer>();
        public virtual ICollection<Document> UploadedDocuments { get; set; } = new List<Document>();
        public virtual ICollection<QuestionSet> CreatedQuestionSets { get; set; } = new List<QuestionSet>();
        public virtual ICollection<DuelRoom> HostedDuelRooms { get; set; } = new List<DuelRoom>();
        public virtual ICollection<DuelAnswer> DuelAnswers { get; set; } = new List<DuelAnswer>();
        public virtual ICollection<StudyReviewer> StudyReviewers { get; set; } = new List<StudyReviewer>();

        // Batch 10 Social & Coins navigations
        public virtual ICollection<UserFollow> Following { get; set; } = new List<UserFollow>();
        public virtual ICollection<UserFollow> Followers { get; set; } = new List<UserFollow>();
        public virtual ICollection<UserBlock> BlockedUsers { get; set; } = new List<UserBlock>();
        public virtual ICollection<UserBlock> BlockedByUsers { get; set; } = new List<UserBlock>();
        public virtual ICollection<UserChatMessage> SentChatMessages { get; set; } = new List<UserChatMessage>();
        public virtual ICollection<UserChatMessage> ReceivedChatMessages { get; set; } = new List<UserChatMessage>();
        public virtual ICollection<CoinTransaction> CoinTransactions { get; set; } = new List<CoinTransaction>();
        public virtual ICollection<UserNotification> Notifications { get; set; } = new List<UserNotification>();
    }
}