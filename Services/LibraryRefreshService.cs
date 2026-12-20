namespace TaraQuiz.Services;

/// <summary>
/// Broadcasts lightweight refresh signals so the Sidebar subject tree and Library
/// update live whenever quizzes/reviewers are created, updated, or deleted.
/// </summary>
public sealed class LibraryRefreshService
{
    public event Action<string?>? OnChanged;

    public void Notify(string? userId = null)
    {
        try { OnChanged?.Invoke(userId); } catch { }
    }
}