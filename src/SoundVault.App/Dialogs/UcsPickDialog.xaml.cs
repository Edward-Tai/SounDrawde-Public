using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundVault.App.Services;

namespace SoundVault.App.Dialogs;

/// <summary>
/// 选一个 UCS 分类（一级 + 二级），v1.0.4.3。
/// 菜单里塞 82 × 10 项太难用，改成这个可搜索的小窗：
/// 左边一级、右边二级、上面能打字筛。
/// </summary>
public partial class UcsPickDialog : Window
{
    private sealed record CatRow(string Id, string Display)
    {
        public override string ToString() => Display;
    }

    private sealed record SubRow(string Name, string Display)
    {
        public override string ToString() => Display;
    }

    private const string OnlyCatDisplay = "（只设一级，不细分）";

    private List<CatRow> _cats = new();
    private CatRow? _cat;
    private string _sub = "";

    /// <summary>应用时回传的结果；取消时 Ok=false。</summary>
    public bool Ok { get; private set; }
    public string SelectedCat => _cat?.Id ?? "";
    public string SelectedSub => _sub;

    public UcsPickDialog()
    {
        InitializeComponent();

        TitleText.Text = Lang.T("选 UCS 分类");
        OkText.Text = Lang.T("应用");

        _cats = Ucs.Categories
                    .Where(c => c.Id != Ucs.Uncategorized)
                    .Select(c => new CatRow(c.Id, $"{c.Id}  {Lang.T(c.Cn)}"))
                    .ToList();

        RefreshCats("");
        Loaded += (_, _) => FilterBox.Focus();
        KeyDown += OnKey;
    }

    public static UcsPickDialog Ask(Window? owner, string title, string body, string okText = "应用")
    {
        var dlg = new UcsPickDialog { Owner = owner };
        if (owner is null || !owner.IsLoaded) dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.TitleText.Text = Lang.T(title);
        dlg.BodyText.Text = Lang.T(body);
        dlg.OkText.Text = Lang.T(okText);
        dlg.ShowDialog();
        return dlg;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Ok = false; Close(); }
        else if (e.Key == Key.Enter) { Accept(); }
    }

    private void Filter_Changed(object sender, TextChangedEventArgs e) => RefreshCats(FilterBox.Text.Trim());

    private void RefreshCats(string filter)
    {
        var list = string.IsNullOrEmpty(filter)
            ? _cats
            : _cats.Where(c => c.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                               (Ucs.ChineseName(c.Id) ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                               Lang.T(Ucs.ChineseName(c.Id) ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase))
                   .ToList();

        CatList.ItemsSource = list;

        // 尽量保住当前选中；没选中就选第一个
        var keep = list.FirstOrDefault(c => _cat is not null && string.Equals(c.Id, _cat.Id, StringComparison.OrdinalIgnoreCase));
        CatList.SelectedItem = keep ?? list.FirstOrDefault();
    }

    private void Cat_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CatList.SelectedItem is not CatRow row) { SubList.ItemsSource = null; return; }

        _cat = row;

        var subs = new List<SubRow> { new("", Lang.T(OnlyCatDisplay)) };
        subs.AddRange(Ucs.SubsOf(row.Id).Select(s => new SubRow(s.Name, $"{s.Name}  {Lang.T(s.Cn)}")));

        SubList.ItemsSource = subs;
        SubList.SelectedItem = subs.FirstOrDefault(s => string.Equals(s.Name, _sub, StringComparison.OrdinalIgnoreCase)) ?? subs[0];
    }

    private void Sub_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (SubList.SelectedItem is SubRow row) _sub = row.Name;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => Accept();

    private void Accept()
    {
        if (_cat is null) { MessageBox.Show(this, "先选一个一级分类"); return; }
        Ok = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) { Ok = false; Close(); }
}
