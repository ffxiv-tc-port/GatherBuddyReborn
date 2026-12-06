using ECommons.ImGuiMethods;
using System;
using System.Numerics;
using Dalamud.Interface.Utility;
using Dalamud.Bindings.ImGui;

namespace GatherBuddy.Gui;

public partial class Interface
{
    public static Vector2 IconSize;
    public static Vector2 WeatherIconSize;
    public static Vector2 SmallIconSize;
    public static Vector2 LineIconSize;
    public static Vector2 ItemSpacing;
    public static Vector2 FramePadding;
    public static Vector2 IconButtonSize;
    public static float   SelectorWidth;
    public static float   SetInputWidth;
    public static Vector2 HorizontalSpace = Vector2.Zero;
    public static float   TextHeight;
    public static float   TextHeightSpacing;
    public static float   Scale;

    private static void SetupValues()
    {
        Scale             = ImGuiHelpers.GlobalScale;
        ItemSpacing       = ImGui.GetStyle().ItemSpacing;
        FramePadding      = ImGui.GetStyle().FramePadding;
        SelectorWidth     = Math.Max(ImGui.GetWindowSize().X * 0.15f, 150f.Scale());
        SetInputWidth     = 200f.Scale();
        TextHeight        = ImGui.GetTextLineHeight();
        TextHeightSpacing = ImGui.GetTextLineHeightWithSpacing();
        IconSize          = new Vector2(40, 40).Scale();
        WeatherIconSize   = new Vector2(30, 30).Scale();
        SmallIconSize     = new Vector2(20, 20).Scale();
        LineIconSize      = new Vector2(TextHeight,             TextHeight);
        IconButtonSize    = new Vector2(ImGui.GetFrameHeight(), 0);
    }

    private static float TextWidth(string text)
        => ImGui.CalcTextSize(text).X + ItemSpacing.X;
}
