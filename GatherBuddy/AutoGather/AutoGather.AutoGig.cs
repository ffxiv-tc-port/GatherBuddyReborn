using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dalamud.Plugin.Ipc.Exceptions;
using ECommons.LanguageHelpers;
using GatherBuddy.AutoGather.Extensions;
using GatherBuddy.AutoGather.Helpers;
using GatherBuddy.Classes;
using GatherBuddy.Plugin;
using Fish = GatherBuddy.Classes.Fish;

namespace GatherBuddy.AutoGather;

// 本檔假設與契約：
// - 全部在框架執行緒（DoAutoGather、Enabled 的 setter、Dispose）；IPC 由 AutoHook 端就地執行。
// - 交棒狀態只存刺魚場 id、GatheringPoint 列號、道具 id 與 preset 名稱，不存原生指標或物件包裝。
// - GatherBuddy 不按刺魚視窗、也不替它關窗：出手只有 AutoHook 的自動刺魚；卡住時停止並請使用者手動關。
// - 建立的匿名刺魚 preset 名稱寫進設定目錄的記錄檔，收尾刪掉才清；沒收尾（遊戲當掉）就在下次載入後清。
public partial class AutoGather
{
    private const string AutoGigRecordFileName = "autogig_handoff.json";
    private const long   AutoGigOpenTimeoutMs  = 3_000;
    private const long   AutoGigQueueTimeoutMs = 15_000;

    private static readonly AutoGigIpcPort AutoGigPort = new();

    private AutoGigSession? _autoGigSession;

    // 交棒中要數的魚（目標魚；閒置退路換成本刺魚場全部的魚）。
    private Fish[] _autoGigCountFish = [];

    // 這一輪已提示過的退回原因；停用自動採集時清空。
    private readonly HashSet<AutoGigFallback> _autoGigNoticed = [];

    private string? _autoGigStalePreset;
    private string? _autoGigStaleOriginal;
    private long    _autoGigStaleRetryAtMs;
    private int     _autoGigStaleFailures;

    private sealed class AutoGigIpcPort : IAutoGigPort
    {
        public bool IsMissingEndpoint(Exception e)
            => e is IpcNotReadyError;

        public bool GetAutoGigState()
            => AutoHook.GetAutoGigState();

        public string? GetSelectedGigPresetName()
            => AutoHook.GetSelectedGigPresetName();

        public string CreateAndSelectAnonymousGigPreset(uint[] itemIds)
            => AutoHook.CreateAndSelectAnonymousGigPreset(itemIds);

        public void SetAutoGigState(bool state)
            => AutoHook.SetAutoGigState(state);

        public bool DeleteAnonymousGigPreset(string name)
            => AutoHook.DeleteAnonymousGigPreset(name);

        public void SetPresetAutogig(string name)
            => AutoHook.SetPresetAutogig(name);
    }

    private static string AutoGigRecordPath
        => Path.Combine(Dalamud.PluginInterface.ConfigDirectory.FullName, AutoGigRecordFileName);

    private void LoadAutoGigRecord()
    {
        try
        {
            var path = AutoGigRecordPath;
            if (!File.Exists(path))
                return;

            if (!AutoHookHandoff.TryParseRecord(File.ReadAllText(path), out var preset, out var original))
                return;

            _autoGigStalePreset   = preset;
            _autoGigStaleOriginal = original;
            GatherBuddy.Log.Information($"[自動刺魚交棒] 上次留下暫用刺魚 preset「{preset}」沒有收尾，AutoHook 可用時會刪掉。");
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Warning($"[自動刺魚交棒] 讀取交棒記錄失敗，上次若有殘留的暫用刺魚 preset 不會自動刪除：{e.GetType().Name}: {e.Message}");
        }
    }

    private static void WriteAutoGigRecord(string text)
        => ConfigFileSafety.EnqueueWrite(AutoGigRecordPath, text, "[自動刺魚交棒] 寫入交棒記錄失敗",
            s => GatherBuddy.Log.Warning(s));

