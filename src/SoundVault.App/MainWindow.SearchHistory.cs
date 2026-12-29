using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>搜尋框下方的「搜尋歷史」面板：預設只露出一行，按「展開更多」才全部顯示。</summary>
public partial class MainWindow
{
    /// <summary>一行紀錄的高度：膠囊 26 + 上方留給刪除鈕的 8。</summary>
    private const double SearchHistoryRowHeight = 34;

    private bool _searchHistoryExpanded;

    private bool IsSearchHistoryOpen => SearchHistoryPanel.Visibility == Visibility.Visible;

    private void ShowSearchHistory()
    {
        if (IsSearchHistoryOpen || _store.SearchHistory is not { Count: > 0 }) return;
        _searchHistoryExpanded = false;
        SearchHistoryPanel.Visibility = Visibility.Visible;
        RefreshSearchHistory();
    }

    private void HideSearchHistory() => SearchHistoryPanel.Visibility = Visibility.Collapsed;

    private void RefreshSearchHistory()
    {
        if (_store.SearchHistory is not { Count: > 0 }) { HideSearchHistory(); return; }
        SearchHistoryItems.ItemsSource = _store.SearchHistory;
        LayoutSearchHistory();
        Lang.ApplyTo(SearchHistoryPanel);       // 刪除鈕隨紀錄動態產生，提示文字要補翻譯
    }

    /// <summary>對齊搜尋框，並依實際換行結果決定要不要顯示「展開更多」。</summary>
    private void LayoutSearchHistory()
    {
        if (!IsSearchHistoryOpen) return;
        var at = SearchSlot.TranslatePoint(new Point(0, SearchSlot.ActualHeight + 4), Root);
        SearchHistoryPanel.Margin = new Thickness(at.X, at.Y, 0, 0);
        SearchHistoryPanel.Width = SearchSlot.ActualWidth;
        SearchHistoryClip.MaxHeight = _searchHistoryExpanded ? double.PositiveInfinity : SearchHistoryRowHeight;
        SearchHistoryPanel.UpdateLayout();

        int count = SearchHistoryItems.Items.Count;
        bool wraps = count > 0
            && SearchHistoryItems.ItemContainerGenerator.ContainerFromIndex(count - 1) is UIElement last
            && last.TranslatePoint(new Point(), SearchHistoryItems).Y > 1;
        SearchHistoryMoreBtn.Visibility = wraps ? Visibility.Visible : Visibility.Collapsed;
        Lang.SetText(SearchHistoryMoreText, _searchHistoryExpanded ? "收起" : "展开更多");
        SearchHistoryMoreIcon.Text = _searchHistoryExpanded ? "\uE70E" : "\uE70D";
    }

    private void RecordSearchHistory(string query, bool ai)
    {
        _store.SearchHistory = SearchHistory.Add(_store.SearchHistory, query, ai);
        _store.SaveDebounced();
    }

    private void SearchSlot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 等這一輪版面排完再對位，否則會取到舊座標
        if (IsSearchHistoryOpen) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, LayoutSearchHistory);
    }

    private void SearchBox_LostKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e) => HideSearchHistory();

    private void SearchHistoryItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not string q) return;
        HideSearchHistory();

        _suppressSearch = true;
        try { SearchBox.Text = q; }
        finally { _suppressSearch = false; }
        UpdateSearchAffordances();

        // 依紀錄當時的方式搜尋，不受目前「AI 白話」開關影響
        SubmitSearch(q, SearchHistory.IsAi(q));
    }

    private void SearchHistoryRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not string q) return;
        _store.SearchHistory = SearchHistory.Remove(_store.SearchHistory, q);
        _store.SaveDebounced();
        RefreshSearchHistory();
    }

    private void SearchHistoryClear_Click(object sender, RoutedEventArgs e)
    {
        _store.SearchHistory = new List<string>();
        _store.SaveDebounced();
        HideSearchHistory();
    }

    private void SearchHistoryMore_Click(object sender, RoutedEventArgs e)
    {
        _searchHistoryExpanded = !_searchHistoryExpanded;
        LayoutSearchHistory();
    }
}
