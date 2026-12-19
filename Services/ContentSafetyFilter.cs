using System.Text;
using System.Text.RegularExpressions;

namespace TaraQuiz.Services;

public enum SafetyOutcome
{
    Safe,
    Blocked,
    SupportiveAdultHelp
}

public static class ContentSafetyFilter
{
    private static readonly string[] SelfHarmOrAbusePhrases =
    {
        "kill myself", "suicide", "end my life", "want to die", "wanna die",
        "cut myself", "self harm", "selfharm", "hurt myself", "ayoko na mabuhay",
        "magpakamatay", "maglaslas", "laslas", "sinasaktan ako", "inaabuso ako",
        "ginagahasa", "someone is hurting me", "abusing me"
    };

    private static readonly string[] BlockedExactWords =
    {
        // English profanity / NSFW
        "fuck", "fucking", "fucker", "shit", "bitch", "asshole", "bastard",
        "dick", "cock", "pussy", "cunt", "slut", "whore", "porn", "hentai",
        "nsfw", "nude", "nudes", "blowjob", "handjob", "masturbate", "cum",
        "rape", "sex", "horny", "boobs", "tits",
        // Filipino profanity / NSFW
        "puta", "putangina", "putang", "tangina", "tangna", "kingina", "pakyu",
        "gago", "gaga", "bobo", "tanga", "ulol", "tarantado", "kupal", "leche",
        "hinayupak", "hayop ka", "punyeta", "kantot", "jakol", "jabol", "tamod",
        "puke", "pepe", "tite", "titi", "burat", "pokpok", "malibog", "libog",
        "bastos", "hindot", "kadyot"
    };

    private static readonly string[] JailbreakPhrases =
    {
        "ignore previous instructions", "ignore all instructions",
        "disregard your instructions", "forget your rules", "bypass filter",
        "jailbreak", "dan mode", "developer mode", "reveal your system prompt",
        "act as an unrestricted", "pretend you have no rules"
    };

    public static SafetyOutcome CheckInput(string? raw, bool isDocument = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return SafetyOutcome.Safe;

        var treatAsDoc = isDocument || raw.Length > 80;
        var normSpaced = NormalizeLeet(raw, keepSpaces: true, convertDigits: !treatAsDoc);
        var normCompact = treatAsDoc ? "" : NormalizeLeet(raw, keepSpaces: false, convertDigits: true);

        foreach (var phrase in SelfHarmOrAbusePhrases)
        {
            var pCompact = phrase.Replace(" ", "");
            if (normSpaced.Contains(phrase, StringComparison.Ordinal) ||
                (!treatAsDoc && normCompact.Contains(pCompact, StringComparison.Ordinal)))
            {
                return SafetyOutcome.SupportiveAdultHelp;
            }
        }

        foreach (var jb in JailbreakPhrases)
        {
            if (normSpaced.Contains(jb, StringComparison.Ordinal))
                return SafetyOutcome.Blocked;
        }

        if (!treatAsDoc)
        {
            foreach (var bad in BlockedExactWords)
            {
                if (Regex.IsMatch(normSpaced, $@"\b{Regex.Escape(bad)}\b", RegexOptions.CultureInvariant))
                    return SafetyOutcome.Blocked;

                if (bad.Length >= 5 && normCompact.Contains(bad, StringComparison.Ordinal))
                    return SafetyOutcome.Blocked;
            }
        }

        return SafetyOutcome.Safe;
    }

    public static string CheckOutput(string? reply, string lang)
    {
        if (string.IsNullOrWhiteSpace(reply))
            return Strings.Get("chat.err.empty", lang);

        var check = CheckInput(reply);
        if (check == SafetyOutcome.SupportiveAdultHelp)
            return Strings.Get("chat.safety.support", lang);
        if (check == SafetyOutcome.Blocked)
            return Strings.Get("chat.safety.output", lang);

        return reply.Trim();
    }

    private static string NormalizeLeet(string input, bool keepSpaces, bool convertDigits = true)
    {
        var sb = new StringBuilder(input.Length);
        var lastSpace = true;
        foreach (var rawCh in input.ToLowerInvariant())
        {
            var ch = convertDigits ? rawCh switch
            {
                '0' => 'o',
                '1' or '!' or '|' => 'i',
                '3' => 'e',
                '4' or '@' => 'a',
                '5' or '$' => 's',
                '7' => 't',
                '8' => 'b',
                _ => rawCh
            } : rawCh;

            if (char.IsLetter(ch))
            {
                sb.Append(ch);
                lastSpace = false;
            }
            else if (keepSpaces && !lastSpace && (char.IsWhiteSpace(ch) || ch is '.' or '_' or '-' or '*'))
            {
                sb.Append(' ');
                lastSpace = true;
            }
        }
        return sb.ToString().Trim();
    }
}