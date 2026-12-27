using System.Collections.Concurrent;

namespace TaraQuiz.Services;

public sealed class UndoDeleteItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string UserId { get; init; } = "";
    public string Label { get; init; } = "";
    public string ActionText { get; init; } = "Deleting";
    public double DurationSeconds { get; init; } = 2.5;
    public double SecondsLeft { get; set; } = 2.5;
    public bool Committing { get; set; }
    public IReadOnlyList<string> EntityKeys { get; init; } = Array.Empty<string>();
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

    public HashSet<string> GetPendingKeys(string? userId, string prefix)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(userId)) return set;
        foreach (var it in _items.Values)
            if (it.UserId == userId)
                foreach (var k in it.EntityKeys)
                    if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) set.Add(k);
        return set;
    }

    public Guid Queue(
        string userId,
        string label,
        Func<Task> commitAsync,
        Func<Task>? onUndoAsync = null,
        Func<Task>? onCommittedAsync = null,
        string actionText = "Deleting",
        double seconds = 2.5,
        IEnumerable<string>? entityKeys = null)
    {
        var safeSec = Math.Max(0.5, seconds);
        var keys = entityKeys is null
            ? Array.Empty<string>()
            : entityKeys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var item = new UndoDeleteItem
        {
            UserId = userId,
            Label = label.Length > 48 ? label[..48] + "…" : label,
            ActionText = actionText,
            DurationSeconds = safeSec,
            SecondsLeft = safeSec,
            EntityKeys = keys,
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
            var ms = (int)Math.Round(item.DurationSeconds * 1000.0);
            while (ms > 0)
            {
                item.SecondsLeft = Math.Round(ms / 1000.0, 1);
                OnChanged?.Invoke();
                var step = Math.Min(500, ms);
                await Task.Delay(step, item.Cts.Token);
                ms -= step;
            }
            if (item.Cts.IsCancellationRequested) return;

            item.Committing = true;
            item.SecondsLeft = 0;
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