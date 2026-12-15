using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using ECommons.DalamudServices;
using ECommons.ExcelServices;
using ECommons.GameHelpers;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using GatherBuddy.AutoGather.Helpers;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Classes;
using GatherBuddy.CustomInfo;
using GatherBuddy.Plugin;
using Fish = GatherBuddy.Classes.Fish;
using ObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace GatherBuddy.AutoGather;

// 本檔假設與契約：
// - 到刺魚點、開刺魚視窗：位置來自刺魚場的 WorldPositions（GatheringPoint 列號→座標），物件每幀從物件表重找，只記 GameObjectId／列號／座標。
// - 開窗走和一般採集點同一條互動路（重查物件後 OpenObjectInteraction），先設目標：AutoHook 的自動刺魚靠目標判斷刺魚點。
// - 成敗只看刺魚視窗有沒有在時限內出現，不看互動函式的回傳值。
// - 不寫任何下潛輸入：水下靠 vnavmesh 的飛行／潛水路徑。
public partial class AutoGather
{
    private const float SpearCloseHorizontal  = 3.5f;
    private const float SpearCloseVertical    = 3f;
    private const long  SpearNodeFailureMs    = 10 * 60_000;
    private const int   SpearSpotMaxFailures  = 3;
    private const float SpearFarSeenDistance  = 50f;

    private uint _spearApproachSpotId;
    private readonly SpearApproachTimer _spearApproach = new();
    private int  _spearfishFailures;

    // 開不了刺魚視窗的刺魚點（GatheringPoint 列號）→ 到這個時刻前不再選。
    private readonly Dictionary<uint, long> _spearNodeFailedUntil = [];
    private readonly HashSet<uint>          _spearSpotNoticed     = [];
    private readonly List<Vector3>          _spearPositions       = [];

    private readonly record struct SpearNode(ulong GameObjectId, uint BaseId, Vector3 Position);

    private void ResetSpearfishing()
    {
        _spearApproachSpotId = 0;
        _spearfishFailures   = 0;
        _spearNodeFailedUntil.Clear();
        _spearSpotNoticed.Clear();
        _autoGigNoticed.Clear();
    }

    /// <summary>目標是刺魚場時的移動：找看得到的刺魚點就靠近並交棒開窗，看不到就往還沒看過的座標走。</summary>
    private void DoSpearfishMovement(List<GatherTarget> next)
    {
        var spot = next[0].FishingSpot!;
        if (Player.Job != Job.FSH || SpearfishingWindowOpen)
            return;

        var now = Environment.TickCount64;
        if (_spearApproachSpotId != spot.Id)
        {
            _spearApproachSpotId = spot.Id;
            _spearfishFailures   = 0;
            _spearApproach.Restart();
            FarNodesSeenSoFar.Clear();
        }

        var timeoutMs = Math.Max(30, GatherBuddy.Config.AutoGatherConfig.SpearfishApproachTimeoutSeconds) * 1000L;
        if (_spearApproach.Tick(now) >= timeoutMs)
        {
            BlockSpearSpot(spot, $"{timeoutMs / 1000} 秒內沒能靠近任何一個刺魚點（可能潛不過去或刺魚點不在記錄的位置）");
            return;
        }

        if (FindClosestSpearNode(spot, now) is { } node)
        {
            AutoStatus = "Moving to spearfishing node...".Loc();
            var h = Vector2.Distance(new Vector2(node.Position.X, node.Position.Z), new Vector2(Player.Position.X, Player.Position.Z));
            var v = Math.Abs(node.Position.Y - Player.Position.Y);
            if (h < SpearCloseHorizontal && v < SpearCloseVertical)
            {
                if (Dalamud.Conditions[ConditionFlag.Mounted])
                {
                    EnqueueDismount();
                    return;
                }

                if (IsPathing || IsPathGenerating)
                    StopNavigation();

                var targets = SpearTargetsAt(next, spot);
                if (!TryBeginAutoGig(spot, node.BaseId, targets))
                    return;

                _spearApproach.Restart();
                EnqueueSpearNodeInteraction(node.GameObjectId);
                return;
            }

            if (h < Math.Max(GatherBuddy.Config.AutoGatherConfig.MountUpDistance, 5))
                Navigate(node.Position, ShouldFly(node.Position));
            else
                MoveToFarNode(node.Position);
            return;
        }

        AutoStatus = "Moving to far spearfishing node...".Loc();
        CollectSpearPositions(spot, now);
        if (CurrentDestination != default)
        {
            foreach (var position in _spearPositions)
            {
                if (position.DistanceToPlayer() < SpearFarSeenDistance)
                    FarNodesSeenSoFar.Add(position);
            }

            if (CurrentDestination.DistanceToPlayer() >= SpearFarSeenDistance && _spearPositions.Contains(CurrentDestination))
                return;
        }

        var selected = _spearPositions
            .Where(p => !FarNodesSeenSoFar.Contains(p))
            .OrderBy(p => Vector3.Distance(Player.Position, p))
            .FirstOrDefault();
        if (selected == default)
        {
            FarNodesSeenSoFar.Clear();
            return;
        }

        MoveToFarNode(selected);
    }

