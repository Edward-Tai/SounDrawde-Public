using System.Windows;
using System.Windows.Input;

namespace SoundVault.App.Dialogs;

/// <summary>与应用视觉统一的提示框，替代系统 MessageBox（浅色、方角、字体不一致）。</summary>
public partial class MessageDialog : Window
{
    private Action? _action;
    private bool _confirmMode;
    private bool _result;

    public MessageDialog()
    {
        InitializeComponent();
        PreviewKeyDown += (_, e) =>
          {
              // 确认框：Enter = 安全选择（否），Esc 也等于否；提示框 Enter = 知道了
              if (e.Key == Key.Escape) { _result = false; Close(); }
              else if (e.Key == Key.Enter) { _result = !_confirmMode; if (!_confirmMode) _action?.Invoke(); Close(); }
          };
    }

    public static void Show(Window? owner, string title, string body, string? actionText = null, Action? action = null, string okText = "知道了")
    {
        var dlg = new MessageDialog { Owner = owner };

        // Owner 未显示时不能设置 Owner，否则抛异常
        if (owner is null || !owner.IsLoaded) dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        dlg.TitleText.Text = title;
        dlg.BodyText.Text = body;
        dlg._action = action;

        if (!string.IsNullOrEmpty(actionText))
        {
            dlg.ActionBtn.Visibility = Visibility.Visible;
            dlg.ActionBtn.Content = actionText;                       // 模板里是 ContentPresenter
        }

        dlg.ShowDialog();
    }

    /// <summary>
    /// v1.0.4：确认框（是 / 否）。和提示框同一套自绘样式，跟随深浅主题，
    /// 不再用系统 MessageBox（那玩意是白底方角、系统字体）。
    /// </summary>
    public static bool Confirm(Window? owner, string title, string body,
                               string yesText = "是", string noText = "否")
    {
        var dlg = new MessageDialog { Owner = owner, _confirmMode = true, _result = false };
        if (owner is null || !owner.IsLoaded) dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        dlg.TitleText.Text = title;
        dlg.BodyText.Text = body;

        // **有颜色的强调按钮 = 否**（安全选择），破坏性操作放左边的次要按钮。
        // 删除类确认里，回车/默认焦点落在"否"上才不会误删。
        if (dlg.OkBtn is not null) dlg.OkBtn.Content = noText;

        dlg.ActionBtn.Visibility = Visibility.Visible;
        dlg.ActionBtn.Content = yesText;

        dlg.ShowDialog();
        return dlg._result;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        // 强调按钮：确认模式下是「否」，提示模式下是「知道了」
        _result = !_confirmMode;

        if (!_confirmMode) _action?.Invoke();

        Close();
    }

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        // 次要按钮：确认模式下是「是」，提示模式下是附带的动作按钮
        _result = _confirmMode;
        _action?.Invoke();
        Close();
    }

    private void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        try { DragMove(); } catch { }
    }
}
