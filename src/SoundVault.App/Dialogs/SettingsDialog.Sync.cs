using System.IO;
using System.Windows;
using System.Windows.Input;
using SoundVault.App.Services;

namespace SoundVault.App.Dialogs;

public partial class SettingsDialog
{
    private IndexDb? _db;

    public string SyncDir2 => (SyncDirBox?.Text ?? "").Trim();
    public bool SyncAuto2 => SyncAutoBox?.IsChecked == true;
    public bool SyncOrganize2 => SyncOrganizeBox?.IsChecked != false;
    public bool SyncTags2 => SyncTagsBox?.IsChecked != false;
    public bool SyncPrefs2 => SyncPrefsBox?.IsChecked != false;
    public SyncResult? SyncPulledResult { get; private set; }

    private void InitSyncSection(Store store, IndexDb? db)
    {
        _db = db;
        if (SyncDirBox is null) return;
        SyncDirBox.Text = store.SyncDir ?? "";
        SyncAutoBox.IsChecked = store.SyncAuto;
        SyncOrganizeBox.IsChecked = store.SyncOrganize;
        SyncTagsBox.IsChecked = store.SyncTags;
        SyncPrefsBox.IsChecked = store.SyncPrefs;
        RefreshSyncStatusText(store.SyncDir);
    }

    private void RefreshSyncStatusText(string? dirOverride = null)
    {
        if (SyncStatusText is null) return;
        var preview = new Store
        {
            SyncDir = (dirOverride ?? SyncDirBox.Text ?? "").Trim(),
            SyncAuto = SyncAutoBox.IsChecked == true,
            SyncOrganize = SyncOrganizeBox.IsChecked != false,
            SyncTags = SyncTagsBox.IsChecked != false,
            SyncPrefs = SyncPrefsBox.IsChecked != false,
            SyncOrganizeStamp = _store.SyncOrganizeStamp,
            SyncTagsStamp = _store.SyncTagsStamp,
            SyncPrefsStamp = _store.SyncPrefsStamp
        };
        SyncStatusText.Text = SyncService.GetStatusSummary(preview);
    }

    private void SyncOptionChanged_Click(object sender, RoutedEventArgs e) => RefreshSyncStatusText();

