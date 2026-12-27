using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App.Controls;

/// <summary>
/// 清單模式下的虛擬化多欄資料列：
/// 1. 依 <see cref="Layout.Columns"/> 動態生成儲存格，並於拖曳調寬時原地更新寬度（不重建視覺樹）。
/// 2. 支援凍結釘選欄隨水平捲動位移保持在最前面，且捲動區以精準 Clip 裁切避免任何穿透重疊。
/// 3. 相容 <c>VirtualizationMode="Recycling"</c>：儲存格使用相對 DataContext 繫結，容器回收時自動刷新顯示值。
/// </summary>
public sealed class AssetColumnRow : UserControl
{
    private readonly Grid _root;
    private readonly StackPanel _scrollPanel;
    private readonly Border _pinnedHost;
    private readonly StackPanel _pinnedPanel;
    private readonly TranslateTransform _pinnedTranslate = new();

    private readonly Dictionary<string, FrameworkElement> _cellById = new(StringComparer.OrdinalIgnoreCase);
    private int _appliedSchema = -1;
    private bool _subscribed;

    public AssetColumnRow()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        _root = new Grid();

        _scrollPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        _pinnedPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal
        };

        _pinnedHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            BorderThickness = new Thickness(0, 0, 1, 0),
            RenderTransform = _pinnedTranslate,
            Child = _pinnedPanel
        };
        _pinnedHost.SetResourceReference(Border.BorderBrushProperty, "Divider");

        _root.Children.Add(_scrollPanel);
        _root.Children.Add(_pinnedHost);
        Content = _root;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => UpdateScrollClip();

        EnsureSchema();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            Layout.Current.ColumnsChanged += OnColumnsChanged;
            Layout.Current.ColumnWidthsChanged += OnColumnWidthsChanged;
            Layout.Current.HorizontalOffsetChanged += OnHorizontalOffsetChanged;
            _subscribed = true;
        }
        EnsureSchema();
        SyncHorizontalOffset();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed)
        {
            Layout.Current.ColumnsChanged -= OnColumnsChanged;
            Layout.Current.ColumnWidthsChanged -= OnColumnWidthsChanged;
            Layout.Current.HorizontalOffsetChanged -= OnHorizontalOffsetChanged;
            _subscribed = false;
        }
    }

    private void OnColumnsChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(EnsureSchema));

    private void OnColumnWidthsChanged(object? sender, EventArgs e) => ApplyWidthsInPlace();

    private void OnHorizontalOffsetChanged(object? sender, EventArgs e) => SyncHorizontalOffset();

    private void EnsureSchema()
    {
        int schema = Layout.Current.ColumnSchemaVersion;
        if (_appliedSchema == schema && _cellById.Count > 0)
        {
            ApplyWidthsInPlace();
            return;
        }
        _appliedSchema = schema;
        RebuildCells();
    }

    private void RebuildCells()
    {
        _pinnedPanel.Children.Clear();
        _scrollPanel.Children.Clear();
        _cellById.Clear();

        var cols = Layout.Current.Columns;
        bool hasPinned = false;

        foreach (var col in cols)
        {
            if (!col.Visible) continue;
            var meta = ListColumns.MetaOf(col.Id);
            if (meta is null) continue;

            var cell = BuildCell(col, meta);
            cell.Width = col.Width;
            _cellById[col.Id] = cell;

            if (col.Pinned)
            {
                hasPinned = true;
                _pinnedPanel.Children.Add(cell);
            }
            else
            {
                _scrollPanel.Children.Add(cell);
            }
        }

        _pinnedHost.Visibility = hasPinned ? Visibility.Visible : Visibility.Collapsed;
        ApplyWidthsInPlace();
        SyncHorizontalOffset();
    }

    private void ApplyWidthsInPlace()
    {
        var lay = Layout.Current;
        MinWidth = lay.TotalWidth;
        _root.MinWidth = lay.TotalWidth;

        foreach (var col in lay.Columns)
        {
            if (!col.Visible) continue;
            if (_cellById.TryGetValue(col.Id, out var cell) && Math.Abs(cell.Width - col.Width) >= 0.5)
                cell.Width = col.Width;
        }

        _pinnedHost.Width = lay.PinnedWidth;
        _scrollPanel.Margin = new Thickness(lay.PinnedWidth, 0, 0, 0);
        UpdateScrollClip();
    }

    private bool _pinnedBorderShown;
    private readonly RectangleGeometry _scrollClip = new();

    private void SyncHorizontalOffset()
    {
        double offset = Layout.Current.HorizontalOffset;
        _pinnedTranslate.X = offset;

        bool showBorder = offset > 0.5 && Layout.Current.PinnedWidth > 0;
        if (showBorder != _pinnedBorderShown)
        {
            _pinnedBorderShown = showBorder;
            if (showBorder)
                _pinnedHost.SetResourceReference(Border.BorderBrushProperty, "Divider");
            else
                _pinnedHost.BorderBrush = Brushes.Transparent;
        }

        UpdateScrollClip();
    }

    private void UpdateScrollClip()
    {
        double offset = Layout.Current.HorizontalOffset;
        double pinnedW = Layout.Current.PinnedWidth;
        double scrollW = Math.Max(0, Layout.Current.TotalWidth - pinnedW);

        if (offset <= 0.1 || pinnedW <= 0)
        {
            if (_scrollPanel.Clip is not null) _scrollPanel.Clip = null;
            return;
        }

        double clipW = Math.Max(0, scrollW - offset);
        double clipH = ActualHeight > 0 ? ActualHeight : 120;
        _scrollClip.Rect = new Rect(offset, 0, clipW, clipH);
        if (!ReferenceEquals(_scrollPanel.Clip, _scrollClip))
            _scrollPanel.Clip = _scrollClip;
    }

    private FrameworkElement BuildCell(ListColumnState col, ListColumnMeta meta)
    {
        if (string.Equals(col.Id, "name", StringComparison.OrdinalIgnoreCase))
            return BuildNameCell();
        if (string.Equals(col.Id, "wave", StringComparison.OrdinalIgnoreCase))
            return BuildWaveCell();
        if (string.Equals(col.Id, "rating", StringComparison.OrdinalIgnoreCase))
            return BuildRatingCell();

        return BuildTextCell(col.Id, meta);
    }

    private static readonly Style NameWrapStyle = BuildNameWrapStyle();
    private static readonly Style AiTagVisStyle = BuildVisibilityStyle(nameof(AssetItem.HasAiTagText), showWhenTrue: false, Visibility.Collapsed);
    private static readonly Style RelTagVisStyle = BuildVisibilityStyle(nameof(AssetItem.HasRelatedBadge), showWhenTrue: false, Visibility.Collapsed);
    private static readonly Style MissingBadgeVisStyle = BuildMissingBadgeStyle();

    private static Style BuildNameWrapStyle()
    {
        var st = new Style(typeof(Border));
        st.Setters.Add(new Setter(Border.PaddingProperty, new Thickness(8, 0, 8, 0)));
        var aiTrig = new DataTrigger { Binding = new Binding(nameof(AssetItem.HasAiTagText)), Value = true };
        aiTrig.Setters.Add(new Setter(Border.PaddingProperty, new Thickness(8, 2, 8, 2)));
        var relTrig = new DataTrigger { Binding = new Binding(nameof(AssetItem.HasRelatedBadge)), Value = true };
        relTrig.Setters.Add(new Setter(Border.PaddingProperty, new Thickness(8, 2, 8, 2)));
        st.Triggers.Add(aiTrig);
        st.Triggers.Add(relTrig);
        st.Seal();
        return st;
    }

    private static Style BuildVisibilityStyle(string flagProp, bool showWhenTrue, Visibility altVis)
    {
        var st = new Style(typeof(TextBlock));
        var trig = new DataTrigger { Binding = new Binding(flagProp), Value = showWhenTrue };
        trig.Setters.Add(new Setter(VisibilityProperty, altVis));
        st.Triggers.Add(trig);
        st.Seal();
        return st;
    }

    private static Style BuildMissingBadgeStyle()
    {
        var st = new Style(typeof(Border));
        st.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        var trig = new DataTrigger { Binding = new Binding(nameof(AssetItem.IsMissing)), Value = true };
        trig.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible));
        st.Triggers.Add(trig);
        st.Seal();
        return st;
    }

    private FrameworkElement BuildNameCell()
    {
        var wrap = new Border
        {
            Background = Brushes.Transparent,
            Style = NameWrapStyle
        };

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var titleRow = new Grid();
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new TextBlock
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetBinding(TextBlock.TextProperty, new Binding(nameof(AssetItem.DisplayName)));
        title.SetBinding(ToolTipProperty, new Binding(nameof(AssetItem.DisplayName)));
        title.SetResourceReference(TextBlock.FontSizeProperty, "FontList");
        title.SetResourceReference(TextBlock.FontWeightProperty, "AssetNameFontWeight");
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        Grid.SetColumn(title, 0);
        titleRow.Children.Add(title);

        var missingText = new TextBlock { FontWeight = FontWeights.SemiBold };
        missingText.SetBinding(TextBlock.TextProperty, new Binding(nameof(AssetItem.MissingBadge)));
        missingText.SetResourceReference(TextBlock.FontSizeProperty, "FontCardMeta");
        missingText.SetResourceReference(TextBlock.ForegroundProperty, "OnWarn");
        var missingBadge = new Border
        {
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Style = MissingBadgeVisStyle,
            Child = missingText
        };
        missingBadge.SetResourceReference(Border.CornerRadiusProperty, "R6");
        missingBadge.SetResourceReference(Border.BackgroundProperty, "WarnBg");
        Grid.SetColumn(missingBadge, 1);
        titleRow.Children.Add(missingBadge);

        stack.Children.Add(titleRow);

        // AI 變體時間點／雙模共識／分數與相關提示（若有才顯示第二行；兩欄 Grid 確保省略號有效）
        var badges = new Grid();
        badges.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        badges.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var aiTag = CreateBadgeBlock(nameof(AssetItem.AiTagText), AiTagVisStyle, "Accent", marginLeft: 0);
        aiTag.SetResourceReference(TextBlock.FontSizeProperty, "FontListBadge");
        aiTag.SetBinding(ToolTipProperty, new Binding(nameof(AssetItem.AiTagText)));
        Grid.SetColumn(aiTag, 0);

        var relTag = CreateBadgeBlock(nameof(AssetItem.RelatedBadge), RelTagVisStyle, "TextTertiary", marginLeft: 8);
        Grid.SetColumn(relTag, 1);

        badges.Children.Add(aiTag);
        badges.Children.Add(relTag);
        stack.Children.Add(badges);

        wrap.Child = stack;
        return wrap;
    }

    private static TextBlock CreateBadgeBlock(string textProp, Style visStyle, string brushKey, double marginLeft)
    {
        var tb = new TextBlock
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(marginLeft, 0, 0, 0),
            Style = visStyle
        };
        tb.SetBinding(TextBlock.TextProperty, new Binding(textProp));
        tb.SetResourceReference(TextBlock.FontSizeProperty, "FontListMeta");
        tb.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return tb;
    }

    private FrameworkElement BuildWaveCell()
    {
        var outer = new Border
        {
            Padding = new Thickness(6, 0, 6, 0),
            Background = Brushes.Transparent
        };

        var plate = new Border
        {
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true,
            Cursor = Cursors.Hand
        };
        plate.SetResourceReference(FrameworkElement.HeightProperty, "ListWaveHeight");
        plate.SetResourceReference(Border.CornerRadiusProperty, "R7");
        plate.SetResourceReference(Border.BackgroundProperty, "WavePlate");

        var wv = new WaveformView();
        wv.SetBinding(WaveformView.WaveDataSourceProperty, new Binding(nameof(AssetItem.Wave)));
        wv.SetBinding(WaveformView.PlayheadFractionProperty, new Binding(nameof(AssetItem.Playhead)));
        wv.SetBinding(WaveformView.CursorFractionProperty, new Binding(nameof(AssetItem.CursorPos)));
        wv.SetResourceReference(WaveformView.WaveBrushProperty, "Wave");
        wv.SetResourceReference(WaveformView.PlayedBrushProperty, "Accent");
        wv.SetResourceReference(WaveformView.PlayheadBrushProperty, "Playhead");

        plate.MouseLeftButtonDown += (s, e) => HostWindow?.Wave_Seek(s!, e);
        plate.MouseLeftButtonUp += (s, e) => HostWindow?.Wave_MouseUp(s!, e);
        plate.LostMouseCapture += (s, e) => HostWindow?.Wave_LostCapture(s!, e);
        plate.MouseMove += (s, e) => HostWindow?.Wave_MouseMove(s!, e);
        plate.MouseLeave += (s, e) => HostWindow?.Wave_MouseLeave(s!, e);

        plate.Child = wv;
        outer.Child = plate;
        return outer;
    }

    private FrameworkElement BuildRatingCell()
    {
        var wrap = new Border
        {
            Padding = new Thickness(8, 0, 8, 0),
            Background = Brushes.Transparent
        };

        var stars = new StarRating
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        stars.SetBinding(StarRating.ValueProperty, new Binding(nameof(AssetItem.Rating)));
        stars.SetResourceReference(StarRating.FilledBrushProperty, "Accent");
        stars.SetResourceReference(StarRating.EmptyBrushProperty, "TextTertiary");
        stars.StarClicked += (s, e) => HostWindow?.Star_Click(s, e);
        System.Windows.Automation.AutomationProperties.SetName(stars, Lang.T("评分"));

        wrap.Child = stars;
        return wrap;
    }

    private static FrameworkElement BuildTextCell(string colId, ListColumnMeta meta)
    {
        var wrap = new Border
        {
            Padding = new Thickness(8, 0, 8, 0),
            Background = Brushes.Transparent
        };

        string propName = colId.ToLowerInvariant() switch
        {
            "duration" => nameof(AssetItem.DurationTableText),
            "channels" => nameof(AssetItem.ChannelsText),
            "bits" => nameof(AssetItem.BitsText),
            "samplerate" => nameof(AssetItem.SampleRateText),
            "format" => nameof(AssetItem.ExtText),
            "ucs" => nameof(AssetItem.UcsDisplayText),
            "description" => nameof(AssetItem.Description),
            "folder" => nameof(AssetItem.FolderPathText),
            "tags" => nameof(AssetItem.TagsText),
            "size" => nameof(AssetItem.SizeText),
            _ => nameof(AssetItem.DisplayName)
        };

        var tb = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = meta.AlignRight ? TextAlignment.Right : TextAlignment.Left
        };
        tb.SetBinding(TextBlock.TextProperty, new Binding(propName));

        if (colId is "duration" or "channels" or "bits" or "samplerate" or "format" or "size")
            tb.FontFamily = new FontFamily("Consolas, Microsoft YaHei UI");

        if (colId is "folder" or "description" or "tags" or "ucs")
            tb.SetBinding(ToolTipProperty, new Binding(propName));

        string fontKey = colId is "folder" or "format" ? "FontDetailSmall" : "FontList";
        string fgKey = colId switch
        {
            "ucs" => "Accent",
            "description" => "TextSecondary",
            _ => "TextTertiary"
        };
        tb.SetResourceReference(TextBlock.FontSizeProperty, fontKey);
        tb.SetResourceReference(TextBlock.ForegroundProperty, fgKey);

        wrap.Child = tb;
        return wrap;
    }

    private MainWindow? HostWindow => Window.GetWindow(this) as MainWindow;
}
