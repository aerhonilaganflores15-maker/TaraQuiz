using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using D = DocumentFormat.OpenXml.Drawing;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace TaraQuiz.Services;

public sealed record ExtractedSourceResult(
    string Text,
    int SectionCount,
    string SourceLabel,
    string? Error = null);

public sealed record ParsedFlashcard(string Term, string Definition);

public static class UniversalSourceExtractor
{
    private const long MaxFetchBytes = 2 * 1024 * 1024; // 2 MB cap
    private static readonly Regex ScriptStyleRx = new(
        @"<(script|style|noscript|svg|header|footer|nav)\b[^>]*>.*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex HtmlTagRx = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRx = new(@"[ \t]{2,}", RegexOptions.Compiled);

    /// <summary>Extracts paragraph &amp; table text from a .docx stream.</summary>
    public static ExtractedSourceResult ExtractDocx(Stream stream, string fileName)
    {
        try
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            ms.Position = 0;

            using var doc = WordprocessingDocument.Open(ms, false);
            var body = doc.MainDocumentPart?.Document?.Body;
            if (body is null)
                return new("", 0, fileName, "Empty Word document.");

            var sb = new StringBuilder();
            int blocks = 0;
            foreach (var p in body.Descendants<W.Paragraph>())
            {
                var line = string.Concat(p.Descendants<W.Text>().Select(t => t.Text)).Trim();
                if (line.Length == 0) continue;
                sb.AppendLine(line);
                blocks++;
            }

            return new(sb.ToString().Trim(), blocks, fileName);
        }
        catch (Exception ex)
        {
            return new("", 0, fileName, $"Could not read DOCX: {ex.Message}");
        }
    }

