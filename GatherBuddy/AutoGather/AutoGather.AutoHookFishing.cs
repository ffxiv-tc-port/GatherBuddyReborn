using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Dalamud.Plugin.Ipc.Exceptions;
using ECommons.ExcelServices;
using ECommons.GameHelpers;
using ECommons.LanguageHelpers;
using GatherBuddy.AutoGather.Helpers;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Plugin;
using Fish = GatherBuddy.Classes.Fish;

namespace GatherBuddy.AutoGather;

// 本檔假設與契約：
// - 全部在框架執行緒（DoAutoGather、Enabled 的 setter、Dispose）；IPC 由 AutoHook 端就地執行。
// - 交棒狀態只存魚的道具 id、站位座標與 preset 名稱，不存原生指標或物件包裝；玩家狀態每次重讀。
// - 交棒期間 GatherBuddy 不拋竿不提鉤；移動、站位、魚警戒、停留時間、數量與停止仍由 GatherBuddy 管，離開前先收尾。
// - 建立的匿名 preset 名稱寫進設定目錄的記錄檔，收尾刪掉才清；沒收尾（遊戲當掉）就在下次載入後清。
public partial class AutoGather
{
    private const string AutoHookRecordFileName   = "autohook_handoff.json";
    private const float  AutoHookStationRadius    = 3f;
    private const long   AutoHookStaleRetryMs     = 10_000;
    private const int    AutoHookStaleMaxFailures = 3;

    private static readonly AutoHookIpcPort AutoHookPort = new();

    private AutoHookHandoffSession? _autoHookFishing;
    private Vector3                 _autoHookStation;

    // 這一輪自動採集已退回 GatherBuddy 自己釣的魚（道具 id）：不再交棒、也不再提示；停用自動採集時清空。
    private readonly HashSet<uint> _autoHookFallbackFish = [];

    private string? _autoHookStalePreset;
    private string? _autoHookStaleOriginal;
    private long    _autoHookStaleRetryAtMs;
    private int     _autoHookStaleFailures;

    private sealed class AutoHookIpcPort : IAutoHookFishingPort
    {
        public bool IsMissingEndpoint(Exception e)
            => e is IpcNotReadyError;

        public string? GetSelectedPresetName()
            => AutoHook.GetSelectedPresetName();

        public bool GetPluginState()
            => AutoHook.GetPluginState();

        public bool GetAutoStartFishing()
            => AutoHook.GetAutoStartFishing();

        public string CreateAndSelectAnonymousPresetForFish(uint itemId, bool timers, bool intuitionPrep)
            => AutoHook.CreateAndSelectAnonymousPresetForFish(itemId, timers, intuitionPrep);

        public void SetPluginState(bool state)
            => AutoHook.SetPluginState(state);

        public void SetAutoStartFishing(bool state)
            => AutoHook.SetAutoStartFishing(state);

        public bool GetEffectivePluginState()
            => AutoHook.GetEffectivePluginState();

        public bool DeleteAnonymousPreset(string name)
            => AutoHook.DeleteAnonymousPreset(name);

        public void SetPreset(string name)
            => AutoHook.SetPreset(name);
    }

    private static string AutoHookRecordPath
        => Path.Combine(Dalamud.PluginInterface.ConfigDirectory.FullName, AutoHookRecordFileName);

