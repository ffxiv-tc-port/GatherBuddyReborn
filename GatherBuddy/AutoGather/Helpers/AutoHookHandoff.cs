using System;
using System.Text.Json;

namespace GatherBuddy.AutoGather.Helpers;

// 本檔假設與契約：
// - 只描述「把拋竿提鉤交給 AutoHook」的呼叫順序與判斷；不碰遊戲狀態、不寫 log，IPC 經 IAutoHookFishingPort 注入（離線探針直接驅動這份原始碼）。
// - 只在框架執行緒呼叫：AutoHook 端在框架執行緒上就地執行，不等下一幀。
// - 壓制租約由呼叫端處理：Borrow 之前放開、RestoreSwitches 之後取回。
// - 任何一步擲例外都不往外傳，換成退回原因或結果欄位。
internal interface IAutoHookFishingPort
{
    /// <summary>例外是不是「對方沒有這個端點」（舊版 AutoHook）。</summary>
    bool IsMissingEndpoint(Exception e);

    string? GetSelectedPresetName();
    bool GetPluginState();
    bool GetAutoStartFishing();
    string CreateAndSelectAnonymousPresetForFish(uint itemId, bool timers, bool intuitionPrep);
    void SetPluginState(bool state);
    void SetAutoStartFishing(bool state);
    bool GetEffectivePluginState();
    bool DeleteAnonymousPreset(string name);
    void SetPreset(string name);
}

internal enum AutoHookFallback
{
    None,
    NotLoaded,
    OutdatedAutoHook,
    NoPresetForFish,
    PausedByOtherPlugin,
    CallFailed,
    NotCasting,
}

internal sealed class AutoHookHandoffSession(uint fishItemId, string presetName, string? originalPreset, bool originalEnabled,
    bool originalAutoStart)
{
    public readonly uint FishItemId = fishItemId;

    /// <summary>這次建立的匿名 preset；空字串＝用使用者自己選的，收尾不刪也不還原。</summary>
    public readonly string PresetName = presetName;

    /// <summary>交棒前選的 preset；null＝讀不到（不還原），空字串＝原本沒選（不必還原）。</summary>
    public readonly string? OriginalPreset = originalPreset;

    public readonly bool OriginalEnabled   = originalEnabled;
    public readonly bool OriginalAutoStart = originalAutoStart;

    /// <summary>最近一次看到「沒在釣魚」的時刻（Environment.TickCount64）；0＝在釣。</summary>
    public long IdleSinceMs;
}

/// <summary>釣魚與刺魚交棒共用的 preset 收尾結果。</summary>
internal readonly record struct AnonPresetCleanup(bool DeleteCalled, bool Deleted, bool Restored, string? SelectedAtCleanup, string? Error);

internal static class AutoHookHandoff
{
    public const string AnonPrefix = "anon_";

    // 計時是國際服社群資料，錯了會靜默不提目標魚；不帶計時＝和 GatherBuddy 自己釣一樣只看咬鉤力道。
    public const bool Timers = false;

    // 有前置魚時 AutoHook 一律只設直感提鉤，不準備前置魚就永遠釣不到；沒有前置魚時這個旗標沒有作用。
    public const bool IntuitionPrep = true;

    public const long NotCastingTimeoutMs = 15_000;

    /// <summary>開始的第 1～2 步：拍快照、建立並選取這條魚的 preset。回 None 才有 <paramref name="session"/>。</summary>
    public static AutoHookFallback Begin(IAutoHookFishingPort port, uint fishItemId, bool useSelectedPreset,
        out AutoHookHandoffSession? session, out string detail)
    {
        session = null;
        detail  = string.Empty;
        string? original;
        bool    enabled, autoStart;
        try
        {
            original  = port.GetSelectedPresetName();
            enabled   = port.GetPluginState();
            autoStart = port.GetAutoStartFishing();
        }
        catch (Exception e)
        {
            detail = Describe(e);
            return port.IsMissingEndpoint(e) ? AutoHookFallback.OutdatedAutoHook : AutoHookFallback.CallFailed;
        }

        var name = string.Empty;
        if (!useSelectedPreset)
        {
            try
            {
                name = port.CreateAndSelectAnonymousPresetForFish(fishItemId, Timers, IntuitionPrep) ?? string.Empty;
            }
            catch (Exception e)
            {
                detail = Describe(e);
                return port.IsMissingEndpoint(e) ? AutoHookFallback.OutdatedAutoHook : AutoHookFallback.CallFailed;
            }

            if (name.Length == 0)
            {
                detail = "CreateAndSelectAnonymousPresetForFish 回空字串";
                return AutoHookFallback.NoPresetForFish;
            }
        }

        session = new AutoHookHandoffSession(fishItemId, name, original, enabled, autoStart);
        return AutoHookFallback.None;
    }

