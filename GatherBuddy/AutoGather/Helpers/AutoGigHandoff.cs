using System;

namespace GatherBuddy.AutoGather.Helpers;

// 本檔假設與契約：
// - 只描述「把刺魚交給 AutoHook 的自動刺魚」的呼叫順序與判斷；不碰遊戲狀態、不寫 log，IPC 經 IAutoGigPort 注入（離線探針直接驅動這份原始碼）。
// - 只在框架執行緒呼叫：AutoHook 端在框架執行緒上就地執行，不等下一幀。
// - 壓制租約由呼叫端處理：Borrow 之前放開、RestoreSwitch 之後取回。GatherBuddy 全程不按刺魚視窗，出手只有 AutoHook。
// - 任何一步擲例外都不往外傳，換成退回原因或結果欄位。
internal interface IAutoGigPort
{
    /// <summary>例外是不是「對方沒有這個端點」（舊版 AutoHook）。</summary>
    bool IsMissingEndpoint(Exception e);

    bool GetAutoGigState();
    string? GetSelectedGigPresetName();
    string CreateAndSelectAnonymousGigPreset(uint[] itemIds);
    void SetAutoGigState(bool state);
    bool DeleteAnonymousGigPreset(string name);
    void SetPresetAutogig(string name);
}

internal enum AutoGigFallback
{
    None,
    NotLoaded,
    OutdatedAutoHook,
    NoPresetForFish,
    CallFailed,
}

internal enum AutoGigIdleAction
{
    None,
    SwitchToAllFish,
    GiveUp,
}

internal sealed class AutoGigSession(uint spotId, uint nodeId, string presetName, string? originalPreset, bool originalEnabled, long startedMs)
{
    /// <summary>刺魚場（FishingSpot.Id）與要開的刺魚點（GatheringPoint 列號）；不存物件包裝。</summary>
    public readonly uint SpotId = spotId;
    public readonly uint NodeId = nodeId;

    /// <summary>目前選取的匿名刺魚 preset；換成全魚 preset 時跟著換。</summary>
    public string PresetName = presetName;

    /// <summary>交棒前選的刺魚 preset；null＝讀不到（不還原），空字串＝原本沒選（不必還原）。</summary>
    public readonly string? OriginalPreset = originalPreset;

    public readonly bool OriginalEnabled = originalEnabled;
    public readonly long StartedMs       = startedMs;

    /// <summary>送出互動的時刻（Environment.TickCount64）；0＝還沒送。</summary>
    public long OpenRequestedMs;

    /// <summary>第一次看到刺魚視窗的時刻；0＝還沒看到。</summary>
    public long WindowSeenMs;

    /// <summary>最近一次數到目標魚變多（或視窗剛開）的時刻；0＝還沒開始計。</summary>
    public long LastProgressMs;

    public int  LastCount;
    public bool SwitchedToAllFish;

    /// <summary>換全魚 preset 時沒刪到的舊匿名 preset；呼叫端接手當殘留清理，非 null 期間不可遺失。</summary>
    public string? LeftoverPreset;
}

/// <summary>
/// 靠近刺魚點的計時：只累計連續兩次呼叫之間的時間，間隔超過 <see cref="MaxGapMs"/>（中途去做別的、產生路徑、讓位手動操作）不算，
/// 所以離開又回到同一個刺魚場不會一回來就判逾時。
/// </summary>
internal sealed class SpearApproachTimer
{
    public const long MaxGapMs = 1_000;

    private long _lastMs;
    private long _elapsedMs;
    private bool _running;

    public void Restart()
    {
        _elapsedMs = 0;
        _running   = false;
    }

    /// <summary>每次分派到這個刺魚場時呼叫；回累計的毫秒數。</summary>
    public long Tick(long nowMs)
    {
        if (_running && nowMs - _lastMs is > 0 and <= MaxGapMs)
            _elapsedMs += nowMs - _lastMs;

        _running = true;
        _lastMs  = nowMs;
        return _elapsedMs;
    }
}

internal readonly record struct AutoGigPresetCleanup(bool DeleteCalled, bool Deleted, bool Restored, string? SelectedAtCleanup, string? Error);

internal static class AutoGigHandoff
{
    /// <summary>開始的第 1～2 步：拍快照、建立並選取這些魚的匿名刺魚 preset。回 None 才有 <paramref name="session"/>。</summary>
    public static AutoGigFallback Begin(IAutoGigPort port, uint spotId, uint nodeId, uint[] itemIds, long nowMs,
        out AutoGigSession? session, out string detail)
    {
        session = null;
        detail  = string.Empty;
        string? original;
        bool    enabled;
        string  name;
        try
        {
            enabled  = port.GetAutoGigState();
            original = port.GetSelectedGigPresetName();
            name     = port.CreateAndSelectAnonymousGigPreset(itemIds) ?? string.Empty;
        }
        catch (Exception e)
        {
            detail = Describe(e);
            return port.IsMissingEndpoint(e) ? AutoGigFallback.OutdatedAutoHook : AutoGigFallback.CallFailed;
        }

        if (name.Length == 0)
        {
            detail = "CreateAndSelectAnonymousGigPreset 回空字串";
            return AutoGigFallback.NoPresetForFish;
        }

        session = new AutoGigSession(spotId, nodeId, name, original, enabled, nowMs);
        return AutoGigFallback.None;
    }

