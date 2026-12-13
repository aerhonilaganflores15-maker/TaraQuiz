using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaraQuiz.Data;
using TaraQuiz.Services;

namespace TaraQuiz;

public static class SettingsEndpoints
{
    public static void MapSettingsEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/settings");

        // ---------------- CHANGE PASSWORD, step 1: email a 6-digit code ----------------
        group.MapPost("/password/send", async (
            HttpContext ctx,
            UserManager<ApplicationUser> users,
            EmailSender mail,
            IConfiguration config,
            IHostEnvironment env) =>
        {
            var user = await users.GetUserAsync(ctx.User);
            if (user is null || string.IsNullOrWhiteSpace(user.Email)) return SignIn();

            var blocked = PasswordCodes.CanSend(user.Id);   // "wait" or "limit" or null
            if (blocked is not null) return Fail(blocked);

            var code = PasswordCodes.Issue(user.Id);
            var lang = Localizer.Normalize(user.PreferredLanguage);

            // EmailSender returns false when nothing was sent. The 4th value is what it writes in the
            // Output window when no email is set up yet, so while testing you can read the code there.
            var sent = await mail.SendAsync(
                user.Email,
                Strings.Get("email.code.subject", lang),
                BuildCodeEmail(lang, code),
                code);

            var emailIsSetUp = !string.IsNullOrWhiteSpace(config["Email:Host"]);
            if (!sent && (emailIsSetUp || !env.IsDevelopment()))
            {
                PasswordCodes.Clear(user.Id);
                return Fail("mail");
            }

            return Results.Redirect("/settings/password");
        });

        // ---------------- CHANGE PASSWORD, step 2: check the code ----------------
        group.MapPost("/password/verify", async (
            HttpContext ctx,
            [FromForm] string? code,
            UserManager<ApplicationUser> users) =>
        {
            var user = await users.GetUserAsync(ctx.User);
            if (user is null) return SignIn();

            return PasswordCodes.Verify(user.Id, code) switch
            {
                CodeCheck.Ok => Results.Redirect("/settings/password"),       // the page now shows step 3
                CodeCheck.Expired => Fail("expired"),
                CodeCheck.Locked => Fail("locked"),
                _ => Fail("code")
            };
        });

        // ---------------- CHANGE PASSWORD, step 3: the new password ----------------
        group.MapPost("/password/change", async (
            HttpContext ctx,
            [FromForm] string? password,
            [FromForm] string? confirm,
            UserManager<ApplicationUser> users,
            SignInManager<ApplicationUser> signIn) =>
        {
            var user = await users.GetUserAsync(ctx.User);
            if (user is null) return SignIn();

            // Nobody can skip the code: step 3 only works after step 2 was passed.
            if (!PasswordCodes.IsVerified(user.Id)) return Results.Redirect("/settings/password");

            if (string.IsNullOrEmpty(password) || password != confirm) return Fail("mismatch");

            // The new password must be different from the old one.
            if (await users.CheckPasswordAsync(user, password)) return Fail("same");

            var token = await users.GeneratePasswordResetTokenAsync(user);
            var result = await users.ResetPasswordAsync(user, token, password);   // also applies the password rules
            if (!result.Succeeded)
                return Fail(result.Errors.Any(e => e.Code.StartsWith("Password")) ? "weak" : "generic");

            PasswordCodes.Clear(user.Id);
            await signIn.RefreshSignInAsync(user);   // keep this person signed in on this device

            return Results.Redirect("/settings?pw=done");
        });
        // ---------------- FLOATING AI CHAT TOGGLE ----------------
        group.MapPost("/floating-ai", async (
            HttpContext ctx,
            [FromForm] string? show,
            UserManager<ApplicationUser> users) =>
        {
            var user = await users.GetUserAsync(ctx.User);
            if (user is null) return SignIn();

            user.ShowFloatingAi = show == "1" || string.Equals(show, "true", StringComparison.OrdinalIgnoreCase);
            await users.UpdateAsync(user);
            return Results.Redirect("/settings?ai=saved");
        });

        // ---------------- DAILY STUDY GOAL ----------------
        group.MapPost("/daily-goal", async (
            HttpContext ctx,
            [FromForm] int target,
            UserManager<ApplicationUser> users) =>
        {
            var user = await users.GetUserAsync(ctx.User);
            if (user is null) return SignIn();

            user.DailyGoalTarget = Math.Clamp(target, 5, 100);
            await users.UpdateAsync(user);
            return Results.Redirect("/settings?goal=saved");
        });

