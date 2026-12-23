using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using SoundVault.App.Services;

namespace SoundVault.App.Dialogs;

/// <summary>設定重複音檔「智慧勾選」的保留優先順序。</summary>
public partial class KeepRulesDialog : Window
{
    public sealed class RuleRow
    {
        public string Key { get; init; } = "";
        public string Text { get; init; } = "";
        public bool IsOn { get; set; } = true;
    }

    private readonly ObservableCollection<RuleRow> _keep = new(), _drop = new(), _criteria = new();
    private KeepRules? _result;

    private KeepRulesDialog(KeepRules rules)
    {
        InitializeComponent();
        KeepList.ItemsSource = _keep;
        DropList.ItemsSource = _drop;
        CriteriaList.ItemsSource = _criteria;
        Load(rules);
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
    }

    /// <summary>回傳新的規則；取消時為 null。</summary>
    public static KeepRules? Edit(Window owner, KeepRules rules)
    {
        var dlg = new KeepRulesDialog(rules) { Owner = owner };
        dlg.ShowDialog();
        return dlg._result;
    }

    private void Load(KeepRules rules)
    {
        _keep.Clear();
        _drop.Clear();
        _criteria.Clear();
        foreach (var f in rules.KeepFolders) _keep.Add(new RuleRow { Key = f, Text = f });
        foreach (var f in rules.DropFolders) _drop.Add(new RuleRow { Key = f, Text = f });
        var on = rules.Criteria.Where(KeepRules.AllCriteria.Contains).Distinct().ToList();
        foreach (var c in on.Concat(KeepRules.AllCriteria.Except(on)))
            _criteria.Add(new RuleRow { Key = c, Text = Lang.T(NameOf(c)), IsOn = on.Contains(c) });
        RandomBox.IsChecked = rules.RandomTie;
        AcousticBox.IsChecked = rules.FoldersForAcoustic;
        Changed();
    }

    private static string NameOf(string key) => key switch
    {
        KeepRules.SampleRate => "采样率较高",
        KeepRules.Bits => "位深较高",
        KeepRules.Rating => "评分较高",
        KeepRules.Tags => "标签较多",
        _ => "路径较短",
    };

    private void Changed()
    {
        ErrorText.Visibility = Visibility.Collapsed;
        KeepEmpty.Visibility = _keep.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DropEmpty.Visibility = _drop.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // 新產生的列也要套用介面語言（提示文字）
        if (IsLoaded) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => Lang.ApplyTo(this)));
    }

    private void Fail(string text)
    {
        ErrorText.Text = Lang.T(text);
        ErrorText.Visibility = Visibility.Visible;
    }

    private void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = Lang.T("选择文件夹") };
        if (dlg.ShowDialog(this) == true) Add((string)((FrameworkElement)sender).Tag, dlg.FolderName);
    }

    private void TypeFolder_Click(object sender, RoutedEventArgs e)
    {
        var name = InputDialog.Ask(this, Lang.T("文件夹名称"), Lang.T("任何位置的同名文件夹都会套用，名称须完全相同。"));
        if (name is not null) Add((string)((FrameworkElement)sender).Tag, name);
    }

    private void Add(string which, string input)
    {
        if (KeepRules.Normalize(input) is not { } rule)
        {
            Fail("这不是有效的文件夹名称或完整路径。");
            return;
        }
        if (_keep.Concat(_drop).Any(r => string.Equals(r.Key, rule, StringComparison.OrdinalIgnoreCase)))
        {
            Fail("这个文件夹已经在清单里。");
            return;
        }
        (which == "Keep" ? _keep : _drop).Add(new RuleRow { Key = rule, Text = rule });
        Changed();
    }

    private void Up_Click(object sender, RoutedEventArgs e) => Move(sender, -1);
    private void Down_Click(object sender, RoutedEventArgs e) => Move(sender, 1);

    private void Move(object sender, int delta)
    {
        if ((sender as FrameworkElement)?.DataContext is not RuleRow row) return;
        var list = ListOf(row);
        int from = list.IndexOf(row), to = from + delta;
        if (from < 0 || to < 0 || to >= list.Count) return;
        list.Move(from, to);
        Changed();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not RuleRow row) return;
        ListOf(row).Remove(row);
        Changed();
    }

    private ObservableCollection<RuleRow> ListOf(RuleRow row) =>
        _keep.Contains(row) ? _keep : _drop.Contains(row) ? _drop : _criteria;

    private void Reset_Click(object sender, RoutedEventArgs e) => Load(new KeepRules());
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _result = new KeepRules
        {
            KeepFolders = _keep.Select(r => r.Key).ToList(),
            DropFolders = _drop.Select(r => r.Key).ToList(),
            Criteria = _criteria.Where(r => r.IsOn).Select(r => r.Key).ToList(),
            RandomTie = RandomBox.IsChecked == true,
            FoldersForAcoustic = AcousticBox.IsChecked == true,
        };
        Close();
    }

    private void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        try { DragMove(); } catch { }
    }
}