    /// <summary>開始的第 3～4 步（呼叫端已放開壓制租約）：借開啟用與自動拋竿，再確認實際生效。不是 None 就要走收尾。</summary>
    public static AutoHookFallback Borrow(IAutoHookFishingPort port, out string detail)
    {
        detail = string.Empty;
        try
        {
            port.SetPluginState(true);
            port.SetAutoStartFishing(true);
            if (port.GetEffectivePluginState())
                return AutoHookFallback.None;

            detail = "借開之後 GetEffectivePluginState 仍是 false";
            return AutoHookFallback.PausedByOtherPlugin;
        }
        catch (Exception e)
        {
            detail = Describe(e);
            return port.IsMissingEndpoint(e) ? AutoHookFallback.OutdatedAutoHook : AutoHookFallback.CallFailed;
        }
    }

    /// <summary>收尾第 1 步：還原兩個開關（各自獨立，一個失敗不影響另一個）。回 null＝都成功。</summary>
    public static string? RestoreSwitches(IAutoHookFishingPort port, AutoHookHandoffSession session)
    {
        string? error = null;
        try
        {
            port.SetAutoStartFishing(session.OriginalAutoStart);
        }
        catch (Exception e)
        {
            error = "SetAutoStartFishing " + Describe(e);
        }

        try
        {
            port.SetPluginState(session.OriginalEnabled);
        }
        catch (Exception e)
        {
            error = JoinError(error, "SetPluginState " + Describe(e));
        }

        return error;
    }

    /// <summary>
    /// 收尾第 2～4 步：先讀目前選的、只刪自己建的那一個；目前選的仍是它才選回原本的。
    /// 原本選的是別人的匿名 preset 不選回：它的主人（例如 ICE 交任務時清掉全部匿名 preset）可能已經刪了它，
    /// 而 SetPreset 找不到名字時會把選取清成預設 preset。
    /// </summary>
    public static AnonPresetCleanup CleanupPreset(IAutoHookFishingPort port, string presetName, string? originalPreset)
    {
        if (presetName.Length == 0)
            return default;

        return CleanupAnonPreset(presetName, originalPreset, port.GetSelectedPresetName, "GetSelectedPresetName ",
            port.DeleteAnonymousPreset, "DeleteAnonymousPreset ", port.SetPreset, "SetPreset ");
    }

    /// <summary>
    /// <see cref="CleanupPreset"/> 與刺魚版共用的第 2～4 步；兩邊只差端點，由委派帶入，
    /// <c>*Label</c> 是該端點寫進錯誤字串的前綴（含尾端空白）。
    /// </summary>
    internal static AnonPresetCleanup CleanupAnonPreset(string presetName, string? originalPreset,
        Func<string?> getSelected, string getSelectedLabel, Func<string, bool> delete, string deleteLabel,
        Action<string> select, string selectLabel)
    {
        string? current = null;
        string? error   = null;
        try
        {
            current = getSelected();
        }
        catch (Exception e)
        {
            error = getSelectedLabel + Describe(e);
        }

        bool deleted;
        try
        {
            deleted = delete(presetName);
        }
        catch (Exception e)
        {
            return new AnonPresetCleanup(false, false, false, current, JoinError(error, deleteLabel + Describe(e)));
        }

        var restored = false;
        if (current == presetName && !string.IsNullOrEmpty(originalPreset)
         && !originalPreset.StartsWith(AnonPrefix, StringComparison.Ordinal))
        {
            try
            {
                select(originalPreset);
                restored = true;
            }
            catch (Exception e)
            {
                error = JoinError(error, selectLabel + Describe(e));
            }
        }

        return new AnonPresetCleanup(true, deleted, restored, current, error);
    }

    /// <summary>交棒中每次輪到時呼叫：連續沒在釣魚超過 <see cref="NotCastingTimeoutMs"/> 回 true。</summary>
    public static bool IsIdleTooLong(AutoHookHandoffSession session, bool fishing, long nowMs)
    {
        if (fishing)
        {
            session.IdleSinceMs = 0;
            return false;
        }

        if (session.IdleSinceMs == 0)
        {
            session.IdleSinceMs = nowMs;
            return false;
        }

        return nowMs - session.IdleSinceMs >= NotCastingTimeoutMs;
    }

    private sealed class Record
    {
        public string  Preset   { get; set; } = string.Empty;
        public string? Original { get; set; }
    }

    public static string FormatRecord(string presetName, string? originalPreset)
        => JsonSerializer.Serialize(new Record { Preset = presetName, Original = originalPreset });

    /// <summary>空白或解不開回 false；只收匿名 preset 名稱。</summary>
    public static bool TryParseRecord(string text, out string presetName, out string? originalPreset)
    {
        presetName     = string.Empty;
        originalPreset = null;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        try
        {
            var r = JsonSerializer.Deserialize<Record>(text);
            if (r == null || string.IsNullOrEmpty(r.Preset) || !r.Preset.StartsWith(AnonPrefix, StringComparison.Ordinal))
                return false;

            presetName     = r.Preset;
            originalPreset = r.Original;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string Describe(Exception e)
        => $"{e.GetType().Name}: {e.Message}";

    internal static string JoinError(string? error, string part)
        => error == null ? part : error + "；" + part;
}
