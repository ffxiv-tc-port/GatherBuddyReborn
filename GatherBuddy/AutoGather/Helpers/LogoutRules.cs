namespace GatherBuddy.AutoGather.Helpers;

// 純判斷，不碰 Dalamud 與遊戲狀態（離線探針直接編譯這個檔）。
internal static class LogoutRules
{
    public enum Decision
    {
        Ignore,
        KeepForAutoRetainer,
        Stop,
    }

    // 登出即停，登入不自動開始；唯一例外是 AutoRetainer 多角色模式換角：那時已在讓位（Waiting），壓制租約也已歸還。
    public static Decision OnLogout(bool enabled, bool autoRetainerMultiMode, bool waiting)
    {
        if (!enabled)
            return Decision.Ignore;
        if (autoRetainerMultiMode && waiting)
            return Decision.KeepForAutoRetainer;
        return Decision.Stop;
    }
}
