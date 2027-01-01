using System;
using System.Collections.Generic;

namespace SoundVault.App.Services;

/// <summary>
/// 瀏覽紀錄：上一頁／下一頁要回到哪個檢視位置。只管規則，不碰畫面；目的地還在不在由呼叫端告知。
///
/// 切換分頁、重新整理都不算「前往」，不留紀錄（<see cref="Arrive"/>）；
/// 但從切過去的分頁再前往別處時，會先補記離開的那一頁，上一頁才回得去。
/// </summary>
public sealed class ViewHistory
{
    /// <param name="Extra">還原時需要、但不影響是否為同一頁的資料（AI 結果清單）。</param>
    public sealed record Entry(ViewLocation Location, string Title, object? Extra = null);

    public const int Max = 50;

    /// <summary>最後一筆通常就是目前這一頁；切換分頁或分頁全關之後則不是。</summary>
    private readonly List<Entry> _back = new();

    /// <summary>只有剛後退過才有內容。</summary>
    private readonly List<Entry> _forward = new();

    public Entry? Current { get; private set; }

    public int BackCount => _back.Count;
    public int ForwardCount => _forward.Count;

    public bool CanBack => _back.Count > (CurrentIsRecorded ? 1 : 0);
    public bool CanForward => _forward.Count > 0;

    private bool CurrentIsRecorded => _back.Count > 0 && IsCurrent(_back[^1].Location);

    private bool IsCurrent(ViewLocation loc) => Current is not null && loc.Equals(Current.Location);

    /// <summary>使用者前往某一頁。已經在那一頁時不重複記。</summary>
    public void Go(Entry entry)
    {
        if (IsCurrent(entry.Location)) { Arrive(entry); return; }
        if (Current is not null && !CurrentIsRecorded) Push(Current);
        Push(entry);
        _forward.Clear();
        Current = entry;
    }

    /// <summary>畫面換成某一頁但不算前往：切換分頁、重新整理。</summary>
    public void Arrive(Entry entry)
    {
        Current = entry;
        if (CurrentIsRecorded) _back[^1] = entry;      // 同一頁重新載入：換成最新的標題與清單
    }

    /// <summary>後退或前進的畫面載入後，以實際停留的位置為準（例如只有一個資料夾的類別會直接進到那個資料夾）。</summary>
    public void Settle(Entry entry)
    {
        if (_back.Count > 0) _back[^1] = entry;
        Current = entry;
    }

    /// <summary>補記目前這一頁（例如清掉搜尋、回到搜尋前的位置）。</summary>
    public void RecordCurrent()
    {
        if (Current is null || CurrentIsRecorded) return;
        Push(Current);
        _forward.Clear();
    }

    /// <summary>沒有任何檢視（分頁全部關閉）。</summary>
    public void Leave() => Current = null;

    /// <summary>
    /// 退回上一頁，傳回實際要顯示的那一頁；沒有就傳回 null。
    /// 目的地已不存在時改用退到的上層；退完等於目前這一頁的就略過，否則按了沒反應、永遠卡在那裡。
    /// </summary>
    public Entry? Back(Func<ViewLocation, ViewLocation> resolve)
    {
        bool leaving = CurrentIsRecorded;
        for (int i = _back.Count - (leaving ? 2 : 1); i >= 0; i--)
        {
            var target = Resolved(_back[i], resolve);
            if (IsCurrent(target.Location)) continue;

            if (leaving) _forward.Add(_back[^1]);
            _back.RemoveRange(i, _back.Count - i);
            _back.Add(target);
            return Current = target;
        }
        return null;
    }

    /// <summary>前進到下一頁；規則與 <see cref="Back"/> 相同。</summary>
    public Entry? Forward(Func<ViewLocation, ViewLocation> resolve)
    {
        while (_forward.Count > 0)
        {
            var target = Resolved(_forward[^1], resolve);
            _forward.RemoveAt(_forward.Count - 1);
            if (IsCurrent(target.Location)) continue;

            Push(target);
            return Current = target;
        }
        return null;
    }

    private static Entry Resolved(Entry entry, Func<ViewLocation, ViewLocation> resolve)
    {
        var loc = resolve(entry.Location);
        return loc.Equals(entry.Location) ? entry : new Entry(loc, "");      // 標題等畫面載入後再補
    }

    private void Push(Entry entry)
    {
        _back.Add(entry);
        if (_back.Count > Max) _back.RemoveAt(0);
    }
}
