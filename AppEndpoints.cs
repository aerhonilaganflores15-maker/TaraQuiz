using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaraQuiz.Data;
using TaraQuiz.Services;

namespace TaraQuiz;

public static class AppEndpoints
{
    public static void MapAppEndpoints(this WebApplication app)
    {
        // ---------------- LANGUAGE ----------------
        // /lang/ph?returnUrl=/start/account  saves the language, then goes back to returnUrl
        app.MapGet("/lang/{code}", async (
            HttpContext ctx,
            string code,
            string? returnUrl,
            UserManager<ApplicationUser> userManager) =>
        {
            var lang = Localizer.Normalize(code);
            Localizer.WriteCookie(ctx, lang);

            // Signed in? Remember the language in the account too.
            if (ctx.User.Identity?.IsAuthenticated == true)
            {
                var user = await userManager.GetUserAsync(ctx.User);
                if (user is not null)
                {
                    user.PreferredLanguage = Localizer.ToStored(lang);
                    await userManager.UpdateAsync(user);
                }
            }

            return Results.Redirect(UrlHelpers.Safe(returnUrl, "/"));
        });

        // ---------------- ONBOARDING: nickname check ----------------
        app.MapGet("/welcome/check-nickname", async (
            HttpContext ctx,
            string? name,
            UserManager<ApplicationUser> userManager) =>
        {
            var nickname = OnboardingOptions.CleanNickname(name);
            if (nickname is null)
                return Results.Json(new { valid = false, available = false });

            var myId = ctx.User.Identity?.IsAuthenticated == true ? userManager.GetUserId(ctx.User) : null;
            var taken = await userManager.Users.AnyAsync(u => u.Nickname == nickname && u.Id != myId);

            return Results.Json(new { valid = true, available = !taken });
        });

        // ---------------- ONBOARDING: finish ----------------
        app.MapPost("/welcome/complete", async (
            HttpContext ctx,
            [FromForm] string? nickname,
            [FromForm] string? level,
            [FromForm] string? grade,
            [FromForm] string? purposes,
            [FromForm] string? interests,
            [FromForm] string? referral,
            UserManager<ApplicationUser> userManager,
            SignInManager<ApplicationUser> signInManager) =>
        {
            var cleanNickname = OnboardingOptions.CleanNickname(nickname);
            var cleanLevel = OnboardingOptions.CleanLevel(level);
            if (cleanNickname is null || cleanLevel is null)
                return Results.Redirect("/welcome?error=invalid");

            var cleanGrade = OnboardingOptions.CleanGrade(cleanLevel, grade);
            if (cleanLevel != "other" && cleanGrade is null)
                return Results.Redirect("/welcome?error=invalid");

            var cleanPurposes = OnboardingOptions.CleanList(purposes, OnboardingOptions.Purposes);
            var cleanInterests = OnboardingOptions.CleanList(interests, OnboardingOptions.Interests);
            var cleanReferral = OnboardingOptions.CleanReferral(referral);

            ApplicationUser? user = null;
            if (ctx.User.Identity?.IsAuthenticated == true)
                user = await userManager.GetUserAsync(ctx.User);

            var myId = user?.Id;
            var taken = await userManager.Users.AnyAsync(u => u.Nickname == cleanNickname && u.Id != myId);
            if (taken)
                return Results.Redirect("/welcome?error=taken");

            if (user is not null)
            {
                // Existing account or guest session: update onboarding answers in the database.
                user.Nickname = cleanNickname;
                user.EducationLevel = cleanLevel;
                user.GradeOrYear = cleanGrade;
                user.Purposes = cleanPurposes;
                user.Interests = cleanInterests;
                user.Referral = cleanReferral;
                user.OnboardingCompleted = true;
                user.PreferredLanguage = Localizer.ToStored(
                    Localizer.Normalize(ctx.Request.Cookies[Localizer.CookieName]));

                try
                {
                    var result = await userManager.UpdateAsync(user);
                    if (!result.Succeeded)
                        return Results.Redirect("/welcome?error=invalid");
                }
                catch (DbUpdateException)
                {
                    return Results.Redirect("/welcome?error=taken");
                }
            }
            else
            {
                // Guest: create a lightweight guest account (5 quizzes max, 10 TaraOwl chats)
                // and sign in for this session so quizzes & attempts save cleanly.
                user = new ApplicationUser
                {
                    UserName = $"guest_{Guid.NewGuid():N}",
                    IsGuestAccount = true,
                    Nickname = cleanNickname,
                    EducationLevel = cleanLevel,
                    GradeOrYear = cleanGrade,
                    Purposes = cleanPurposes,
                    Interests = cleanInterests,
                    Referral = cleanReferral,
                    OnboardingCompleted = true,
                    PreferredLanguage = Localizer.ToStored(
                        Localizer.Normalize(ctx.Request.Cookies[Localizer.CookieName])),
                    LastActivity = DateTime.UtcNow,
                    ShowFloatingAi = true
                };

                try
                {
                    var createRes = await userManager.CreateAsync(user);
                    if (!createRes.Succeeded)
                        return Results.Redirect("/welcome?error=invalid");
                }
                catch (DbUpdateException)
                {
                    return Results.Redirect("/welcome?error=taken");
                }

                GuestCookie.Clear(ctx);
                await signInManager.SignInAsync(user, isPersistent: false);
            }

            return Results.Redirect("/home");
        });
    }
}