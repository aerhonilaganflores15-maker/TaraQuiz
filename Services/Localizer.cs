namespace TaraQuiz.Services;

/// <summary>
/// Gives the current page its language ("en" or "ph") and the translated texts.
/// Use it in Razor like this:  @L["nav.features"]   (L is injected in _Imports.razor)
/// The language is saved in a cookie called tq_lang.
/// </summary>
public sealed class Localizer
{
    public const string CookieName = "tq_lang";

    public Localizer(IHttpContextAccessor http)
    {
        Lang = Normalize(http.HttpContext?.Request.Cookies[CookieName]);
    }

    public string Lang { get; }

    public bool IsFilipino => Lang == "ph";

    public string this[string key] => Strings.Get(key, Lang);

    public string Format(string key, params object[] args) => string.Format(this[key], args);

    /// <summary>Turns anything ("Filipino", "tl", "ph", "English", null...) into "ph" or "en".</summary>
    public static string Normalize(string? code)
    {
        var c = code?.Trim().ToLowerInvariant();
        return c is "ph" or "fil" or "filipino" or "tl" or "tagalog" ? "ph" : "en";
    }

    /// <summary>The text saved in the database (ApplicationUser.PreferredLanguage).</summary>
    public static string ToStored(string lang) => lang == "ph" ? "Filipino" : "English";

    public static void WriteCookie(HttpContext ctx, string lang)
    {
        ctx.Response.Cookies.Append(CookieName, Normalize(lang), new CookieOptions
        {
            Expires = DateTimeOffset.UtcNow.AddYears(1),
            HttpOnly = true,
            IsEssential = true,
            SameSite = SameSiteMode.Lax,
            Secure = ctx.Request.IsHttps
        });
    }
}