    private void SyncBrowse_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        string initial = SyncDirBox.Text.Trim();
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Lang.T("选择跨机同步文件夹（如 Dropbox 里的专用目录）"),
            InitialDirectory = Directory.Exists(initial) ? initial : ""
        };
        if (dlg.ShowDialog(this) != true) return;

        string prev = SyncDirBox.Text.Trim();
        string picked = dlg.FolderName.Trim();
        SyncDirBox.Text = picked;

        if (!string.Equals(prev, picked, StringComparison.OrdinalIgnoreCase) && SyncService.HasAnySyncFile(picked))
        {
            bool loadNow = MessageDialog.Confirm(
                this,
                Lang.T("检测到已有同步数据"),
                Lang.T("该文件夹内已有另一台电脑的同步文件。\n\n• 点「确定」：立即从同步夹加载并套用到本机\n• 点「取消」：先保留本机数据（稍后可手动点拉取或推送）"),
                Lang.T("立即加载"),
                Lang.T("保留本机"));

            if (loadNow)
            {
                ApplyTempSyncSelectionToStore(picked);
                var r = SyncService.Pull(_store, _db, SyncScope.All, force: true);
                RecordPulledResult(r);
                SyncControlsFromPulledStore(r);
                RefreshSyncStatusText(picked);
                if (r.HasAnyPull)
                    MessageDialog.Show(this, Lang.T("跨机同步"), Lang.T("已从同步夹加载：") + r.FormatPulledFiles() + Lang.T("\n\n点右下角「确定」后完整生效。"));
                return;
            }
        }

        RefreshSyncStatusText(picked);
        if (!SyncService.HasAnySyncFile(picked))
            SyncStatusText.Text += "\n" + Lang.T("目录已选定，点「确定」后将自动建立初始同步文件（若开启自动同步）或可立即推送。");
    }

    private void SyncClear_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SyncDirBox.Text = "";
        SyncStatusText.Text = Lang.T("已停用跨机同步（本机数据不会被删除）");
    }

    private void SyncPullNow_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        string dir = SyncDirBox.Text.Trim();
        if (dir.Length == 0 || !Directory.Exists(dir))
        {
            MessageDialog.Show(this, Lang.T("跨机同步"), Lang.T("请先选择有效的同步文件夹。"));
            return;
        }
        if (!SyncService.HasAnySyncFile(dir))
        {
            MessageDialog.Show(this, Lang.T("跨机同步"), Lang.T("该文件夹内还没有同步文件，请先在另一台电脑执行推送。"));
            return;
        }
        if (!MessageDialog.Confirm(this, Lang.T("从同步夹拉取"), Lang.T("确定要用同步夹内已勾选的 JSON 覆盖本机对应数据吗？"), Lang.T("拉取"), Lang.T("取消")))
            return;

        ApplyTempSyncSelectionToStore(dir);
        var r = SyncService.Pull(_store, _db, SyncScope.All, force: true);
        RecordPulledResult(r);
        SyncControlsFromPulledStore(r);
        RefreshSyncStatusText(dir);

        string msg = r.HasAnyPull
            ? Lang.T("已拉取：") + r.FormatPulledFiles() + Lang.T("\n\n点右下角「确定」后完整生效。")
            : Lang.T("没有可拉取的已勾选文件。");
        MessageDialog.Show(this, Lang.T("跨机同步"), msg);
    }

    private void SyncPushNow_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        string dir = SyncDirBox.Text.Trim();
        if (dir.Length == 0)
        {
            MessageDialog.Show(this, Lang.T("跨机同步"), Lang.T("请先选择同步文件夹。"));
            return;
        }

        ApplyTempSyncSelectionToStore(dir);
        var newer = SyncService.DetectNewerRemoteFiles(_store, SyncScope.All);
        if (newer.Count > 0)
        {
            bool overwrite = MessageDialog.Confirm(
                this,
                Lang.T("同步夹有较新版本"),
                Lang.T("以下文件在同步夹中比本机记录更新：\n") + string.Join("、", newer) + Lang.T("\n\n确定要用本机数据覆盖它们吗？"),
                Lang.T("覆盖推送"),
                Lang.T("取消"));
            if (!overwrite) return;
        }

        var r = SyncService.Push(_store, _db, SyncScope.All, force: true, onlyIfChanged: false);
        RefreshSyncStatusText(dir);
        if (!string.IsNullOrEmpty(r.Error))
            MessageDialog.Show(this, Lang.T("跨机同步"), Lang.T("推送失败：") + r.Error);
        else if (r.HasAnyPush)
            MessageDialog.Show(this, Lang.T("跨机同步"), Lang.T("已推送到同步夹：") + r.FormatPushedFiles());
        else
            MessageDialog.Show(this, Lang.T("跨机同步"), Lang.T("没有勾选要同步的项目。"));
    }

    private void ApplyTempSyncSelectionToStore(string dir)
    {
        _store.SyncDir = dir;
        _store.SyncAuto = SyncAutoBox.IsChecked == true;
        _store.SyncOrganize = SyncOrganizeBox.IsChecked != false;
        _store.SyncTags = SyncTagsBox.IsChecked != false;
        _store.SyncPrefs = SyncPrefsBox.IsChecked != false;
    }

    private void RecordPulledResult(SyncResult r)
    {
        if (!r.HasAnyPull) return;
        SyncPulledResult ??= new SyncResult();
        SyncPulledResult.MergeFrom(r);
    }

    private void SyncControlsFromPulledStore(SyncResult r)
    {
        if (!r.PulledPrefs) return;
        _langCode = string.IsNullOrWhiteSpace(_store.LangCode) ? Lang.Hant : _store.LangCode;
        TemplateBox.Text = string.IsNullOrWhiteSpace(_store.ExportTemplate) ? ExportNames.DefaultTemplate : _store.ExportTemplate;
        RulesBox.Text = string.Join(Environment.NewLine, NameCleaner.Normalize(_store.CleanupRules));
        HoverPreviewBox.IsChecked = _store.HoverPreview;
        UcsBadgeBox.IsChecked = _store.ShowUcsBadge;
        if (BoldFileNameBox is not null) BoldFileNameBox.IsChecked = _store.BoldFileName;
        ScrollAnimBox.IsChecked = _store.ScrollAnim;
        _animMs = _store.ScrollAnimMs > 0 ? _store.ScrollAnimMs : 140;
        UpdateSpeedPills();
        AutoTrimSilenceBox.IsChecked = _store.AutoTrimSilence;
        _autoTrimDb = Audio.SilenceTrimmer.NormalizeThresholdDb(_store.AutoTrimThresholdDb);
        UpdateTrimThreshPills();
        _hkMods = _store.HotKeyMods;
        _hkVk = _store.HotKeyVk;
        _hkName = _store.HotKeyName;
        _hkDisabled = _store.HotKeyDisabled;
        HotKeyBox.Text = GlobalHotKeyBoxText();
        InitShortcutsPage(_store);
        UpdateUiPills();
    }
}
