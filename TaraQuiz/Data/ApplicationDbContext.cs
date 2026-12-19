using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using TaraQuiz.Models;

namespace TaraQuiz.Data
{
    public class ApplicationDbContext : IdentityDbContext<ApplicationUser>
    {
        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
            : base(options)
        {
        }

        // Application tables
        public DbSet<Subject> Subjects { get; set; }
        public DbSet<Topic> Topics { get; set; }
        public DbSet<Document> Documents { get; set; }
        public DbSet<QuestionSet> QuestionSets { get; set; }
        public DbSet<Question> Questions { get; set; }
        public DbSet<Choice> Choices { get; set; }
        public DbSet<Attempt> Attempts { get; set; }
        public DbSet<AttemptAnswer> AttemptAnswers { get; set; }
        public DbSet<ReviewSchedule> ReviewSchedules { get; set; }
        public DbSet<ExamPlan> ExamPlans { get; set; }
        public DbSet<Badge> Badges { get; set; }
        public DbSet<UserBadge> UserBadges { get; set; }
        public DbSet<Report> Reports { get; set; }
        public DbSet<AiJob> AiJobs { get; set; }
        public DbSet<AiUsageLog> AiUsageLogs { get; set; }
        public DbSet<DuelRoom> DuelRooms { get; set; }
        public DbSet<DuelPlayer> DuelPlayers { get; set; }
        public DbSet<DuelAnswer> DuelAnswers { get; set; }
        public DbSet<StudyReviewer> StudyReviewers { get; set; }

        // Batch 10 Social, Safe Chat & Coin Audit tables
        public DbSet<UserFollow> UserFollows { get; set; }
        public DbSet<UserBlock> UserBlocks { get; set; }
        public DbSet<UserChatMessage> UserChatMessages { get; set; }
        public DbSet<CoinTransaction> CoinTransactions { get; set; }
        public DbSet<UserNotification> UserNotifications { get; set; }

        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);

            builder.Entity<ApplicationUser>()
                .Property(u => u.IsProfilePrivate)
                .HasDefaultValue(true);

            builder.Entity<ApplicationUser>()
                .Property(u => u.DailyGoalTarget)
                .HasDefaultValue(15);

            builder.Entity<ApplicationUser>()
                .Property(u => u.EmailRemindersEnabled)
                .HasDefaultValue(false);

            builder.Entity<ApplicationUser>()
                .Property(u => u.IsLibraryPublic)
                .HasDefaultValue(false);

            builder.Entity<ApplicationUser>()
                .Property(u => u.TaraCoins)
                .HasDefaultValue(0);

            builder.Entity<ApplicationUser>()
                .Property(u => u.EquippedFrameKey)
                .HasMaxLength(30)
                .HasDefaultValue("common");

            builder.Entity<ApplicationUser>()
                .Property(u => u.DailyGoalMinutes)
                .HasDefaultValue(15);

            builder.Entity<ApplicationUser>()
                .Property(u => u.ThemePreference)
                .HasMaxLength(12)
                .HasDefaultValue("system");

            // Subject configuration
            builder.Entity<Subject>(entity =>
            {
                entity.ToTable("Subjects");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
                entity.Property(e => e.Description).HasMaxLength(500);
                entity.Property(e => e.Color).HasMaxLength(20);
                entity.HasIndex(e => e.Name);
            });

