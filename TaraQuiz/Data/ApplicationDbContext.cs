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

        // Custom entities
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

        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);

            builder.Entity<ApplicationUser>()
            .Property(u => u.IsProfilePrivate)
            .HasDefaultValue(true);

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
                entity.HasOne(t => t.Subject)
                    .WithMany(s => s.Topics)
                    .HasForeignKey(t => t.SubjectId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasIndex(e => new { e.SubjectId, e.Name });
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
                entity.Property(e => e.UploadedByUserId).HasMaxLength(450);
                entity.HasOne<ApplicationUser>()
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
                entity.Property(a => a.QuestionSetId).HasColumnName("QuestionSetId");
            });

            // AttemptAnswer configuration
            builder.Entity<AttemptAnswer>(entity =>
            {
                entity.ToTable("AttemptAnswers");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.SelectedChoiceId).HasColumnName("SelectedChoiceId");
                entity.Property(e => e.AnswerText).HasMaxLength(500);
                entity.Property(e => e.IsCorrect).HasDefaultValue(false);
                entity.HasOne(aa => aa.Attempt)
                    .WithMany(a => a.Answers)
                    .HasForeignKey(aa => aa.AttemptId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne<Choice>()
                    .WithMany()
                    .HasForeignKey(aa => aa.SelectedChoiceId)
                    .OnDelete(DeleteBehavior.SetNull);
                entity.Property(aa => aa.SelectedChoiceId).HasColumnName("SelectedChoiceId");
            });

            // ReviewSchedule configuration
            builder.Entity<ReviewSchedule>(entity =>
            {
                entity.ToTable("ReviewSchedules");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.IntervalDays).HasDefaultValue(1);
                entity.HasOne<ApplicationUser>()
                    .WithMany(u => u.ReviewSchedules)
                    .HasForeignKey(rs => rs.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne<Question>()
                    .WithMany()
                    .HasForeignKey(rs => rs.QuestionId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.Property(rs => rs.QuestionId).HasColumnName("QuestionId");
            });

            // ExamPlan configuration
            builder.Entity<ExamPlan>(entity =>
            {
                entity.ToTable("ExamPlans");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.ExamDate).IsRequired();
                entity.Property(e => e.DailyQuestionCount).HasDefaultValue(5);
                entity.Property(e => e.IsActive).HasDefaultValue(true);
                entity.HasOne<ApplicationUser>()
                    .WithMany(u => u.ExamPlans)
                    .HasForeignKey(ep => ep.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.Property(ep => ep.UserId).HasColumnName("UserId");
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
                entity.HasOne<ApplicationUser>()
                    .WithMany(u => u.EarnedBadges)
                    .HasForeignKey(ub => ub.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne<Badge>()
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
                entity.HasOne<ApplicationUser>()
                    .WithMany(u => u.Reports)
                    .HasForeignKey(r => r.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne<Question>()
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
                entity.HasOne<ApplicationUser>()
                    .WithMany(u => u.AiJobs)
                    .HasForeignKey(a => a.CreatedByUserId)
                    .OnDelete(DeleteBehavior.SetNull);
                entity.Property(e => e.CreatedByUserId).HasColumnName("CreatedByUserId");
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
                entity.HasOne<ApplicationUser>()
                    .WithMany(u => u.AiUsageLogs)
                    .HasForeignKey(a => a.UserId)
                    .OnDelete(DeleteBehavior.SetNull);
                entity.Property(e => e.UserId).HasColumnName("UserId");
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
                entity.HasOne<ApplicationUser>()
                    .WithMany(u => u.HostedDuelRooms)
                    .HasForeignKey(d => d.HostUserId)
                    .OnDelete(DeleteBehavior.SetNull);
                entity.HasMany<DuelPlayer>()
                    .WithOne(dp => dp.DuelRoom)
                    .HasForeignKey(dp => dp.DuelRoomId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // DuelPlayer configuration
            builder.Entity<DuelPlayer>(entity =>
            {
                entity.ToTable("DuelPlayers");
                entity.HasKey(e => new { e.UserId, e.DuelRoomId });
                entity.Property(e => e.Team).HasMaxLength(10);
                entity.Property(e => e.Ready).HasDefaultValue(false);
                entity.Property(e => e.Score).HasDefaultValue(0);
                entity.HasOne<ApplicationUser>()
                    .WithMany(u => u.DuelPlayers)
                    .HasForeignKey(dp => dp.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne<DuelRoom>()
                    .WithMany(dr => dr.Players)
                    .HasForeignKey(dp => dp.DuelRoomId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // DuelAnswer configuration
            builder.Entity<DuelAnswer>(entity =>
            {
                entity.ToTable("DuelAnswers");
                entity.HasKey(e => new { e.UserId, e.DuelRoomId, e.QuestionId });
                entity.Property(e => e.SelectedChoiceId).HasColumnName("SelectedChoiceId");
                entity.HasOne<Question>()
                .WithMany()
                .HasForeignKey(aa => aa.QuestionId)
                .OnDelete(DeleteBehavior.SetNull);
                entity.Property(e => e.AnswerText).HasMaxLength(500);
                entity.Property(e => e.IsCorrect).HasDefaultValue(false);
                entity.HasOne<ApplicationUser>()
                    .WithMany(u => u.DuelAnswers)
                    .HasForeignKey(da => da.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne<DuelRoom>()
                    .WithMany(dr => dr.Answers)
                    .HasForeignKey(da => da.DuelRoomId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne<Question>()
                    .WithMany()
                    .HasForeignKey(da => da.QuestionId)
                    .OnDelete(DeleteBehavior.Cascade);
            });
        }
    }
}