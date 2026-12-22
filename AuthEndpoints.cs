using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using TaraQuiz.Data;
using TaraQuiz.Services;

namespace TaraQuiz;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/auth");

        // ---------------- SIGN IN ----------------
        group.MapPost("/login", async (
            HttpContext ctx,
            [FromForm] string? email,
            [FromForm] string? password,
            [FromForm] string? returnUrl,
            SignInManager<ApplicationUser> signInManager,
            UserManager<ApplicationUser> userManager) =>
        {
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
                return Fail("signin", "invalid", returnUrl);

            var user = await userManager.FindByEmailAsync(email.Trim());
            if (user is null)
                return Fail("signin", "invalid", returnUrl);

            var result = await signInManager.PasswordSignInAsync(
                user, password, isPersistent: true, lockoutOnFailure: true);

            if (result.IsLockedOut) return Fail("signin", "locked", returnUrl);
            if (!result.Succeeded) return Fail("signin", "invalid", returnUrl);

            // Keep the language the person just picked. If there is none, use the one saved in the account.
            if (!ctx.Request.Cookies.ContainsKey(Localizer.CookieName))
                Localizer.WriteCookie(ctx, Localizer.Normalize(user.PreferredLanguage));

            // A guest who already answered the onboarding does not need to answer it again.
            if (!user.OnboardingCompleted)
                await ApplyGuestAsync(ctx, user, userManager);

            var target = user.OnboardingCompleted
                ? UrlHelpers.Safe(returnUrl, "/home")
                : "/welcome";

            return Results.Redirect(target);
        });

        // ---------------- SIGN UP ----------------
        group.MapPost("/register", async (
            HttpContext ctx,
            [FromForm] string? email,
            [FromForm] string? password,
            SignInManager<ApplicationUser> signInManager,
            UserManager<ApplicationUser> userManager) =>
        {
            var cleanEmail = email?.Trim();
            if (!IsValidEmail(cleanEmail)) return Fail("signup", "email", null);

            if (string.IsNullOrEmpty(password)) return Fail("signup", "weak", null);

            var lang = Localizer.Normalize(ctx.Request.Cookies[Localizer.CookieName]);

            // If currently browsing as a Guest, upgrade that guest account in-place
            // so all quizzes, attempts, and TaraOwl history are preserved.
            var currentGuest = ctx.User.Identity?.IsAuthenticated == true
                ? await userManager.GetUserAsync(ctx.User)
                : null;

            if (currentGuest is not null && currentGuest.IsGuestAccount)
            {
                foreach (var validator in userManager.PasswordValidators)
                {
                    var vr = await validator.ValidateAsync(userManager, currentGuest, password);
                    if (!vr.Succeeded)
                        return Fail("signup", "weak", null);
                }

                var existingEmail = await userManager.FindByEmailAsync(cleanEmail!);
                if (existingEmail is not null)
                    return Fail("signup", "duplicate", null);

                if (string.IsNullOrEmpty(currentGuest.PasswordHash))
                {
                    var pwRes = await userManager.AddPasswordAsync(currentGuest, password);
                    if (!pwRes.Succeeded)
                        return Fail("signup", pwRes.Errors.Any(e => e.Code.StartsWith("Password")) ? "weak" : "generic", null);
                }

                currentGuest.UserName = cleanEmail;
                currentGuest.Email = cleanEmail;
                currentGuest.IsGuestAccount = false;
                currentGuest.PreferredLanguage = Localizer.ToStored(lang);

                var updRes = await userManager.UpdateAsync(currentGuest);
                if (!updRes.Succeeded)
                {
                    var dup = updRes.Errors.Any(e => e.Code == "DuplicateUserName" || e.Code == "DuplicateEmail");
                    return Fail("signup", dup ? "duplicate" : "generic", null);
                }

                await signInManager.SignInAsync(currentGuest, isPersistent: true);
                return Results.Redirect("/home");
            }

            var user = new ApplicationUser
            {
                UserName = cleanEmail,
                Email = cleanEmail,
                PreferredLanguage = Localizer.ToStored(lang),
                LastActivity = DateTime.UtcNow,
                StreakDays = 0
            };

            var result = await userManager.CreateAsync(user, password);
            if (!result.Succeeded)
            {
                var duplicate = result.Errors.Any(e => e.Code == "DuplicateUserName" || e.Code == "DuplicateEmail");
                var weak = result.Errors.Any(e => e.Code.StartsWith("Password"));
                return Fail("signup", duplicate ? "duplicate" : weak ? "weak" : "generic", null);
            }

            await signInManager.SignInAsync(user, isPersistent: true);

            // If this person already answered the onboarding as a guest, use those answers.
            var merged = await ApplyGuestAsync(ctx, user, userManager);
            return Results.Redirect(merged ? "/home" : "/welcome");
        });

        // ---------------- SIGN OUT ----------------
        group.MapPost("/logout", async (SignInManager<ApplicationUser> signInManager) =>
        {
            await signInManager.SignOutAsync();
            return Results.Redirect("/");
        });

        // ---------------- FORGOT PASSWORD ----------------
        group.MapPost("/forgot", async (
            HttpContext ctx,
            [FromForm] string? email,
            UserManager<ApplicationUser> userManager,
            EmailSender mail,
            IConfiguration config) =>
        {
            var cleanEmail = email?.Trim();

            if (IsValidEmail(cleanEmail))
            {
                var user = await userManager.FindByEmailAsync(cleanEmail!);
                if (user is not null)
                {
                    var token = await userManager.GeneratePasswordResetTokenAsync(user);
                    var encoded = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
                    var baseUrl = (config["App:BaseUrl"] ?? $"{ctx.Request.Scheme}://{ctx.Request.Host}").TrimEnd('/');
                    var link = $"{baseUrl}/reset-password?email={Uri.EscapeDataString(cleanEmail!)}&token={encoded}";

                    var lang = Localizer.Normalize(user.PreferredLanguage);
                    await mail.SendAsync(
                        cleanEmail!,
                        Strings.Get("email.reset.subject", lang),
                        BuildResetEmail(lang, link),
                        link);
                }
            }

            // Always the same answer, so nobody can use this form to find out which emails have accounts.
            return Results.Redirect("/forgot-password?sent=1");
        });

        // ---------------- RESET PASSWORD ----------------
        group.MapPost("/reset", async (
            [FromForm] string? email,
            [FromForm] string? token,
            [FromForm] string? password,
            [FromForm] string? confirm,
            UserManager<ApplicationUser> userManager) =>
        {
            IResult Back(string code) => Results.Redirect(
                $"/reset-password?email={Uri.EscapeDataString(email ?? "")}&token={Uri.EscapeDataString(token ?? "")}&error={code}");

            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(token))
                return Back("invalid");

            if (string.IsNullOrEmpty(password) || password != confirm)
                return Back("mismatch");

            string rawToken;
            try
            {
                rawToken = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token));
            }
            catch (FormatException)
            {
                return Back("invalid");
            }

            var user = await userManager.FindByEmailAsync(email.Trim());
            if (user is null) return Back("invalid");

            var result = await userManager.ResetPasswordAsync(user, rawToken, password);
            if (result.Succeeded)
                return Results.Redirect("/auth?mode=signin&reset=1");

            return Back(result.Errors.Any(e => e.Code.StartsWith("Password")) ? "weak" : "invalid");
        });

        // ---------------- GUEST: CLEAR & CHECK (used by wwwroot/js/guest-tab.js) ----------------
        // Wipes guest session when opened in another tab or after 1h idle, leaving real accounts untouched.
        app.MapPost("/guest/clear", async (
            HttpContext ctx,
            SignInManager<ApplicationUser> signInManager,
            UserManager<ApplicationUser> userManager) =>
        {
            var cleared = false;

            if (ctx.User.Identity?.IsAuthenticated == true)
            {
                var user = await userManager.GetUserAsync(ctx.User);
                if (user is not null && user.IsGuestAccount)
                {
                    await signInManager.SignOutAsync();
                    cleared = true;
                }
                else if (user is null || ctx.User.HasClaim("tq_guest", "1"))
                {
                    await signInManager.SignOutAsync();
                    cleared = true;
                }
            }

            if (GuestCookie.Read(ctx) is not null)
            {
                GuestCookie.Clear(ctx);
                cleared = true;
            }

            return Results.Text(cleared ? "1" : "0");
        }).DisableAntiforgery();

        app.MapGet("/guest/alive", async (
            HttpContext ctx,
            UserManager<ApplicationUser> userManager) =>
        {
            ctx.Response.Headers.CacheControl = "no-store, no-cache";

            if (ctx.User.Identity?.IsAuthenticated == true)
            {
                var user = await userManager.GetUserAsync(ctx.User);
                if (user is not null && user.IsGuestAccount)
                    return Results.Text(user.Id);
            }

            return Results.Text(GuestCookie.Read(ctx) is not null ? "legacy" : "");
        });
    }

    // Goes back to the sign in / sign up page and shows an error (the page turns the code into a message).
    private static IResult Fail(string mode, string code, string? returnUrl)
    {
        var url = $"/auth?mode={mode}&error={code}";
        var safe = UrlHelpers.Safe(returnUrl, "");
        if (safe.Length > 0) url += $"&returnUrl={Uri.EscapeDataString(safe)}";
        return Results.Redirect(url);
    }

    private static bool IsValidEmail(string? email) =>
        !string.IsNullOrWhiteSpace(email)
        && System.Net.Mail.MailAddress.TryCreate(email, out var parsed)
        && parsed.Address == email;

    /// <summary>
    /// If the person answered the onboarding as a guest before signing up, copy those answers to the new account.
    /// Returns true when the account is now fully set up.
    /// </summary>
    private static async Task<bool> ApplyGuestAsync(HttpContext ctx, ApplicationUser user, UserManager<ApplicationUser> users)
    {
        if (user.OnboardingCompleted) return true;

        var guest = GuestCookie.Read(ctx);
        if (guest?.Nickname is null) return false;

        var nickname = guest.Nickname;
        var taken = await users.Users.AnyAsync(u => u.Nickname == nickname && u.Id != user.Id);
        if (taken)
            nickname = nickname[..Math.Min(nickname.Length, 16)] + Random.Shared.Next(100, 999);

        user.Nickname = nickname;
        user.EducationLevel = guest.EducationLevel;
        user.GradeOrYear = guest.GradeOrYear;
        user.Purposes = guest.Purposes;
        user.Interests = guest.Interests;
        user.Referral = guest.Referral;
        user.OnboardingCompleted = true;

        try
        {
            var result = await users.UpdateAsync(user);
            if (!result.Succeeded)
            {
                user.OnboardingCompleted = false;
                return false;
            }
        }
        catch (DbUpdateException)
        {
            user.OnboardingCompleted = false;
            return false;
        }

        GuestCookie.Clear(ctx);
        return true;
    }

    private static string BuildResetEmail(string lang, string link)
    {
        var safeLink = System.Net.WebUtility.HtmlEncode(link);
        var body = System.Net.WebUtility.HtmlEncode(Strings.Get("email.reset.body", lang));
        var cta = System.Net.WebUtility.HtmlEncode(Strings.Get("email.reset.cta", lang));
        var title = lang == "ph" ? "I-reset ang iyong password" : "Reset your password";
        var ignoreText = lang == "ph"
            ? "Kung hindi ikaw ang nag-request nito, puwede mong balewalain ang email na ito."
            : "If you didn't request this, you can safely ignore this email.";

        return $@"<!DOCTYPE html>
<html lang=""{lang}"">
<head>
  <meta charset=""UTF-8"" />
  <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"" />
</head>
<body style=""margin:0;padding:0;background-color:#f4faf8;font-family:'Segoe UI',Arial,sans-serif;color:#102a2a;"">
  <table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""background-color:#f4faf8;padding:32px 16px;"">
    <tr>
      <td align=""center"">
        <table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""max-width:500px;background-color:#ffffff;border:1px solid #dcebe7;border-radius:24px;overflow:hidden;box-shadow:0 12px 30px rgba(16,42,42,0.08);"">
          <tr>
            <td style=""height:6px;background:linear-gradient(90deg,#0f766e,#f97316);font-size:0;line-height:0;"">&nbsp;</td>
          </tr>
          <tr>
            <td align=""center"" style=""padding:34px 28px 30px;text-align:center;"">
              <div style=""font-size:24px;font-weight:900;color:#102a2a;margin-bottom:16px;"">
                🦉 Tara<span style=""color:#f97316;"">Quiz</span>
              </div>
              <div style=""width:60px;height:60px;line-height:60px;border-radius:16px;background-color:#e6f4f1;font-size:28px;margin:0 auto 16px;"">
                🔐
              </div>
              <h1 style=""margin:0 0 10px;font-size:21px;font-weight:800;color:#102a2a;"">{title}</h1>
              <p style=""margin:0 0 24px;font-size:15px;line-height:1.55;color:#4a5568;max-width:390px;"">
                {body}
              </p>
              <table role=""presentation"" cellpadding=""0"" cellspacing=""0"" style=""margin:0 auto 22px;"">
                <tr>
                  <td align=""center"" bgcolor=""#0f766e"" style=""border-radius:12px;"">
                    <a href=""{safeLink}"" target=""_blank""
                       style=""display:inline-block;padding:14px 30px;font-size:15px;font-weight:700;color:#ffffff;text-decoration:none;border-radius:12px;background-color:#0f766e;"">
                      {cta}
                    </a>
                  </td>
                </tr>
              </table>
              <p style=""margin:0;font-size:12.5px;line-height:1.5;color:#64748b;"">
                {ignoreText}
              </p>
            </td>
          </tr>
          <tr>
            <td align=""center"" style=""background-color:#f4faf8;border-top:1px solid #dcebe7;padding:14px 20px;text-align:center;font-size:12px;color:#64748b;"">
              &copy; 2026 <strong>TaraQuiz</strong>
            </td>
          </tr>
        </table>
      </td>
    </tr>
  </table>
</body>
</html>";
    }
}