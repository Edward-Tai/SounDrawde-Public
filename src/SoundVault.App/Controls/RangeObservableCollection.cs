using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace SoundVault.App.Controls;

/// <summary>
/// 整批替换时不发上千次逐条通知：一次性 Reset。
/// 万级文件列表如果逐个 Add，光 CollectionChanged 就会卡住界面。
/// </summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    private bool _quiet;

    public void ResetWith(IEnumerable<T> items)
    {
        _quiet = true;
        try
        {
            Items.Clear();
            foreach (var item in items) Items.Add(item);
        }
        finally
        {
            _quiet = false;
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    /// <summary>在指定索引批次插入多個項目，只發出單次重置通知（供側欄展開子樹用）。</summary>
    public void InsertRange(int index, IReadOnlyList<T> items)
    {
        if (items.Count == 0) return;
        int pos = Math.Clamp(index, 0, Items.Count);
        _quiet = true;
        try
        {
            for (int i = 0; i < items.Count; i++)
                Items.Insert(pos + i, items[i]);
        }
        finally
        {
            _quiet = false;
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    /// <summary>從指定索引移除連續區段，只發出單次重置通知（供側欄收起子樹用）。</summary>
    public void RemoveRange(int index, int count)
    {
        if (count <= 0 || index < 0 || index >= Items.Count) return;
        int actual = Math.Min(count, Items.Count - index);
        _quiet = true;
        try
        {
            for (int i = actual - 1; i >= 0; i--)
                Items.RemoveAt(index + i);
        }
        finally
        {
            _quiet = false;
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (!_quiet) base.OnCollectionChanged(e);
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (!_quiet) base.OnPropertyChanged(e);
    }
}
