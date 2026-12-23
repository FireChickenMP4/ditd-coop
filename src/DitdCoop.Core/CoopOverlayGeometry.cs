namespace DitdCoop.Core;

/// <summary>
/// 联机 IMGUI 面板的虚拟布局常量与指针命中换算：屏幕坐标先按 UI 缩放系数换算回虚拟坐标，
/// 供 CoopOverlayUi 绘制与 CoopRuntimeController 命中判定共用，纯 .NET 便于 L1 单测。
/// </summary>
public static class CoopOverlayGeometry
{
    public const float PanelWidth = 420f;
    public const float PanelHeight = 600f;
    public const float PanelTop = 38f;
    public const float PanelRightMargin = 8f;
    public const float DefaultUiScale = 1.5f;

    /// <summary>判断 Unity 屏幕坐标（原点左下）是否落在展开的面板矩形内。</summary>
    public static bool IsOverPanel(float screenWidth, float screenHeight, float scale, float pointX, float pointYFromBottom, bool expanded)
    {
        if (!expanded) return false;
        float s = scale > 0f ? scale : DefaultUiScale;
        float viewWidth = screenWidth / s;
        float viewHeight = screenHeight / s;
        float maxHeight = System.Math.Max(260f, viewHeight - 48f);
        float panelHeight = System.Math.Min(PanelHeight, maxHeight);
        float guiX = pointX / s;
        float guiY = (screenHeight - pointYFromBottom) / s;
        float panelX = System.Math.Max(PanelRightMargin, viewWidth - PanelWidth - PanelRightMargin);
        return guiX >= panelX && guiX <= panelX + PanelWidth
            && guiY >= PanelTop && guiY <= PanelTop + panelHeight;
    }
}