    /// <summary>Extracts slide titles, body text, and speaker notes from a .pptx stream.</summary>
    public static ExtractedSourceResult ExtractPptx(Stream stream, string fileName)
    {
        try
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            ms.Position = 0;

            using var ppt = PresentationDocument.Open(ms, false);
            var presPart = ppt.PresentationPart;
            var slideIds = presPart?.Presentation?.SlideIdList?.Elements<DocumentFormat.OpenXml.Presentation.SlideId>().ToList();
            if (presPart is null || slideIds is null || slideIds.Count == 0)
                return new("", 0, fileName, "No slides found in PowerPoint file.");

            var sb = new StringBuilder();
            int slideNum = 0;

            foreach (var sid in slideIds)
            {
                if (sid.RelationshipId?.Value is null) continue;
                if (presPart.GetPartById(sid.RelationshipId.Value) is not SlidePart slidePart) continue;

                slideNum++;
                var lines = slidePart.Slide?
                    .Descendants<D.Paragraph>()
                    .Select(p => string.Concat(p.Descendants<D.Text>().Select(t => t.Text)).Trim())
                    .Where(t => t.Length > 0)
                    .ToList() ?? [];

                var notes = slidePart.NotesSlidePart?.NotesSlide?
                    .Descendants<D.Paragraph>()
                    .Select(p => string.Concat(p.Descendants<D.Text>().Select(t => t.Text)).Trim())
                    .Where(t => t.Length > 0)
                    .ToList() ?? [];

                if (lines.Count == 0 && notes.Count == 0) continue;

                sb.AppendLine($"[Slide {slideNum}]");
                foreach (var l in lines) sb.AppendLine(l);
                if (notes.Count > 0)
                {
                    sb.AppendLine("Notes: " + string.Join(" ", notes));
                }
                sb.AppendLine();
            }

            return new(sb.ToString().Trim(), slideNum, fileName);
        }
        catch (Exception ex)
        {
            return new("", 0, fileName, $"Could not read PPTX: {ex.Message}");
        }
    }

    /// <summary>SSRF-hardened web page fetch (blocks localhost, private LAN, metadata IPs, non-HTTP/S).</summary>
    public static async Task<ExtractedSourceResult> FetchUrlSafeAsync(string rawUrl, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new("", 0, rawUrl, "Only valid http:// or https:// links are allowed.");
        }

        if (!await IsPublicHostAsync(uri.Host, ct))
            return new("", 0, uri.Host, "Blocked unsafe or private network address.");

        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("TaraQuizBot/1.0 (+StudyAssistant)");

        try
        {
            var currentUri = uri;
            HttpResponseMessage? resp = null;

            for (int hop = 0; hop < 3; hop++)
            {
                resp?.Dispose();
                resp = await http.GetAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, ct);

                if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is not null)
                {
                    var next = resp.Headers.Location.IsAbsoluteUri
                        ? resp.Headers.Location
                        : new Uri(currentUri, resp.Headers.Location);
                    if ((next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps) ||
                        !await IsPublicHostAsync(next.Host, ct))
                    {
                        return new("", 0, next.Host, "Redirect target blocked for security.");
                    }
                    currentUri = next;
                    continue;
                }
                break;
            }

            if (resp is null || !resp.IsSuccessStatusCode)
                return new("", 0, uri.Host, $"Could not fetch page ({resp?.StatusCode}). Paste the text directly instead.");

            await using var bodyStream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buf = new byte[16384];
            long total = 0;
            int read;
            while ((read = await bodyStream.ReadAsync(buf, ct)) > 0)
            {
                total += read;
                if (total > MaxFetchBytes) break;
                ms.Write(buf, 0, read);
            }

            var html = Encoding.UTF8.GetString(ms.ToArray());
            var cleaned = ScriptStyleRx.Replace(html, " ");
            cleaned = HtmlTagRx.Replace(cleaned, "\n");
            cleaned = WebUtility.HtmlDecode(cleaned);
            var lines = cleaned
                .Split('\n')
                .Select(l => WhitespaceRx.Replace(l.Trim(), " "))
                .Where(l => l.Length >= 3);

            var text = string.Join("\n", lines);
            return text.Length < 40
                ? new("", 0, uri.Host, "Too little readable text on that page. Please paste the notes directly.")
                : new(text, 1, currentUri.Host);
        }
        catch (Exception)
        {
            return new("", 0, uri.Host, "Link fetch timed out or failed. Paste the text directly instead.");
        }
    }

    /// <summary>Parses Quizlet/Anki TSV, CSV, or "Term - Definition" text into flashcards.</summary>
    public static List<ParsedFlashcard> ParseFlashcards(string rawText)
    {
        var cards = new List<ParsedFlashcard>();
        foreach (var rawLine in rawText.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length < 3) continue;

            string? term = null, def = null;

            if (line.Contains('\t'))
            {
                var parts = line.Split('\t', 2);
                term = parts[0].Trim();
                def = parts[1].Trim();
            }
            else if (line.Contains(','))
            {
                var parts = SplitCsvTwoColumns(line);
                if (parts is not null) (term, def) = parts.Value;
            }
            else if (line.Contains(" - "))
            {
                var parts = line.Split(" - ", 2);
                term = parts[0].Trim();
                def = parts[1].Trim();
            }
            else if (line.Contains(':'))
            {
                var parts = line.Split(':', 2);
                term = parts[0].Trim();
                def = parts[1].Trim();
            }

            if (!string.IsNullOrWhiteSpace(term) && !string.IsNullOrWhiteSpace(def))
                cards.Add(new ParsedFlashcard(term, def));
        }
        return cards;
    }

    private static (string, string)? SplitCsvTwoColumns(string line)
    {
        if (!line.StartsWith('"'))
        {
            var p = line.Split(',', 2);
            return p.Length == 2 ? (p[0].Trim(), p[1].Trim().Trim('"')) : null;
        }
        int endQuote = line.IndexOf("\",", 1, StringComparison.Ordinal);
        if (endQuote < 0) return null;
        var first = line[1..endQuote].Replace("\"\"", "\"").Trim();
        var second = line[(endQuote + 2)..].Trim().Trim('"').Replace("\"\"", "\"");
        return (first, second);
    }

    private static async Task<bool> IsPublicHostAsync(string host, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var lower = host.Trim().ToLowerInvariant();
        if (lower is "localhost" || lower.EndsWith(".local") || lower.EndsWith(".internal"))
            return false;

        IPAddress[] addresses;
        if (IPAddress.TryParse(lower, out var ip))
            addresses = [ip];
        else
        {
            try { addresses = await Dns.GetHostAddressesAsync(lower, ct); }
            catch { return false; }
        }

        if (addresses.Length == 0) return false;
        foreach (var raw in addresses)
        {
            var addr = raw.IsIPv4MappedToIPv6 ? raw.MapToIPv4() : raw;
            if (IPAddress.IsLoopback(addr) || addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.IPv6Any))
                return false;

            if (addr.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = addr.GetAddressBytes();
                if (b[0] is 0 or 10 or 127 ||
                    (b[0] == 169 && b[1] == 254) ||
                    (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                    (b[0] == 192 && b[1] == 168) ||
                    b[0] >= 224)
                    return false;
            }
            else if (addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal || addr.IsIPv6Multicast ||
                     (addr.GetAddressBytes()[0] & 0xFE) == 0xFC)
            {
                return false;
            }
        }
        return true;
    }
}