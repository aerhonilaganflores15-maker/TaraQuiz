using System.Collections.Concurrent;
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
    public int MaxNoteChars { get; set; } = 150000;
    public int DailyAiCallLimit { get; set; } = 40;
    public int GuestDailyAiCallLimit { get; set; } = 10;
    public int DailyUploadLimit { get; set; } = 15;
    public int DailyChatLimit { get; set; } = 30;
    public int DailyTutorTurnLimit { get; set; } = 60;
    public int DailyReviewerExportLimit { get; set; } = 10;
    public int GuestDailyReviewerExportLimit { get; set; } = 5;
    public int MaxBatchesPerUpload { get; set; } = 28;
    public int MinQuestionsPerBatch { get; set; } = 10;
    public int MaxQuestionsPerBatch { get; set; } = 20;
    public int CooldownMinutes { get; set; } = 5;
    public string WebSearchApiKey { get; set; } = "";
    public List<AiProviderConfig> Providers { get; set; } = new();
}

public sealed class AiProviderConfig
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "OpenAiCompatible";
    public string Endpoint { get; set; } = "";
    public string Model { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public List<string> ApiKeys { get; set; } = new();

    /// <summary>Supports single ApiKey, comma-separated ApiKey, OR ApiKeys[] array (10–20+ keys).</summary>
    public List<string> GetAllKeys()
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(ApiKey))
        {
            foreach (var part in ApiKey.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!string.IsNullOrWhiteSpace(part)) list.Add(part);
        }
        if (ApiKeys is { Count: > 0 })
        {
            foreach (var k in ApiKeys)
            {
                if (!string.IsNullOrWhiteSpace(k))
                    list.Add(k.Trim());
            }
        }
        return list.Distinct(StringComparer.Ordinal).ToList();
    }
}

public sealed record ChatTurn(string Role, string Content);
public sealed record AiCallResult(bool Ok, string Json, string Provider, string Model, int TokensUsed, string? Error);

