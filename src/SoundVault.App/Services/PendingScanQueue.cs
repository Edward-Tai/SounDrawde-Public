using System;
using System.Collections.Generic;

namespace SoundVault.App.Services;

/// <summary>
/// 待掃描素材庫路徑的執行緒安全去重佇列。
/// 當主掃描或背景補波形佔用 _scanRunning 時，跨機同步拉取的新庫／空庫會先排入此處，
/// 待目前作業收尾後自動補掃，避免請求被靜默丟棄。
/// </summary>
public sealed class PendingScanQueue
{
    private readonly object _gate = new();
    private readonly Queue<string> _queue = new();
    private readonly HashSet<string> _set = new(StringComparer.OrdinalIgnoreCase);

    public int Count
    {
        get
        {
            lock (_gate) return _queue.Count;
        }
    }

    public int EnqueueRange(IEnumerable<string> roots, Func<string, string>? normalize = null)
    {
        int added = 0;
        lock (_gate)
        {
            foreach (var raw in roots)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string key = normalize is null ? raw.Trim() : normalize(raw);
                if (string.IsNullOrWhiteSpace(key)) continue;
                if (_set.Add(key))
                {
                    _queue.Enqueue(key);
                    added++;
                }
            }
        }
        return added;
    }

    public List<string> DrainAll()
    {
        lock (_gate)
        {
            var list = new List<string>(_queue.Count);
            while (_queue.Count > 0)
                list.Add(_queue.Dequeue());
            _set.Clear();
            return list;
        }
    }
}
