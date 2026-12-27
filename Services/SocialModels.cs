namespace TaraQuiz.Services;

public sealed record FollowCounts(int Followers, int Following, int Friends);

public sealed record SocialUserCard(
    string UserId,
    string Handle,
    string DisplayName,
    string AvatarEmoji,
    string AvatarBg,
    string FrameKey,
    string? Country,
    int Level,
    string RankTitle,
    int StreakDays,
    bool IsProfilePrivate,
    bool IsLibraryPublic,
    bool IsFollowing,
    bool FollowsYou,
    bool IsFriend,
    bool IsBlockedByMe,
    bool HasBlockedMe,
    string Subtitle);

public sealed record PublicQuizCard(
    int QuizId,
    string Title,
    string? Description,
    int SubjectId,
    string SubjectName,
    string SubjectColor,
    string? TopicName,
    int QuestionCount,
    string CreatedByUserId,
    string OwnerHandle,
    string OwnerDisplayName,
    string OwnerAvatarEmoji,
    string OwnerAvatarBg,
    string OwnerFrameKey);

public sealed record DiscoverySubjectRow(
    int SubjectId,
    string SubjectName,
    string SubjectColor,
    int QuizCount,
    int QuestionCount,
    int StudiedCount,
    string OwnerUserId,
    string OwnerHandle,
    string OwnerDisplayName,
    string OwnerAvatarEmoji,
    string OwnerAvatarBg,
    string OwnerFrameKey,
    DateTime LastStudiedUtc,
    List<PublicQuizCard> Quizzes,
    int TopicCount = 0,
    int ReviewerCount = 0);

public sealed record PublicProfileView(
    string UserId,
    string Handle,
    string DisplayName,
    string AvatarEmoji,
    string AvatarBg,
    string FrameKey,
    string? Country,
    string? EducationLevel,
    string? GradeOrYear,
    bool IsOwnProfile,
    bool IsProfilePrivate,
    bool IsLibraryPublic,
    bool CanViewProfile,
    bool CanViewLibrary,
    bool IsFollowing,
    bool FollowsYou,
    bool IsFriend,
    bool IsBlockedByMe,
    bool HasBlockedMe,
    FollowCounts Counts,
    int Level,
    string RankTitle,
    int TotalXp,
    int StreakDays,
    int QuizzesCompleted,
    int DuelsPlayed,
    int DuelWins,
    int TaraCoins,
    List<DiscoverySubjectRow> PublicSubjects);

public sealed record LeaderboardEntry(
    int Rank,
    string UserId,
    string Handle,
    string DisplayName,
    string AvatarEmoji,
    string AvatarBg,
    string FrameKey,
    int Level,
    string RankTitle,
    int StreakDays,
    int ScoreXp,
    int TaraCoins,
    bool IsCurrentUser,
    bool IsFriend,
    bool IsFollowing,
    bool CanOpenProfile);

public sealed record LeaderboardSnapshot(
    List<LeaderboardEntry> TopEntries,
    LeaderboardEntry? CurrentUserEntry,
    int TotalRankedUsers,
    int RemainingCount,
    int LoadedCount);

public sealed record CoinRewardLine(string SourceType, string Label, int Amount);

public sealed record DuelCoinSummary(
    int TotalAwarded,
    int NewBalance,
    bool EligibleForCoins,
    string? IneligibleReason,
    List<CoinRewardLine> Lines);

public sealed record CoinHistoryItem(
    int Id,
    int Amount,
    int BalanceAfter,
    string SourceType,
    string Description,
    DateTime CreatedAtUtc);

public sealed record ChatThreadPreview(
    string PeerUserId,
    string PeerHandle,
    string PeerDisplayName,
    string PeerAvatarEmoji,
    string PeerAvatarBg,
    string PeerFrameKey,
    string LastMessage,
    string? LastSharedType,
    DateTime LastSentAtUtc,
    int UnreadCount,
    bool IsFriend,
    bool IsBlockedByMe,
    bool HasBlockedMe,
    bool CanOpenProfile);

public sealed record ChatMessageItem(
    int Id,
    string SenderId,
    string RecipientId,
    string Body,
    string? SharedType,
    int? SharedQuizSetId,
    int? SharedSubjectId,
    string? SharedTitle,
    string? SharedSubtitle,
    int? SharedQuestionCount,
    DateTime SentAtUtc,
    bool IsRead,
    bool IsMine,
    bool IsShareUnavailable,
    int? SharedReviewerId = null);

public sealed record SendChatResult(bool Ok, string? ErrorKey, ChatMessageItem? Message);

public sealed record ShareableQuizOption(
    int QuizId,
    string Title,
    string SubjectName,
    string TopicName,
    int QuestionCount,
    bool IsPrivate);

public sealed record ShareableSubjectOption(
    int SubjectId,
    string Name,
    string Color,
    int QuizCount,
    int QuestionCount);

public sealed record ShareableReviewerOption(
    int ReviewerId,
    string Title,
    string SubjectName,
    string SourceType,
    string DetailLevel);

public sealed record UserNotificationItem(
    int Id,
    string Kind,
    string Title,
    string? Body,
    string? LinkUrl,
    bool IsRead,
    DateTime CreatedAtUtc,
    string ActorDisplayName,
    string ActorEmoji,
    string ActorBg,
    string ActorFrameKey);

public sealed record PublicReviewerCard(
    int Id,
    string Title,
    string DetailLevel,
    DateTime UpdatedAt);

public sealed record PublicSubjectDetail(
    int TopicCount,
    int ReviewerCount,
    List<PublicReviewerCard> Reviewers);

public sealed record CloneSubjectResult(
    bool Ok,
    string? SubjectName,
    int ClonedQuizzes,
    int ClonedReviewers,
    string? ErrorMessage);