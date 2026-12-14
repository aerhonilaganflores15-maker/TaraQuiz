using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

public class StudyMessagingService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IOptions<SocialSettings> _socialOptions;
    private readonly SocialService _social;

    public event Action<string, string>? ConversationUpdated;

    public StudyMessagingService(
        IServiceScopeFactory scopes,
        IOptions<SocialSettings> socialOptions,
        SocialService social)
    {
        _scopes = scopes;
        _socialOptions = socialOptions;
        _social = social;
    }

    private static (string Emoji, string Bg) ResolveAvatar(string? avatarUrl)
    {
        var av = ProfileOptions.FindAvatar(avatarUrl) ?? ProfileOptions.Avatars[0];
        return (av.Emoji, av.Color);
    }

    private static string SafeFrameKey(string? frameKey) =>
        string.IsNullOrWhiteSpace(frameKey) ? "common" : frameKey.Trim().ToLowerInvariant();

    public async Task<int> GetUnreadCountAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return 0;

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var blockedIds = await db.UserBlocks.AsNoTracking()
            .Where(b => b.BlockerId == userId || b.BlockedUserId == userId)
            .Select(b => b.BlockerId == userId ? b.BlockedUserId : b.BlockerId)
            .ToListAsync();

        return await db.UserChatMessages.AsNoTracking()
            .CountAsync(m => m.RecipientId == userId
                          && !m.IsRead
                          && !blockedIds.Contains(m.SenderId)
                          && !m.Sender.IsGuestAccount);
    }

    public async Task<List<ChatThreadPreview>> GetConversationsAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return new();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var myBlocks = (await db.UserBlocks.AsNoTracking()
            .Where(b => b.BlockerId == userId)
            .Select(b => b.BlockedUserId)
            .ToListAsync()).ToHashSet(StringComparer.Ordinal);

        var blockedMe = (await db.UserBlocks.AsNoTracking()
            .Where(b => b.BlockedUserId == userId)
            .Select(b => b.BlockerId)
            .ToListAsync()).ToHashSet(StringComparer.Ordinal);

        var followingIds = (await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowerId == userId)
            .Select(f => f.FollowingId)
            .ToListAsync()).ToHashSet(StringComparer.Ordinal);

        var followerIds = (await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowingId == userId)
            .Select(f => f.FollowerId)
            .ToListAsync()).ToHashSet(StringComparer.Ordinal);

        var friendIds = followingIds.Intersect(followerIds, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);

        var rawMsgs = await db.UserChatMessages.AsNoTracking()
            .Where(m => m.SenderId == userId || m.RecipientId == userId)
            .OrderByDescending(m => m.SentAtUtc)
            .Take(600)
            .Select(m => new
            {
                PeerId = m.SenderId == userId ? m.RecipientId : m.SenderId,
                m.SenderId,
                m.Body,
                m.SharedType,
                m.SharedTitle,
                m.SentAtUtc,
                m.IsRead
            })
            .ToListAsync();

        var lastByPeer = rawMsgs
            .GroupBy(m => m.PeerId, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => new
                {
                    Last = g.First(),
                    Unread = g.Count(x => x.SenderId != userId && !x.IsRead)
                },
                StringComparer.Ordinal);

        var allPeerIds = lastByPeer.Keys
            .Concat(friendIds)
            .Where(id => id != userId)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (allPeerIds.Count == 0) return new();

        var peers = await db.Users.AsNoTracking()
            .Where(u => allPeerIds.Contains(u.Id) && !u.IsGuestAccount)
            .Select(u => new
            {
                u.Id,
                u.Nickname,
                u.FullName,
                u.AvatarUrl,
                u.EquippedFrameKey,
                u.IsProfilePrivate
            })
            .ToListAsync();

        var threads = new List<ChatThreadPreview>();
        foreach (var p in peers)
        {
            var (emoji, bg) = ResolveAvatar(p.AvatarUrl);
            bool hasMsg = lastByPeer.TryGetValue(p.Id, out var info);
            bool isFriend = friendIds.Contains(p.Id);
            bool isBlockedByMe = myBlocks.Contains(p.Id);
            bool hasBlockedMe = blockedMe.Contains(p.Id);

            string previewText = hasMsg
                ? (!string.IsNullOrWhiteSpace(info!.Last.SharedTitle)
                    ? $"📎 {info.Last.SharedTitle}"
                    : info.Last.Body)
                : "Say hi & share a study deck!";

            threads.Add(new ChatThreadPreview(
                PeerUserId: p.Id,
                PeerHandle: SocialService.BuildHandle(p.Id, p.Nickname),
                PeerDisplayName: SocialService.DisplayNameOf(p.Nickname, p.FullName),
                PeerAvatarEmoji: emoji,
                PeerAvatarBg: bg,
                PeerFrameKey: SafeFrameKey(p.EquippedFrameKey),
                LastMessage: previewText,
                LastSharedType: hasMsg ? info!.Last.SharedType : null,
                LastSentAtUtc: hasMsg ? info!.Last.SentAtUtc : DateTime.MinValue,
                UnreadCount: hasMsg ? info!.Unread : 0,
                IsFriend: isFriend,
                IsBlockedByMe: isBlockedByMe,
                HasBlockedMe: hasBlockedMe,
                CanOpenProfile: !isBlockedByMe && !hasBlockedMe && (!p.IsProfilePrivate || isFriend || followingIds.Contains(p.Id) || followerIds.Contains(p.Id) || hasMsg)));
        }

        return threads
            .OrderByDescending(t => t.UnreadCount > 0)
            .ThenByDescending(t => t.LastSentAtUtc)
            .ThenBy(t => t.PeerDisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<List<ChatMessageItem>> GetMessagesAsync(string userId, string peerId, int take = 80)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(peerId))
            return new();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var markedMsg = await db.UserChatMessages
            .Where(m => m.SenderId == peerId && m.RecipientId == userId && !m.IsRead)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsRead, true));

        var markedNotif = await db.UserNotifications
            .Where(n => n.UserId == userId && n.ActorUserId == peerId && n.Kind == "chat" && !n.IsRead)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.IsRead, true));

        if (markedMsg > 0 || markedNotif > 0)
        {
            _social.NotifyUsers(userId, peerId);
            ConversationUpdated?.Invoke(peerId, userId);
        }

        var raw = await db.UserChatMessages.AsNoTracking()
            .Where(m => (m.SenderId == userId && m.RecipientId == peerId)
                     || (m.SenderId == peerId && m.RecipientId == userId))
            .OrderByDescending(m => m.SentAtUtc)
            .ThenByDescending(m => m.Id)
            .Take(take)
            .ToListAsync();

        raw.Reverse();

        var quizIds = raw.Where(m => m.SharedQuizSetId.HasValue).Select(m => m.SharedQuizSetId!.Value).Distinct().ToList();
        var existingQuizzes = quizIds.Count == 0
            ? new HashSet<int>()
            : (await db.QuestionSets.AsNoTracking()
                .Where(q => quizIds.Contains(q.Id))
                .Select(q => q.Id)
                .ToListAsync()).ToHashSet();

        var revIds = raw.Where(m => m.SharedReviewerId.HasValue).Select(m => m.SharedReviewerId!.Value).Distinct().ToList();
        var existingReviewers = revIds.Count == 0
            ? new HashSet<int>()
            : (await db.StudyReviewers.AsNoTracking()
                .Where(r => revIds.Contains(r.Id))
                .Select(r => r.Id)
                .ToListAsync()).ToHashSet();

        bool isBlocked = await db.UserBlocks.AsNoTracking()
            .AnyAsync(b => (b.BlockerId == userId && b.BlockedUserId == peerId)
                        || (b.BlockerId == peerId && b.BlockedUserId == userId));

        return raw.Select(m =>
        {
            bool shareUnavailable = isBlocked;
            if (!shareUnavailable)
            {
                if (m.SharedType == "quiz" && m.SharedQuizSetId.HasValue)
                    shareUnavailable = !existingQuizzes.Contains(m.SharedQuizSetId.Value);
                else if (m.SharedType == "reviewer" && m.SharedReviewerId.HasValue)
                    shareUnavailable = !existingReviewers.Contains(m.SharedReviewerId.Value);
            }

            return new ChatMessageItem(
                Id: m.Id,
                SenderId: m.SenderId,
                RecipientId: m.RecipientId,
                Body: m.Body,
                SharedType: m.SharedType,
                SharedQuizSetId: m.SharedQuizSetId,
                SharedSubjectId: m.SharedSubjectId,
                SharedTitle: m.SharedTitle,
                SharedSubtitle: m.SharedSubtitle,
                SharedQuestionCount: m.SharedQuestionCount,
                SentAtUtc: DateTime.SpecifyKind(m.SentAtUtc, DateTimeKind.Utc),
                IsRead: m.IsRead,
                IsMine: m.SenderId == userId,
                IsShareUnavailable: shareUnavailable,
                SharedReviewerId: m.SharedReviewerId);
        }).ToList();
    }

    public async Task<SendChatResult> SendMessageAsync(
        string senderId,
        string recipientId,
        string? body,
        string? sharedType = null,
        int? sharedId = null)
    {
        if (string.IsNullOrWhiteSpace(senderId) || string.IsNullOrWhiteSpace(recipientId) || senderId == recipientId)
            return new SendChatResult(false, "InvalidRecipient", null);

        var cfg = _socialOptions.Value;
        var cleanBody = (body ?? "").Trim();
        var cleanShareType = string.IsNullOrWhiteSpace(sharedType) ? null : sharedType.Trim().ToLowerInvariant();

        if (string.IsNullOrWhiteSpace(cleanBody) && cleanShareType is null)
            return new SendChatResult(false, "Empty", null);

        if (cleanBody.Length > cfg.MaxMessageLength)
            return new SendChatResult(false, "TooLong", null);

        if (!string.IsNullOrWhiteSpace(cleanBody))
        {
            var safety = ContentSafetyFilter.CheckInput(cleanBody);
            if (safety == SafetyOutcome.SupportiveAdultHelp)
                return new SendChatResult(false, "SafetySupport", null);
            if (safety == SafetyOutcome.Blocked)
                return new SendChatResult(false, "SafetyBlocked", null);
        }

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var users = await db.Users.AsNoTracking()
            .Where(u => (u.Id == senderId || u.Id == recipientId) && !u.IsGuestAccount)
            .Select(u => new { u.Id, u.Nickname, u.FullName })
            .ToListAsync();
        if (users.Count < 2)
            return new SendChatResult(false, "AccountRequired", null);

        bool blocked = await db.UserBlocks.AsNoTracking()
            .AnyAsync(b => (b.BlockerId == senderId && b.BlockedUserId == recipientId)
                        || (b.BlockerId == recipientId && b.BlockedUserId == senderId));
        if (blocked)
            return new SendChatResult(false, "Blocked", null);

        var nowUtc = DateTime.UtcNow;

        var cooldownSec = Math.Max(0, cfg.MessageCooldownSeconds);
        if (cooldownSec > 0)
        {
            var lastSent = await db.UserChatMessages.AsNoTracking()
                .Where(m => m.SenderId == senderId)
                .OrderByDescending(m => m.SentAtUtc)
                .Select(m => (DateTime?)m.SentAtUtc)
                .FirstOrDefaultAsync();
            if (lastSent.HasValue && (nowUtc - DateTime.SpecifyKind(lastSent.Value, DateTimeKind.Utc)).TotalSeconds < cooldownSec)
                return new SendChatResult(false, "Cooldown", null);
        }

        var hourCount = await db.UserChatMessages.AsNoTracking()
            .CountAsync(m => m.SenderId == senderId && m.SentAtUtc >= nowUtc.AddHours(-1));
        if (hourCount >= cfg.MaxMessagesPerHour)
            return new SendChatResult(false, "RateHour", null);

        var dayCount = await db.UserChatMessages.AsNoTracking()
            .CountAsync(m => m.SenderId == senderId && m.SentAtUtc >= nowUtc.AddDays(-1));
        if (dayCount >= cfg.MaxMessagesPerDay)
            return new SendChatResult(false, "RateDay", null);

        int? sharedQuizId = null;
        int? sharedSubjectId = null;
        int? sharedReviewerId = null;
        string? sharedTitle = null;
        string? sharedSubtitle = null;
        int? sharedQCount = null;

        if (cleanShareType == "subject" && sharedId.HasValue)
        {
            var subj = await db.Subjects.AsNoTracking()
                .Where(s => s.Id == sharedId.Value)
                .Select(s => new { s.Id, s.Name })
                .FirstOrDefaultAsync();
            if (subj is null)
                return new SendChatResult(false, "ShareUnavailable", null);

            var stats = await db.QuestionSets.AsNoTracking()
                .Where(q => q.CreatedByUserId == senderId && q.Topic != null && q.Topic.SubjectId == subj.Id && q.Questions.Any())
                .Select(q => q.Questions.Count)
                .ToListAsync();
            if (stats.Count == 0)
                return new SendChatResult(false, "ShareUnavailable", null);

            sharedSubjectId = subj.Id;
            sharedTitle = subj.Name.Length > 155 ? subj.Name[..155] : subj.Name;
            sharedSubtitle = $"{stats.Count} {(stats.Count == 1 ? "quiz" : "quizzes")}";
            sharedQCount = stats.Sum();
            if (string.IsNullOrWhiteSpace(cleanBody))
                cleanBody = $"Shared subject: {sharedTitle}";
        }
        else if (cleanShareType == "reviewer" && sharedId.HasValue)
        {
            var rev = await db.StudyReviewers.AsNoTracking()
                .Where(r => r.Id == sharedId.Value && r.UserId == senderId)
                .Select(r => new { r.Id, r.Title, r.SubjectName, r.DetailLevel })
                .FirstOrDefaultAsync();
            if (rev is null)
                return new SendChatResult(false, "ShareUnavailable", null);

            sharedReviewerId = rev.Id;
            sharedTitle = rev.Title.Length > 155 ? rev.Title[..155] : rev.Title;
            var levelText = rev.DetailLevel == "detailed" ? "Detailed Guide" : "Concise Guide";
            sharedSubtitle = $"{rev.SubjectName} · {levelText}";
            if (sharedSubtitle.Length > 155) sharedSubtitle = sharedSubtitle[..155];
            if (string.IsNullOrWhiteSpace(cleanBody))
                cleanBody = $"Shared reviewer: {sharedTitle}";
        }
        else if (cleanShareType == "quiz" && sharedId.HasValue)
        {
            var q = await db.QuestionSets.AsNoTracking()
                .Where(x => x.Id == sharedId.Value && x.CreatedByUserId == senderId)
                .Select(x => new
                {
                    x.Id,
                    x.Title,
                    Subject = x.Topic != null ? x.Topic.Subject.Name : "General",
                    Topic = x.Topic != null ? x.Topic.Name : "Quiz",
                    Count = x.Questions.Count
                })
                .FirstOrDefaultAsync();
            if (q is null || q.Count == 0)
                return new SendChatResult(false, "ShareUnavailable", null);

            sharedQuizId = q.Id;
            sharedTitle = q.Title.Length > 155 ? q.Title[..155] : q.Title;
            sharedSubtitle = $"{q.Subject} · {q.Topic}";
            if (sharedSubtitle.Length > 155) sharedSubtitle = sharedSubtitle[..155];
            sharedQCount = q.Count;
            if (string.IsNullOrWhiteSpace(cleanBody))
                cleanBody = $"Shared quiz: {sharedTitle}";
        }
        else
        {
            cleanShareType = null;
        }

        if (cleanBody.Length > 1000) cleanBody = cleanBody[..1000];

        var entity = new UserChatMessage
        {
            SenderId = senderId,
            RecipientId = recipientId,
            Body = cleanBody,
            SharedType = cleanShareType,
            SharedQuizSetId = sharedQuizId,
            SharedSubjectId = sharedSubjectId,
            SharedReviewerId = sharedReviewerId,
            SharedTitle = sharedTitle,
            SharedSubtitle = sharedSubtitle,
            SharedQuestionCount = sharedQCount,
            SentAtUtc = nowUtc,
            IsRead = false
        };
        db.UserChatMessages.Add(entity);

        var senderInfo = users.FirstOrDefault(u => u.Id == senderId);
        var senderName = SocialService.DisplayNameOf(senderInfo?.Nickname, senderInfo?.FullName);
        var notifBody = cleanShareType switch
        {
            "subject" => $"shared subject '{sharedTitle}'",
            "reviewer" => $"shared reviewer '{sharedTitle}'",
            _ => cleanBody.Length > 85 ? cleanBody[..85] + "…" : cleanBody
        };

        var existingChatNotif = await db.UserNotifications
            .FirstOrDefaultAsync(n => n.UserId == recipientId && n.ActorUserId == senderId && n.Kind == "chat" && !n.IsRead);
        if (existingChatNotif is not null)
        {
            existingChatNotif.Title = senderName;
            existingChatNotif.Body = notifBody;
            existingChatNotif.LinkUrl = $"/chat/{senderId}";
            existingChatNotif.CreatedAtUtc = nowUtc;
        }
        else
        {
            db.UserNotifications.Add(new UserNotification
            {
                UserId = recipientId,
                ActorUserId = senderId,
                Kind = "chat",
                Title = senderName,
                Body = notifBody,
                LinkUrl = $"/chat/{senderId}",
                IsRead = false,
                CreatedAtUtc = nowUtc
            });
        }

        await db.SaveChangesAsync();

        var dto = new ChatMessageItem(
            Id: entity.Id,
            SenderId: entity.SenderId,
            RecipientId: entity.RecipientId,
            Body: entity.Body,
            SharedType: entity.SharedType,
            SharedQuizSetId: entity.SharedQuizSetId,
            SharedSubjectId: entity.SharedSubjectId,
            SharedTitle: entity.SharedTitle,
            SharedSubtitle: entity.SharedSubtitle,
            SharedQuestionCount: entity.SharedQuestionCount,
            SentAtUtc: entity.SentAtUtc,
            IsRead: entity.IsRead,
            IsMine: true,
            IsShareUnavailable: false,
            SharedReviewerId: entity.SharedReviewerId);

        ConversationUpdated?.Invoke(senderId, recipientId);
        _social.NotifyUsers(senderId, recipientId);
        return new SendChatResult(true, null, dto);
    }

    public async Task<(List<ShareableSubjectOption> Subjects, List<ShareableReviewerOption> Reviewers)> GetShareableItemsAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return (new(), new());

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var quizzes = await db.QuestionSets.AsNoTracking()
            .Where(q => q.CreatedByUserId == userId && q.Topic != null && q.Questions.Any())
            .Select(q => new
            {
                SubjectId = q.Topic!.SubjectId,
                SubjectName = q.Topic.Subject.Name,
                SubjectColor = q.Topic.Subject.Color ?? "#0f766e",
                QuestionCount = q.Questions.Count
            })
            .ToListAsync();

        var subjectOptions = quizzes
            .Where(q => q.SubjectId > 0)
            .GroupBy(q => new { q.SubjectId, q.SubjectName, q.SubjectColor })
            .Select(g => new ShareableSubjectOption(
                g.Key.SubjectId,
                g.Key.SubjectName,
                g.Key.SubjectColor,
                g.Count(),
                g.Sum(x => x.QuestionCount)))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var reviewerOptions = await db.StudyReviewers.AsNoTracking()
            .Where(r => r.UserId == userId)
            .OrderByDescending(r => r.UpdatedAt)
            .Select(r => new ShareableReviewerOption(
                r.Id,
                r.Title,
                r.SubjectName,
                r.SourceType,
                r.DetailLevel))
            .ToListAsync();

        return (subjectOptions, reviewerOptions);
    }

    // ------------------------------------------------------------------
    // BLOCK & REPORT CONTROLS
    // ------------------------------------------------------------------

    public async Task<bool> BlockUserAsync(string blockerId, string targetUserId, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(blockerId) || string.IsNullOrWhiteSpace(targetUserId) || blockerId == targetUserId)
            return false;

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        bool exists = await db.UserBlocks.AsNoTracking()
            .AnyAsync(b => b.BlockerId == blockerId && b.BlockedUserId == targetUserId);
        if (!exists)
        {
            db.UserBlocks.Add(new UserBlock
            {
                BlockerId = blockerId,
                BlockedUserId = targetUserId,
                Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()[..Math.Min(200, reason.Trim().Length)],
                CreatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        await db.UserFollows
            .Where(f => (f.FollowerId == blockerId && f.FollowingId == targetUserId)
                     || (f.FollowerId == targetUserId && f.FollowingId == blockerId))
            .ExecuteDeleteAsync();

        await db.UserNotifications
            .Where(n => n.UserId == blockerId && n.ActorUserId == targetUserId && !n.IsRead)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.IsRead, true));

        ConversationUpdated?.Invoke(blockerId, targetUserId);
        _social.NotifyUsers(blockerId, targetUserId);
        return true;
    }

    public async Task<bool> UnblockUserAsync(string blockerId, string targetUserId)
    {
        if (string.IsNullOrWhiteSpace(blockerId) || string.IsNullOrWhiteSpace(targetUserId))
            return false;

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var removed = await db.UserBlocks
            .Where(b => b.BlockerId == blockerId && b.BlockedUserId == targetUserId)
            .ExecuteDeleteAsync();

        ConversationUpdated?.Invoke(blockerId, targetUserId);
        _social.NotifyUsers(blockerId, targetUserId);
        return removed > 0;
    }

    public async Task<bool> ReportChatAsync(string reporterId, string targetUserId, int? messageId, string? details)
    {
        if (string.IsNullOrWhiteSpace(reporterId) || string.IsNullOrWhiteSpace(targetUserId))
            return false;

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        db.Reports.Add(new Report
        {
            UserId = reporterId,
            ReportedUserId = targetUserId,
            ChatMessageId = messageId,
            Subject = messageId.HasValue ? "Study Chat Message Report" : "Study Chat User Report",
            Details = string.IsNullOrWhiteSpace(details) ? "Reported via Study Chat safety menu." : details.Trim(),
            CreatedAt = DateTime.UtcNow
        });

        await db.SaveChangesAsync();
        return true;
    }
}