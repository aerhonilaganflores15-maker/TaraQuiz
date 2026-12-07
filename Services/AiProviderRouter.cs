using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TaraQuiz.Data;
using TaraQuiz.Models;

namespace TaraQuiz.Services;

public sealed class AiSettings
{
    public int MaxUploadMb { get; set; } = 10;
    public int DailyUploadLimit { get; set; } = 5;
    public int MaxBatchesPerUpload { get; set; } = 8;
    public int MinQuestionsPerBatch { get; set; } = 10;
    public int MaxQuestionsPerBatch { get; set; } = 15;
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

public sealed record AiCallResult(bool Ok, string Json, string Provider, string Model, int TokensUsed, string? Error);

public sealed class AiProviderRouter
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly IOptionsMonitor<AiSettings> _options;
    private readonly IServiceScopeFactory _scopes;
    private readonly ConcurrentDictionary<string, DateTime> _cooldowns = new();

    public AiProviderRouter(
        IHttpClientFactory httpFactory,
        IOptionsMonitor<AiSettings> options,
        IServiceScopeFactory scopes)
    {
        _httpFactory = httpFactory;
        _options = options;
        _scopes = scopes;
    }

    public async Task<AiCallResult> CompleteJsonAsync(
        string? userId,
        string systemPrompt,
        string userPrompt,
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
                    ? await CallGeminiAsync(provider, systemPrompt, userPrompt, ct)
                    : await CallOpenAiCompatibleAsync(provider, systemPrompt, userPrompt, ct);

                var cleaned = StripMarkdownFences(json);
                await LogUsageAsync(userId, provider.Name, provider.Model, tokens);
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

    private async Task<(string Text, int Tokens)> CallGeminiAsync(
        AiProviderConfig p, string systemPrompt, string userPrompt, CancellationToken ct)
    {
        var client = _httpFactory.CreateClient("AiProvider");
        var url = $"{p.Endpoint.TrimEnd('/')}/models/{p.Model}:generateContent?key={Uri.EscapeDataString(p.ApiKey)}";

        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
            contents = new[]
            {
                new { role = "user", parts = new[] { new { text = userPrompt } } }
            },
            generationConfig = new
            {
                temperature = 0.2,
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
        AiProviderConfig p, string systemPrompt, string userPrompt, CancellationToken ct)
    {
        var (ok, status, raw) = await SendOpenAiRequestAsync(p, systemPrompt, userPrompt, useJsonMode: true, ct);

        // Some free models (like OpenRouter :free) reject response_format with HTTP 400 — retry without it.
        if (!ok && status == 400)
            (ok, status, raw) = await SendOpenAiRequestAsync(p, systemPrompt, userPrompt, useJsonMode: false, ct);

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
        AiProviderConfig p, string systemPrompt, string userPrompt, bool useJsonMode, CancellationToken ct)
    {
        var client = _httpFactory.CreateClient("AiProvider");

        object body = useJsonMode
            ? new
            {
                model = p.Model,
                temperature = 0.2,
                response_format = new { type = "json_object" },
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt }
                }
            }
            : new
            {
                model = p.Model,
                temperature = 0.2,
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt }
                }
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
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.AiUsageLogs.Add(new AiUsageLog
        {
            UserId = userId,
            Provider = provider,
            Model = model,
            TokensUsed = tokens,
            Cost = 0m,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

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
}