using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

public sealed class AiSettings
{
    public int MaxUploadMb { get; set; } = 10;
    public int MaxNoteChars { get; set; } = 40000;
    public int DailyAiCallLimit { get; set; } = 40;
    public int GuestDailyAiCallLimit { get; set; } = 10;
    public int DailyUploadLimit { get; set; } = 15;
    public int DailyChatLimit { get; set; } = 30;
    public int DailyReviewerExportLimit { get; set; } = 10;
    public int GuestDailyReviewerExportLimit { get; set; } = 5;
    public int MaxBatchesPerUpload { get; set; } = 8;
    public int MinQuestionsPerBatch { get; set; } = 10;
    public int MaxQuestionsPerBatch { get; set; } = 18;
    public int CooldownMinutes { get; set; } = 5;
    public List<AiProviderConfig> Providers { get; set; } = new();
}

public sealed class AiProviderConfig
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "OpenAiCompatible";
    public string Endpoint { get; set; } = "";
    public string Model { get; set; } = "";
    public string ApiKey { get; set; } = "";
}

public sealed record ChatTurn(string Role, string Content);
public sealed record AiCallResult(bool Ok, string Json, string Provider, string Model, int TokensUsed, string? Error);

public sealed class AiProviderRouter
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpClientFactory _httpFactory;
    private readonly IOptionsMonitor<AiSettings> _options;
    private readonly IServiceScopeFactory _scopes;
    private readonly ConcurrentDictionary<string, DateTime> _cooldowns = new();

    // Monotonic anchor synced to real online UTC so changing local Windows clock cannot bypass 12:00 AM Manila reset
    private readonly SemaphoreSlim _clockLock = new(1, 1);
    private DateTime _anchoredOnlineUtc;
    private long _anchoredStopwatchTicks;
    private long _lastClockSyncTicks;
    private bool _hasOnlineClockAnchor;

    public AiProviderRouter(
        IHttpClientFactory httpFactory,
        IOptionsMonitor<AiSettings> options,
        IServiceScopeFactory scopes)
    {
        _httpFactory = httpFactory;
        _options = options;
        _scopes = scopes;
    }

    public int GetMaxUploadMb() => Math.Clamp(_options.CurrentValue.MaxUploadMb, 1, 25);
    public int GetMaxNoteChars() => Math.Clamp(_options.CurrentValue.MaxNoteChars, 5000, 100000);

    public int EstimateReviewerCalls(int charCount, int imageCount = 0)
    {
        var textCalls = Math.Clamp((int)Math.Ceiling(Math.Max(1, charCount) / 4500.0), 1, 8);
        var visionCalls = imageCount > 0 ? Math.Min(3, (imageCount + 5) / 6) : 0;
        return textCalls + visionCalls;
    }

    public int EstimateQuizMaxCalls(int charCount, int imageCount = 0)
    {
        var cfg = _options.CurrentValue;
        var maxBatches = Math.Clamp(cfg.MaxBatchesPerUpload, 1, 12);
        var batchCalls = Math.Clamp((int)Math.Ceiling(Math.Max(1, charCount) / 4500.0), 1, maxBatches);
        var visionCalls = imageCount > 0 ? Math.Min(3, (imageCount + 5) / 6) : 0;
        return batchCalls + visionCalls;
    }

    // -----------------------------------------------------------------------
    // Online Manila Time (UTC+8) & Daily AI Call Quota
    // -----------------------------------------------------------------------

    public async Task<DateTime> GetOnlineUtcNowAsync(CancellationToken ct = default)
    {
        var nowTicks = Stopwatch.GetTimestamp();
        if (_hasOnlineClockAnchor)
        {
            var ageSeconds = (nowTicks - _lastClockSyncTicks) / (double)Stopwatch.Frequency;
            if (ageSeconds is >= 0 and < 600)
            {
                var elapsedSinceAnchor = (nowTicks - _anchoredStopwatchTicks) / (double)Stopwatch.Frequency;
                return _anchoredOnlineUtc.AddSeconds(Math.Max(0, elapsedSinceAnchor));
            }
        }

        await _clockLock.WaitAsync(ct);
        try
        {
            nowTicks = Stopwatch.GetTimestamp();
            if (_hasOnlineClockAnchor)
            {
                var ageSeconds = (nowTicks - _lastClockSyncTicks) / (double)Stopwatch.Frequency;
                if (ageSeconds is >= 0 and < 600)
                {
                    var elapsedSinceAnchor = (nowTicks - _anchoredStopwatchTicks) / (double)Stopwatch.Frequency;
                    return _anchoredOnlineUtc.AddSeconds(Math.Max(0, elapsedSinceAnchor));
                }
            }

            var fetched = await FetchOnlineUtcAsync(ct);
            if (fetched is DateTime onlineUtc)
            {
                _anchoredOnlineUtc = onlineUtc;
                _anchoredStopwatchTicks = Stopwatch.GetTimestamp();
                _lastClockSyncTicks = _anchoredStopwatchTicks;
                _hasOnlineClockAnchor = true;
                return onlineUtc;
            }

            if (_hasOnlineClockAnchor)
            {
                _lastClockSyncTicks = Stopwatch.GetTimestamp();
                var elapsedSinceAnchor = (_lastClockSyncTicks - _anchoredStopwatchTicks) / (double)Stopwatch.Frequency;
                return _anchoredOnlineUtc.AddSeconds(Math.Max(0, elapsedSinceAnchor));
            }

            return DateTime.UtcNow;
        }
        finally
        {
            _clockLock.Release();
        }
    }

    public async Task<(DateTime StartUtc, DateTime EndUtc, TimeSpan UntilReset)> GetManilaTodayWindowAsync(CancellationToken ct = default)
    {
        var utcNow = await GetOnlineUtcNowAsync(ct);
        var manilaNow = utcNow.AddHours(8);
        var startUtc = manilaNow.Date.AddHours(-8);
        var endUtc = startUtc.AddDays(1);
        var untilReset = endUtc > utcNow ? endUtc - utcNow : TimeSpan.Zero;
        return (startUtc, endUtc, untilReset);
    }

    public async Task<(int UsedToday, int Limit, bool IsGuest, TimeSpan UntilReset)> GetDailyAiCallStatusAsync(string? userId)
    {
        var cfg = _options.CurrentValue;
        var signedLimit = Math.Max(1, cfg.DailyAiCallLimit > 0 ? cfg.DailyAiCallLimit : 40);
        var guestLimit = Math.Max(1, cfg.GuestDailyAiCallLimit > 0 ? cfg.GuestDailyAiCallLimit : 10);
        var (startUtc, endUtc, untilReset) = await GetManilaTodayWindowAsync();

        if (string.IsNullOrWhiteSpace(userId))
            return (0, guestLimit, true, untilReset);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var isGuest = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.IsGuestAccount)
            .FirstOrDefaultAsync();

        var used = await db.AiUsageLogs.AsNoTracking()
            .CountAsync(l => l.UserId == userId && l.CreatedAt >= startUtc && l.CreatedAt < endUtc);

        return (used, isGuest ? guestLimit : signedLimit, isGuest, untilReset);
    }

    public async Task<(int UsedToday, int Limit, bool IsGuest)> GetDailyAiCallQuotaAsync(string? userId)
    {
        var (used, limit, isGuest, _) = await GetDailyAiCallStatusAsync(userId);
        return (used, limit, isGuest);
    }

    // -----------------------------------------------------------------------
    // AI Text / JSON Calls
    // -----------------------------------------------------------------------

    public Task<AiCallResult> CompleteJsonAsync(
        string? userId,
        string systemPrompt,
        string userPrompt,
        CancellationToken ct = default)
        => CompleteChatJsonAsync(userId, systemPrompt, Array.Empty<ChatTurn>(), userPrompt, logPrefix: "", ct);

    public async Task<AiCallResult> CompleteChatJsonAsync(
        string? userId,
        string systemPrompt,
        IReadOnlyList<ChatTurn> history,
        string userPrompt,
        string logPrefix = "[chat] ",
        CancellationToken ct = default)
    {
        var cfg = _options.CurrentValue;
        var configured = cfg.Providers
            .Where(p => !string.IsNullOrWhiteSpace(p.ApiKey) && !string.IsNullOrWhiteSpace(p.Model))
            .ToList();

        if (configured.Count == 0)
            return new(false, "", "", "", 0, "No AI provider API keys configured in User Secrets.");

        var now = DateTime.UtcNow;
        var active = configured
            .Where(p => !_cooldowns.TryGetValue(p.Name, out var until) || until <= now)
            .ToList();
        if (active.Count == 0) active = configured;

        var errors = new List<string>();
        foreach (var provider in active)
        {
            try
            {
                var (json, tokens) = provider.Kind.Equals("Gemini", StringComparison.OrdinalIgnoreCase)
                    ? await CallGeminiAsync(provider, systemPrompt, history, userPrompt, ct)
                    : await CallOpenAiCompatibleAsync(provider, systemPrompt, history, userPrompt, ct);

                var cleaned = StripMarkdownFences(json);
                var modelLabel = string.IsNullOrEmpty(logPrefix)
                    ? provider.Model
                    : ClampModel($"{logPrefix}{provider.Model}");

                await LogUsageAsync(userId, provider.Name, modelLabel, tokens);
                return new(true, cleaned, provider.Name, provider.Model, tokens, null);
            }
            catch (Exception ex) when (ex is ProviderCallException or TaskCanceledException or HttpRequestException)
            {
                _cooldowns[provider.Name] = DateTime.UtcNow.AddMinutes(Math.Max(1, cfg.CooldownMinutes));
                errors.Add($"{provider.Name}: {ex.Message}");
            }
        }

        return new(false, "", "", "", 0, string.Join(" | ", errors));
    }

    // -----------------------------------------------------------------------
    // Gemini Multimodal Vision OCR for PDF Embedded Code/Diagram Images
    // -----------------------------------------------------------------------

    public async Task<List<PdfImageTranscription>> TranscribePdfImagesAsync(
        string? userId,
        IReadOnlyList<PdfEmbeddedImage> images,
        string lang = "en",
        CancellationToken ct = default)
    {
        var results = new List<PdfImageTranscription>();
        if (images.Count == 0) return results;

        var cfg = _options.CurrentValue;
        var geminiProviders = cfg.Providers
            .Where(p => p.Kind.Equals("Gemini", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(p.ApiKey) &&
                        !string.IsNullOrWhiteSpace(p.Model))
            .ToList();

        if (geminiProviders.Count == 0)
            return results;

        const int batchSize = 6;
        for (var offset = 0; offset < images.Count && offset < 18; offset += batchSize)
        {
            var batch = images.Skip(offset).Take(batchSize).ToList();
            var parsedBatch = await TranscribeVisionBatchAsync(userId, geminiProviders, batch, cfg.CooldownMinutes, ct);
            if (parsedBatch.Count > 0)
                results.AddRange(parsedBatch);
        }

        return results;
    }

    private async Task<List<PdfImageTranscription>> TranscribeVisionBatchAsync(
        string? userId,
        List<AiProviderConfig> geminiProviders,
        List<PdfEmbeddedImage> batch,
        int cooldownMinutes,
        CancellationToken ct)
    {
        var parts = new List<object>();
        var manifest = new StringBuilder();
        manifest.AppendLine("Transcribe EVERY attached PDF figure/image COMPLETELY and VERBATIM.");
        manifest.AppendLine("CRITICAL RULES:");
        manifest.AppendLine("- Preserve ALL source code lines, keywords, class/method/variable names, brackets, indentation, symbols, math formulas, table cells, and diagram labels verbatim.");
        manifest.AppendLine("- Wrap multi-line source code inside triple backticks (``` ... ```) so exact formatting is kept.");
        manifest.AppendLine("- Do NOT summarize, skip lines, or paraphrase.");
        manifest.AppendLine("- Return STRICT JSON only:");
        manifest.AppendLine("""{ "items": [ { "index": 0, "caption": "Figure title/file name if visible", "transcription": "verbatim text/code/table" } ] }""");
        manifest.AppendLine();
        manifest.AppendLine("IMAGE MANIFEST:");

        for (var i = 0; i < batch.Count; i++)
        {
            var img = batch[i];
            manifest.AppendLine($"- index {i}: Page {img.PageNumber}, Image #{img.IndexOnPage}");
        }

        parts.Add(new { text = manifest.ToString() });
        foreach (var img in batch)
        {
            parts.Add(new
            {
                inlineData = new
                {
                    mimeType = img.MimeType,
                    data = Convert.ToBase64String(img.Bytes)
                }
            });
        }

        const string sysPrompt =
            "You are a high-precision OCR & code/diagram transcriber. Output exact verbatim text, code, tables, and equations from images in strict JSON.";

        foreach (var provider in geminiProviders)
        {
            try
            {
                var client = _httpFactory.CreateClient("AiProvider");
                var url = $"{provider.Endpoint.TrimEnd('/')}/models/{provider.Model}:generateContent?key={provider.ApiKey}";
                var body = new
                {
                    systemInstruction = new { parts = new[] { new { text = sysPrompt } } },
                    contents = new[] { new { role = "user", parts } },
                    generationConfig = new
                    {
                        temperature = 0.1,
                        maxOutputTokens = 8192,
                        responseMimeType = "application/json"
                    }
                };

                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
                };
                using var res = await client.SendAsync(req, ct);
                var raw = await res.Content.ReadAsStringAsync(ct);
                if (!res.IsSuccessStatusCode)
                    throw new ProviderCallException($"HTTP {(int)res.StatusCode}: {Shorten(raw)}");

                using var doc = JsonDocument.Parse(raw);
                var jsonText = doc.RootElement
                    .GetProperty("candidates")[0]
                    .GetProperty("content")
                    .GetProperty("parts")[0]
                    .GetProperty("text")
                    .GetString() ?? "";

                var tokens = 0;
                if (doc.RootElement.TryGetProperty("usageMetadata", out var usage) &&
                    usage.TryGetProperty("totalTokenCount", out var total))
                    tokens = total.GetInt32();

                var cleaned = StripMarkdownFences(jsonText);
                var parsed = ParseVisionJson(cleaned);
                if (parsed is null || parsed.Items.Count == 0)
                    continue;

                await LogUsageAsync(userId, provider.Name, ClampModel($"[vision] {provider.Model}"), tokens);

                var mapped = new List<PdfImageTranscription>();
                foreach (var item in parsed.Items)
                {
                    if (item.Index < 0 || item.Index >= batch.Count) continue;
                    if (string.IsNullOrWhiteSpace(item.Transcription)) continue;
                    var src = batch[item.Index];
                    mapped.Add(new PdfImageTranscription(
                        src.PageNumber,
                        src.IndexOnPage,
                        (item.Caption ?? "").Trim(),
                        item.Transcription.Trim()));
                }
                return mapped;
            }
            catch (Exception ex) when (ex is ProviderCallException or TaskCanceledException or HttpRequestException or JsonException)
            {
                _cooldowns[provider.Name] = DateTime.UtcNow.AddMinutes(Math.Max(1, cooldownMinutes));
            }
        }

        return new List<PdfImageTranscription>();
    }

    private static VisionResponseJson? ParseVisionJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<VisionResponseJson>(json, JsonOpts);
        }
        catch
        {
            var start = json.IndexOf('{');
            var end = json.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                try
                {
                    return JsonSerializer.Deserialize<VisionResponseJson>(json[start..(end + 1)], JsonOpts);
                }
                catch { }
            }
            return null;
        }
    }

    // -----------------------------------------------------------------------
    // Provider Implementations & Logging
    // -----------------------------------------------------------------------

    private async Task<DateTime?> FetchOnlineUtcAsync(CancellationToken ct)
    {
        var client = _httpFactory.CreateClient("AiProvider");

        string[] urls =
        {
            "https://www.google.com/generate_204",
            "https://1.1.1.1/cdn-cgi/trace"
        };

        foreach (var url in urls)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
                using var req = new HttpRequestMessage(HttpMethod.Head, url);
                using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                if (res.Headers.Date is DateTimeOffset serverDate)
                    return serverDate.UtcDateTime;
            }
            catch
            {
                // Fallback to next time source
            }
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            var raw = await client.GetStringAsync("https://1.1.1.1/cdn-cgi/trace", timeoutCts.Token);
            foreach (var line in raw.Split('\n'))
            {
                if (line.StartsWith("ts=", StringComparison.OrdinalIgnoreCase) &&
                    double.TryParse(line[3..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var unixSec))
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds((long)(unixSec * 1000.0)).UtcDateTime;
                }
            }
        }
        catch
        {
            // Offline fallback handled by caller
        }

        return null;
    }

    private async Task<(string Text, int Tokens)> CallGeminiAsync(
        AiProviderConfig p, string systemPrompt, IReadOnlyList<ChatTurn> history, string userPrompt, CancellationToken ct)
    {
        var client = _httpFactory.CreateClient("AiProvider");
        var url = $"{p.Endpoint.TrimEnd('/')}/models/{p.Model}:generateContent?key={p.ApiKey}";

        var contents = new List<object>();
        foreach (var h in history)
        {
            contents.Add(new
            {
                role = h.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ? "model" : "user",
                parts = new[] { new { text = h.Content } }
            });
        }
        contents.Add(new { role = "user", parts = new[] { new { text = userPrompt } } });

        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
            contents,
            generationConfig = new
            {
                temperature = history.Count > 0 ? 0.45 : 0.2,
                maxOutputTokens = 8192,
                responseMimeType = "application/json"
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        using var res = await client.SendAsync(req, ct);
        var raw = await res.Content.ReadAsStringAsync(ct);

        if (!res.IsSuccessStatusCode)
            throw new ProviderCallException($"HTTP {(int)res.StatusCode}: {Shorten(raw)}");

        using var doc = JsonDocument.Parse(raw);
        var text = doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString() ?? "";

        var tokens = 0;
        if (doc.RootElement.TryGetProperty("usageMetadata", out var usage) &&
            usage.TryGetProperty("totalTokenCount", out var total))
            tokens = total.GetInt32();

        return (text, tokens);
    }

    private async Task<(string Text, int Tokens)> CallOpenAiCompatibleAsync(
        AiProviderConfig p, string systemPrompt, IReadOnlyList<ChatTurn> history, string userPrompt, CancellationToken ct)
    {
        var (ok, status, raw) = await SendOpenAiRequestAsync(p, systemPrompt, history, userPrompt, useJsonMode: true, includeMaxTokens: true, ct);
        if (!ok && status == 400)
            (ok, status, raw) = await SendOpenAiRequestAsync(p, systemPrompt, history, userPrompt, useJsonMode: true, includeMaxTokens: false, ct);
        if (!ok && status == 400)
            (ok, status, raw) = await SendOpenAiRequestAsync(p, systemPrompt, history, userPrompt, useJsonMode: false, includeMaxTokens: false, ct);

        if (!ok)
            throw new ProviderCallException($"HTTP {status}: {Shorten(raw)}");

        using var doc = JsonDocument.Parse(raw);
        var text = doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? "";

        var tokens = 0;
        if (doc.RootElement.TryGetProperty("usage", out var usage) &&
            usage.TryGetProperty("total_tokens", out var total))
            tokens = total.GetInt32();

        return (text, tokens);
    }

    private async Task<(bool Ok, int Status, string Raw)> SendOpenAiRequestAsync(
        AiProviderConfig p, string systemPrompt, IReadOnlyList<ChatTurn> history, string userPrompt,
        bool useJsonMode, bool includeMaxTokens, CancellationToken ct)
    {
        var client = _httpFactory.CreateClient("AiProvider");
        var messages = new List<object>
        {
            new { role = "system", content = systemPrompt }
        };
        foreach (var h in history)
        {
            messages.Add(new
            {
                role = h.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user",
                content = h.Content
            });
        }
        messages.Add(new { role = "user", content = userPrompt });

        var temp = history.Count > 0 ? 0.45 : 0.2;
        object body = (useJsonMode, includeMaxTokens) switch
        {
            (true, true) => new { model = p.Model, temperature = temp, max_tokens = 8192, response_format = new { type = "json_object" }, messages },
            (true, false) => new { model = p.Model, temperature = temp, response_format = new { type = "json_object" }, messages },
            (false, true) => new { model = p.Model, temperature = temp, max_tokens = 8192, messages },
            _ => new { model = p.Model, temperature = temp, messages }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, p.Endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", p.ApiKey);

        using var res = await client.SendAsync(req, ct);
        var raw = await res.Content.ReadAsStringAsync(ct);
        return (res.IsSuccessStatusCode, (int)res.StatusCode, raw);
    }

    private async Task LogUsageAsync(string? userId, string provider, string model, int tokens)
    {
        var onlineNow = await GetOnlineUtcNowAsync();
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.AiUsageLogs.Add(new AiUsageLog
        {
            UserId = userId,
            Provider = provider,
            Model = model,
            TokensUsed = tokens,
            Cost = 0m,
            CreatedAt = onlineNow
        });

        if (!string.IsNullOrWhiteSpace(userId))
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
            if (user is not null)
                user.LastActivity = onlineNow;
        }

        await db.SaveChangesAsync();
    }

    private static string ClampModel(string s) => s.Length > 100 ? s[..100] : s;

    private static string StripMarkdownFences(string s)
    {
        var t = s.Trim();
        if (t.StartsWith("```"))
        {
            var firstNewline = t.IndexOf('\n');
            if (firstNewline >= 0) t = t[(firstNewline + 1)..];
            if (t.EndsWith("```")) t = t[..^3];
        }
        return t.Trim();
    }

    private static string Shorten(string s)
    {
        var t = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return t.Length > 140 ? t[..140] + "..." : t;
    }

    private sealed class ProviderCallException : Exception
    {
        public ProviderCallException(string message) : base(message) { }
    }

    private sealed class VisionResponseJson
    {
        public List<VisionItemJson> Items { get; set; } = new();
    }

    private sealed class VisionItemJson
    {
        public int Index { get; set; }
        public string? Caption { get; set; }
        public string? Transcription { get; set; }
    }
}