    /// <summary>
    /// 交棒：拍快照 → 建立並選取目標魚的 preset → 記錄 → 放開壓制租約 → 借開自動刺魚。
    /// 回 true＝AutoHook 接手，呼叫端接著送互動；false＝已提示並把這些魚這一輪略過。
    /// </summary>
    private bool TryBeginAutoGig(FishingSpot spot, uint nodeId, Fish[] targets)
    {
        var ids = targets.Select(f => f.ItemId).ToArray();
        if (!AutoHookPresent())
        {
            FailAutoGig(targets, AutoGigFallback.NotLoaded, "AutoHook 不在已載入的插件裡");
            return false;
        }

        // 記錄檔只記一個 preset：殘留還沒清掉（或還沒放棄）前不開新的交棒，否則殘留的名字會被覆寫而漏刪。
        // 照重試間隔：站在刺魚點旁每幀都走到這裡，強制重試會在幾幀內用完放棄次數、把殘留留在 AutoHook 裡
        if (_autoGigStalePreset is { } stale)
            CleanupStaleAutoGigPreset(stale, false);
        if (_autoGigStalePreset != null)
            return false;

        var fallback = AutoGigHandoff.Begin(AutoGigPort, spot.Id, nodeId, ids, Environment.TickCount64, out var session, out var detail);
        if (fallback != AutoGigFallback.None || session == null)
        {
            FailAutoGig(targets, fallback, detail);
            return false;
        }

        _autoGigSession   = session;
        _autoGigCountFish = targets;
        WriteAutoGigRecord(AutoHookHandoff.FormatRecord(session.PresetName, session.OriginalPreset));

        AutoHookSuppression.RestoreNow("刺魚交給 AutoHook");
        fallback = AutoGigHandoff.Borrow(AutoGigPort, out detail);
        if (fallback != AutoGigFallback.None)
        {
            EndAutoGigSession("AutoHook 沒有接手", true);
            FailAutoGig(targets, fallback, detail);
            return false;
        }

        GatherBuddy.Log.Information(
            $"[自動刺魚交棒] 刺魚場 {spot.Name}（{spot.Id:X}）刺魚點 {nodeId} 交給 AutoHook：暫用刺魚 preset「{session.PresetName}」"
          + $"，魚 {string.Join("、", targets.Select(f => $"{f.Name[GatherBuddy.Language]}（{f.ItemId}）"))}"
          + $"，原本選的「{session.OriginalPreset ?? "?"}」、自動刺魚 {session.OriginalEnabled}。");
        return true;
    }

    /// <summary>
    /// 每個 DoAutoGather 在 ObserveTeleportBusy 之後呼叫（在 CanAct 之前：刺魚視窗開著時 CanAct 的值不明）。
    /// 回 true＝交棒中，這一幀其他事都不做。
    /// </summary>
    private bool TickAutoGig()
    {
        var session = _autoGigSession;
        if (session == null)
            return false;

        var now  = Environment.TickCount64;
        var open = SpearfishingWindowOpen;
        if (!GatherBuddy.Config.AutoGatherConfig.AutoSpearfish)
        {
            EndAutoGigSession("「自動刺魚」已關閉", true);
            return open;
        }

        if (FreeInventorySlots == 0)
        {
            EndAutoGigSession("背包滿了", true);
            StopForSpearfish("背包滿了，自動刺魚停下。", open);
            return true;
        }

        if (open)
        {
            AutoStatus = "Spearfishing with AutoHook...".Loc();
            if (session.WindowSeenMs == 0)
            {
                session.WindowSeenMs = now;
                _spearfishFailures   = 0;
                GatherBuddy.Log.Information($"[自動刺魚交棒] 刺魚視窗開了（刺魚點 {session.NodeId}，送出互動後 {now - session.OpenRequestedMs} 毫秒）。");
            }

            var idleMs = Math.Max(10, GatherBuddy.Config.AutoGatherConfig.SpearfishIdleSeconds) * 1000L;
            switch (AutoGigHandoff.CheckIdle(session, CountAutoGigFish(), now, idleMs))
            {
                case AutoGigIdleAction.SwitchToAllFish: SwitchAutoGigToAllFish(session, open); break;
                case AutoGigIdleAction.GiveUp:
                    EndAutoGigSession("刺魚視窗停住了", true);
                    StopForSpearfish($"刺魚視窗開著、換成全部的魚之後又 {idleMs / 1000} 秒沒刺到，自動採集停下。", true);
                    break;
            }

            return true;
        }

        if (session.WindowSeenMs != 0)
        {
            var spot = GatherBuddy.GameData.FishingSpots.GetValueOrDefault(session.SpotId);
            EndAutoGigSession("刺魚視窗關了", true);
            MarkSpearNodeVisited(spot, session.NodeId);
            _activeItemList.RequestUpdate();
            return true;
        }

        var waited = session.OpenRequestedMs == 0
            ? now - session.StartedMs >= AutoGigQueueTimeoutMs && !TaskManager.IsBusy
            : now - session.OpenRequestedMs >= AutoGigOpenTimeoutMs;
        if (!waited)
        {
            AutoStatus = "Opening the spearfishing window...".Loc();
            return true;
        }

        var failedSpot = GatherBuddy.GameData.FishingSpots.GetValueOrDefault(session.SpotId);
        EndAutoGigSession(session.OpenRequestedMs == 0 ? "互動沒有送出" : "刺魚視窗沒開", true);
        RecordSpearInteractFailure(failedSpot, session.NodeId);
        return true;
    }

