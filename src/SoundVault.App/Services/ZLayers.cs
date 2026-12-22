namespace SoundVault.App.Services;

/// <summary>
/// 自绘层序号唯一来源（规范 §2.4）。
/// 业务代码里的 <c>Panel.ZIndex="数字"</c> 一律改引用这里的常量。
/// </summary>
public static class ZLayers
{
    public const int Inline = 1;        // 行内浮起元素
    public const int Floating = 10;     // 悬浮按钮
    public const int Dropdown = 100;    // 下拉 / 右键菜单
    public const int DragGhost = 900;   // 拖拽预览 / 落点提示
    public const int Modal = 1000;      // 模态遮罩
    public const int Toast = 5000;      // toast
    public const int Hint = 9500;       // 引导提示气泡
    public const int Spotlight = 99999; // 新手引导聚光灯
}
