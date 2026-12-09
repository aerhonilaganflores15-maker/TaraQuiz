using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using TaraQuiz.Data;
using TaraQuiz.Services;

namespace TaraQuiz;

public static class LibraryEndpoints
{
    public static void MapLibraryEndpoints(this WebApplication app)
    {
        // Delete one of my own quizzes (posted by the "Delete" button in the Library)
        app.MapPost("/library/delete", async (
            [FromForm] int id,
            HttpContext http,
            UserManager<ApplicationUser> users,
            QuizService quizzes) =>
        {
            var userId = users.GetUserId(http.User);
            if (userId is null)
                return Results.Redirect("/auth?mode=signin&returnUrl=%2Flibrary");

            var deleted = await quizzes.DeleteAsync(userId, id);
            return Results.Redirect(deleted ? "/library?deleted=1" : "/library");
        });

        // Download generated AI Subject Reviewer as PDF or Word (.docx)
        app.MapGet("/library/export-reviewer", (
            [FromQuery] string? token,
            [FromQuery] string? format,
            HttpContext http,
            UserManager<ApplicationUser> users,
            ReviewerExportService exporter) =>
        {
            var userId = users.GetUserId(http.User);
            if (userId is null)
                return Results.Redirect("/auth?mode=signin&returnUrl=%2Flibrary");

            if (string.IsNullOrWhiteSpace(token))
                return Results.BadRequest("Missing reviewer token.");

            var file = exporter.BuildDownloadFile(userId, token, format ?? "pdf");
            if (file is null)
                return Results.NotFound("Reviewer expired or unavailable. Please generate again.");

            return Results.File(file.Value.Bytes, file.Value.ContentType, file.Value.FileName);
        });
    }
}