        // ---------------- EMAIL STUDY REMINDERS TOGGLE ----------------
        group.MapPost("/email-reminders", async (
            HttpContext ctx,
            [FromForm] string? enabled,
            UserManager<ApplicationUser> users) =>
        {
            var user = await users.GetUserAsync(ctx.User);
            if (user is null) return SignIn();

            user.EmailRemindersEnabled = enabled == "1" || string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase);
            await users.UpdateAsync(user);
            return Results.Redirect("/settings?rem=saved");
        });

        // ---------------- DELETE ACCOUNT ----------------
        group.MapPost("/delete", async (
            HttpContext ctx,
            [FromForm] string? password,
            UserManager<ApplicationUser> users,
            SignInManager<ApplicationUser> signIn,
            ApplicationDbContext db) =>
        {
            var user = await users.GetUserAsync(ctx.User);
            if (user is null) return SignIn();

            if (string.IsNullOrEmpty(password))
                return Results.Redirect("/settings?del=password#danger");

            var check = await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
            if (check.IsLockedOut) return Results.Redirect("/settings?del=locked#danger");
            if (!check.Succeeded) return Results.Redirect("/settings?del=password#danger");

            await using var tx = await db.Database.BeginTransactionAsync();

            // Topics and subjects are shared, so remember which ones this person used.
            var topicIds = await db.QuestionSets
                .Where(q => q.CreatedByUserId == user.Id && q.TopicId != null)
                .Select(q => q.TopicId!.Value)
                .Distinct()
                .ToListAsync();

            var subjectIds = await db.Topics
                .Where(t => topicIds.Contains(t.Id))
                .Select(t => t.SubjectId)
                .Distinct()
                .ToListAsync();

            // The quizzes (their questions and choices go with them). Attempts, answers, badges, etc. go with the account.
            await db.QuestionSets.Where(q => q.CreatedByUserId == user.Id).ExecuteDeleteAsync();

            // Clean up topics and subjects that nobody uses anymore.
            await db.Topics
                .Where(t => topicIds.Contains(t.Id) && !t.QuestionSets.Any())
                .ExecuteDeleteAsync();
            await db.Subjects
                .Where(s => subjectIds.Contains(s.Id) && !s.Topics.Any())
                .ExecuteDeleteAsync();

            var result = await users.DeleteAsync(user);
            if (!result.Succeeded)
            {
                await tx.RollbackAsync();
                return Results.Redirect("/settings?del=failed#danger");
            }

            await tx.CommitAsync();
            await signIn.SignOutAsync();
            return Results.Redirect("/?deleted=1");
        });
    }

    private static IResult SignIn() => Results.Redirect("/auth?mode=signin&returnUrl=%2Fsettings");

    private static IResult Fail(string error) => Results.Redirect($"/settings/password?err={error}");

    private static string BuildCodeEmail(string lang, string code)
    {
        var title = System.Net.WebUtility.HtmlEncode(Strings.Get("email.code.title", lang));
        var body = System.Net.WebUtility.HtmlEncode(Strings.Get("email.code.body", lang));
        var safeCode = System.Net.WebUtility.HtmlEncode(code);

        return $@"
<!DOCTYPE html>
<html lang=""{lang}"">
<head><meta charset=""UTF-8"" /><meta name=""viewport"" content=""width=device-width, initial-scale=1.0"" /></head>
<body style=""margin:0;padding:0;background-color:#f4faf8;font-family:'Segoe UI',Arial,sans-serif;color:#102a2a;"">
  <table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""background-color:#f4faf8;padding:32px 16px;"">
    <tr><td align=""center"">
      <table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""max-width:500px;background-color:#ffffff;border:1px solid #dcebe7;border-radius:24px;overflow:hidden;"">
        <tr><td style=""height:6px;background:linear-gradient(90deg,#0f766e,#f97316);font-size:0;line-height:0;"">&nbsp;</td></tr>
        <tr><td align=""center"" style=""padding:34px 28px 30px;text-align:center;"">
          <div style=""font-size:24px;font-weight:900;margin-bottom:16px;"">🦉 Tara<span style=""color:#f97316;"">Quiz</span></div>
          <h1 style=""margin:0 0 10px;font-size:21px;font-weight:800;"">{title}</h1>
          <p style=""margin:0 0 22px;font-size:15px;line-height:1.55;color:#4a5568;"">{body}</p>
          <div style=""display:inline-block;padding:14px 28px;border-radius:14px;background-color:#e6f4f1;font-size:32px;font-weight:900;letter-spacing:8px;color:#0f766e;"">{safeCode}</div>
        </td></tr>
        <tr><td align=""center"" style=""background-color:#f4faf8;border-top:1px solid #dcebe7;padding:14px 20px;font-size:12px;color:#64748b;"">&copy; 2026 <strong>TaraQuiz</strong></td></tr>
      </table>
    </td></tr>
  </table>
</body>
</html>";
    }
}