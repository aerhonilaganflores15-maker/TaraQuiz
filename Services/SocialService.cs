using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

public class SocialService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IOptions<DuelRewardSettings> _duelOptions;

    public event Action<string>? SocialChanged;

    public SocialService(IServiceScopeFactory scopes, IOptions<DuelRewardSettings> duelOptions)
    {
        _scopes = scopes;
        _duelOptions = duelOptions;
    }

    public void NotifyUsers(params string[] userIds)
    {
        if (userIds is null || userIds.Length == 0) return;
        foreach (var id in userIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal))
        {
            try { SocialChanged?.Invoke(id); }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // HELPERS
    // ------------------------------------------------------------------

    public static string BuildHandle(string userId, string? nickname) =>
        !string.IsNullOrWhiteSpace(nickname)
            ? nickname.Trim()
            : userId;

    public static string BuildProfileUrl(string userId, string? nickname) =>
        $"/u/{Uri.EscapeDataString(BuildHandle(userId, nickname))}";

    public static string DisplayNameOf(string? nickname, string? fullName) =>
        !string.IsNullOrWhiteSpace(nickname)
            ? nickname.Trim()
            : (!string.IsNullOrWhiteSpace(fullName) ? fullName.Trim() : "Learner");

    private static DateTime ToUserLocal(DateTime utc, string? tzId)
    {
        var kinded = utc.Kind == DateTimeKind.Utc ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        if (!string.IsNullOrWhiteSpace(tzId) && !string.Equals(tzId, "UTC", StringComparison.OrdinalIgnoreCase))
        {
            try { return TimeZoneInfo.ConvertTimeFromUtc(kinded, TimeZoneInfo.FindSystemTimeZoneById(tzId)); }
            catch { }
        }
        return kinded.AddHours(8);
    }

    private static DateTime GetUserLocalDayStartUtc(string? tzId)
    {
        var nowUtc = DateTime.UtcNow;
        var localNow = ToUserLocal(nowUtc, tzId);
        var localMidnight = localNow.Date;
        var offset = localNow - nowUtc;
        return DateTime.SpecifyKind(localMidnight - offset, DateTimeKind.Utc);
    }

    private static string SafeFrameKey(string? frameKey) =>
        string.IsNullOrWhiteSpace(frameKey) ? "common" : frameKey.Trim().ToLowerInvariant();

    private static (string Emoji, string Bg) ResolveAvatar(string? avatarUrl)
    {
        var av = ProfileOptions.FindAvatar(avatarUrl) ?? ProfileOptions.Avatars[0];
        return (av.Emoji, av.Color);
    }

    private async Task<HashSet<string>> GetBlockedUserIdsBothWaysAsync(ApplicationDbContext db, string? viewerId)
    {
        if (string.IsNullOrWhiteSpace(viewerId)) return new HashSet<string>(StringComparer.Ordinal);
        var pairs = await db.UserBlocks.AsNoTracking()
            .Where(b => b.BlockerId == viewerId || b.BlockedUserId == viewerId)
            .Select(b => b.BlockerId == viewerId ? b.BlockedUserId : b.BlockerId)
            .ToListAsync();
        return pairs.ToHashSet(StringComparer.Ordinal);
    }

    // ------------------------------------------------------------------
    // FOLLOW / FRIENDS / SEARCH
    // ------------------------------------------------------------------

    public async Task<FollowCounts> GetFollowCountsAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new FollowCounts(0, 0, 0);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var blocked = await GetBlockedUserIdsBothWaysAsync(db, userId);

        var followingIds = await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowerId == userId && !f.Following.IsGuestAccount)
            .Select(f => f.FollowingId)
            .ToListAsync();

        var followerIds = await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowingId == userId && !f.Follower.IsGuestAccount)
            .Select(f => f.FollowerId)
            .ToListAsync();

        var followingClean = followingIds.Where(id => !blocked.Contains(id)).ToHashSet(StringComparer.Ordinal);
        var followerClean = followerIds.Where(id => !blocked.Contains(id)).ToHashSet(StringComparer.Ordinal);
        var friendsCount = followingClean.Count(id => followerClean.Contains(id));

        return new FollowCounts(followerClean.Count, followingClean.Count, friendsCount);
    }

    public async Task<bool> FollowUserAsync(string followerId, string targetUserId)
    {
        if (string.IsNullOrWhiteSpace(followerId) || string.IsNullOrWhiteSpace(targetUserId)) return false;
        if (followerId == targetUserId) return false;

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var follower = await db.Users.AsNoTracking()
            .Where(u => u.Id == followerId && !u.IsGuestAccount)
            .Select(u => new { u.Id, u.Nickname, u.FullName })
            .FirstOrDefaultAsync();
        if (follower is null) return false;

        var target = await db.Users.AsNoTracking()
            .Where(u => u.Id == targetUserId && !u.IsGuestAccount)
            .Select(u => new { u.Id, u.IsProfilePrivate })
            .FirstOrDefaultAsync();
        if (target is null) return false;

        bool isBlocked = await db.UserBlocks.AsNoTracking()
            .AnyAsync(b => (b.BlockerId == followerId && b.BlockedUserId == targetUserId)
                        || (b.BlockerId == targetUserId && b.BlockedUserId == followerId));
        if (isBlocked) return false;

        bool targetFollowsViewer = await db.UserFollows.AsNoTracking()
            .AnyAsync(f => f.FollowerId == targetUserId && f.FollowingId == followerId);
        bool hasChatHistory = await db.UserChatMessages.AsNoTracking()
            .AnyAsync(m => (m.SenderId == followerId && m.RecipientId == targetUserId)
                        || (m.SenderId == targetUserId && m.RecipientId == followerId));

        if (target.IsProfilePrivate && !targetFollowsViewer && !hasChatHistory)
            return false;

        bool exists = await db.UserFollows.AsNoTracking()
            .AnyAsync(f => f.FollowerId == followerId && f.FollowingId == targetUserId);
        if (exists) return true;

        var nowUtc = DateTime.UtcNow;
        db.UserFollows.Add(new UserFollow
        {
            FollowerId = followerId,
            FollowingId = targetUserId,
            CreatedAtUtc = nowUtc
        });

        var actorName = DisplayNameOf(follower.Nickname, follower.FullName);
        db.UserNotifications.Add(new UserNotification
        {
            UserId = targetUserId,
            ActorUserId = followerId,
            Kind = targetFollowsViewer ? "friend" : "follow",
            Title = actorName,
            Body = targetFollowsViewer
                ? "followed you back — you are now Friends!"
                : "started following you.",
            LinkUrl = BuildProfileUrl(followerId, follower.Nickname),
            IsRead = false,
            CreatedAtUtc = nowUtc
        });

        await db.SaveChangesAsync();
        NotifyUsers(followerId, targetUserId);
        return true;
    }

    public async Task<bool> UnfollowUserAsync(string followerId, string targetUserId)
    {
        if (string.IsNullOrWhiteSpace(followerId) || string.IsNullOrWhiteSpace(targetUserId)) return false;

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var deleted = await db.UserFollows
            .Where(f => f.FollowerId == followerId && f.FollowingId == targetUserId)
            .ExecuteDeleteAsync();

        if (deleted > 0)
            NotifyUsers(followerId, targetUserId);

        return deleted > 0;
    }

    public async Task<List<SocialUserCard>> GetFriendsListAsync(string userId, string? filter = null)
    {
        if (string.IsNullOrWhiteSpace(userId)) return new();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var blocked = await GetBlockedUserIdsBothWaysAsync(db, userId);

        var followingIds = await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowerId == userId)
            .Select(f => f.FollowingId)
            .ToListAsync();

        var followerIds = await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowingId == userId)
            .Select(f => f.FollowerId)
            .ToListAsync();

        var friendIds = followingIds
            .Intersect(followerIds, StringComparer.Ordinal)
            .Where(id => !blocked.Contains(id))
            .ToList();

        if (friendIds.Count == 0) return new();

        var query = db.Users.AsNoTracking()
            .Where(u => friendIds.Contains(u.Id) && !u.IsGuestAccount);

        if (!string.IsNullOrWhiteSpace(filter))
        {
            var term = filter.Trim();
            query = query.Where(u =>
                (u.Nickname != null && u.Nickname.Contains(term)) ||
                (u.FullName != null && u.FullName.Contains(term)));
        }

        var users = await query
            .OrderByDescending(u => u.LastActivity)
            .Select(u => new
            {
                u.Id,
                u.Nickname,
                u.FullName,
                u.AvatarUrl,
                u.EquippedFrameKey,
                u.Country,
                u.StreakDays,
                u.LastActivity,
                u.TimeZone,
                u.IsProfilePrivate,
                u.IsLibraryPublic
            })
            .ToListAsync();

        var xpMap = await ComputeAllTimeXpMapAsync(db, users.Select(u => u.Id).ToList());

        return users.Select(u =>
        {
            var (emoji, bg) = ResolveAvatar(u.AvatarUrl);
            var (effStreak, _) = ProgressService.ComputeEffectiveStreak(u.StreakDays, u.LastActivity, u.TimeZone);
            xpMap.TryGetValue(u.Id, out var xp);
            var (lvl, _, _, _) = ProgressService.ComputeLevel(xp);
            return new SocialUserCard(
                UserId: u.Id,
                Handle: BuildHandle(u.Id, u.Nickname),
                DisplayName: DisplayNameOf(u.Nickname, u.FullName),
                AvatarEmoji: emoji,
                AvatarBg: bg,
                FrameKey: SafeFrameKey(u.EquippedFrameKey),
                Country: u.Country,
                Level: lvl,
                RankTitle: ProgressService.GetRankTitle(lvl, false),
                StreakDays: effStreak,
                IsProfilePrivate: u.IsProfilePrivate,
                IsLibraryPublic: u.IsLibraryPublic,
                IsFollowing: true,
                FollowsYou: true,
                IsFriend: true,
                IsBlockedByMe: false,
                HasBlockedMe: false,
                Subtitle: effStreak > 0 ? $"{effStreak}-day streak · Lv.{lvl}" : $"Lv.{lvl} learner");
        }).ToList();
    }

    public async Task<List<SocialUserCard>> GetConnectionsListAsync(string profileUserId, string viewerId, string mode)
    {
        // mode: "followers" | "following" | "friends"
        if (string.IsNullOrWhiteSpace(profileUserId) || string.IsNullOrWhiteSpace(viewerId))
            return new();

        if (string.Equals(mode, "friends", StringComparison.OrdinalIgnoreCase))
            return await GetFriendsListAsync(profileUserId);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var viewerBlocked = await GetBlockedUserIdsBothWaysAsync(db, viewerId);

        List<string> targetIds = string.Equals(mode, "followers", StringComparison.OrdinalIgnoreCase)
            ? await db.UserFollows.AsNoTracking()
                .Where(f => f.FollowingId == profileUserId && !f.Follower.IsGuestAccount)
                .Select(f => f.FollowerId)
                .ToListAsync()
            : await db.UserFollows.AsNoTracking()
                .Where(f => f.FollowerId == profileUserId && !f.Following.IsGuestAccount)
                .Select(f => f.FollowingId)
                .ToListAsync();

        targetIds = targetIds.Where(id => !viewerBlocked.Contains(id)).Distinct().ToList();
        if (targetIds.Count == 0) return new();

        var viewerFollowing = (await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowerId == viewerId && targetIds.Contains(f.FollowingId))
            .Select(f => f.FollowingId)
            .ToListAsync()).ToHashSet(StringComparer.Ordinal);

        var viewerFollowers = (await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowingId == viewerId && targetIds.Contains(f.FollowerId))
            .Select(f => f.FollowerId)
            .ToListAsync()).ToHashSet(StringComparer.Ordinal);

        var users = await db.Users.AsNoTracking()
            .Where(u => targetIds.Contains(u.Id) && !u.IsGuestAccount)
            .Select(u => new
            {
                u.Id,
                u.Nickname,
                u.FullName,
                u.AvatarUrl,
                u.EquippedFrameKey,
                u.Country,
                u.StreakDays,
                u.LastActivity,
                u.TimeZone,
                u.IsProfilePrivate,
                u.IsLibraryPublic
            })
            .ToListAsync();

        var xpMap = await ComputeAllTimeXpMapAsync(db, users.Select(u => u.Id).ToList());

        return users.Select(u =>
        {
            var (emoji, bg) = ResolveAvatar(u.AvatarUrl);
            var (effStreak, _) = ProgressService.ComputeEffectiveStreak(u.StreakDays, u.LastActivity, u.TimeZone);
            xpMap.TryGetValue(u.Id, out var xp);
            var (lvl, _, _, _) = ProgressService.ComputeLevel(xp);
            bool isFollowing = viewerFollowing.Contains(u.Id);
            bool followsYou = viewerFollowers.Contains(u.Id);
            return new SocialUserCard(
                UserId: u.Id,
                Handle: BuildHandle(u.Id, u.Nickname),
                DisplayName: DisplayNameOf(u.Nickname, u.FullName),
                AvatarEmoji: emoji,
                AvatarBg: bg,
                FrameKey: SafeFrameKey(u.EquippedFrameKey),
                Country: u.Country,
                Level: lvl,
                RankTitle: ProgressService.GetRankTitle(lvl, false),
                StreakDays: effStreak,
                IsProfilePrivate: u.IsProfilePrivate,
                IsLibraryPublic: u.IsLibraryPublic,
                IsFollowing: isFollowing,
                FollowsYou: followsYou,
                IsFriend: isFollowing && followsYou,
                IsBlockedByMe: false,
                HasBlockedMe: false,
                Subtitle: effStreak > 0 ? $"{effStreak}-day streak · Lv.{lvl}" : $"Lv.{lvl} learner");
        }).ToList();
    }

    public async Task<List<SocialUserCard>> GetPeopleYouMayKnowAsync(string userId, int take = 6)
    {
        if (string.IsNullOrWhiteSpace(userId)) return new();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var me = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.EducationLevel })
            .FirstOrDefaultAsync();

        var blocked = await GetBlockedUserIdsBothWaysAsync(db, userId);

        var alreadyFollowing = (await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowerId == userId)
            .Select(f => f.FollowingId)
            .ToListAsync()).ToHashSet(StringComparer.Ordinal);

        var followsMe = (await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowingId == userId)
            .Select(f => f.FollowerId)
            .ToListAsync()).ToHashSet(StringComparer.Ordinal);
        var chatPeerList = await db.UserChatMessages.AsNoTracking()
            .Where(m => m.SenderId == userId || m.RecipientId == userId)
            .Select(m => m.SenderId == userId ? m.RecipientId : m.SenderId)
            .Distinct()
            .OrderBy(id => id)
            .Take(40)
            .ToListAsync();
        var chatPeerSet = chatPeerList.ToHashSet(StringComparer.Ordinal);
        var followsMeList = followsMe.ToList();

        var candidates = await db.Users.AsNoTracking()
            .Where(u => u.Id != userId
                     && !u.IsGuestAccount
                     && (!u.IsProfilePrivate || followsMeList.Contains(u.Id) || chatPeerList.Contains(u.Id)))
            .OrderByDescending(u => u.StreakDays)
            .ThenByDescending(u => u.LastActivity)
            .Take(60)
            .Select(u => new
            {
                u.Id,
                u.Nickname,
                u.FullName,
                u.AvatarUrl,
                u.EquippedFrameKey,
                u.Country,
                u.EducationLevel,
                u.StreakDays,
                u.LastActivity,
                u.TimeZone,
                u.IsProfilePrivate,
                u.IsLibraryPublic
            })
            .ToListAsync();

        var filtered = candidates
            .Where(u => !blocked.Contains(u.Id) && !alreadyFollowing.Contains(u.Id))
            .OrderByDescending(u => followsMe.Contains(u.Id))
            .ThenByDescending(u => chatPeerSet.Contains(u.Id))
            .ThenByDescending(u => !string.IsNullOrWhiteSpace(me?.EducationLevel) && u.EducationLevel == me.EducationLevel)
            .ThenByDescending(u => u.StreakDays)
            .Take(take)
            .ToList();

        var xpMap = await ComputeAllTimeXpMapAsync(db, filtered.Select(u => u.Id).ToList());

        return filtered.Select(u =>
        {
            var (emoji, bg) = ResolveAvatar(u.AvatarUrl);
            var (effStreak, _) = ProgressService.ComputeEffectiveStreak(u.StreakDays, u.LastActivity, u.TimeZone);
            xpMap.TryGetValue(u.Id, out var xp);
            var (lvl, _, _, _) = ProgressService.ComputeLevel(xp);
            bool backFollow = followsMe.Contains(u.Id);
            var sub = backFollow
                ? "Follows you · Follow back to connect"
                : (effStreak > 0 ? $"{effStreak}-day streak · Lv.{lvl}" : $"Lv.{lvl} learner");
            return new SocialUserCard(
                UserId: u.Id,
                Handle: BuildHandle(u.Id, u.Nickname),
                DisplayName: DisplayNameOf(u.Nickname, u.FullName),
                AvatarEmoji: emoji,
                AvatarBg: bg,
                FrameKey: SafeFrameKey(u.EquippedFrameKey),
                Country: u.Country,
                Level: lvl,
                RankTitle: ProgressService.GetRankTitle(lvl, false),
                StreakDays: effStreak,
                IsProfilePrivate: u.IsProfilePrivate,
                IsLibraryPublic: u.IsLibraryPublic,
                IsFollowing: false,
                FollowsYou: backFollow,
                IsFriend: false,
                IsBlockedByMe: false,
                HasBlockedMe: false,
                Subtitle: sub);
        }).ToList();
    }

    public async Task<List<SocialUserCard>> SearchUsersAsync(string viewerId, string query, int take = 20)
    {
        if (string.IsNullOrWhiteSpace(viewerId)) return new();

        var term = (query ?? "").Trim();
        if (term.Length < 1)
            return await GetPeopleYouMayKnowAsync(viewerId, Math.Min(take, 10));

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var blocked = await GetBlockedUserIdsBothWaysAsync(db, viewerId);

        var viewerFollowingList = await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowerId == viewerId)
            .Select(f => f.FollowingId)
            .ToListAsync();

        var viewerFollowersList = await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowingId == viewerId)
            .Select(f => f.FollowerId)
            .ToListAsync();

        var chatPeerList = await db.UserChatMessages.AsNoTracking()
            .Where(m => m.SenderId == viewerId || m.RecipientId == viewerId)
            .Select(m => m.SenderId == viewerId ? m.RecipientId : m.SenderId)
            .Distinct()
            .ToListAsync();

        var viewerFollowing = viewerFollowingList.ToHashSet(StringComparer.Ordinal);
        var viewerFollowers = viewerFollowersList.ToHashSet(StringComparer.Ordinal);

        var matches = await db.Users.AsNoTracking()
            .Where(u => u.Id != viewerId
                     && !u.IsGuestAccount
                     && (!u.IsProfilePrivate
                         || viewerFollowingList.Contains(u.Id)
                         || viewerFollowersList.Contains(u.Id)
                         || chatPeerList.Contains(u.Id))
                     && ((u.Nickname != null && u.Nickname.Contains(term))
                      || (u.FullName != null && u.FullName.Contains(term))))
            .OrderByDescending(u => u.StreakDays)
            .ThenBy(u => u.Nickname)
            .Take(take + 10)
            .Select(u => new
            {
                u.Id,
                u.Nickname,
                u.FullName,
                u.AvatarUrl,
                u.EquippedFrameKey,
                u.Country,
                u.StreakDays,
                u.LastActivity,
                u.TimeZone,
                u.IsProfilePrivate,
                u.IsLibraryPublic
            })
            .ToListAsync();

        var clean = matches.Where(u => !blocked.Contains(u.Id)).Take(take).ToList();
        var xpMap = await ComputeAllTimeXpMapAsync(db, clean.Select(u => u.Id).ToList());

        return clean.Select(u =>
        {
            var (emoji, bg) = ResolveAvatar(u.AvatarUrl);
            var (effStreak, _) = ProgressService.ComputeEffectiveStreak(u.StreakDays, u.LastActivity, u.TimeZone);
            xpMap.TryGetValue(u.Id, out var xp);
            var (lvl, _, _, _) = ProgressService.ComputeLevel(xp);
            bool isFollowing = viewerFollowing.Contains(u.Id);
            bool followsYou = viewerFollowers.Contains(u.Id);
            return new SocialUserCard(
                UserId: u.Id,
                Handle: BuildHandle(u.Id, u.Nickname),
                DisplayName: DisplayNameOf(u.Nickname, u.FullName),
                AvatarEmoji: emoji,
                AvatarBg: bg,
                FrameKey: SafeFrameKey(u.EquippedFrameKey),
                Country: u.Country,
                Level: lvl,
                RankTitle: ProgressService.GetRankTitle(lvl, false),
                StreakDays: effStreak,
                IsProfilePrivate: u.IsProfilePrivate,
                IsLibraryPublic: u.IsLibraryPublic,
                IsFollowing: isFollowing,
                FollowsYou: followsYou,
                IsFriend: isFollowing && followsYou,
                IsBlockedByMe: false,
                HasBlockedMe: false,
                Subtitle: effStreak > 0 ? $"{effStreak}-day streak · Lv.{lvl}" : $"Lv.{lvl} learner");
        }).ToList();
    }

    // ------------------------------------------------------------------
    // PUBLIC PROFILE (/u/{Identifier}) & PUBLIC LIBRARY
    // ------------------------------------------------------------------

    public async Task<PublicProfileView?> GetPublicProfileAsync(string? viewerId, string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return null;
        var decoded = Uri.UnescapeDataString(identifier).Trim();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var target = await db.Users.AsNoTracking()
            .Where(u => !u.IsGuestAccount && (u.Nickname == decoded || u.Id == decoded))
            .Select(u => new
            {
                u.Id,
                u.Nickname,
                u.FullName,
                u.AvatarUrl,
                u.EquippedFrameKey,
                u.Country,
                u.EducationLevel,
                u.GradeOrYear,
                u.IsProfilePrivate,
                u.IsLibraryPublic,
                u.StreakDays,
                u.LastActivity,
                u.TimeZone,
                u.TaraCoins
            })
            .FirstOrDefaultAsync();

        if (target is null) return null;

        bool isOwn = !string.IsNullOrWhiteSpace(viewerId) && viewerId == target.Id;
        bool isBlockedByMe = false;
        bool hasBlockedMe = false;
        bool isFollowing = false;
        bool followsYou = false;
        bool hasChatHistory = false;

        if (!isOwn && !string.IsNullOrWhiteSpace(viewerId))
        {
            isBlockedByMe = await db.UserBlocks.AsNoTracking()
                .AnyAsync(b => b.BlockerId == viewerId && b.BlockedUserId == target.Id);
            hasBlockedMe = await db.UserBlocks.AsNoTracking()
                .AnyAsync(b => b.BlockerId == target.Id && b.BlockedUserId == viewerId);
            isFollowing = await db.UserFollows.AsNoTracking()
                .AnyAsync(f => f.FollowerId == viewerId && f.FollowingId == target.Id);
            followsYou = await db.UserFollows.AsNoTracking()
                .AnyAsync(f => f.FollowerId == target.Id && f.FollowingId == viewerId);
            hasChatHistory = await db.UserChatMessages.AsNoTracking()
                .AnyAsync(m => (m.SenderId == viewerId && m.RecipientId == target.Id)
                            || (m.SenderId == target.Id && m.RecipientId == viewerId));
        }

        bool isFriend = isFollowing && followsYou;
        bool blockedAny = isBlockedByMe || hasBlockedMe;
        bool canViewProfile = !blockedAny && (isOwn || !target.IsProfilePrivate || isFriend || followsYou || isFollowing || hasChatHistory);
        bool canViewLibrary = canViewProfile && (isOwn || target.IsLibraryPublic);

        var counts = await GetFollowCountsAsync(target.Id);
        var (emoji, bg) = ResolveAvatar(target.AvatarUrl);
        var (effStreak, _) = ProgressService.ComputeEffectiveStreak(target.StreakDays, target.LastActivity, target.TimeZone);

        var xpMap = await ComputeAllTimeXpMapAsync(db, new List<string> { target.Id });
        xpMap.TryGetValue(target.Id, out var totalXp);
        var (lvl, _, _, _) = ProgressService.ComputeLevel(totalXp);

        int quizzesDone = await db.Attempts.AsNoTracking()
            .CountAsync(a => a.UserId == target.Id && a.IsCompleted);
        int duelsPlayed = await db.DuelPlayers.AsNoTracking()
            .CountAsync(dp => dp.UserId == target.Id && dp.DuelRoom.Status == "finished");
        int duelWins = await db.DuelPlayers.AsNoTracking()
            .CountAsync(dp => dp.UserId == target.Id && dp.DuelRoom.Status == "finished" && dp.Team == "WIN");

        var publicSubjects = canViewLibrary
            ? await LoadUserPublicSubjectsAsync(db, target.Id, target.Nickname, target.FullName, emoji, bg, SafeFrameKey(target.EquippedFrameKey))
            : new List<DiscoverySubjectRow>();

        return new PublicProfileView(
            UserId: target.Id,
            Handle: BuildHandle(target.Id, target.Nickname),
            DisplayName: DisplayNameOf(target.Nickname, target.FullName),
            AvatarEmoji: emoji,
            AvatarBg: bg,
            FrameKey: SafeFrameKey(target.EquippedFrameKey),
            Country: target.Country,
            EducationLevel: target.EducationLevel,
            GradeOrYear: target.GradeOrYear,
            IsOwnProfile: isOwn,
            IsProfilePrivate: target.IsProfilePrivate,
            IsLibraryPublic: target.IsLibraryPublic,
            CanViewProfile: canViewProfile,
            CanViewLibrary: canViewLibrary,
            IsFollowing: isFollowing,
            FollowsYou: followsYou,
            IsFriend: isFriend,
            IsBlockedByMe: isBlockedByMe,
            HasBlockedMe: hasBlockedMe,
            Counts: counts,
            Level: lvl,
            RankTitle: ProgressService.GetRankTitle(lvl, false),
            TotalXp: totalXp,
            StreakDays: effStreak,
            QuizzesCompleted: quizzesDone,
            DuelsPlayed: duelsPlayed,
            DuelWins: duelWins,
            TaraCoins: target.TaraCoins,
            PublicSubjects: publicSubjects);
    }

    private static async Task<List<DiscoverySubjectRow>> LoadUserPublicSubjectsAsync(
        ApplicationDbContext db,
        string ownerId,
        string? nickname,
        string? fullName,
        string emoji,
        string bg,
        string frameKey,
        bool includeClones = false)
    {
        var quizzes = await db.QuestionSets.AsNoTracking()
            .Where(q => q.CreatedByUserId == ownerId && q.Topic != null)
            .OrderByDescending(q => q.Id)
            .Select(q => new
            {
                q.Id,
                q.Title,
                q.Description,
                SubjectId = q.Topic!.SubjectId,
                SubjectName = q.Topic.Subject.Name,
                SubjectColor = q.Topic.Subject.Color,
                TopicName = q.Topic.Name,
                QuestionCount = q.Questions.Count
            })
            .ToListAsync();

        if (quizzes.Count == 0) return new();

        var handle = BuildHandle(ownerId, nickname);
        var displayName = DisplayNameOf(nickname, fullName);

        return quizzes
            .Where(q => q.QuestionCount > 0 && (includeClones || !IsClonedDescription(q.Description)))
            .GroupBy(q => new { q.SubjectId, q.SubjectName, q.SubjectColor })
            .Select(g => new DiscoverySubjectRow(
                SubjectId: g.Key.SubjectId,
                SubjectName: g.Key.SubjectName,
                SubjectColor: string.IsNullOrWhiteSpace(g.Key.SubjectColor) ? "#0f766e" : g.Key.SubjectColor!,
                QuizCount: g.Count(),
                QuestionCount: g.Sum(x => x.QuestionCount),
                StudiedCount: 0,
                OwnerUserId: ownerId,
                OwnerHandle: handle,
                OwnerDisplayName: displayName,
                OwnerAvatarEmoji: emoji,
                OwnerAvatarBg: bg,
                OwnerFrameKey: frameKey,
                LastStudiedUtc: DateTime.UtcNow,
                Quizzes: g.Select(x => new PublicQuizCard(
                    QuizId: x.Id,
                    Title: x.Title,
                    Description: x.Description,
                    SubjectId: x.SubjectId,
                    SubjectName: x.SubjectName,
                    SubjectColor: string.IsNullOrWhiteSpace(x.SubjectColor) ? "#0f766e" : x.SubjectColor!,
                    TopicName: x.TopicName,
                    QuestionCount: x.QuestionCount,
                    CreatedByUserId: ownerId,
                    OwnerHandle: handle,
                    OwnerDisplayName: displayName,
                    OwnerAvatarEmoji: emoji,
                    OwnerAvatarBg: bg,
                    OwnerFrameKey: frameKey)).ToList()))
            .OrderByDescending(s => s.QuizCount)
            .ToList();
    }

    // ------------------------------------------------------------------
    // HOME DISCOVERY FEEDS (FRIENDS RECENT & POPULAR PUBLIC)
    // ------------------------------------------------------------------

    public async Task<List<DiscoverySubjectRow>> GetFriendRecentSubjectsAsync(string viewerId, int take = 6)
    {
        if (string.IsNullOrWhiteSpace(viewerId)) return new();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var blocked = await GetBlockedUserIdsBothWaysAsync(db, viewerId);

        var followingIds = await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowerId == viewerId)
            .Select(f => f.FollowingId)
            .ToListAsync();

        var followerIds = await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowingId == viewerId)
            .Select(f => f.FollowerId)
            .ToListAsync();

        var friendIds = followingIds
            .Intersect(followerIds, StringComparer.Ordinal)
            .Where(id => !blocked.Contains(id))
            .ToList();

        if (friendIds.Count == 0) return new();

        var publicFriends = await db.Users.AsNoTracking()
            .Where(u => friendIds.Contains(u.Id) && !u.IsGuestAccount && u.IsLibraryPublic)
            .Select(u => new
            {
                u.Id,
                u.Nickname,
                u.FullName,
                u.AvatarUrl,
                u.EquippedFrameKey
            })
            .ToListAsync();

        if (publicFriends.Count == 0) return new();

        var pubFriendMap = publicFriends.ToDictionary(u => u.Id, StringComparer.Ordinal);
        var pubFriendIds = publicFriends.Select(u => u.Id).ToList();

        // Recent quiz attempts by friends on their own non-cloned public library subjects
        var recentAttempts = (await db.Attempts.AsNoTracking()
            .Where(a => pubFriendIds.Contains(a.UserId)
                     && a.IsCompleted
                     && a.QuestionSet != null
                     && a.QuestionSet.CreatedByUserId == a.UserId
                     && a.QuestionSet.Topic != null)
            .OrderByDescending(a => a.CompletedAt ?? DateTime.UtcNow)
            .Take(120)
            .Select(a => new
            {
                OwnerId = a.UserId,
                SetDescription = a.QuestionSet!.Description,
                SubjectId = a.QuestionSet!.Topic!.SubjectId,
                SubjectName = a.QuestionSet.Topic.Subject.Name,
                SubjectColor = a.QuestionSet.Topic.Subject.Color,
                LastUtc = a.CompletedAt ?? DateTime.UtcNow
            })
            .ToListAsync())
            .Where(a => !IsClonedDescription(a.SetDescription))
            .ToList();

        // Original (non-cloned) quizzes in those friends' public libraries
        var friendQuizzes = (await db.QuestionSets.AsNoTracking()
            .Where(q => q.CreatedByUserId != null
                     && pubFriendIds.Contains(q.CreatedByUserId)
                     && q.Topic != null
                     && q.Questions.Any())
            .OrderByDescending(q => q.Id)
            .Select(q => new
            {
                OwnerId = q.CreatedByUserId!,
                q.Id,
                q.Title,
                q.Description,
                SubjectId = q.Topic!.SubjectId,
                SubjectName = q.Topic.Subject.Name,
                SubjectColor = q.Topic.Subject.Color,
                TopicName = q.Topic.Name,
                QuestionCount = q.Questions.Count
            })
            .ToListAsync())
            .Where(q => !IsClonedDescription(q.Description))
            .ToList();

        if (friendQuizzes.Count == 0) return new();

        var friendRevCounts = await db.StudyReviewers.AsNoTracking()
            .Where(r => pubFriendIds.Contains(r.UserId) && r.SubjectName != "")
            .GroupBy(r => new { r.UserId, Subj = r.SubjectName.ToLower() })
            .Select(g => new { g.Key.UserId, g.Key.Subj, Cnt = g.Count() })
            .ToListAsync();
        var friendRevMap = friendRevCounts.ToDictionary(x => (x.UserId, x.Subj), x => x.Cnt);

        var attemptStatsByKey = recentAttempts
            .GroupBy(a => (a.OwnerId, a.SubjectId))
            .ToDictionary(g => g.Key, g => (Count: g.Count(), LastUtc: g.Max(x => x.LastUtc)));

        return friendQuizzes
            .GroupBy(q => (q.OwnerId, q.SubjectId, q.SubjectName, q.SubjectColor))
            .Select(g =>
            {
                var owner = pubFriendMap[g.Key.OwnerId];
                var (emoji, bg) = ResolveAvatar(owner.AvatarUrl);
                var handle = BuildHandle(owner.Id, owner.Nickname);
                var disp = DisplayNameOf(owner.Nickname, owner.FullName);
                var frame = SafeFrameKey(owner.EquippedFrameKey);

                attemptStatsByKey.TryGetValue((g.Key.OwnerId, g.Key.SubjectId), out var stat);
                var fTopicCnt = g.Select(x => (x.TopicName ?? "").Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                friendRevMap.TryGetValue((g.Key.OwnerId, g.Key.SubjectName.Trim().ToLower()), out var fRevCnt);

                return new DiscoverySubjectRow(
                    SubjectId: g.Key.SubjectId,
                    SubjectName: g.Key.SubjectName,
                    SubjectColor: string.IsNullOrWhiteSpace(g.Key.SubjectColor) ? "#0f766e" : g.Key.SubjectColor!,
                    QuizCount: g.Count(),
                    QuestionCount: g.Sum(x => x.QuestionCount),
                    StudiedCount: stat.Count,
                    OwnerUserId: owner.Id,
                    OwnerHandle: handle,
                    OwnerDisplayName: disp,
                    OwnerAvatarEmoji: emoji,
                    OwnerAvatarBg: bg,
                    OwnerFrameKey: frame,
                    LastStudiedUtc: stat.LastUtc == default ? DateTime.UtcNow.AddDays(-3) : stat.LastUtc,
                    Quizzes: g.Select(x => new PublicQuizCard(
                        x.Id, x.Title, x.Description, x.SubjectId, x.SubjectName,
                        string.IsNullOrWhiteSpace(x.SubjectColor) ? "#0f766e" : x.SubjectColor!,
                        x.TopicName, x.QuestionCount, owner.Id, handle, disp, emoji, bg, frame)).ToList(),
                    TopicCount: fTopicCnt,
                    ReviewerCount: fRevCnt);
            })
            .OrderByDescending(r => r.LastStudiedUtc)
            .ThenByDescending(r => r.StudiedCount)
            .ThenByDescending(r => r.QuizCount)
            .Take(take)
            .ToList();
    }

    public async Task<List<DiscoverySubjectRow>> GetPopularPublicSubjectsAsync(string? viewerId, int take = 6)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var blocked = await GetBlockedUserIdsBothWaysAsync(db, viewerId);

        var publicUsers = await db.Users.AsNoTracking()
            .Where(u => !u.IsGuestAccount && u.IsLibraryPublic && (viewerId == null || u.Id != viewerId))
            .Select(u => new
            {
                u.Id,
                u.Nickname,
                u.FullName,
                u.AvatarUrl,
                u.EquippedFrameKey
            })
            .ToListAsync();

        publicUsers = publicUsers.Where(u => !blocked.Contains(u.Id)).ToList();
        if (publicUsers.Count == 0) return new();

        var ownerMap = publicUsers.ToDictionary(u => u.Id, StringComparer.Ordinal);
        var ownerIds = publicUsers.Select(u => u.Id).ToList();

        var quizzes = (await db.QuestionSets.AsNoTracking()
            .Where(q => q.CreatedByUserId != null
                     && ownerIds.Contains(q.CreatedByUserId)
                     && q.Topic != null
                     && q.Questions.Any())
            .OrderByDescending(q => q.Id)
            .Select(q => new
            {
                OwnerId = q.CreatedByUserId!,
                q.Id,
                q.Title,
                q.Description,
                SubjectId = q.Topic!.SubjectId,
                SubjectName = q.Topic.Subject.Name,
                SubjectColor = q.Topic.Subject.Color,
                TopicName = q.Topic.Name,
                QuestionCount = q.Questions.Count,
                AttemptCount = db.Attempts.Count(a => a.QuestionSetId == q.Id && a.IsCompleted),
                LastAttemptUtc = db.Attempts
                    .Where(a => a.QuestionSetId == q.Id && a.IsCompleted)
                    .Max(a => (DateTime?)a.CompletedAt)
            })
            .ToListAsync())
            .Where(q => !IsClonedDescription(q.Description))
            .ToList();

        if (quizzes.Count == 0) return new();

        var popRevCounts = await db.StudyReviewers.AsNoTracking()
            .Where(r => ownerIds.Contains(r.UserId) && r.SubjectName != "")
            .GroupBy(r => new { r.UserId, Subj = r.SubjectName.ToLower() })
            .Select(g => new { g.Key.UserId, g.Key.Subj, Cnt = g.Count() })
            .ToListAsync();
        var popRevMap = popRevCounts.ToDictionary(x => (x.UserId, x.Subj), x => x.Cnt);

        return quizzes
            .GroupBy(q => (q.OwnerId, q.SubjectId, q.SubjectName, q.SubjectColor))
            .Select(g =>
            {
                var owner = ownerMap[g.Key.OwnerId];
                var (emoji, bg) = ResolveAvatar(owner.AvatarUrl);
                var handle = BuildHandle(owner.Id, owner.Nickname);
                var disp = DisplayNameOf(owner.Nickname, owner.FullName);
                var frame = SafeFrameKey(owner.EquippedFrameKey);

                var studiedCount = g.Sum(x => x.AttemptCount);
                var lastStudied = g.Max(x => x.LastAttemptUtc) ?? DateTime.UtcNow.AddDays(-7);
                var pTopicCnt = g.Select(x => (x.TopicName ?? "").Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                popRevMap.TryGetValue((g.Key.OwnerId, g.Key.SubjectName.Trim().ToLower()), out var pRevCnt);

                return new DiscoverySubjectRow(
                    SubjectId: g.Key.SubjectId,
                    SubjectName: g.Key.SubjectName,
                    SubjectColor: string.IsNullOrWhiteSpace(g.Key.SubjectColor) ? "#0f766e" : g.Key.SubjectColor!,
                    QuizCount: g.Count(),
                    QuestionCount: g.Sum(x => x.QuestionCount),
                    StudiedCount: studiedCount,
                    OwnerUserId: owner.Id,
                    OwnerHandle: handle,
                    OwnerDisplayName: disp,
                    OwnerAvatarEmoji: emoji,
                    OwnerAvatarBg: bg,
                    OwnerFrameKey: frame,
                    LastStudiedUtc: lastStudied,
                    Quizzes: g.Select(x => new PublicQuizCard(
                        x.Id, x.Title, x.Description, x.SubjectId, x.SubjectName,
                        string.IsNullOrWhiteSpace(x.SubjectColor) ? "#0f766e" : x.SubjectColor!,
                        x.TopicName, x.QuestionCount, owner.Id, handle, disp, emoji, bg, frame)).ToList(),
                    TopicCount: pTopicCnt,
                    ReviewerCount: pRevCnt);
            })
            .OrderByDescending(r => r.LastStudiedUtc)
            .ThenByDescending(r => r.StudiedCount)
            .ThenByDescending(r => r.QuizCount)
            .Take(take)
            .ToList();
    }

    // ------------------------------------------------------------------
    // DUAL LEADERBOARDS (FRIENDS + GLOBAL · WEEKLY + ALL-TIME)
    // ------------------------------------------------------------------

    public async Task<LeaderboardSnapshot> GetLeaderboardAsync(
        string viewerId,
        string scopeMode, // "friends" | "global"
        string period,    // "weekly" | "alltime"
        int take = 10)
    {
        if (string.IsNullOrWhiteSpace(viewerId))
            return new LeaderboardSnapshot(new(), null, 0, 0, 0);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var blocked = await GetBlockedUserIdsBothWaysAsync(db, viewerId);

        var viewerFollowing = (await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowerId == viewerId)
            .Select(f => f.FollowingId)
            .ToListAsync()).ToHashSet(StringComparer.Ordinal);

        var viewerFollowers = (await db.UserFollows.AsNoTracking()
            .Where(f => f.FollowingId == viewerId)
            .Select(f => f.FollowerId)
            .ToListAsync()).ToHashSet(StringComparer.Ordinal);

        var friendIds = viewerFollowing
            .Intersect(viewerFollowers, StringComparer.Ordinal)
            .Where(id => !blocked.Contains(id))
            .ToHashSet(StringComparer.Ordinal);

        IQueryable<ApplicationUser> userQuery = db.Users.AsNoTracking().Where(u => !u.IsGuestAccount);

        bool isFriendsScope = string.Equals(scopeMode, "friends", StringComparison.OrdinalIgnoreCase);
        if (isFriendsScope)
        {
            var pool = friendIds.Append(viewerId).Distinct().ToList();
            userQuery = userQuery.Where(u => pool.Contains(u.Id));
        }

        var users = await userQuery
            .Select(u => new
            {
                u.Id,
                u.Nickname,
                u.FullName,
                u.AvatarUrl,
                u.EquippedFrameKey,
                u.StreakDays,
                u.LastActivity,
                u.TimeZone,
                u.TaraCoins,
                u.IsProfilePrivate
            })
            .ToListAsync();

        users = users.Where(u => u.Id == viewerId || !blocked.Contains(u.Id)).ToList();
        var userIds = users.Select(u => u.Id).ToList();

        bool isWeekly = string.Equals(period, "weekly", StringComparison.OrdinalIgnoreCase);
        var weekCutoffUtc = DateTime.UtcNow.AddDays(-7);

        var allTimeXp = await ComputeAllTimeXpMapAsync(db, userIds);
        var scoreMap = isWeekly
            ? await ComputeWeeklyXpMapAsync(db, userIds, weekCutoffUtc)
            : allTimeXp;

        var ranked = users
            .Select(u =>
            {
                scoreMap.TryGetValue(u.Id, out var periodXp);
                allTimeXp.TryGetValue(u.Id, out var totalXp);
                var (lvl, _, _, _) = ProgressService.ComputeLevel(totalXp);
                var (effStreak, _) = ProgressService.ComputeEffectiveStreak(u.StreakDays, u.LastActivity, u.TimeZone);
                var (emoji, bg) = ResolveAvatar(u.AvatarUrl);
                bool isFollowing = viewerFollowing.Contains(u.Id);
                bool isFriend = friendIds.Contains(u.Id);
                bool isSelf = u.Id == viewerId;

                return new
                {
                    u.Id,
                    Handle = BuildHandle(u.Id, u.Nickname),
                    DisplayName = DisplayNameOf(u.Nickname, u.FullName),
                    Emoji = emoji,
                    Bg = bg,
                    FrameKey = SafeFrameKey(u.EquippedFrameKey),
                    Level = lvl,
                    RankTitle = ProgressService.GetRankTitle(lvl, false),
                    StreakDays = effStreak,
                    ScoreXp = periodXp,
                    u.TaraCoins,
                    IsCurrentUser = isSelf,
                    IsFriend = isFriend,
                    IsFollowing = isFollowing,
                    CanOpenProfile = isSelf || !u.IsProfilePrivate || isFriend
                };
            })
            .OrderByDescending(x => x.ScoreXp)
            .ThenByDescending(x => x.StreakDays)
            .ThenByDescending(x => x.Level)
            .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select((x, idx) => new LeaderboardEntry(
                Rank: idx + 1,
                UserId: x.Id,
                Handle: x.Handle,
                DisplayName: x.DisplayName,
                AvatarEmoji: x.Emoji,
                AvatarBg: x.Bg,
                FrameKey: x.FrameKey,
                Level: x.Level,
                RankTitle: x.RankTitle,
                StreakDays: x.StreakDays,
                ScoreXp: x.ScoreXp,
                TaraCoins: x.TaraCoins,
                IsCurrentUser: x.IsCurrentUser,
                IsFriend: x.IsFriend,
                IsFollowing: x.IsFollowing,
                CanOpenProfile: x.CanOpenProfile))
            .ToList();

        int clampedTake = Math.Clamp(take, 10, 200);
        var topEntries = ranked.Take(clampedTake).ToList();
        var currentUserEntry = ranked.FirstOrDefault(e => e.IsCurrentUser);
        int remaining = Math.Max(0, ranked.Count - topEntries.Count);

        return new LeaderboardSnapshot(
            TopEntries: topEntries,
            CurrentUserEntry: currentUserEntry,
            TotalRankedUsers: ranked.Count,
            RemainingCount: remaining,
            LoadedCount: topEntries.Count);
    }

    private static async Task<Dictionary<string, int>> ComputeAllTimeXpMapAsync(ApplicationDbContext db, List<string> userIds)
    {
        var map = userIds.Distinct().ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        if (map.Count == 0) return map;

        var attempts = await db.Attempts.AsNoTracking()
            .Where(a => userIds.Contains(a.UserId) && a.IsCompleted)
            .Select(a => new
            {
                a.UserId,
                a.Score,
                Correct = a.Answers.Count(x => x.IsCorrect)
            })
            .ToListAsync();

        foreach (var a in attempts)
        {
            int xp = 25 + (a.Correct * 3) + (a.Score >= 100m ? 30 : a.Score >= 80m ? 15 : 0);
            map[a.UserId] = map.GetValueOrDefault(a.UserId) + xp;
        }

        var reviews = await db.ReviewSchedules.AsNoTracking()
            .Where(rs => userIds.Contains(rs.UserId))
            .Select(rs => new { rs.UserId, rs.IsMastered, rs.BoxNumber })
            .ToListAsync();

        foreach (var r in reviews)
        {
            int xp = (r.IsMastered || r.BoxNumber >= 5) ? 15 : 5;
            map[r.UserId] = map.GetValueOrDefault(r.UserId) + xp;
        }

        var duels = await db.DuelPlayers.AsNoTracking()
            .Where(dp => userIds.Contains(dp.UserId) && dp.DuelRoom.Status == "finished")
            .Select(dp => new { dp.UserId, dp.Team, dp.Score })
            .ToListAsync();

        foreach (var d in duels)
        {
            int xp = 20 + (d.Team == "WIN" ? 40 : d.Team == "TIE" ? 20 : 0) + Math.Max(0, d.Score / 50);
            map[d.UserId] = map.GetValueOrDefault(d.UserId) + xp;
        }

        var createdCounts = await db.QuestionSets.AsNoTracking()
            .Where(q => q.CreatedByUserId != null && userIds.Contains(q.CreatedByUserId))
            .GroupBy(q => q.CreatedByUserId!)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToListAsync();

        foreach (var c in createdCounts)
            map[c.UserId] = map.GetValueOrDefault(c.UserId) + (c.Count * 25);

        var badgeCounts = await db.UserBadges.AsNoTracking()
            .Where(ub => userIds.Contains(ub.UserId))
            .GroupBy(ub => ub.UserId)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToListAsync();

        foreach (var b in badgeCounts)
            map[b.UserId] = map.GetValueOrDefault(b.UserId) + (b.Count * 30);

        return map;
    }

    private static async Task<Dictionary<string, int>> ComputeWeeklyXpMapAsync(
        ApplicationDbContext db,
        List<string> userIds,
        DateTime weekCutoffUtc)
    {
        var map = userIds.Distinct().ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        if (map.Count == 0) return map;

        var attempts = await db.Attempts.AsNoTracking()
            .Where(a => userIds.Contains(a.UserId) && a.IsCompleted && a.CompletedAt != null && a.CompletedAt >= weekCutoffUtc)
            .Select(a => new
            {
                a.UserId,
                a.Score,
                Correct = a.Answers.Count(x => x.IsCorrect)
            })
            .ToListAsync();

        foreach (var a in attempts)
        {
            int xp = 25 + (a.Correct * 3) + (a.Score >= 100m ? 30 : a.Score >= 80m ? 15 : 0);
            map[a.UserId] = map.GetValueOrDefault(a.UserId) + xp;
        }

        var reviews = await db.ReviewSchedules.AsNoTracking()
            .Where(rs => userIds.Contains(rs.UserId) && rs.LastReviewedAt != null && rs.LastReviewedAt >= weekCutoffUtc)
            .Select(rs => new { rs.UserId, rs.IsMastered, rs.BoxNumber })
            .ToListAsync();

        foreach (var r in reviews)
        {
            int xp = (r.IsMastered || r.BoxNumber >= 5) ? 15 : 5;
            map[r.UserId] = map.GetValueOrDefault(r.UserId) + xp;
        }

        var duels = await db.DuelPlayers.AsNoTracking()
            .Where(dp => userIds.Contains(dp.UserId)
                      && dp.DuelRoom.Status == "finished"
                      && dp.DuelRoom.CreatedAtUtc >= weekCutoffUtc)
            .Select(dp => new { dp.UserId, dp.Team, dp.Score })
            .ToListAsync();

        foreach (var d in duels)
        {
            int xp = 20 + (d.Team == "WIN" ? 40 : d.Team == "TIE" ? 20 : 0) + Math.Max(0, d.Score / 50);
            map[d.UserId] = map.GetValueOrDefault(d.UserId) + xp;
        }

        return map;
    }

    // ------------------------------------------------------------------
    // TARACOINS REWARD ENGINE & DAILY DUEL LIMIT
    // ------------------------------------------------------------------

    public async Task<int> GetCoinBalanceAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return 0;

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        return await db.Users.AsNoTracking()
            .Where(u => u.Id == userId && !u.IsGuestAccount)
            .Select(u => u.TaraCoins)
            .FirstOrDefaultAsync();
    }

    public async Task<List<CoinHistoryItem>> GetCoinHistoryAsync(string userId, int take = 20)
    {
        if (string.IsNullOrWhiteSpace(userId)) return new();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        return await db.CoinTransactions.AsNoTracking()
            .Where(c => c.UserId == userId)
            .OrderByDescending(c => c.CreatedAtUtc)
            .ThenByDescending(c => c.Id)
            .Take(take)
            .Select(c => new CoinHistoryItem(
                c.Id,
                c.Amount,
                c.BalanceAfter,
                c.SourceType,
                c.Description ?? c.SourceType,
                c.CreatedAtUtc))
            .ToListAsync();
    }

    public async Task<(int CreatedToday, int DailyLimit)> GetDailyDuelRoomUsageAsync(string userId)
    {
        int limit = Math.Max(1, _duelOptions.Value.DailyDuelRoomLimit);
        if (string.IsNullOrWhiteSpace(userId)) return (0, limit);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var tz = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.TimeZone)
            .FirstOrDefaultAsync();

        var dayStartUtc = GetUserLocalDayStartUtc(tz);

        int count = await db.DuelRooms.AsNoTracking()
            .CountAsync(r => r.HostUserId == userId && r.CreatedAtUtc >= dayStartUtc);

        return (count, limit);
    }

    public async Task<DuelCoinSummary> AwardDuelCoinsAsync(
        string userId,
        int roomId,
        string roomCode,
        bool isWin,
        bool isTie,
        int answeredQuestionsCount,
        int totalQuestionsCount)
    {
        var cfg = _duelOptions.Value;
        int minQ = Math.Max(1, cfg.MinQuestionsForRewards);

        if (string.IsNullOrWhiteSpace(userId))
            return new DuelCoinSummary(0, 0, false, "Sign in required to earn TaraCoins.", new());

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null || user.IsGuestAccount)
            return new DuelCoinSummary(0, 0, false, "Registered account required for TaraCoins.", new());

        if (totalQuestionsCount < minQ || answeredQuestionsCount < minQ)
        {
            return new DuelCoinSummary(
                TotalAwarded: 0,
                NewBalance: user.TaraCoins,
                EligibleForCoins: false,
                IneligibleReason: $"Play at least {minQ} questions to unlock TaraCoins rewards.",
                Lines: new());
        }

        string refId = $"duel:{roomId}:{roomCode.Trim().ToUpperInvariant()}";

        // Idempotent check so a refresh/double-finish never credits twice
        var existingLines = await db.CoinTransactions.AsNoTracking()
            .Where(c => c.UserId == userId && c.ReferenceId == refId)
            .OrderBy(c => c.Id)
            .ToListAsync();

        if (existingLines.Count > 0)
        {
            return new DuelCoinSummary(
                TotalAwarded: existingLines.Sum(x => x.Amount),
                NewBalance: user.TaraCoins,
                EligibleForCoins: true,
                IneligibleReason: null,
                Lines: existingLines.Select(x => new CoinRewardLine(x.SourceType, x.Description ?? x.SourceType, x.Amount)).ToList());
        }

        var lines = new List<CoinRewardLine>();

        if (cfg.ParticipationCoins > 0)
            lines.Add(new CoinRewardLine("DuelParticipation", isTie ? "Tie Match Bonus" : "Match Participation", cfg.ParticipationCoins));

        if (isWin && cfg.WinnerBonusCoins > 0)
            lines.Add(new CoinRewardLine("DuelWin", "Duel Victory Bonus", cfg.WinnerBonusCoins));

        if (isWin && cfg.FirstWinOfDayBonusCoins > 0)
        {
            var dayStartUtc = GetUserLocalDayStartUtc(user.TimeZone);
            bool alreadyHadFirstWin = await db.CoinTransactions.AsNoTracking()
                .AnyAsync(c => c.UserId == userId && c.SourceType == "DuelFirstWin" && c.CreatedAtUtc >= dayStartUtc);

            if (!alreadyHadFirstWin)
                lines.Add(new CoinRewardLine("DuelFirstWin", "First Win of the Day", cfg.FirstWinOfDayBonusCoins));
        }

        if (cfg.StreakBonusCoins > 0)
        {
            var progress = scope.ServiceProvider.GetRequiredService<ProgressService>();
            var streakSnap = await progress.GetStreakSnapshotAsync(userId);
            if (streakSnap.DisplayStreakDays > 0)
                lines.Add(new CoinRewardLine("DuelStreakBonus", $"{streakSnap.DisplayStreakDays}-Day Streak Bonus", cfg.StreakBonusCoins));
        }

        int runningBalance = user.TaraCoins;
        int totalAwarded = 0;
        var nowUtc = DateTime.UtcNow;

        foreach (var line in lines)
        {
            runningBalance += line.Amount;
            totalAwarded += line.Amount;
            db.CoinTransactions.Add(new CoinTransaction
            {
                UserId = userId,
                Amount = line.Amount,
                BalanceAfter = runningBalance,
                SourceType = line.SourceType,
                ReferenceId = refId,
                Description = line.Label,
                CreatedAtUtc = nowUtc
            });
        }

        user.TaraCoins = runningBalance;
        await db.SaveChangesAsync();
        NotifyUsers(userId);

        return new DuelCoinSummary(
            TotalAwarded: totalAwarded,
            NewBalance: runningBalance,
            EligibleForCoins: true,
            IneligibleReason: null,
            Lines: lines);
    }


    // ------------------------------------------------------------------
    // CHAT SHARED SUBJECT MODAL & IN-APP NOTIFICATIONS
    // ------------------------------------------------------------------

    public async Task<DiscoverySubjectRow?> GetSharedSubjectForChatAsync(string viewerId, string ownerId, int subjectId)
    {
        if (string.IsNullOrWhiteSpace(viewerId) || string.IsNullOrWhiteSpace(ownerId) || subjectId <= 0)
            return null;

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        bool isBlocked = viewerId != ownerId && await db.UserBlocks.AsNoTracking()
            .AnyAsync(b => (b.BlockerId == viewerId && b.BlockedUserId == ownerId)
                        || (b.BlockerId == ownerId && b.BlockedUserId == viewerId));
        if (isBlocked) return null;

        bool wasShared = viewerId == ownerId || await db.UserChatMessages.AsNoTracking()
            .AnyAsync(m => m.SharedType == "subject"
                        && m.SharedSubjectId == subjectId
                        && m.SenderId == ownerId
                        && (m.SenderId == viewerId || m.RecipientId == viewerId));
        if (!wasShared) return null;

        var owner = await db.Users.AsNoTracking()
            .Where(u => u.Id == ownerId && !u.IsGuestAccount)
            .Select(u => new { u.Id, u.Nickname, u.FullName, u.AvatarUrl, u.EquippedFrameKey })
            .FirstOrDefaultAsync();
        if (owner is null) return null;

        var (emoji, bg) = ResolveAvatar(owner.AvatarUrl);
        var all = await LoadUserPublicSubjectsAsync(
            db, owner.Id, owner.Nickname, owner.FullName, emoji, bg, SafeFrameKey(owner.EquippedFrameKey), includeClones: true);
        return all.FirstOrDefault(s => s.SubjectId == subjectId);
    }

    public async Task<int> GetUnreadNotificationCountAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return 0;
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.UserNotifications.AsNoTracking()
            .CountAsync(n => n.UserId == userId && !n.IsRead);
    }

    public async Task<List<UserNotificationItem>> GetNotificationsAsync(string userId, int take = 15)
    {
        if (string.IsNullOrWhiteSpace(userId)) return new();
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var rows = await db.UserNotifications.AsNoTracking()
            .Include(n => n.ActorUser)
            .Where(n => n.UserId == userId)
            .OrderByDescending(n => n.CreatedAtUtc)
            .ThenByDescending(n => n.Id)
            .Take(Math.Clamp(take, 1, 40))
            .ToListAsync();

        return rows.Select(n =>
        {
            var actorName = n.ActorUser is null
                ? n.Title
                : DisplayNameOf(n.ActorUser.Nickname, n.ActorUser.FullName);
            var (emoji, bg) = ResolveAvatar(n.ActorUser?.AvatarUrl);
            var frame = SafeFrameKey(n.ActorUser?.EquippedFrameKey);
            return new UserNotificationItem(
                Id: n.Id,
                Kind: n.Kind,
                Title: n.Title,
                Body: n.Body,
                LinkUrl: n.LinkUrl,
                IsRead: n.IsRead,
                CreatedAtUtc: DateTime.SpecifyKind(n.CreatedAtUtc, DateTimeKind.Utc),
                ActorDisplayName: actorName,
                ActorEmoji: emoji,
                ActorBg: bg,
                ActorFrameKey: frame);
        }).ToList();
    }

    public async Task MarkNotificationReadAsync(string userId, int notificationId)
    {
        if (string.IsNullOrWhiteSpace(userId) || notificationId <= 0) return;
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var updated = await db.UserNotifications
            .Where(n => n.Id == notificationId && n.UserId == userId && !n.IsRead)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.IsRead, true));
        if (updated > 0)
            NotifyUsers(userId);
    }

    public async Task MarkAllNotificationsReadAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var updated = await db.UserNotifications
            .Where(n => n.UserId == userId && !n.IsRead)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.IsRead, true));
        if (updated > 0)
            NotifyUsers(userId);
    }

    // ------------------------------------------------------------------
    // COMMUNITY SUBJECT DETAILS & ONE-TAP CLONE (ZERO-MIGRATION META)
    // ------------------------------------------------------------------

    private const string CloneMetaPrefix = "[tq-clone:";

    public static bool IsClonedDescription(string? description)
        => !string.IsNullOrEmpty(description)
           && description.Contains(CloneMetaPrefix, StringComparison.Ordinal);

    public static string AppendCloneMeta(string? description, string ownerHandle, string ownerDisplayName)
    {
        var safeHandle = (ownerHandle ?? "").Replace("|", "").Replace("]", "").Replace("[", "").Trim();
        var safeName = (ownerDisplayName ?? "").Replace("|", "").Replace("]", "").Replace("[", "").Trim();
        if (safeName.Length == 0) safeName = safeHandle.Length > 0 ? safeHandle : "classmate";
        if (safeName.Length > 60) safeName = safeName.Substring(0, 60);
        if (safeHandle.Length > 60) safeHandle = safeHandle.Substring(0, 60);

        var (clean, existingHandle, existingName) = ParseCloneMeta(description);
        if (!string.IsNullOrWhiteSpace(existingName))
        {
            safeHandle = existingHandle ?? safeHandle;
            safeName = existingName!;
        }

        var tag = $"{CloneMetaPrefix}{safeHandle}|{safeName}]";
        if (string.IsNullOrWhiteSpace(clean))
            return tag;

        var maxClean = Math.Max(0, 495 - tag.Length);
        var trimmed = clean.Length > maxClean ? clean.Substring(0, maxClean).TrimEnd() : clean;
        return string.IsNullOrWhiteSpace(trimmed) ? tag : $"{trimmed}\n{tag}";
    }

    public static (string CleanDescription, string? OwnerHandle, string? OwnerDisplayName) ParseCloneMeta(string? description)
    {
        if (string.IsNullOrEmpty(description))
            return ("", null, null);

        var start = description.LastIndexOf(CloneMetaPrefix, StringComparison.Ordinal);
        if (start < 0)
            return (description.Trim(), null, null);

        var end = description.IndexOf(']', start + CloneMetaPrefix.Length);
        if (end < 0)
            return (description.Trim(), null, null);

        var payload = description.Substring(start + CloneMetaPrefix.Length, end - (start + CloneMetaPrefix.Length));
        var parts = payload.Split('|', 2);
        var handle = parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]) ? parts[0].Trim() : null;
        var name = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : handle;
        var clean = (description.Substring(0, start) + description.Substring(end + 1)).Trim();
        return (clean, handle, name);
    }

    public async Task<PublicSubjectDetail> GetPublicSubjectDetailsAsync(string? viewerId, string ownerId, int subjectId)
    {
        if (string.IsNullOrWhiteSpace(ownerId) || subjectId <= 0)
            return new PublicSubjectDetail(0, 0, new());

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var blocked = await GetBlockedUserIdsBothWaysAsync(db, viewerId);
        if (blocked.Contains(ownerId))
            return new PublicSubjectDetail(0, 0, new());

        var owner = await db.Users.AsNoTracking()
            .Where(u => u.Id == ownerId && !u.IsGuestAccount && (u.IsLibraryPublic || u.Id == viewerId))
            .Select(u => new { u.Id })
            .FirstOrDefaultAsync();
        if (owner is null)
            return new PublicSubjectDetail(0, 0, new());

        var subjectName = await db.Subjects.AsNoTracking()
            .Where(s => s.Id == subjectId)
            .Select(s => s.Name)
            .FirstOrDefaultAsync();
        if (string.IsNullOrWhiteSpace(subjectName))
            return new PublicSubjectDetail(0, 0, new());

        var originalTopicIds = (await db.QuestionSets.AsNoTracking()
            .Where(q => q.CreatedByUserId == ownerId
                     && q.Topic != null
                     && q.Topic.SubjectId == subjectId
                     && q.Questions.Any())
            .Select(q => new { q.TopicId, q.Description })
            .ToListAsync())
            .Where(q => !IsClonedDescription(q.Description))
            .Select(q => q.TopicId)
            .Distinct()
            .ToList();
        var topicCount = originalTopicIds.Count;
        if (topicCount == 0)
            return new PublicSubjectDetail(0, 0, new());

        var normSubj = subjectName.Trim().ToLower();
        var reviewers = await db.StudyReviewers.AsNoTracking()
            .Where(r => r.UserId == ownerId && r.SubjectName.ToLower() == normSubj)
            .OrderByDescending(r => r.UpdatedAt)
            .Select(r => new PublicReviewerCard(r.Id, r.Title, r.DetailLevel, r.UpdatedAt))
            .ToListAsync();

        return new PublicSubjectDetail(topicCount, reviewers.Count, reviewers);
    }

    public async Task<CloneSubjectResult> ClonePublicSubjectAsync(string userId, string ownerId, int subjectId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new CloneSubjectResult(false, null, 0, 0, "Please sign in to clone subjects.");
        if (string.Equals(userId, ownerId, StringComparison.Ordinal))
            return new CloneSubjectResult(false, null, 0, 0, "This subject is already yours.");

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var blocked = await GetBlockedUserIdsBothWaysAsync(db, userId);
        if (blocked.Contains(ownerId))
            return new CloneSubjectResult(false, null, 0, 0, "This subject is not available.");

        var owner = await db.Users.AsNoTracking()
            .Where(u => u.Id == ownerId && !u.IsGuestAccount && u.IsLibraryPublic)
            .Select(u => new { u.Id, u.Nickname, u.FullName })
            .FirstOrDefaultAsync();
        if (owner is null)
            return new CloneSubjectResult(false, null, 0, 0, "This library is private or unavailable.");

        var me = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.Id, u.IsGuestAccount })
            .FirstOrDefaultAsync();
        if (me is null)
            return new CloneSubjectResult(false, null, 0, 0, "Account not found.");

        var subject = await db.Subjects.AsNoTracking()
            .Where(s => s.Id == subjectId)
            .Select(s => new { s.Id, s.Name, s.Color })
            .FirstOrDefaultAsync();
        if (subject is null || string.IsNullOrWhiteSpace(subject.Name))
            return new CloneSubjectResult(false, null, 0, 0, "Subject not found.");

        var normName = subject.Name.Trim().ToLower();

        var alreadyHasQuiz = await db.QuestionSets.AsNoTracking()
            .AnyAsync(q => q.CreatedByUserId == userId
                        && q.Topic != null
                        && q.Topic.Subject.Name.ToLower() == normName);
        var alreadyHasReviewer = await db.StudyReviewers.AsNoTracking()
            .AnyAsync(r => r.UserId == userId
                        && r.SubjectName.ToLower() == normName);

        if (alreadyHasQuiz || alreadyHasReviewer)
            return new CloneSubjectResult(false, subject.Name, 0, 0, "You already have a subject with this title in your library.");

        var sourceSets = (await db.QuestionSets.AsNoTracking()
            .Where(q => q.CreatedByUserId == ownerId
                     && q.Topic != null
                     && q.Topic.SubjectId == subjectId
                     && q.Questions.Any())
            .Include(q => q.Questions)
                .ThenInclude(qq => qq.Choices)
            .OrderBy(q => q.SortOrder)
            .ThenBy(q => q.Id)
            .ToListAsync())
            .Where(q => !IsClonedDescription(q.Description))
            .ToList();

        var sourceReviewers = await db.StudyReviewers.AsNoTracking()
            .Where(r => r.UserId == ownerId && r.SubjectName.ToLower() == normName)
            .OrderBy(r => r.Id)
            .ToListAsync();

        if (sourceSets.Count == 0 && sourceReviewers.Count == 0)
            return new CloneSubjectResult(false, subject.Name, 0, 0, "No quizzes or reviewers found to clone.");

        if (me.IsGuestAccount)
        {
            var myQuizCount = await db.QuestionSets.AsNoTracking().CountAsync(q => q.CreatedByUserId == userId);
            if (myQuizCount + sourceSets.Count > QuizService.GuestMaxQuizzes)
                return new CloneSubjectResult(false, subject.Name, 0, 0, $"Guest accounts can keep up to {QuizService.GuestMaxQuizzes} quizzes. Sign up to clone this subject.");
        }

        var ownerHandle = BuildHandle(owner.Id, owner.Nickname);
        var ownerDisplay = DisplayNameOf(owner.Nickname, owner.FullName);

        foreach (var src in sourceSets)
        {
            var clonedSet = new QuestionSet
            {
                Title = src.Title,
                Description = AppendCloneMeta(src.Description, ownerHandle, ownerDisplay),
                IsPrivate = true,
                ShareCode = null,
                SortOrder = src.SortOrder,
                SourceDocumentId = null,
                CreatedByUserId = userId,
                TopicId = src.TopicId
            };

            foreach (var q in src.Questions.OrderBy(x => x.Id))
            {
                var clonedQ = new Question
                {
                    Text = q.Text,
                    Explanation = q.Explanation,
                    Difficulty = q.Difficulty,
                    Language = q.Language,
                    Type = q.Type,
                    SourcePassage = q.SourcePassage,
                    MetadataJson = q.MetadataJson,
                    SourcePageNumber = q.SourcePageNumber,
                    PreBakedExplanationJson = q.PreBakedExplanationJson,
                    TopicId = q.TopicId
                };
                foreach (var ch in q.Choices.OrderBy(x => x.Id))
                {
                    clonedQ.Choices.Add(new Choice
                    {
                        Text = ch.Text,
                        IsCorrect = ch.IsCorrect
                    });
                }
                clonedSet.Questions.Add(clonedQ);
            }
            db.QuestionSets.Add(clonedSet);
        }

        foreach (var rv in sourceReviewers)
        {
            db.StudyReviewers.Add(new StudyReviewer
            {
                Title = rv.Title,
                SubjectName = subject.Name,
                SubjectColor = string.IsNullOrWhiteSpace(rv.SubjectColor) ? (subject.Color ?? "#0969DA") : rv.SubjectColor,
                SourceType = rv.SourceType,
                Language = rv.Language,
                DetailLevel = rv.DetailLevel,
                Overview = rv.Overview,
                SectionsJson = rv.SectionsJson,
                ImageOcclusionsJson = rv.ImageOcclusionsJson,
                TutorNotesJson = rv.TutorNotesJson,
                HighlightsJson = rv.HighlightsJson,
                SourceDocumentId = null,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                UserId = userId
            });
        }

        await db.SaveChangesAsync();
        return new CloneSubjectResult(true, subject.Name, sourceSets.Count, sourceReviewers.Count, null);
    }
}