    /// <summary>開始的第 3 步（呼叫端已放開壓制租約）：借開自動刺魚。不是 None 就要走收尾。</summary>
    public static AutoGigFallback Borrow(IAutoGigPort port, out string detail)
    {
        detail = string.Empty;
        try
        {
            port.SetAutoGigState(true);
            return AutoGigFallback.None;
        }
        catch (Exception e)
        {
            detail = Describe(e);
            return port.IsMissingEndpoint(e) ? AutoGigFallback.OutdatedAutoHook : AutoGigFallback.CallFailed;
        }
    }

    /// <summary>收尾第 1 步：還原自動刺魚開關。回 null＝成功。</summary>
    public static string? RestoreSwitch(IAutoGigPort port, AutoGigSession session)
    {
        try
        {
            port.SetAutoGigState(session.OriginalEnabled);
            return null;
        }
        catch (Exception e)
        {
            return "SetAutoGigState " + Describe(e);
        }
    }

    /// <summary>
    /// 收尾第 2～4 步：先讀目前選的、只刪自己建的那一個；目前選的仍是它才選回原本的。
    /// 原本選的是別人的匿名 preset 不選回（理由同 <see cref="AutoHookHandoff.CleanupPreset"/>）。
    /// </summary>
    public static AutoGigPresetCleanup CleanupPreset(IAutoGigPort port, string presetName, string? originalPreset)
    {
        if (presetName.Length == 0 || !presetName.StartsWith(AutoHookHandoff.AnonPrefix, StringComparison.Ordinal))
            return default;

        string? current = null;
        string? error   = null;
        try
        {
            current = port.GetSelectedGigPresetName();
        }
        catch (Exception e)
        {
            error = "GetSelectedGigPresetName " + Describe(e);
        }

        bool deleted;
        try
        {
            deleted = port.DeleteAnonymousGigPreset(presetName);
        }
        catch (Exception e)
        {
            return new AutoGigPresetCleanup(false, false, false, current, JoinError(error, "DeleteAnonymousGigPreset " + Describe(e)));
        }

        var restored = false;
        if (current == presetName && !string.IsNullOrEmpty(originalPreset)
         && !originalPreset.StartsWith(AutoHookHandoff.AnonPrefix, StringComparison.Ordinal))
        {
            try
            {
                port.SetPresetAutogig(originalPreset);
                restored = true;
            }
            catch (Exception e)
            {
                error = JoinError(error, "SetPresetAutogig " + Describe(e));
            }
        }

        return new AutoGigPresetCleanup(true, deleted, restored, current, error);
    }

    /// <summary>
    /// 閒置退路第一段：建立並選取「本刺魚場全部的魚」的 preset，成功才刪掉舊的。
    /// 回新名稱；失敗回 null（舊 preset 仍選著、仍在 session 裡），<paramref name="detail"/> 說明原因。
    /// </summary>
    public static string? SwitchPreset(IAutoGigPort port, AutoGigSession session, uint[] itemIds, out string detail)
    {
        detail = string.Empty;
        string name;
        try
        {
            name = port.CreateAndSelectAnonymousGigPreset(itemIds) ?? string.Empty;
        }
        catch (Exception e)
        {
            detail = "CreateAndSelectAnonymousGigPreset " + Describe(e);
            return null;
        }

        if (name.Length == 0)
        {
            detail = "CreateAndSelectAnonymousGigPreset 回空字串";
            return null;
        }

        var old = session.PresetName;
        session.PresetName = name;
        try
        {
            port.DeleteAnonymousGigPreset(old);
        }
        catch (Exception e)
        {
            session.LeftoverPreset = old;
            detail                 = $"舊 preset「{old}」沒刪到：DeleteAnonymousGigPreset {Describe(e)}";
        }

        return name;
    }

    /// <summary>
    /// 刺魚視窗開著的每一幀呼叫：數量變多就重計時；連續 <paramref name="idleMs"/> 沒變多，
    /// 第一次回 SwitchToAllFish、換過之後再一次回 GiveUp。
    /// </summary>
    public static AutoGigIdleAction CheckIdle(AutoGigSession session, int count, long nowMs, long idleMs)
    {
        if (session.LastProgressMs == 0 || count > session.LastCount)
        {
            session.LastProgressMs = nowMs;
            session.LastCount      = count;
            return AutoGigIdleAction.None;
        }

        session.LastCount = count;
        if (nowMs - session.LastProgressMs < idleMs)
            return AutoGigIdleAction.None;

        if (session.SwitchedToAllFish)
            return AutoGigIdleAction.GiveUp;

        session.SwitchedToAllFish = true;
        session.LastProgressMs    = nowMs;
        return AutoGigIdleAction.SwitchToAllFish;
    }

    private static string Describe(Exception e)
        => $"{e.GetType().Name}: {e.Message}";

    private static string JoinError(string? error, string part)
        => error == null ? part : error + "；" + part;
}