    private static bool AutoHookPresent()
    {
        try
        {
            return AutoHook.Enabled;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void LoadAutoHookRecord()
    {
        try
        {
            var path = AutoHookRecordPath;
            if (!File.Exists(path))
                return;

            var text = File.ReadAllText(path);
            if (!AutoHookHandoff.TryParseRecord(text, out var preset, out var original))
                return;

            _autoHookStalePreset   = preset;
            _autoHookStaleOriginal = original;
            GatherBuddy.Log.Information($"[AutoHook 交棒] 上次留下暫用 preset「{preset}」沒有收尾，AutoHook 可用時會刪掉。");
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Warning($"[AutoHook 交棒] 讀取交棒記錄失敗，上次若有殘留的暫用 preset 不會自動刪除：{e.GetType().Name}: {e.Message}");
        }
    }

    private static void WriteAutoHookRecord(string text)
        => ConfigFileSafety.EnqueueWrite(AutoHookRecordPath, text, "[AutoHook 交棒] 寫入交棒記錄失敗",
            s => GatherBuddy.Log.Warning(s));

    /// <summary>每個 DoAutoGather 開頭呼叫（在 AutoHookSuppression.Sync 之前）：清上次的殘留、交棒中離開釣點就收尾。</summary>
    private void TickAutoHookFishing()
    {
        if (_autoHookStalePreset != null)
            CleanupStaleAutoHookPreset(false);

        if (_autoHookFishing == null)
            return;

        if (!_enabled)
            EndAutoHookFishing("自動採集沒有在跑", false);
        else if (!GatherBuddy.Config.AutoGatherConfig.FishWithAutoHook)
            EndAutoHookFishing("「釣魚交給 AutoHook」已關閉", true);
        else if (!Player.Available || Player.Job != Job.FSH)
            EndAutoHookFishing("不是捕魚人", true);
        else if (!IsGathering && !IsFishing && Vector3.Distance(Player.Position, _autoHookStation) > AutoHookStationRadius)
            EndAutoHookFishing("離開了站位", true);
    }

    /// <summary>
    /// DoFishingTasks 在拋竿提鉤之前呼叫。回 true＝AutoHook 在釣，GatherBuddy 這一輪不拋竿不提鉤。
    /// <paramref name="verifiedStation"/> 只有「到點且確認能拋竿」時才有值，交棒只從那裡開始。
    /// </summary>
    private bool FishingByAutoHook(GatherTarget target, Vector3? verifiedStation)
    {
        var fish    = target.Fish!;
        var session = _autoHookFishing;
        if (session != null)
        {
            if (session.FishItemId != fish.ItemId)
            {
                EndAutoHookFishing("換了目標魚", true);
            }
            else if (AutoHookHandoff.IsIdleTooLong(session, IsGathering || IsFishing, Environment.TickCount64))
            {
                EndAutoHookFishing("AutoHook 沒有拋竿", true);
                NoticeAutoHookFallback(fish, AutoHookFallback.NotCasting,
                    $"交棒後連續 {AutoHookHandoff.NotCastingTimeoutMs / 1000} 秒沒有進入釣魚狀態");
                return false;
            }
            else
            {
                AutoStatus = "Fishing with AutoHook...".Loc();
                return true;
            }
        }

        if (verifiedStation is not { } station
         || !GatherBuddy.Config.AutoGatherConfig.FishWithAutoHook
         || fish.IsSpearFish
         || _autoHookFallbackFish.Contains(fish.ItemId))
            return false;

        return TryStartAutoHookFishing(fish, station);
    }

    private bool TryStartAutoHookFishing(Fish fish, Vector3 station)
    {
        if (!AutoHookPresent())
        {
            NoticeAutoHookFallback(fish, AutoHookFallback.NotLoaded, "AutoHook 不在已載入的插件裡");
            return false;
        }

        if (_autoHookStalePreset != null)
            CleanupStaleAutoHookPreset(true);

        var useSelected = GatherBuddy.Config.AutoGatherConfig.AutoHookUseSelectedPreset;
        var fallback    = AutoHookHandoff.Begin(AutoHookPort, fish.ItemId, useSelected, out var session, out var detail);
        if (fallback != AutoHookFallback.None || session == null)
        {
            NoticeAutoHookFallback(fish, fallback, detail);
            return false;
        }

        _autoHookFishing = session;
        _autoHookStation = station;
        if (session.PresetName.Length > 0)
            WriteAutoHookRecord(AutoHookHandoff.FormatRecord(session.PresetName, session.OriginalPreset));

        AutoHookSuppression.RestoreNow("釣魚交給 AutoHook");
        fallback = AutoHookHandoff.Borrow(AutoHookPort, out detail);
        if (fallback != AutoHookFallback.None)
        {
            EndAutoHookFishing("AutoHook 沒有接手", true);
            NoticeAutoHookFallback(fish, fallback, detail);
            return false;
        }

        GatherBuddy.Log.Information(
            $"[AutoHook 交棒] {fish.Name[GatherBuddy.Language]}（{fish.ItemId}）交給 AutoHook 釣："
          + (useSelected ? "用使用者選的 preset" : $"暫用 preset「{session.PresetName}」")
          + $"，原本選的「{session.OriginalPreset ?? "?"}」、啟用 {session.OriginalEnabled}、自動拋竿 {session.OriginalAutoStart}"
          + $"，站位 ({station.X:F1},{station.Y:F1},{station.Z:F1})。");
        AutoStatus = "Fishing with AutoHook...".Loc();
        return true;
    }

    /// <summary>收回控制權：還原開關 → 取回壓制租約（<paramref name="resuppress"/>）→ 只刪自己建的 preset → 必要時選回原本的。不收竿，由呼叫端的既有流程收。</summary>
    private void EndAutoHookFishing(string reason, bool resuppress)
    {
        var session = _autoHookFishing;
        if (session == null)
            return;

        _autoHookFishing = null;
        if (!AutoHookPresent())
        {
            // AutoHook 卸載時開關隨它歸零；它存過的暫用 preset 還在設定檔裡，留給下次清。
            if (session.PresetName.Length > 0)
            {
                _autoHookStalePreset   = session.PresetName;
                _autoHookStaleOriginal = session.OriginalPreset;
            }

            GatherBuddy.Log.Information($"[AutoHook 交棒] 收回控制權（{reason}）：AutoHook 已經不在，暫用 preset 等它回來再刪。");
            return;
        }

        var switchError = AutoHookHandoff.RestoreSwitches(AutoHookPort, session);
        if (resuppress)
            AutoHookSuppression.SuppressNow();

        var cleanup = AutoHookHandoff.CleanupPreset(AutoHookPort, session.PresetName, session.OriginalPreset);
        if (session.PresetName.Length > 0)
        {
            if (cleanup.DeleteCalled)
            {
                WriteAutoHookRecord(string.Empty);
            }
            else
            {
                _autoHookStalePreset   = session.PresetName;
                _autoHookStaleOriginal = session.OriginalPreset;
            }
        }

        GatherBuddy.Log.Information(
            $"[AutoHook 交棒] 收回控制權（{reason}）：啟用還原為 {session.OriginalEnabled}、自動拋竿還原為 {session.OriginalAutoStart}"
          + (session.PresetName.Length == 0
                ? "，用的是使用者自己的 preset，不刪不還原"
                : $"，暫用 preset「{session.PresetName}」{(cleanup.Deleted ? "已刪除" : cleanup.DeleteCalled ? "已不在" : "沒刪到（下次再刪）")}"
              + $"，收尾時選的是「{cleanup.SelectedAtCleanup ?? "?"}」{(cleanup.Restored ? $"，已選回「{session.OriginalPreset}」" : "，不選回")}")
          + (switchError == null && cleanup.Error == null ? "。" : $"。失敗：{switchError}{cleanup.Error}"));
    }

    private void CleanupStaleAutoHookPreset(bool now)
    {
        var preset = _autoHookStalePreset;
        if (preset == null)
            return;

        var tick = Environment.TickCount64;
        if (!now && tick < _autoHookStaleRetryAtMs)
            return;

        _autoHookStaleRetryAtMs = tick + AutoHookStaleRetryMs;
        if (!AutoHookPresent())
            return;

        var cleanup = AutoHookHandoff.CleanupPreset(AutoHookPort, preset, _autoHookStaleOriginal);
        if (!cleanup.DeleteCalled && ++_autoHookStaleFailures < AutoHookStaleMaxFailures)
            return;

        var original = _autoHookStaleOriginal;
        _autoHookStalePreset   = null;
        _autoHookStaleOriginal = null;
        _autoHookStaleFailures = 0;
        if (_autoHookFishing is not { PresetName.Length: > 0 })
            WriteAutoHookRecord(string.Empty);

        GatherBuddy.Log.Information(cleanup.DeleteCalled
            ? $"[AutoHook 交棒] 清掉上次殘留的暫用 preset「{preset}」：{(cleanup.Deleted ? "已刪除" : "已經不在")}"
          + $"{(cleanup.Restored ? $"，已選回「{original}」" : string.Empty)}。"
            : $"[AutoHook 交棒] 連續 {AutoHookStaleMaxFailures} 次刪不掉上次殘留的暫用 preset「{preset}」，放棄（{cleanup.Error}）；可以在 AutoHook 裡手動刪除。");
    }

    private void NoticeAutoHookFallback(Fish fish, AutoHookFallback reason, string detail)
    {
        if (!_autoHookFallbackFish.Add(fish.ItemId))
            return;

        var name = fish.Name[GatherBuddy.Language];
        GatherBuddy.Log.Information($"[AutoHook 交棒] {name}（{fish.ItemId}）改由 GatherBuddy 自己釣：{reason}（{detail}）。這一輪自動採集不再交棒這條魚。");
        Communicator.Print("[GatherBuddy Reborn] ?? will be fished by GatherBuddy itself instead of AutoHook: ??".Loc(name, AutoHookFallbackText(reason)));
    }

    private static string AutoHookFallbackText(AutoHookFallback reason)
        => reason switch
        {
            AutoHookFallback.NotLoaded           => "AutoHook is not installed or not loaded.".Loc(),
            AutoHookFallback.OutdatedAutoHook    => "This AutoHook version is too old. Please update AutoHook.".Loc(),
            AutoHookFallback.NoPresetForFish     => "AutoHook could not build a preset for this fish (usually its fish data is incomplete).".Loc(),
            AutoHookFallback.PausedByOtherPlugin => "AutoHook is paused by another plugin.".Loc(),
            AutoHookFallback.NotCasting          => "AutoHook did not cast within 15 seconds.".Loc(),
            _                                    => "Calling AutoHook failed (details in the log).".Loc(),
        };
}