    private static Fish[] SpearTargetsAt(List<GatherTarget> next, FishingSpot spot)
        => next.Where(t => t.Fish != null && t.FishingSpot?.Id == spot.Id).Select(t => t.Fish!).Distinct().ToArray();

    // 已訪與失敗的點先排除；排除後一個都不剩就只排除失敗的（點太少時已訪記憶會把整場鎖死）。
    private bool SpearNodeUsable(uint baseId, long now, bool skipVisited)
        => (!_spearNodeFailedUntil.TryGetValue(baseId, out var until) || now >= until)
         && (!skipVisited || !VisitedNodes.Contains(baseId));

    private SpearNode? FindClosestSpearNode(FishingSpot spot, long now)
    {
        return Find(true) ?? Find(false);

        SpearNode? Find(bool skipVisited)
        {
            SpearNode? closest  = null;
            var        distance = float.MaxValue;
            foreach (var o in Svc.Objects)
            {
                if (o.ObjectKind != ObjectKind.GatheringPoint || !o.IsTargetable
                 || !spot.WorldPositions.ContainsKey(o.BaseId) || !SpearNodeUsable(o.BaseId, now, skipVisited))
                    continue;

                var d = Vector3.Distance(Player.Position, o.Position);
                if (d < distance)
                {
                    closest  = new SpearNode(o.GameObjectId, o.BaseId, o.Position);
                    distance = d;
                }
            }

            return closest;
        }
    }

    private void CollectSpearPositions(FishingSpot spot, long now)
    {
        Collect(true);
        if (_spearPositions.Count == 0)
            Collect(false);

        void Collect(bool skipVisited)
        {
            _spearPositions.Clear();
            foreach (var (baseId, positions) in spot.WorldPositions)
            {
                if (SpearNodeUsable(baseId, now, skipVisited))
                    _spearPositions.AddRange(positions);
            }
        }
    }

    /// <summary>重查物件、先設目標再互動；物件不見了也記下送出時刻，讓 3 秒判定照常走到失敗。</summary>
    private unsafe void EnqueueSpearNodeInteraction(ulong objectId)
    {
        var targetSystem = TargetSystem.Instance();
        if (targetSystem == null)
            return;

        TaskManager.Enqueue(() =>
        {
            if (_autoGigSession is not { } session)
                return;

            session.OpenRequestedMs = Environment.TickCount64;
            var node = Svc.Objects.SearchById(objectId);
            if (node == null)
            {
                GatherBuddy.Log.Information($"[自動刺魚] 要互動時刺魚點物件已經不在（刺魚點 {session.NodeId}）。");
                return;
            }

            Svc.Targets.Target = node;
            targetSystem->OpenObjectInteraction((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)node.Address);
        });
    }

    private void MarkSpearNodeVisited(FishingSpot? spot, uint nodeId)
    {
        _spearApproach.Restart();
        if (VisitedNodes.Last?.Value == nodeId)
            return;

        FarNodesSeenSoFar.Clear();
        VisitedNodes.AddLast(nodeId);
        while (VisitedNodes.Count > ((spot?.WorldPositions.Count ?? 5) <= 4 ? 2 : 4))
            VisitedNodes.RemoveFirst();
    }

    private void RecordSpearInteractFailure(FishingSpot? spot, uint nodeId)
    {
        _spearNodeFailedUntil[nodeId] = Environment.TickCount64 + SpearNodeFailureMs;
        ++_spearfishFailures;
        GatherBuddy.Log.Information($"[自動刺魚] 刺魚點 {nodeId} 互動後 {AutoGigOpenTimeoutMs / 1000} 秒內沒開刺魚視窗，10 分鐘內不再選它（這個刺魚場連續第 {_spearfishFailures} 次）。");
        if (spot != null && _spearfishFailures >= SpearSpotMaxFailures)
            BlockSpearSpot(spot, $"連續 {SpearSpotMaxFailures} 次開不了刺魚視窗");
    }

    private void BlockSpearSpot(FishingSpot spot, string why)
    {
        StopNavigation();
        _activeItemList.BlockSpearfishSpot(spot);
        _spearApproachSpotId = 0;
        GatherBuddy.Log.Information($"[自動刺魚] 刺魚場 {spot.Name}（{spot.Id:X}）這一輪不再去：{why}。");
        if (_spearSpotNoticed.Add(spot.Id))
            Communicator.PrintError($"[GatherBuddy Reborn] 刺魚場「{spot.Name}」{why}，這一輪不再去；只出在這裡的刺魚會略過，請自己去刺。");
    }
}