            // Topic configuration
            builder.Entity<Topic>(entity =>
            {
                entity.ToTable("Topics");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
                entity.Property(e => e.Description).HasMaxLength(500);
                entity.Property(e => e.SortOrder).HasDefaultValue(0);
                entity.Property(e => e.Color).HasMaxLength(20);
                entity.HasOne(t => t.Subject)
                    .WithMany(s => s.Topics)
                    .HasForeignKey(t => t.SubjectId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasIndex(e => new { e.SubjectId, e.Name });
                entity.HasIndex(e => new { e.SubjectId, e.SortOrder });
            });

            // Document configuration
            builder.Entity<Document>(entity =>
            {
                entity.ToTable("Documents");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.FileName).IsRequired().HasMaxLength(255);
                entity.Property(e => e.OriginalFileName).IsRequired().HasMaxLength(255);
                entity.Property(e => e.ContentType).HasMaxLength(100);
                entity.Property(e => e.FilePath).IsRequired().HasMaxLength(500);
                entity.Property(e => e.ExtractedText).HasColumnType("longtext");
                entity.Property(e => e.StoredSourcePath).HasMaxLength(500);
                entity.Property(e => e.SourcePagesJson).HasColumnType("longtext");
                entity.Property(e => e.UploadedByUserId).HasMaxLength(450);

                entity.HasOne(d => d.UploadedByUser)
                    .WithMany(u => u.UploadedDocuments)
                    .HasForeignKey(d => d.UploadedByUserId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            // QuestionSet configuration
            builder.Entity<QuestionSet>(entity =>
            {
                entity.ToTable("QuestionSets");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Title).IsRequired().HasMaxLength(150);
                entity.Property(e => e.Description).HasMaxLength(500);
                entity.Property(e => e.ShareCode).HasMaxLength(8);
                entity.Property(e => e.IsPrivate).HasDefaultValue(true);

                entity.HasOne(qs => qs.CreatedByUser)
                    .WithMany(u => u.CreatedQuestionSets)
                    .HasForeignKey(qs => qs.CreatedByUserId)
                    .OnDelete(DeleteBehavior.SetNull);

                entity.HasOne(qs => qs.Topic)
                    .WithMany(t => t.QuestionSets)
                    .HasForeignKey(qs => qs.TopicId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasIndex(e => new { e.TopicId, e.IsPrivate });
            });

            // Question configuration
            builder.Entity<Question>(entity =>
            {
                entity.ToTable("Questions");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Text).IsRequired().HasColumnType("longtext");
                entity.Property(e => e.Explanation).HasColumnType("longtext");
                entity.Property(e => e.Difficulty).HasMaxLength(20);
                entity.Property(e => e.Type).HasMaxLength(30);
                entity.Property(e => e.Language).HasMaxLength(20);
                entity.Property(e => e.SourcePassage).HasColumnType("longtext");
                entity.Property(e => e.MetadataJson).HasColumnType("longtext");
                entity.Property(e => e.PreBakedExplanationJson).HasColumnType("longtext");
                entity.HasOne(q => q.QuestionSet)
                    .WithMany(qs => qs.Questions)
                    .HasForeignKey(q => q.QuestionSetId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(q => q.Topic)
                    .WithMany(t => t.Questions)
                    .HasForeignKey(q => q.TopicId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            // Choice configuration
            builder.Entity<Choice>(entity =>
            {
                entity.ToTable("Choices");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Text).IsRequired().HasMaxLength(500);
                entity.Property(e => e.IsCorrect).HasDefaultValue(false);

                entity.HasOne(c => c.Question)
                    .WithMany(q => q.Choices)
                    .HasForeignKey(c => c.QuestionId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // Attempt configuration
            builder.Entity<Attempt>(entity =>
            {
                entity.ToTable("Attempts");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Score).HasColumnType("decimal(5,2)");
                entity.Property(e => e.TimeSpentSeconds).HasColumnType("int");
                entity.Property(e => e.IsCompleted).HasDefaultValue(false);

                entity.HasOne(a => a.User)
                    .WithMany(u => u.Attempts)
                    .HasForeignKey(a => a.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(a => a.QuestionSet)
                    .WithMany()
                    .HasForeignKey(a => a.QuestionSetId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            // AttemptAnswer configuration
            builder.Entity<AttemptAnswer>(entity =>
            {
                entity.ToTable("AttemptAnswers");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.AnswerText).HasMaxLength(500);
                entity.Property(e => e.IsCorrect).HasDefaultValue(false);
                entity.Property(e => e.Revealed).HasDefaultValue(false);
                entity.Property(e => e.DurationSeconds).HasDefaultValue(0);

                entity.HasOne(aa => aa.Attempt)
                    .WithMany(a => a.Answers)
                    .HasForeignKey(aa => aa.AttemptId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne<Choice>()
                    .WithMany()
                    .HasForeignKey(aa => aa.SelectedChoiceId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            // ReviewSchedule configuration (Explicitly mapped to prevent shadow properties)
            builder.Entity<ReviewSchedule>(entity =>
            {
                entity.ToTable("ReviewSchedules");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.BoxNumber).HasDefaultValue(1);
                entity.Property(e => e.IntervalDays).HasDefaultValue(1);
                entity.Property(e => e.ConsecutiveFastCorrect).HasDefaultValue(0);
                entity.Property(e => e.IsMastered).HasDefaultValue(false);

                entity.HasOne(rs => rs.User)
                    .WithMany(u => u.ReviewSchedules)
                    .HasForeignKey(rs => rs.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(rs => rs.Question)
                    .WithMany()
                    .HasForeignKey(rs => rs.QuestionId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // ExamPlan configuration (Explicitly mapped to prevent shadow properties)
            builder.Entity<ExamPlan>(entity =>
            {
                entity.ToTable("ExamPlans");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.ExamDate).IsRequired();
                entity.Property(e => e.DailyQuestionCount).HasDefaultValue(5);
                entity.Property(e => e.IsActive).HasDefaultValue(true);

                entity.HasOne(ep => ep.User)
                    .WithMany(u => u.ExamPlans)
                    .HasForeignKey(ep => ep.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(ep => ep.Subject)
                    .WithMany(s => s.ExamPlans)
                    .HasForeignKey(ep => ep.SubjectId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // Badge configuration
            builder.Entity<Badge>(entity =>
            {
                entity.ToTable("Badges");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
                entity.Property(e => e.Description).HasMaxLength(500);
                entity.Property(e => e.Icon).HasMaxLength(100);
                entity.Property(e => e.Criteria).HasMaxLength(500);
            });

            // UserBadge configuration
            builder.Entity<UserBadge>(entity =>
            {
                entity.ToTable("UserBadges");
                entity.HasKey(e => new { e.UserId, e.BadgeId });

                entity.HasOne(ub => ub.User)
                    .WithMany(u => u.EarnedBadges)
                    .HasForeignKey(ub => ub.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(ub => ub.Badge)
                    .WithMany(b => b.UserBadges)
                    .HasForeignKey(ub => ub.BadgeId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // Report configuration
            builder.Entity<Report>(entity =>
            {
                entity.ToTable("Reports");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Subject).HasMaxLength(200);
                entity.Property(e => e.Details).HasColumnType("longtext");
                entity.Property(e => e.ReportedUserId).HasMaxLength(255);

                entity.HasOne(r => r.User)
                    .WithMany(u => u.Reports)
                    .HasForeignKey(r => r.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(r => r.Question)
                    .WithMany()
                    .HasForeignKey(r => r.QuestionId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            // AiJob configuration
            builder.Entity<AiJob>(entity =>
            {
                entity.ToTable("AiJobs");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Provider).HasMaxLength(50);
                entity.Property(e => e.Model).HasMaxLength(100);
                entity.Property(e => e.Status).HasMaxLength(30);
                entity.Property(e => e.RequestJson).HasColumnType("longtext");
                entity.Property(e => e.ResponseJson).HasColumnType("longtext");

                entity.HasOne(a => a.CreatedByUser)
                    .WithMany(u => u.AiJobs)
                    .HasForeignKey(a => a.CreatedByUserId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            // AiUsageLog configuration
            builder.Entity<AiUsageLog>(entity =>
            {
                entity.ToTable("AiUsageLogs");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Provider).HasMaxLength(50);
                entity.Property(e => e.Model).HasMaxLength(100);
                entity.Property(e => e.TokensUsed).HasColumnType("int");
                entity.Property(e => e.Cost).HasColumnType("decimal(10,6)");

                entity.HasOne(a => a.User)
                    .WithMany(u => u.AiUsageLogs)
                    .HasForeignKey(a => a.UserId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            // DuelRoom configuration
            builder.Entity<DuelRoom>(entity =>
            {
                entity.ToTable("DuelRooms");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.RoomCode).IsRequired().HasMaxLength(10);
                entity.Property(e => e.HostUserId).HasMaxLength(450);
                entity.Property(e => e.MaxPlayers).HasDefaultValue(2);
                entity.Property(e => e.Mode).HasMaxLength(30);
                entity.Property(e => e.Status).HasMaxLength(30).HasDefaultValue("lobby");
                entity.Property(e => e.SubjectName).HasMaxLength(100);
                entity.Property(e => e.QuestionCount).HasDefaultValue(10);

                entity.HasIndex(e => e.RoomCode).IsUnique();
                entity.HasIndex(e => new { e.HostUserId, e.CreatedAtUtc });

                entity.HasOne(dr => dr.HostUser)
                    .WithMany(u => u.HostedDuelRooms)
                    .HasForeignKey(dr => dr.HostUserId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            // DuelPlayer configuration
            builder.Entity<DuelPlayer>(entity =>
            {
                entity.ToTable("DuelPlayers");
                entity.HasKey(e => new { e.UserId, e.DuelRoomId });
                entity.Property(e => e.Team).HasMaxLength(10);
                entity.Property(e => e.Ready).HasDefaultValue(false);
                entity.Property(e => e.Score).HasDefaultValue(0);

                entity.HasOne(dp => dp.User)
                    .WithMany(u => u.DuelPlayers)
                    .HasForeignKey(dp => dp.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(dp => dp.DuelRoom)
                    .WithMany(dr => dr.Players)
                    .HasForeignKey(dp => dp.DuelRoomId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // DuelAnswer configuration
            builder.Entity<DuelAnswer>(entity =>
            {
                entity.ToTable("DuelAnswers");
                entity.HasKey(e => new { e.UserId, e.DuelRoomId, e.QuestionId });
                entity.Property(e => e.AnswerText).HasMaxLength(500);
                entity.Property(e => e.IsCorrect).HasDefaultValue(false);

                entity.HasOne<ApplicationUser>()
                    .WithMany(u => u.DuelAnswers)
                    .HasForeignKey(da => da.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(da => da.DuelRoom)
                    .WithMany(dr => dr.Answers)
                    .HasForeignKey(da => da.DuelRoomId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(da => da.Question)
                    .WithMany()
                    .HasForeignKey(da => da.QuestionId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // StudyReviewer configuration (Batch 8C)
            builder.Entity<StudyReviewer>(entity =>
            {
                entity.ToTable("StudyReviewers");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Title).IsRequired().HasMaxLength(180);
                entity.Property(e => e.SubjectName).HasMaxLength(120);
                entity.Property(e => e.SubjectColor).HasMaxLength(20);
                entity.Property(e => e.SourceType).IsRequired().HasMaxLength(20);
                entity.Property(e => e.Language).HasMaxLength(10);
                entity.Property(e => e.DetailLevel).HasMaxLength(20);
                entity.Property(e => e.Overview).HasColumnType("longtext");
                entity.Property(e => e.SectionsJson).HasColumnType("longtext");
                entity.Property(e => e.ImageOcclusionsJson).HasColumnType("longtext");
                entity.Property(e => e.TutorNotesJson).HasColumnType("longtext");
                entity.Property(e => e.HighlightsJson).HasColumnType("longtext");
                entity.HasIndex(e => new { e.UserId, e.UpdatedAt });

                entity.HasOne(r => r.User)
                    .WithMany(u => u.StudyReviewers)
                    .HasForeignKey(r => r.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // UserFollow configuration (Batch 10)
            builder.Entity<UserFollow>(entity =>
            {
                entity.ToTable("UserFollows");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.FollowerId).IsRequired().HasMaxLength(255);
                entity.Property(e => e.FollowingId).IsRequired().HasMaxLength(255);
                entity.HasIndex(e => new { e.FollowerId, e.FollowingId }).IsUnique();
                entity.HasIndex(e => new { e.FollowingId, e.FollowerId });

                entity.HasOne(f => f.Follower)
                    .WithMany(u => u.Following)
                    .HasForeignKey(f => f.FollowerId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(f => f.Following)
                    .WithMany(u => u.Followers)
                    .HasForeignKey(f => f.FollowingId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // UserBlock configuration (Batch 10)
            builder.Entity<UserBlock>(entity =>
            {
                entity.ToTable("UserBlocks");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.BlockerId).IsRequired().HasMaxLength(255);
                entity.Property(e => e.BlockedUserId).IsRequired().HasMaxLength(255);
                entity.Property(e => e.Reason).HasMaxLength(200);
                entity.HasIndex(e => new { e.BlockerId, e.BlockedUserId }).IsUnique();

                entity.HasOne(b => b.Blocker)
                    .WithMany(u => u.BlockedUsers)
                    .HasForeignKey(b => b.BlockerId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(b => b.BlockedUser)
                    .WithMany(u => u.BlockedByUsers)
                    .HasForeignKey(b => b.BlockedUserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // UserChatMessage configuration (Batch 10)
            builder.Entity<UserChatMessage>(entity =>
            {
                entity.ToTable("UserChatMessages");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.SenderId).IsRequired().HasMaxLength(255);
                entity.Property(e => e.RecipientId).IsRequired().HasMaxLength(255);
                entity.Property(e => e.Body).IsRequired().HasMaxLength(1000);
                entity.Property(e => e.SharedType).HasMaxLength(20);
                entity.Property(e => e.SharedTitle).HasMaxLength(160);
                entity.Property(e => e.SharedSubtitle).HasMaxLength(160);
                entity.Property(e => e.IsRead).HasDefaultValue(false);
                entity.HasIndex(e => new { e.SenderId, e.RecipientId, e.SentAtUtc });
                entity.HasIndex(e => new { e.RecipientId, e.IsRead, e.SentAtUtc });

                entity.HasOne(m => m.Sender)
                    .WithMany(u => u.SentChatMessages)
                    .HasForeignKey(m => m.SenderId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(m => m.Recipient)
                    .WithMany(u => u.ReceivedChatMessages)
                    .HasForeignKey(m => m.RecipientId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // UserNotification configuration (Batch 10 Polish)
            builder.Entity<UserNotification>(entity =>
            {
                entity.ToTable("UserNotifications");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.UserId).IsRequired().HasMaxLength(255);
                entity.Property(e => e.ActorUserId).HasMaxLength(255);
                entity.Property(e => e.Kind).IsRequired().HasMaxLength(30);
                entity.Property(e => e.Title).IsRequired().HasMaxLength(140);
                entity.Property(e => e.Body).HasMaxLength(220);
                entity.Property(e => e.LinkUrl).HasMaxLength(200);
                entity.Property(e => e.IsRead).HasDefaultValue(false);
                entity.HasIndex(e => new { e.UserId, e.IsRead, e.CreatedAtUtc });

                entity.HasOne(n => n.User)
                    .WithMany(u => u.Notifications)
                    .HasForeignKey(n => n.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(n => n.ActorUser)
                    .WithMany()
                    .HasForeignKey(n => n.ActorUserId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            // CoinTransaction configuration (Batch 10)
            builder.Entity<CoinTransaction>(entity =>
            {
                entity.ToTable("CoinTransactions");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.UserId).IsRequired().HasMaxLength(255);
                entity.Property(e => e.SourceType).IsRequired().HasMaxLength(40);
                entity.Property(e => e.ReferenceId).HasMaxLength(64);
                entity.Property(e => e.Description).HasMaxLength(200);
                entity.HasIndex(e => new { e.UserId, e.CreatedAtUtc });
                entity.HasIndex(e => new { e.UserId, e.SourceType, e.ReferenceId });

                entity.HasOne(c => c.User)
                    .WithMany(u => u.CoinTransactions)
                    .HasForeignKey(c => c.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });
        }
    }
}