using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Gui.Toast;
using Dalamud.Game.Text.SeStringHandling;
using ECommons.DalamudServices;
using ECommons.GameHelpers;
using ECommons.LanguageHelpers;
using ECommons.MathHelpers;
using FFXIVClientStructs.FFXIV.Client.Game;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Classes;
using GatherBuddy.FishTimer;
using GatherBuddy.Plugin;
using LogMessage = Lumina.Excel.Sheets.LogMessage;

namespace GatherBuddy.AutoGather;

// 本檔假設與契約：
// - 全部只在框架執行緒執行（DoAutoGather、聊天／提示事件、FishingParser 事件都在框架執行緒觸發）。
// - 站位狀態只存座標、釣場 id 與時間，不存任何原生指標或物件包裝；拋竿狀態每次檢查都重取。
// - 拋竿技能（Action 289）的 GetActionStatus 非 0 ＝「這個位置／面向不能拋竿」是未經實機證明的假設：
//   判錯的後果只是多換幾次站位，最後停止自動採集並告知，不會崩潰。
public partial class AutoGather
{
    private const uint  CastActionId         = 289;
    private const int   MaxCastNudges        = 3;
    private const float NudgeDistance        = 1f;
    private const float StationExcludeRadius = 2f;
    private const float WaryMinDistance      = 10f;
    private const long  StationSettleMs      = 1500;
    private const long  StationRecheckMs     = 1000;
    private const long  NudgeTimeoutMs       = 8000;
    private const long  WaryValidMs          = 15_000;
    private const long  WaryCooldownMs       = 10_000;

    private const uint FishWaryMessageId  = 5517;
    private const uint FishAmissMessageId = 3516;

    private sealed class FishStationState(uint spotId, string spotName, Vector3 basePosition, bool? fromLocal)
    {
        public readonly uint    SpotId       = spotId;
        public readonly string  SpotName     = spotName;
        public readonly Vector3 BasePosition = basePosition;
        public readonly bool?   FromLocal    = fromLocal;
        public          Vector3 Target       = basePosition;
        public          long    ArrivedAtMs;
        public          long    NextCheckAtMs;
        public          long    NudgeIssuedAtMs;
        public          int     Nudges;
        public          int     NonzeroStreak;
        public          bool    Verified;
        public          bool    SpotReportPending;
    }

    private FishStationState? _fishStation;

    // 挑過的站位 → 是否取自本機紀錄（給診斷行用）；只是附註，滿了就整份清掉。
    private readonly Dictionary<Vector3, bool> _fishStationSources = [];

    // 釣場 id → 這次自動採集期間判定不能拋竿的站位；停用自動採集時清空。
    private readonly Dictionary<uint, List<Vector3>> _excludedFishStations = [];

    private long   _fishWaryAtMs;
    private long   _fishWaryHandledAtMs;
    private uint   _fishWaryMessageId;
    private string _fishWarySource = string.Empty;

    // LogMessage 文字 → id，只收自動釣魚要認的幾列；啟動時依 id 讀一次，不在每則訊息掃整張表。
    private readonly Dictionary<string, uint> _fishLogMessageIds = BuildFishLogMessageIds();

    private static Dictionary<string, uint> BuildFishLogMessageIds()
    {
        var map = new Dictionary<string, uint>();
        try
        {
            var sheet = Svc.Data.GetExcelSheet<LogMessage>();
            foreach (var id in new uint[] { FishAmissMessageId, FishWaryMessageId, 5565, 5569 })
            {
                var text = sheet.GetRowOrDefault(id)?.Text.ExtractText().ReplaceLineEndings("");
                if (string.IsNullOrEmpty(text))
                    GatherBuddy.Log.Information($"[自動釣魚] 讀不到 LogMessage {id} 的文字，這則訊息不會被辨識。");
                else
                    map.TryAdd(text, id);
            }
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Error($"[自動釣魚] 讀取 LogMessage 失敗，魚警戒換位與擬餌判斷停用：{e.Message}");
        }

        return map;
    }

    /// <summary>站在站位上：1 米內；前移後導航已停、2 米內也算（導航不一定停得進 1 米）。</summary>
    private bool AtFishStation(Vector3 position)
    {
        var d = Vector3.Distance(position, Player.Position);
        if (d < 1)
            return true;

        return _fishStation is { NudgeIssuedAtMs: not 0 } st && st.Target == position && d < 2 && !IsPathing && !IsPathGenerating;
    }

    private bool TryGetFishLogMessageId(string text, out uint id)
        => _fishLogMessageIds.TryGetValue(text.ReplaceLineEndings(""), out id);

    private void OnQuestToastForFishing(ref SeString message, ref QuestToastOptions options, ref bool isHandled)
    {
        try
        {
            if (_enabled && TryGetFishLogMessageId(message.TextValue, out var id))
                NoteFishWary(id, "提示");
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Error($"[自動釣魚] 處理提示訊息失敗：{e.Message}");
        }
    }

