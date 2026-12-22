using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using SoundVault.App.Models;

namespace SoundVault.App.Services;

/// <summary>
/// 全局布局数值（v1.0.4）。
///
/// 为什么要有这个类：列表行是虚拟化的，行模板里想拿"窗口上某个值"用
/// <c>RelativeSource AncestorType=Window</c> 在部分场景下解析不到（实测：每行的名称列宽度
/// 各按自己的内容自适应，手柄横向位置因此一行一个样）。改成绑定一个**静态实例**，
/// 模板在哪一层都能解析，而且值一变所有行（含之后才生成的）同时更新。
/// </summary>
public sealed class Layout : INotifyPropertyChanged
{
    public static readonly Layout Current = new();

    private Layout()
    {
        ApplyColumns(ListColumns.DefaultStates(), structureChanged: true);
    }

    private double _nameColWidth = 220;

    /// <summary>列表视图里「名称」列的宽度（像素）。</summary>
    public double NameColWidth
    {
        get => _nameColWidth;
        set
        {
            if (Math.Abs(_nameColWidth - value) < 0.01) return;
            _nameColWidth = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NameColWidth)));
        }
    }

    private IReadOnlyList<ListColumnState> _columns = Array.Empty<ListColumnState>();
    public IReadOnlyList<ListColumnState> Columns => _columns;
    public int ColumnSchemaVersion { get; private set; }
    public double PinnedWidth { get; private set; }
    public double TotalWidth { get; private set; }

    private double _horizontalOffset;
    public double HorizontalOffset
    {
        get => _horizontalOffset;
        set
        {
            double v = value < 0 ? 0 : value;
            if (Math.Abs(_horizontalOffset - v) < 0.1) return;
            _horizontalOffset = v;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HorizontalOffset)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsHorizontallyScrolled)));
            HorizontalOffsetChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsHorizontallyScrolled => _horizontalOffset > 0.5;

    public event EventHandler? ColumnsChanged;
    public event EventHandler? ColumnWidthsChanged;
    public event EventHandler? HorizontalOffsetChanged;

    /// <summary>套用最新欄位組態，並通知列表行就地調整寬度或重建欄位結構。</summary>
    public void ApplyColumns(IReadOnlyList<ListColumnState> states, bool structureChanged)
    {
        _columns = states.Select(s => new ListColumnState
        {
            Id = s.Id,
            Visible = s.Visible,
            Width = s.Width,
            Pinned = s.Pinned
        }).ToList();

        double pinnedW = 0, totalW = 0;
        foreach (var c in _columns)
        {
            if (!c.Visible) continue;
            totalW += c.Width;
            if (c.Pinned) pinnedW += c.Width;
            if (string.Equals(c.Id, "name", StringComparison.OrdinalIgnoreCase))
                NameColWidth = c.Width;
        }

        PinnedWidth = pinnedW;
        TotalWidth = totalW;

        if (structureChanged)
        {
            ColumnSchemaVersion++;
            ColumnsChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            ColumnWidthsChanged?.Invoke(this, EventArgs.Empty);
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PinnedWidth)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TotalWidth)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