public sealed class AiProviderRouter
{
    private const int VisionBatchSize = 8;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] TimeProbeUrls =
    {
        "https://www.google.com/generate_204",
        "https://www.cloudflare.com/cdn-cgi/trace"
    };

    private readonly IHttpClientFactory _httpFactory;
    private readonly IServiceScopeFactory _scopes;
    private readonly IOptionsMonitor<AiSettings> _options;
    private readonly ConcurrentDictionary<string, DateTime> _cooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _noJsonModeModels = new(StringComparer.OrdinalIgnoreCase);
    private int _rrCounter;

    private long _lastSyncTicks;
    private TimeSpan _serverUtcOffset = TimeSpan.Zero;
    private int _hasOnlineTime;

    public AiProviderRouter(
        IHttpClientFactory httpFactory,
        IServiceScopeFactory scopes,
        IOptionsMonitor<AiSettings> options)
    {
        _httpFactory = httpFactory;
        _scopes = scopes;
        _options = options;
    }

    public int GetMaxUploadMb() => Math.Clamp(_options.CurrentValue.MaxUploadMb, 1, 25);
    public int GetMaxNoteChars() => Math.Clamp(_options.CurrentValue.MaxNoteChars > 0 ? _options.CurrentValue.MaxNoteChars : 150000, 10000, 150000);

    public int EstimateReviewerCalls(int charCount, int imageCount = 0)
    {
        var visionCalls = imageCount > 0
            ? (int)Math.Ceiling(Math.Min(imageCount, PdfTextExtractor.MaxExtractedImages) / (double)VisionBatchSize)
            : 0;
        var textChunks = Math.Clamp((int)Math.Ceiling(Math.Max(1, charCount) / 15000.0), 1, 10);
        return Math.Max(1, visionCalls + textChunks);
    }

    public int EstimateQuizMaxCalls(int charCount, int imageCount = 0)
    {
        var visionCalls = imageCount > 0
            ? (int)Math.Ceiling(Math.Min(imageCount, PdfTextExtractor.MaxExtractedImages) / (double)VisionBatchSize)
            : 0;
        var cfg = _options.CurrentValue;
        var maxBatches = Math.Clamp(cfg.MaxBatchesPerUpload > 0 ? cfg.MaxBatchesPerUpload : 28, 1, 30);
        var chunks = Math.Clamp((int)Math.Ceiling(Math.Max(1, charCount) / 8500.0), 1, maxBatches);
        return Math.Max(1, visionCalls + chunks);
    }

    // -----------------------------------------------------------------------
    // Authoritative Online Time -> Asia/Manila (UTC+8) 12:00 AM Reset
    // -----------------------------------------------------------------------
    public async Task<DateTime> GetOnlineUtcNowAsync(CancellationToken ct = default)
    {
        var lastTicks = Interlocked.Read(ref _lastSyncTicks);
        var elapsed = new TimeSpan(DateTime.UtcNow.Ticks - lastTicks);

        if (Volatile.Read(ref _hasOnlineTime) == 1 && elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(15))
            return DateTime.UtcNow + _serverUtcOffset;

        var fetched = await FetchOnlineUtcAsync(ct);
        if (fetched.HasValue)
        {
            var localNow = DateTime.UtcNow;
            _serverUtcOffset = fetched.Value - localNow;
            Interlocked.Exchange(ref _lastSyncTicks, localNow.Ticks);
            Volatile.Write(ref _hasOnlineTime, 1);
            return fetched.Value;
        }

        if (Volatile.Read(ref _hasOnlineTime) == 1)
            return DateTime.UtcNow + _serverUtcOffset;

        return DateTime.UtcNow;
    }

    private async Task<DateTime?> FetchOnlineUtcAsync(CancellationToken ct)
    {
        var client = _httpFactory.CreateClient("AiProvider");

        foreach (var url in TimeProbeUrls)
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
                // Try next source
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
            // Caller handles fallback
        }

        return null;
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

    public async Task<(int UsedToday, int Limit, bool IsGuest)> GetDailyTutorTurnQuotaAsync(string? userId)
    {
        var cfg = _options.CurrentValue;
        var limit = Math.Max(1, cfg.DailyTutorTurnLimit > 0 ? cfg.DailyTutorTurnLimit : 60);
        if (string.IsNullOrWhiteSpace(userId))
            return (0, Math.Min(limit, 10), true);
        var (startUtc, endUtc, _) = await GetManilaTodayWindowAsync();
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var isGuest = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.IsGuestAccount)
            .FirstOrDefaultAsync();
        var used = await db.AiUsageLogs.AsNoTracking()
            .CountAsync(l => l.UserId == userId
                && l.CreatedAt >= startUtc
                && l.CreatedAt < endUtc
                && l.Model.StartsWith("[tutor-"));
        return (used, isGuest ? Math.Min(limit, 10) : limit, isGuest);
    }

    // -----------------------------------------------------------------------
    // AI Text / JSON Calls (Multi-Key Round-Robin + Instant Per-Key Cooldown)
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

        var slots = new List<(AiProviderConfig Config, string CooldownKey)>();
        foreach (var p in cfg.Providers.Where(p => !string.IsNullOrWhiteSpace(p.Model)))
        {
            var keys = p.GetAllKeys();
            if (keys.Count == 0) continue;

            var start = Math.Abs(Interlocked.Increment(ref _rrCounter)) % keys.Count;
            for (var i = 0; i < keys.Count; i++)
            {
                var kIdx = (start + i) % keys.Count;
                slots.Add((new AiProviderConfig
                {
                    Name = p.Name,
                    Kind = p.Kind,
                    Endpoint = p.Endpoint,
                    Model = p.Model,
                    ApiKey = keys[kIdx]
                }, $"{p.Name}#{kIdx}"));
            }
        }

        if (slots.Count == 0)
            return new(false, "", "", "", 0, "No AI provider API keys configured in User Secrets.");

        var now = DateTime.UtcNow;
        var active = slots
            .Where(s => !_cooldowns.TryGetValue(s.CooldownKey, out var until) || until <= now)
            .ToList();
        if (active.Count == 0) active = slots;

        var errors = new List<string>();

        var isShortCall = logPrefix.Contains("outline", StringComparison.OrdinalIgnoreCase)
            || logPrefix.Contains("topic-q", StringComparison.OrdinalIgnoreCase)
            || logPrefix.Contains("clarify", StringComparison.OrdinalIgnoreCase)
            || logPrefix.Contains("explain-", StringComparison.OrdinalIgnoreCase)
            || logPrefix.Contains("tutor-outline", StringComparison.OrdinalIgnoreCase);
        var isReviewerCall = logPrefix.Contains("reviewer", StringComparison.OrdinalIgnoreCase);
        var maxOutTokens = isShortCall ? 4000 : (isReviewerCall ? 16384 : 8192);
        var attemptTimeout = TimeSpan.FromSeconds(isShortCall ? 15 : (isReviewerCall ? 35 : 18));

        foreach (var (provider, cooldownKey) in active)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(attemptTimeout);

                var (json, tokens) = provider.Kind.Equals("Gemini", StringComparison.OrdinalIgnoreCase)
                    ? await CallGeminiAsync(provider, systemPrompt, history, userPrompt, maxOutTokens, disableThinking: isShortCall, attemptCts.Token)
                    : await CallOpenAiCompatibleAsync(provider, systemPrompt, history, userPrompt, Math.Min(maxOutTokens, 8192), attemptCts.Token);

                var cleaned = StripMarkdownFences(json);
                var modelLabel = string.IsNullOrEmpty(logPrefix)
                    ? provider.Model
                    : ClampModel($"{logPrefix}{provider.Model}");

                Console.WriteLine($"[AI OK] {logPrefix}{cooldownKey}/{provider.Model} {sw.ElapsedMilliseconds}ms ({tokens} tok)");
                try { await LogUsageAsync(userId, provider.Name, modelLabel, tokens); } catch { }
                return new(true, cleaned, provider.Name, provider.Model, tokens, null);
            }
            catch (Exception ex) when (ex is ProviderCallException or TaskCanceledException or HttpRequestException)
            {
                Console.WriteLine($"[AI FAIL] {logPrefix}{cooldownKey}/{provider.Model} {sw.ElapsedMilliseconds}ms -> {Shorten(ex.Message)}");
                var isHardFail = ex.Message.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("HTTP 402", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("HTTP 403", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("HTTP 404", StringComparison.OrdinalIgnoreCase);
                var isTransient = ex.Message.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("HTTP 408", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("HTTP 502", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("HTTP 503", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("HTTP 504", StringComparison.OrdinalIgnoreCase)
                    || ex is TaskCanceledException;

                _cooldowns[cooldownKey] = DateTime.UtcNow.Add(
                    isHardFail ? TimeSpan.FromHours(1)
                    : isTransient ? TimeSpan.FromSeconds(25)
                    : TimeSpan.FromMinutes(Math.Max(1, cfg.CooldownMinutes)));
                errors.Add($"{cooldownKey}: {Shorten(ex.Message)}");
            }
        }

        return new(false, "", "", "", 0, string.Join(" | ", errors));
    }

    // -----------------------------------------------------------------------
    // Parallel Multimodal Vision OCR + Text-vs-Photo + Math Formula Detection
    // -----------------------------------------------------------------------
    public async Task<List<PdfImageTranscription>> TranscribePdfImagesAsync(
        string? userId,
        IReadOnlyList<PdfEmbeddedImage> images,
        string lang = "en",
        CancellationToken ct = default)
    {
        if (images.Count == 0) return new List<PdfImageTranscription>();

        var cfg = _options.CurrentValue;
        var visionProviders = BuildVisionProviders(cfg);
        if (visionProviders.Count == 0) return new List<PdfImageTranscription>();

        var capped = images.Take(PdfTextExtractor.MaxExtractedImages).ToList();
        var batches = new List<List<PdfEmbeddedImage>>();
        for (var i = 0; i < capped.Count; i += VisionBatchSize)
            batches.Add(capped.Skip(i).Take(VisionBatchSize).ToList());

        using var gate = new SemaphoreSlim(4, 4);
        var tasks = batches.Select(async batch =>
        {
            await gate.WaitAsync(ct);
            try
            {
                return await TranscribeVisionBatchAsync(userId, visionProviders, batch, cfg.CooldownMinutes, ct);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        var batchResults = await Task.WhenAll(tasks);
        return batchResults
            .SelectMany(x => x)
            .OrderBy(x => x.PageNumber)
            .ThenBy(x => x.IndexOnPage)
            .ToList();
    }

    private static List<AiProviderConfig> BuildVisionProviders(AiSettings cfg)
    {
        var list = new List<AiProviderConfig>();

        foreach (var rawP in cfg.Providers.Where(x => x.GetAllKeys().Count > 0 && !string.IsNullOrWhiteSpace(x.Model)))
        {
            var p = new AiProviderConfig
            {
                Name = rawP.Name,
                Kind = rawP.Kind,
                Endpoint = rawP.Endpoint,
                Model = rawP.Model,
                ApiKey = rawP.GetAllKeys()[0]
            };

            if (p.Kind.Equals("Gemini", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(p);
            }
            else if (p.Name.Contains("OpenRouter", StringComparison.OrdinalIgnoreCase) ||
                     p.Model.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
                     p.Model.Contains("pixtral", StringComparison.OrdinalIgnoreCase) ||
                     p.Model.Contains("gemini", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(p);
            }
        }

        return list;
    }

    private async Task<List<PdfImageTranscription>> TranscribeVisionBatchAsync(
        string? userId,
        List<AiProviderConfig> providers,
        List<PdfEmbeddedImage> batch,
        int cooldownMinutes,
        CancellationToken ct)
    {
        var manifest = new StringBuilder();
        manifest.AppendLine("Analyze EVERY attached PDF image and return STRICT JSON with exactly one item per image, using the refId from the manifest.");
        manifest.AppendLine("STEP 1 — CLASSIFY:");
        manifest.AppendLine("- \"hasText\": true if the image shows source code, a table, formulas, a labeled diagram, a graph with values or labels, a UI screenshot with text, or scanned text. Otherwise false.");
        manifest.AppendLine("- \"kind\": \"code\" (ONLY source code, terminal output, syntax box, scanned paragraph) | \"table\" (ONLY row/column grid) | \"diagram\" (connected boxes, arrows, relationships, flowcharts, data models, charts) | \"photo\" (ANY real-world photo or illustration, even if it shows signs, vehicle lettering, product labels, or text on objects).");
        manifest.AppendLine("STEP 2 — EXTRACT:");
        manifest.AppendLine("- hasText=true: \"transcription\" contains ALL visible text verbatim. Wrap code in fenced code blocks and keep indentation, brackets, quotes, and symbols such as $ exactly. Write tables as Markdown pipe tables.");
        manifest.AppendLine("- For diagrams, also state the connections, one per line, in the form: A -> B (label).");
        manifest.AppendLine("- For formulas, keep every symbol, exponent, subscript, fraction, radical, and Greek letter.");
        manifest.AppendLine("- Write [unclear] for anything you cannot read.");
        manifest.AppendLine("- hasText=false: \"transcription\" is one sentence describing what is visible. Do not identify people and do not invent text.");
        manifest.AppendLine("- \"caption\": the caption or title visible inside the image, otherwise the KnownCaption, otherwise null.");
        manifest.AppendLine("""Return only: { "items": [ { "refId": "IMG_1", "hasText": true, "kind": "code", "caption": null, "transcription": "..." } ] }""");
        manifest.AppendLine();
        manifest.AppendLine("IMAGE MANIFEST (in exact attachment order):");
        for (var i = 0; i < batch.Count; i++)
        {
            var img = batch[i];
            manifest.AppendLine($"- #{i}: refId={img.RefId}, Page {img.PageNumber}, KnownCaption=\"{img.Caption}\"");
        }

        const string sysPrompt =
            "You are a high-precision OCR, code/table/formula transcriber, and visual classifier. Distinguish images containing readable study content from plain photos. Never guess unreadable content. Return valid JSON only.";

        var now = DateTime.UtcNow;
        var active = providers
            .Where(p => !_cooldowns.TryGetValue("vis:" + p.Name, out var until) || until <= now)
            .ToList();
        if (active.Count == 0) active = providers;

        foreach (var provider in active)
        {
            for (var retry = 0; retry < 2; retry++)
            {
                try
                {
                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attemptCts.CancelAfter(TimeSpan.FromSeconds(15));
                    var (rawText, tokens) = provider.Kind.Equals("Gemini", StringComparison.OrdinalIgnoreCase)
                        ? await CallGeminiVisionAsync(provider, sysPrompt, manifest.ToString(), batch, attemptCts.Token)
                        : await CallOpenAiVisionAsync(provider, sysPrompt, manifest.ToString(), batch, attemptCts.Token);

                    var cleaned = StripMarkdownFences(rawText);
                    var parsed = TryParseVisionJson(cleaned);
                    if (parsed?.Items is null || parsed.Items.Count == 0)
                        break;

                    await LogUsageAsync(userId, provider.Name, ClampModel($"[vision] {provider.Model}"), tokens);

                    var mapped = new List<PdfImageTranscription>();
                    for (var i = 0; i < parsed.Items.Count; i++)
                    {
                        var item = parsed.Items[i];
                        var src = batch.FirstOrDefault(b => b.RefId.Equals(item.RefId, StringComparison.OrdinalIgnoreCase))
                                  ?? (item.Index >= 0 && item.Index < batch.Count ? batch[item.Index] : (i < batch.Count ? batch[i] : null));

                        if (src is null || string.IsNullOrWhiteSpace(item.Transcription))
                            continue;

                        var caption = !string.IsNullOrWhiteSpace(src.Caption) && !src.Caption.StartsWith("Figure/Diagram on Page", StringComparison.OrdinalIgnoreCase)
                            ? src.Caption
                            : item.Caption?.Trim();

                        var kind = string.IsNullOrWhiteSpace(item.Kind) ? "code" : item.Kind.Trim().ToLowerInvariant();
                        mapped.Add(new PdfImageTranscription(
                            src.RefId,
                            src.PageNumber,
                            src.IndexOnPage,
                            caption ?? src.Caption,
                            item.Transcription.Trim(),
                            item.HasText,
                            kind));
                    }

                    if (mapped.Count > 0)
                        return mapped;

                    break;
                }
                catch (Exception ex) when (ex is ProviderCallException or TaskCanceledException or HttpRequestException or JsonException)
                {
                    var isBurst429 = ex.Message.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase);
                    if (isBurst429 && retry == 0)
                    {
                        await Task.Delay(550, ct);
                        continue;
                    }

                    var isTransient = isBurst429
                        || ex.Message.Contains("HTTP 408", StringComparison.OrdinalIgnoreCase)
                        || ex.Message.Contains("HTTP 502", StringComparison.OrdinalIgnoreCase)
                        || ex.Message.Contains("HTTP 503", StringComparison.OrdinalIgnoreCase)
                        || ex.Message.Contains("HTTP 504", StringComparison.OrdinalIgnoreCase)
                        || ex is TaskCanceledException;

                    _cooldowns["vis:" + provider.Name] = DateTime.UtcNow.Add(
                        isTransient ? TimeSpan.FromSeconds(12) : TimeSpan.FromMinutes(Math.Max(1, cooldownMinutes)));
                    break;
                }
            }
        }

        return new List<PdfImageTranscription>();
    }

    private static VisionResponseJson? TryParseVisionJson(string cleaned)
    {
        try
        {
            return JsonSerializer.Deserialize<VisionResponseJson>(cleaned, JsonOpts);
        }
        catch
        {
            var start = cleaned.IndexOf('{');
            var end = cleaned.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                try
                {
                    return JsonSerializer.Deserialize<VisionResponseJson>(cleaned[start..(end + 1)], JsonOpts);
                }
                catch { }
            }
            return null;
        }
    }

    private async Task<(string Text, int Tokens)> CallGeminiVisionAsync(
        AiProviderConfig provider,
        string sysPrompt,
        string manifest,
        List<PdfEmbeddedImage> batch,
        CancellationToken ct)
    {
        var parts = new List<object> { new { text = manifest } };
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
        if (!doc.RootElement.TryGetProperty("candidates", out var cands) || cands.GetArrayLength() == 0
            || !cands[0].TryGetProperty("content", out var content)
            || !content.TryGetProperty("parts", out var resParts) || resParts.GetArrayLength() == 0
            || !resParts[0].TryGetProperty("text", out var textEl))
            throw new ProviderCallException("Empty Gemini Vision response.");
        var text = textEl.GetString() ?? "";

        var tokens = 0;
        if (doc.RootElement.TryGetProperty("usageMetadata", out var usage) &&
            usage.TryGetProperty("totalTokenCount", out var total))
            tokens = total.GetInt32();

        return (text, tokens);
    }

    private async Task<(string Text, int Tokens)> CallOpenAiVisionAsync(
        AiProviderConfig provider,
        string sysPrompt,
        string manifest,
        List<PdfEmbeddedImage> batch,
        CancellationToken ct)
    {
        var contentParts = new List<object> { new { type = "text", text = manifest } };
        foreach (var img in batch)
        {
            var dataUrl = $"data:{img.MimeType};base64,{Convert.ToBase64String(img.Bytes)}";
            contentParts.Add(new
            {
                type = "image_url",
                image_url = new { url = dataUrl }
            });
        }

        var client = _httpFactory.CreateClient("AiProvider");
        var useJsonMode = SupportsJsonObjectMode(provider);
        var payload = new Dictionary<string, object>
        {
            ["model"] = provider.Model,
            ["temperature"] = 0.1,
            ["max_tokens"] = 8192,
            ["messages"] = new object[]
            {
                new { role = "system", content = sysPrompt },
                new { role = "user", content = contentParts }
            }
        };
        if (useJsonMode)
            payload["response_format"] = new { type = "json_object" };

        using var req = new HttpRequestMessage(HttpMethod.Post, provider.Endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provider.ApiKey);
        using var res = await client.SendAsync(req, ct);
        var raw = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode && (int)res.StatusCode == 400 && useJsonMode)
        {
            _noJsonModeModels[provider.Model] = true;
            payload.Remove("response_format");
            using var retryReq = new HttpRequestMessage(HttpMethod.Post, provider.Endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            retryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provider.ApiKey);
            using var retryRes = await client.SendAsync(retryReq, ct);
            raw = await retryRes.Content.ReadAsStringAsync(ct);
            if (!retryRes.IsSuccessStatusCode)
                throw new ProviderCallException($"HTTP {(int)retryRes.StatusCode}: {Shorten(raw)}");
        }
        else if (!res.IsSuccessStatusCode)
        {
            throw new ProviderCallException($"HTTP {(int)res.StatusCode}: {Shorten(raw)}");
        }

        using var doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0
            || !choices[0].TryGetProperty("message", out var msg)
            || !msg.TryGetProperty("content", out var contentEl)
            || contentEl.ValueKind != JsonValueKind.String)
            throw new ProviderCallException("Empty OpenAI-compatible response.");
        var text = contentEl.GetString() ?? "";

        var tokens = 0;
        if (doc.RootElement.TryGetProperty("usage", out var usage) &&
            usage.TryGetProperty("total_tokens", out var total))
            tokens = total.GetInt32();

        return (text, tokens);
    }

    private async Task<(string Text, int Tokens)> CallGeminiAsync(
        AiProviderConfig p, string systemPrompt, IReadOnlyList<ChatTurn> history, string userPrompt,
        int maxOutTokens, bool disableThinking, CancellationToken ct)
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

        async Task<(bool Ok, int Status, string Raw)> SendAsync(bool withThinkingOff)
        {
            object genCfg = withThinkingOff
                ? new
                {
                    temperature = history.Count > 0 ? 0.45 : 0.2,
                    maxOutputTokens = maxOutTokens,
                    responseMimeType = "application/json",
                    thinkingConfig = new { thinkingBudget = 0 }
                }
                : new
                {
                    temperature = history.Count > 0 ? 0.45 : 0.2,
                    maxOutputTokens = maxOutTokens,
                    responseMimeType = "application/json"
                };

            var body = new
            {
                systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
                contents,
                generationConfig = genCfg
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            };
            using var res = await client.SendAsync(req, ct);
            var rawBody = await res.Content.ReadAsStringAsync(ct);
            return (res.IsSuccessStatusCode, (int)res.StatusCode, rawBody);
        }

        var useThinkingOff = disableThinking && !p.Model.Contains("lite", StringComparison.OrdinalIgnoreCase);
        var (ok, status, raw) = await SendAsync(withThinkingOff: useThinkingOff);
        if (!ok && status == 400 && useThinkingOff)
            (ok, status, raw) = await SendAsync(withThinkingOff: false);
        if (!ok)
            throw new ProviderCallException($"HTTP {status}: {Shorten(raw)}");

        using var doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty("candidates", out var cands) || cands.GetArrayLength() == 0
            || !cands[0].TryGetProperty("content", out var content)
            || !content.TryGetProperty("parts", out var parts) || parts.GetArrayLength() == 0
            || !parts[0].TryGetProperty("text", out var textEl))
            throw new ProviderCallException("Empty Gemini response (no text candidate).");
        var text = "";
        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True)
                continue;
            if (part.TryGetProperty("text", out var te))
                text += te.GetString() ?? "";
        }
        if (string.IsNullOrEmpty(text))
            text = textEl.GetString() ?? "";

        if (cands[0].TryGetProperty("finishReason", out var fr))
        {
            var frStr = fr.GetString();
            if (!string.IsNullOrEmpty(frStr) && !frStr.Equals("STOP", StringComparison.OrdinalIgnoreCase))
                Console.WriteLine($"[AI WARN] Gemini finishReason={frStr} model={p.Model}");
        }

        var tokens = 0;
        if (doc.RootElement.TryGetProperty("usageMetadata", out var usage) &&
            usage.TryGetProperty("totalTokenCount", out var total))
            tokens = total.GetInt32();

        return (text, tokens);
    }

    private bool SupportsJsonObjectMode(AiProviderConfig p)
    {
        if (_noJsonModeModels.ContainsKey(p.Model)) return false;
        if (p.Model.Contains("openrouter/free", StringComparison.OrdinalIgnoreCase)) return false;
        if (p.Model.Contains("gpt-oss", StringComparison.OrdinalIgnoreCase)) return false;
        if (p.Model.Contains("qwen3", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private async Task<(string Text, int Tokens)> CallOpenAiCompatibleAsync(
        AiProviderConfig p, string systemPrompt, IReadOnlyList<ChatTurn> history, string userPrompt, int maxOutTokens, CancellationToken ct)
    {
        var tryJson = SupportsJsonObjectMode(p);
        var (ok, status, raw) = await SendOpenAiRequestAsync(p, systemPrompt, history, userPrompt, maxOutTokens, useJsonMode: tryJson, includeMaxTokens: true, ct);
        if (!ok && status == 400 && tryJson)
        {
            _noJsonModeModels[p.Model] = true;
            (ok, status, raw) = await SendOpenAiRequestAsync(p, systemPrompt, history, userPrompt, maxOutTokens, useJsonMode: false, includeMaxTokens: true, ct);
        }

        if (!ok)
            throw new ProviderCallException($"HTTP {status}: {Shorten(raw)}");

        using var doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0
            || !choices[0].TryGetProperty("message", out var msg)
            || !msg.TryGetProperty("content", out var contentEl)
            || contentEl.ValueKind != JsonValueKind.String)
            throw new ProviderCallException("Empty OpenAI-compatible response.");
        var text = contentEl.GetString() ?? "";

        var tokens = 0;
        if (doc.RootElement.TryGetProperty("usage", out var usage) &&
            usage.TryGetProperty("total_tokens", out var total))
            tokens = total.GetInt32();

        return (text, tokens);
    }

    private async Task<(bool Ok, int Status, string Raw)> SendOpenAiRequestAsync(
        AiProviderConfig p, string systemPrompt, IReadOnlyList<ChatTurn> history, string userPrompt,
        int maxOutTokens, bool useJsonMode, bool includeMaxTokens, CancellationToken ct)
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

        var payload = new Dictionary<string, object>
        {
            ["model"] = p.Model,
            ["temperature"] = temp,
            ["messages"] = messages
        };
        if (includeMaxTokens) payload["max_tokens"] = maxOutTokens;
        if (useJsonMode) payload["response_format"] = new { type = "json_object" };
        if (p.Model.Contains("gpt-oss", StringComparison.OrdinalIgnoreCase))
            payload["reasoning_effort"] = "low";
        object body = payload;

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
            if (user is not null && user.IsGuestAccount)
                user.LastActivity = onlineNow;
        }

        await db.SaveChangesAsync();
    }

    private static string ClampModel(string s) => s.Length > 100 ? s[..100] : s;

    private static string StripMarkdownFences(string s)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(
            s ?? "", @"<think>[\s\S]*?</think>", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        if (t.StartsWith("```"))
        {
            var firstNewline = t.IndexOf('\n');
            if (firstNewline >= 0) t = t[(firstNewline + 1)..];
            if (t.EndsWith("```")) t = t[..^3];
            return t.Trim();
        }
        var fenceMatch = System.Text.RegularExpressions.Regex.Match(
            t, @"```(?:json)?\s*\r?\n([\s\S]*?)```", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (fenceMatch.Success)
        {
            var inner = fenceMatch.Groups[1].Value.Trim();
            if (inner.StartsWith('{') || inner.StartsWith('['))
                return inner;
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
        public string? RefId { get; set; }
        public int Index { get; set; }
        public bool HasText { get; set; } = true;
        public string? Kind { get; set; }
        public string? Caption { get; set; }
        public string? Transcription { get; set; }
    }
}