    /// <summary>每個 DoAutoGather 都呼叫（在 Enabled 判斷之前）：上次沒收尾的暫用刺魚 preset 不等使用者再開自動採集就清。</summary>
    private void TickAutoGigStaleCleanup()
    {
        if (_autoGigStalePreset is { } stale)
            CleanupStaleAutoGigPreset(stale, false);
    }

    private int CountAutoGigFish()
    {
        var count = 0;
        foreach (var fish in _autoGigCountFish)
            count += fish.GetInventoryCount();
        return count;
    }

    private void SwitchAutoGigToAllFish(AutoGigSession session, bool windowOpen)
    {
        var spot = GatherBuddy.GameData.FishingSpots.GetValueOrDefault(session.SpotId);
        var     all    = spot?.Items ?? [];
        string? name   = null;
        var     detail = "查不到這個刺魚場的魚";
        if (all.Length > 0)
            name = AutoGigHandoff.SwitchPreset(AutoGigPort, session, all.Select(f => f.ItemId).ToArray(), out detail);

        if (detail.Length > 0)
            GatherBuddy.Log.Information($"[自動刺魚交棒] 換成全魚 preset：{detail}");

        if (name == null)
        {
            EndAutoGigSession("換不了全魚 preset", true);
            StopForSpearfish("刺魚視窗開著一段時間沒刺到目標魚，也換不了「刺這個點全部的魚」，自動採集停下。", windowOpen);
            return;
        }

        if (session.LeftoverPreset is { } leftover)
        {
            if (_autoGigStalePreset == null)
            {
                _autoGigStalePreset    = leftover;
                _autoGigStaleOriginal  = session.OriginalPreset;
                session.LeftoverPreset = null;
            }
            else
            {
                GatherBuddy.Log.Information($"[自動刺魚交棒] 舊的暫用刺魚 preset「{leftover}」沒刪到，又已有另一個殘留在等清理，可以在 AutoHook 裡手動刪除。");
            }
        }

        _autoGigCountFish = all;
        session.LastCount = CountAutoGigFish();
        WriteAutoGigRecord(AutoHookHandoff.FormatRecord(session.PresetName, session.OriginalPreset));
        GatherBuddy.Log.Information($"[自動刺魚交棒] 刺魚視窗開著 {GatherBuddy.Config.AutoGatherConfig.SpearfishIdleSeconds} 秒沒刺到目標魚，改用本刺魚點全部的魚「{name}」把次數用完。");
        Communicator.Print($"[GatherBuddy Reborn] 刺魚視窗開著一段時間沒刺到目標魚，改成刺這個刺魚點的全部魚，把次數用完讓視窗自己關掉。");
    }

    /// <summary>停止自動採集；刺魚視窗還開著就請使用者自己關（GatherBuddy 不按它）。不走 AbortAutoGather：它會收竿、關採集視窗、回家。</summary>
    private void StopForSpearfish(string reason, bool windowOpen)
    {
        var text = windowOpen ? reason + "刺魚視窗請手動關閉。" : reason;
        GatherBuddy.Log.Information($"[自動刺魚交棒] {text}");
        Communicator.PrintError($"[GatherBuddy Reborn] {text}");
        MarkSelfStop(text);
        Enabled = false;
    }