    private void NoteFishWary(uint id, string source)
    {
        if (id is not (FishWaryMessageId or FishAmissMessageId) || !_enabled)
            return;

        var now = Environment.TickCount64;
        // 同一則警戒可能同時從聊天與提示進來；換位後一小段時間內的重複訊息不再觸發。
        if (now - _fishWaryAtMs < WaryCooldownMs || now - _fishWaryHandledAtMs < WaryCooldownMs)
            return;

        _fishWaryAtMs      = now;
        _fishWaryMessageId = id;
        _fishWarySource    = source;
        GatherBuddy.Log.Information($"[自動釣魚] 收到魚警戒訊息（LogMessage {id}，來自{source}）。");
    }

    private void OnBeganFishingForStation(FishingSpot? reported)
    {
        var st = _fishStation;
        if (!_enabled || st is not { SpotReportPending: true })
            return;

        st.SpotReportPending = false;
        var verdict = reported == null ? "未發現的釣場，無法比對" : reported.Id == st.SpotId ? "一致" : "不一致";
        GatherBuddy.Log.Information(
            $"[自動釣魚] 拋竿後遊戲回報釣場 {reported?.Name ?? "?"}（{reported?.Id.ToString() ?? "?"}），目標 {st.SpotName}（{st.SpotId}）⇒ {verdict}");
    }

    private void ResetFishStations()
    {
        _fishStation = null;
        _excludedFishStations.Clear();
        _fishStationSources.Clear();
        _fishWaryAtMs        = 0;
        _fishWaryHandledAtMs = 0;
    }

    private void RememberFishStation(FishRecorder.FishStation station)
    {
        if (_fishStationSources.Count >= 256)
            _fishStationSources.Clear();
        _fishStationSources[station.Position] = station.FromLocal;
    }

    private static string SourceName(bool? fromLocal)
        => fromLocal switch
        {
            true  => "本機",
            false => "內嵌",
            null  => "未知",
        };

    private static string Fmt(Vector3 v)
        => $"({v.X:F1},{v.Y:F1},{v.Z:F1})";

    private List<Vector3> ExcludedStationsFor(uint spotId)
    {
        if (!_excludedFishStations.TryGetValue(spotId, out var list))
            _excludedFishStations[spotId] = list = [];
        return list;
    }

    /// <summary>
    /// 收到魚警戒、人還在站位附近時，換到離目前站位至少 10 米的另一筆（取離玩家最近的）。
    /// 回 true＝已改派站位，這一輪不要再拋竿。
    /// </summary>
    private bool TryRelocateForWaryFish(GatherTarget fish, (Vector3 Position, Angle Rotation, DateTime Expiration) data)
    {
        if (_fishWaryAtMs == 0)
            return false;

        var now = Environment.TickCount64;
        if (now - _fishWaryAtMs > WaryValidMs)
        {
            _fishWaryAtMs = 0;
            return false;
        }

        if (Vector3.Distance(data.Position, Player.Position) > 5)
            return false;

        _fishWaryAtMs        = 0;
        _fishWaryHandledAtMs = now;
        var spot = fish.FishingSpot!;
        var pick = _plugin.FishRecorder.GetNearestPositionForFishingSpot(spot, Player.Position, ExcludedStationsFor(spot.Id),
            StationExcludeRadius, data.Position, WaryMinDistance);
        if (pick is not { } p || Vector3.Distance(p.Station.Position, data.Position) < 1)
        {
            GatherBuddy.Log.Information(
                $"[自動釣魚] 魚警戒（LogMessage {_fishWaryMessageId}，來自{_fishWarySource}）：釣場 {spot.Name}（{spot.Id}）沒有別的站位可換，留在原地。");
            return false;
        }

        RememberFishStation(p.Station);
        FishingSpotData[fish] = (p.Station.Position, p.Station.Rotation, data.Expiration);
        _fishStation          = null;
        AutoStatus            = "Fish are wary, moving to another position...".Loc();
        GatherBuddy.Log.Information(
            $"[自動釣魚] 魚警戒換點（LogMessage {_fishWaryMessageId}，來自{_fishWarySource}）：釣場 {spot.Name}（{spot.Id}）從 {Fmt(data.Position)} 換到 {Fmt(p.Station.Position)}，"
          + $"相距 {Vector3.Distance(p.Station.Position, data.Position):F1} 米，來源 {SourceName(p.Station.FromLocal)}"
          + (p.MetMinDistance ? string.Empty : $"（沒有 {WaryMinDistance:F0} 米外的站位，改用最遠的）"));
        return true;
    }

