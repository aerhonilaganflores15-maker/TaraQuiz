using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace TaraQuiz.Services;

public enum CodeCheck { Ok, Invalid, Expired, Locked }

/// <summary>Where the person is in the "change password" steps.</summary>
public enum PasswordStage
{
    Send,   // step 1: no code yet
    Code,   // step 2: a code was emailed, waiting for it to be typed
    New     // step 3: the code was correct, now the new password
}

/// <summary>
/// The 6-digit codes for changing a password. They live in memory only (they are short lived).
/// If the app restarts, the person simply asks for a new code.
/// </summary>
public static class PasswordCodes
{
    private const int Digits = 6;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);
    private const int MaxPerHour = 5;
    private const int MaxWrongTries = 5;

    private sealed class Entry
    {
        public string Hash = "";
        public DateTime Expires;
        public int Fails;
        public bool Verified;
    }

    private static readonly ConcurrentDictionary<string, Entry> Codes = new();
    private static readonly ConcurrentDictionary<string, List<DateTime>> Sends = new();

    private static string Hash(string userId, string code) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(userId + ":" + code)));

    /// <summary>"wait" (asked again too soon), "limit" (too many in one hour) or null (allowed).</summary>
    public static string? CanSend(string userId)
    {
        var list = Sends.GetOrAdd(userId, _ => new List<DateTime>());
        var now = DateTime.UtcNow;

        lock (list)
        {
            list.RemoveAll(t => now - t > TimeSpan.FromHours(1));
            if (list.Count >= MaxPerHour) return "limit";
            if (list.Count > 0 && now - list[^1] < Cooldown) return "wait";
            return null;
        }
    }

    public static string Issue(string userId)
    {
        var code = RandomNumberGenerator.GetInt32(0, (int)Math.Pow(10, Digits)).ToString("D" + Digits);
        Codes[userId] = new Entry { Hash = Hash(userId, code), Expires = DateTime.UtcNow + Lifetime };

        var list = Sends.GetOrAdd(userId, _ => new List<DateTime>());
        lock (list) list.Add(DateTime.UtcNow);

        return code;
    }

    /// <summary>Step 2. A correct code unlocks step 3 (the new password).</summary>
    public static CodeCheck Verify(string userId, string? code)
    {
        if (!Codes.TryGetValue(userId, out var entry)) return CodeCheck.Expired;

        lock (entry)
        {
            if (DateTime.UtcNow > entry.Expires)
            {
                Codes.TryRemove(userId, out _);
                return CodeCheck.Expired;
            }

            if (entry.Fails >= MaxWrongTries) return CodeCheck.Locked;

            var typed = (code ?? "").Trim();
            var ok = typed.Length == Digits &&
                     CryptographicOperations.FixedTimeEquals(
                         Encoding.UTF8.GetBytes(Hash(userId, typed)),
                         Encoding.UTF8.GetBytes(entry.Hash));

            if (ok)
            {
                entry.Verified = true;
                entry.Expires = DateTime.UtcNow + Lifetime;   // time to choose the new password
                return CodeCheck.Ok;
            }

            entry.Fails++;
            return entry.Fails >= MaxWrongTries ? CodeCheck.Locked : CodeCheck.Invalid;
        }
    }

    /// <summary>True only after the code was typed correctly (and has not expired).</summary>
    public static bool IsVerified(string userId) => Stage(userId) == PasswordStage.New;

    public static PasswordStage Stage(string userId)
    {
        if (!Codes.TryGetValue(userId, out var entry)) return PasswordStage.Send;

        lock (entry)
        {
            if (DateTime.UtcNow > entry.Expires)
            {
                Codes.TryRemove(userId, out _);
                return PasswordStage.Send;
            }

            return entry.Verified ? PasswordStage.New : PasswordStage.Code;
        }
    }

    public static void Clear(string userId) => Codes.TryRemove(userId, out _);
}
