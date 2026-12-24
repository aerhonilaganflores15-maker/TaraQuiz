using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace TaraQuiz.Services;

public sealed record WebSnippet(string Title, string Url, string Content, string Domain);

public sealed record WebSearchResult(
    bool Ok,
    bool UsedCache,
    string Answer,
    List<WebSnippet> Snippets,
    string? Error = null);

public sealed class WebSearchService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);
    private const int MaxCacheEntries = 400;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly Regex LiveCueRegex = new(
        @"\b(ceo|cto|cfo|founder|president|prime\s+minister|current|latest|newest|recent|today|now|this\s+year|breaking|news|price|stock|release|released|launch|launched|update|updated|version|patch|score|winner|election|sino\s+ang|bagong|ngayon|kasalukuyan|202[4-9]|203\d)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IHttpClientFactory _httpFactory;
    private readonly IOptionsMonitor<AiSettings> _options;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    public WebSearchService(IHttpClientFactory httpFactory, IOptionsMonitor<AiSettings> options)
    {
        _httpFactory = httpFactory;
        _options = options;
        Console.WriteLine($"[WEB] Tavily configured: {IsConfigured}");
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.CurrentValue.WebSearchApiKey);

    public bool NeedsLiveSearch(string text)
    {
        var t = (text ?? "").Trim();
        if (t.Length < 4 || t.Length > 400) return false;
        // Skip code/debug prompts — those don't need web search
        if (t.Contains("find(") || t.Contains("SELECT ", StringComparison.OrdinalIgnoreCase) || t.Contains("```"))
            return false;
        return LiveCueRegex.IsMatch(t);
    }

    public async Task<WebSearchResult> SearchAsync(string query, int maxResults = 4, CancellationToken ct = default)
    {
        var apiKey = (_options.CurrentValue.WebSearchApiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            return new(false, false, "", new(), "Web search API key not configured.");

        var cleanQuery = NormalizeQuery(query);
        if (cleanQuery.Length < 2)
            return new(false, false, "", new(), "Query too short.");

        var cacheKey = cleanQuery.ToLowerInvariant();
        if (_cache.TryGetValue(cacheKey, out var hit) && hit.ExpiresUtc > DateTime.UtcNow)
            return hit.Result with { UsedCache = true };

        PruneCacheIfNeeded();

        try
        {
            var client = _httpFactory.CreateClient("WebSearch");
            var payload = new
            {
                api_key = apiKey,
                query = cleanQuery,
                search_depth = "basic",
                max_results = Math.Clamp(maxResults, 1, 6),
                include_answer = true
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.tavily.com/search")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };

            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                Console.WriteLine($"[WEB WARN] Tavily HTTP {(int)res.StatusCode}");
                return new(false, false, "", new(), $"HTTP {(int)res.StatusCode}");
            }

            var raw = await res.Content.ReadAsStringAsync(ct);
            var parsed = JsonSerializer.Deserialize<TavilyResponse>(raw, JsonOpts);
            var snippets = new List<WebSnippet>();

            if (parsed?.Results is not null)
            {
                foreach (var r in parsed.Results)
                {
                    var safeUrl = SafeHttpUrl(r.Url);
                    var content = (r.Content ?? "").Trim();
                    if (content.Length == 0 || safeUrl.Length == 0) continue;
                    if (content.Length > 420) content = content[..420] + "...";

                    var domain = GetDomain(safeUrl);
                    var title = string.IsNullOrWhiteSpace(r.Title) ? domain : r.Title.Trim();
                    snippets.Add(new WebSnippet(title, safeUrl, content, domain));
                }
            }

            var answer = (parsed?.Answer ?? "").Trim();
            if (answer.Length > 600) answer = answer[..600] + "...";

            var result = new WebSearchResult(
                Ok: snippets.Count > 0 || answer.Length > 0,
                UsedCache: false,
                Answer: answer,
                Snippets: snippets);

            if (result.Ok)
                _cache[cacheKey] = new CacheEntry(result, DateTime.UtcNow + CacheTtl);

            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WEB WARN] Tavily failed: {ex.GetType().Name}");
            return new(false, false, "", new(), "Web search unavailable.");
        }
    }

    public static string BuildContextBlock(WebSearchResult r)
    {
        if (!r.Ok) return "";
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(r.Answer))
            sb.AppendLine($"Quick summary: {r.Answer}");
        for (var i = 0; i < r.Snippets.Count; i++)
        {
            var s = r.Snippets[i];
            sb.AppendLine($"[{i + 1}] {s.Title} ({s.Domain}) — {s.Content}");
        }
        return sb.ToString().Trim();
    }

    private static string NormalizeQuery(string raw)
    {
        var s = Regex.Replace((raw ?? "").Trim(), @"\s+", " ");
        return s.Length > 240 ? s[..240] : s;
    }

    private static string SafeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            ? uri.ToString()
            : "";
    }

    private static string GetDomain(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                ? uri.Host[4..]
                : uri.Host;
        return url;
    }

    private void PruneCacheIfNeeded()
    {
        if (_cache.Count < MaxCacheEntries) return;
        var now = DateTime.UtcNow;
        foreach (var kv in _cache)
        {
            if (kv.Value.ExpiresUtc <= now)
                _cache.TryRemove(kv.Key, out _);
        }
        if (_cache.Count >= MaxCacheEntries)
            _cache.Clear();
    }

    private sealed record CacheEntry(WebSearchResult Result, DateTime ExpiresUtc);

    private sealed class TavilyResponse
    {
        [JsonPropertyName("answer")] public string? Answer { get; set; }
        [JsonPropertyName("results")] public List<TavilyItem>? Results { get; set; }
    }

    private sealed class TavilyItem
    {
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("content")] public string? Content { get; set; }
    }
}