    /// <summary>
    /// 到點後確認這裡能拋竿。回 true＝可以開始釣；false＝還在等或已改派站位，這一輪不要拋竿。
    /// 不能拋竿就沿站位面向前移 1 米（最多 3 次），還不行就排除這個站位、改挑離玩家最近的下一筆。
    /// </summary>
    private unsafe bool FishStationReady(GatherTarget fish, (Vector3 Position, Angle Rotation, DateTime Expiration) data)
    {
        var spot = fish.FishingSpot!;
        var now  = Environment.TickCount64;
        var st   = _fishStation;
        if (st == null || st.SpotId != spot.Id || st.Target != data.Position)
        {
            _fishStation = st = new FishStationState(spot.Id, spot.Name, data.Position,
                _fishStationSources.TryGetValue(data.Position, out var local) ? local : null) { ArrivedAtMs = now };
        }

        if (st.Verified)
            return true;

        // 已經在釣＝這裡拋得了竿。
        if (IsGathering || IsFishing)
        {
            st.Verified          = true;
            st.SpotReportPending = true;
            return true;
        }

        var nudging = st.NudgeIssuedAtMs != 0 && now - st.NudgeIssuedAtMs < NudgeTimeoutMs && (IsPathing || IsPathGenerating);
        if (st.ArrivedAtMs == 0 || nudging)
            st.ArrivedAtMs = now;

        if (nudging || Dalamud.Conditions[ConditionFlag.Mounted] || IsPathing || IsPathGenerating
         || now - st.ArrivedAtMs < StationSettleMs || now < st.NextCheckAtMs)
        {
            AutoStatus = "Checking whether you can cast here...".Loc();
            return false;
        }

        // 餌不對時先讓 HandleReady 換餌（換完那一輪不會拋竿），下一輪再檢查。
        if (GetCorrectBaitId(fish) != GatherBuddy.CurrentBait.Current)
            return true;

        var status = ActionManager.Instance()->GetActionStatus(ActionType.Action, CastActionId);
        var head = $"[自動釣魚] 到點檢查：釣場 {spot.Name}（{spot.Id}）站位 {Fmt(st.BasePosition)} 來源 {SourceName(st.FromLocal)}，拋竿狀態 {status}";
        if (status == 0)
        {
            st.Verified          = true;
            st.SpotReportPending = true;
            GatherBuddy.Log.Information($"{head} ⇒ 可拋竿（前移 {st.Nudges} 次）");
            return true;
        }

        // 連兩次不能拋竿才算數，避開剛下坐騎、剛施放潛行這類短暫狀態。
        if (++st.NonzeroStreak < 2)
        {
            st.NextCheckAtMs = now + StationRecheckMs;
            AutoStatus       = "Checking whether you can cast here...".Loc();
            return false;
        }

        st.NonzeroStreak = 0;
        if (st.Nudges < MaxCastNudges)
        {
            st.Nudges++;
            st.NextCheckAtMs = now + StationRecheckMs;
            var rad     = data.Rotation.Rad;
            var forward = new Vector3(MathF.Sin(rad), 0, MathF.Cos(rad));
            var mesh    = VNavmesh.Query.Mesh.NearestPointSafe(Player.Position + forward * NudgeDistance, 0.5f, 1.0f);
            if (mesh is not { } next)
            {
                GatherBuddy.Log.Information($"{head} ⇒ 導航網格上找不到前方 1 米的點，原地再試（第 {st.Nudges}/{MaxCastNudges} 次）");
                return false;
            }

            GatherBuddy.Log.Information($"{head} ⇒ 前移 1 米（第 {st.Nudges}/{MaxCastNudges} 次）");
            st.Target             = next;
            st.NudgeIssuedAtMs    = now;
            st.ArrivedAtMs        = now;
            FishingSpotData[fish] = (next, data.Rotation, data.Expiration);
            AutoStatus            = "Adjusting position for casting...".Loc();
            // 走路過去：MoveToFishingSpot 沒上坐騎時會先上坐騎，1 米不值得。
            Navigate(next, false, data.Rotation);
            return false;
        }

        var excluded = ExcludedStationsFor(spot.Id);
        excluded.Add(st.BasePosition);
        excluded.Add(st.Target);
        var pick = _plugin.FishRecorder.GetNearestPositionForFishingSpot(spot, Player.Position, excluded, StationExcludeRadius, Player.Position, 0);
        if (pick is not { } p)
        {
            GatherBuddy.Log.Information($"{head} ⇒ 前移 {MaxCastNudges} 次仍不能拋竿，這個釣場的站位都試過了，停止自動採集");
            Communicator.PrintError(
                "Every recorded position at fishing spot ?? was tried and none allowed casting. Auto-Fishing cannot continue.".Loc(spot.Name));
            _fishStation = null;
            AbortAutoGather(reason: "No castable position left at that fishing spot.");
            return false;
        }

        RememberFishStation(p.Station);
        GatherBuddy.Log.Information(
            $"{head} ⇒ 前移 {MaxCastNudges} 次仍不能拋竿，排除這個站位，改挑最近的 {Fmt(p.Station.Position)}（距離 {Vector3.Distance(p.Station.Position, Player.Position):F1} 米，來源 {SourceName(p.Station.FromLocal)}）");
        FishingSpotData[fish] = (p.Station.Position, p.Station.Rotation, data.Expiration);
        _fishStation          = null;
        AutoStatus            = "Cannot cast here, moving to another position...".Loc();
        return false;
    }
}