    /// <summary>收回控制權：還原自動刺魚開關 → 取回壓制租約（<paramref name="resuppress"/>）→ 只刪自己建的 preset → 必要時選回原本的。</summary>
    private void EndAutoGigSession(string reason, bool resuppress)
    {
        var session = _autoGigSession;
        if (session == null)
            return;

        _autoGigSession   = null;
        _autoGigCountFish = [];
        if (!AutoHookPresent())
        {
            _autoGigStalePreset   = session.PresetName;
            _autoGigStaleOriginal = session.OriginalPreset;
            GatherBuddy.Log.Information($"[自動刺魚交棒] 收回控制權（{reason}）：AutoHook 已經不在，暫用刺魚 preset 等它回來再刪。");
            return;
        }

        var switchError = AutoGigHandoff.RestoreSwitch(AutoGigPort, session);
        if (resuppress)
            AutoHookSuppression.SuppressNow();

        var cleanup = AutoGigHandoff.CleanupPreset(AutoGigPort, session.PresetName, session.OriginalPreset);
        if (cleanup.DeleteCalled)
        {
            WriteAutoGigRecord(string.Empty);
        }
        else
        {
            _autoGigStalePreset   = session.PresetName;
            _autoGigStaleOriginal = session.OriginalPreset;
        }

        GatherBuddy.Log.Information(
            $"[自動刺魚交棒] 收回控制權（{reason}）：自動刺魚還原為 {session.OriginalEnabled}"
          + $"，暫用刺魚 preset「{session.PresetName}」{(cleanup.Deleted ? "已刪除" : cleanup.DeleteCalled ? "已不在" : "沒刪到（下次再刪）")}"
          + $"，收尾時選的是「{cleanup.SelectedAtCleanup ?? "?"}」{(cleanup.Restored ? $"，已選回「{session.OriginalPreset}」" : "，不選回")}"
          + (switchError == null && cleanup.Error == null ? "。" : $"。失敗：{switchError}{cleanup.Error}"));
    }

    private void CleanupStaleAutoGigPreset(string preset, bool now)
    {
        var tick = Environment.TickCount64;
        if (!now && tick < _autoGigStaleRetryAtMs)
            return;

        _autoGigStaleRetryAtMs = tick + AutoHookStaleRetryMs;
        if (!AutoHookPresent())
            return;

        var cleanup = AutoGigHandoff.CleanupPreset(AutoGigPort, preset, _autoGigStaleOriginal);
        if (!cleanup.DeleteCalled && ++_autoGigStaleFailures < AutoHookStaleMaxFailures)
            return;

        var original = _autoGigStaleOriginal;
        _autoGigStalePreset   = null;
        _autoGigStaleOriginal = null;
        _autoGigStaleFailures = 0;
        if (_autoGigSession == null)
            WriteAutoGigRecord(string.Empty);

        GatherBuddy.Log.Information(cleanup.DeleteCalled
            ? $"[自動刺魚交棒] 清掉上次殘留的暫用刺魚 preset「{preset}」：{(cleanup.Deleted ? "已刪除" : "已經不在")}"
          + $"{(cleanup.Restored ? $"，已選回「{original}」" : string.Empty)}。"
            : $"[自動刺魚交棒] 連續 {AutoHookStaleMaxFailures} 次刪不掉上次殘留的暫用刺魚 preset「{preset}」，放棄（{cleanup.Error}）；可以在 AutoHook 裡手動刪除。");
    }

    /// <summary>交不出去：這些魚這一輪略過；同一種原因只在聊天欄提示一次。GatherBuddy 不自己刺。</summary>
    private void FailAutoGig(Fish[] targets, AutoGigFallback reason, string detail)
    {
        foreach (var fish in targets)
            _activeItemList.BlockSpearfish(fish.ItemId);

        var names = string.Join("、", targets.Select(f => $"「{f.Name[GatherBuddy.Language]}」"));
        GatherBuddy.Log.Information($"[自動刺魚交棒] {names} 交不給 AutoHook，這一輪略過：{reason}（{detail}）。");
        if (!_autoGigNoticed.Add(reason))
            return;

        Communicator.PrintError($"[GatherBuddy Reborn] 刺魚{names}交不給 AutoHook 自動刺，這一輪略過，請自己去刺：{AutoGigFallbackText(reason)}");
    }

    private static string AutoGigFallbackText(AutoGigFallback reason)
        => reason switch
        {
            AutoGigFallback.NotLoaded        => "AutoHook 沒有安裝或沒有載入。",
            AutoGigFallback.OutdatedAutoHook => "AutoHook 版本太舊，請更新 AutoHook。",
            AutoGigFallback.NoPresetForFish  => "AutoHook 的魚資料裡沒有這條魚，建不了刺魚 preset。",
            _                                => "呼叫 AutoHook 失敗（詳見 log）。",
        };
}
