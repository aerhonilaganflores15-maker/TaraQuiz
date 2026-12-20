using System.Collections.Concurrent;

namespace TaraQuiz.Services;

public sealed class UndoDeleteItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string UserId { get; init; } = "";
    public string Label { get; init; } = "";
    public string ActionText { get; init; } = "Deleting";
    public int DurationSeconds { get; init; } = 5;
    public int SecondsLeft { get; set; } = 5;
    public bool Committing { get; set; }
    public CancellationTokenSource Cts { get; } = new();
    public Func<Task> CommitAsync { get; init; } = () => Task.CompletedTask;
    public Func<Task>? OnUndoAsync { get; init; }
    public Func<Task>? OnCommittedAsync { get; init; }
}

public sealed class UndoDeleteService
{
    private readonly ConcurrentDictionary<Guid, UndoDeleteItem> _items = new();
    public event Action? OnChanged;

    public IReadOnlyList<UndoDeleteItem> GetForUser(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return Array.Empty<UndoDeleteItem>();
        return _items.Values
            .Where(x => x.UserId == userId)
            .OrderBy(x => x.Id)
            .ToList();
    }

    public Guid Queue(
        string userId,
        string label,
        Func<Task> commitAsync,
        Func<Task>? onUndoAsync = null,
        Func<Task>? onCommittedAsync = null,
        string actionText = "Deleting",
        int seconds = 5)
    {
        var item = new UndoDeleteItem
        {
            UserId = userId,
            Label = label.Length > 48 ? label[..48] + "…" : label,
            ActionText = actionText,
            DurationSeconds = seconds,
            SecondsLeft = seconds,
            CommitAsync = commitAsync,
            OnUndoAsync = onUndoAsync,
            OnCommittedAsync = onCommittedAsync
        };

        _items[item.Id] = item;
        OnChanged?.Invoke();
        _ = RunTimerAsync(item);
        return item.Id;
    }

    private async Task RunTimerAsync(UndoDeleteItem item)
    {
        try
        {
            for (var s = item.DurationSeconds; s > 0; s--)
            {
                item.SecondsLeft = s;
                OnChanged?.Invoke();
                await Task.Delay(1000, item.Cts.Token);
            }
            if (item.Cts.IsCancellationRequested) return;

            item.Committing = true;
            OnChanged?.Invoke();
            await item.CommitAsync();
            _items.TryRemove(item.Id, out _);
            item.Cts.Dispose();
            OnChanged?.Invoke();

            if (item.OnCommittedAsync is not null)
                await item.OnCommittedAsync();
        }
        catch (TaskCanceledException) { }
        catch
        {
            _items.TryRemove(item.Id, out _);
            item.Cts.Dispose();
            OnChanged?.Invoke();
        }
    }

    public async Task UndoAsync(Guid id)
    {
        if (!_items.TryRemove(id, out var item)) return;
        item.Cts.Cancel();
        item.Cts.Dispose();
        OnChanged?.Invoke();

        if (item.OnUndoAsync is not null)
            await item.OnUndoAsync();
    }
}