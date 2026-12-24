using Dalamud.Game.ClientState.Conditions;
using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Client.Game;
using GatherBuddy.Classes;
using GatherBuddy.CustomInfo;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using System;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons.DalamudServices;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using GatherBuddy.SeFunctions;
using GatherBuddy.Data;
using ECommons.MathHelpers;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using GatherBuddy.Enums;
using Aetheryte = GatherBuddy.Classes.Aetheryte;

namespace GatherBuddy.AutoGather
{
    public partial class AutoGather
    {
        private unsafe void EnqueueDismount()
        {
            TaskManager.Enqueue(StopNavigation);

            var am = ActionManager.Instance();
            TaskManager.Enqueue(() => { if (Dalamud.Conditions[ConditionFlag.Mounted]) am->UseAction(ActionType.Mount, 0); }, "Dismount");

            TaskManager.Enqueue(() => !Dalamud.Conditions[ConditionFlag.InFlight] && CanAct, 1000, "Wait for not in flight");
            TaskManager.Enqueue(() => { if (Dalamud.Conditions[ConditionFlag.Mounted]) am->UseAction(ActionType.Mount, 0); }, "Dismount 2");
            TaskManager.Enqueue(() => !Dalamud.Conditions[ConditionFlag.Mounted] && CanAct, 1000, "Wait for dismount");
            TaskManager.Enqueue(() => { if (!Dalamud.Conditions[ConditionFlag.Mounted]) TaskManager.DelayNextImmediate(500); } );//Prevent "Unable to execute command while jumping."
        }

        private unsafe void EnqueueMountUp()
        {
            var am = ActionManager.Instance();
            var mount = GatherBuddy.Config.AutoGatherConfig.AutoGatherMountId;
            Action doMount;

            if (IsMountUnlocked(mount) && am->GetActionStatus(ActionType.Mount, mount) == 0)
            {
                doMount = () => am->UseAction(ActionType.Mount, mount);
            }
            else
            {
                if (am->GetActionStatus(ActionType.GeneralAction, 24) != 0)
                {
                    return;
                }

                doMount = () => am->UseAction(ActionType.GeneralAction, 24);
            }

            if (!GatherBuddy.Config.AutoGatherConfig.MoveWhileMounting)
                TaskManager.Enqueue(StopNavigation);
            EnqueueActionWithDelay(doMount);
            TaskManager.Enqueue(() => Svc.Condition[ConditionFlag.Mounted], 2000);

            // Reset navigation to find a better path if the mount can fly
            if (GatherBuddy.Config.AutoGatherConfig.MoveWhileMounting && !Dalamud.Conditions[ConditionFlag.Diving])
                TaskManager.Enqueue(StopNavigation);
        }

        private unsafe bool IsMountUnlocked(uint mount)
        {
            var instance = PlayerState.Instance();
            if (instance == null)
                return false;

            return instance->IsMountUnlocked(mount);
        }

        private void MoveToCloseNode(IGameObject gameObject, Gatherable targetItem, ConfigPreset config)
        {
            // We can open a node with less than 3 vertical and less than 3.5 horizontal separation
            var hSeparation = Vector2.Distance(gameObject.Position.ToVector2(), Player.Position.ToVector2());
            var vSeparation = Math.Abs(gameObject.Position.Y - Player.Position.Y);

            if (hSeparation < 3.5)
            {
                var waitGP = targetItem.ItemData.IsCollectable && Player.Object.CurrentGp < config.CollectableMinGP;
                waitGP |= !targetItem.ItemData.IsCollectable && Player.Object.CurrentGp < config.GatherableMinGP;

                if (Dalamud.Conditions[ConditionFlag.Mounted] && (waitGP || Dalamud.Conditions[ConditionFlag.InFlight] || GetConsumablesWithCastTime(config) > 0))
                {
                    //Try to dismount early. It would help with nodes where it is not possible to dismount at vnavmesh's provided floor point
                    EnqueueDismount();
                    var landingNodePosition = gameObject.Position;
                    TaskManager.Enqueue(() => {
                        //If early dismount failed, navigate to the nearest floor point
                        if (Dalamud.Conditions[ConditionFlag.Mounted] && Dalamud.Conditions[ConditionFlag.InFlight] && !Dalamud.Conditions[ConditionFlag.Diving])
                        {
                            try
                            {
                                // 🔴 提供端回的是 Vector3?(navmeshManager.Query?.FindPointOnFloor):取不到落點時是 null。
                                //    取不到就整段跳過,留給後面的進階脫困處理。
                                var floor = VNavmesh.Query.Mesh.PointOnFloorSafe(Player.Position, false, 3);
                                if (floor.HasValue)
                                {
                                    // 正下方的地板（屋頂、岩頂）走不到採集點時，改降在附近走得到採集點的位置。
                                    if (VNavmesh.Query.Mesh.NearestPointSafe(landingNodePosition, 3.0f, 2.5f) is { } nodeMesh)
                                        floor = PreferReachable(floor.Value, Player.Position, nodeMesh, 3, Player.Position, 3, float.MaxValue, "降落點", toFrom: true);
                                    Navigate(floor.Value, true);
                                    TaskManager.Enqueue(() => !IsPathGenerating);
                                    TaskManager.DelayNext(50);
                                    TaskManager.Enqueue(() => !IsPathing, 1000);
                                    EnqueueDismount();
                                }
                            }
                            catch { }
                            //If even that fails, do advanced unstuck
                            TaskManager.Enqueue(() => { if (Dalamud.Conditions[ConditionFlag.Mounted]) _advancedUnstuck.Force(); });
                        }
                    });
                }
                else if (waitGP)
                {
                    StopNavigation();
                    AutoStatus = "Waiting for GP to regenerate...".Loc();
                }
                else
                {
                    // Use consumables with cast time just before gathering a node when player is surely not mounted
                    if (GetConsumablesWithCastTime(config) is var consumable and > 0)
                    {
                        if (IsPathing)
                            StopNavigation();
                        else
                            EnqueueActionWithDelay(() => UseItem(consumable));
                    }
                    else
                    {
                        // Check perception requirement before interacting with node
                        if (DiscipleOfLand.Perception < targetItem.GatheringData.PerceptionReq)
                        {
                            Communicator.PrintError($"Insufficient Perception to gather this item. Required: {targetItem.GatheringData.PerceptionReq}, current: {DiscipleOfLand.Perception}");
                            AbortAutoGather(reason: "Not enough Perception for this item.");
                            return;
                        }

                        if (vSeparation < 3)                        
                            if (targetItem.GatheringType.ToGroup() != JobAsGatheringType && targetItem.GatheringType != GatheringType.Multiple) {
                                if (ChangeGearSet(targetItem.GatheringType.ToGroup(), 0)){
                                    EnqueueNodeInteraction(gameObject, targetItem);
                                } else {
                                    AbortAutoGather(reason: "Could not change to the required gear set.");
                                }
                            }
                            else {
                                EnqueueNodeInteraction(gameObject, targetItem);
                            }

                        // The node could be behind a rock or a tree and not be interactable. This happened in the Endwalker, but seems not to be reproducible in the Dawntrail.
                        // Enqueue navigation anyway, just in case.
                        // Also move if vertical separation is too large.
                        // 採集點不會移動:座標在這一幀抄走,不讓後面的 tick 去讀已可能換人的物件包裝。
                        if (!Dalamud.Conditions[ConditionFlag.Diving])
                        {
                            var nodePosition = gameObject.Position;
                            TaskManager.Enqueue(() => { if (!Dalamud.Conditions[ConditionFlag.Gathering]) Navigate(nodePosition, false); });
                        }
                    }
                }
            }
            else if (hSeparation < Math.Max(GatherBuddy.Config.AutoGatherConfig.MountUpDistance, 5))
            {
                Navigate(gameObject.Position, false);
            }
            else
            {
                if (!Dalamud.Conditions[ConditionFlag.Mounted])
                {
                    if (GatherBuddy.Config.AutoGatherConfig.MoveWhileMounting)
                        Navigate(gameObject.Position, false);
                    EnqueueMountUp();
                }
                else
                {
                    Navigate(gameObject.Position, ShouldFly(gameObject.Position));
                }
            }
        }

        // 自動採集主迴圈送出 vnavmesh 路徑時設、StopNavigation 清：卸載時只憑它判斷「在走的是不是自己的」。
        private bool _ownNavIssued;

        private void StopNavigation()
        {
            // Reset navigation logic here
            // For example, reinitiate navigation to the destination
            CurrentDestination = default;
            CurrentRotation    = default;
            _ownNavIssued      = false;
            // 安全版自帶 Enabled 前置檢查、只攔 IpcNotReadyError、作廢存在性快取。
            VNavmesh.Path.StopSafe();
        }

        private unsafe void SetRotation(Angle angle)
        {
            var playerObject = (GameObject*)Player.Object.Address;
            Svc.Log.Debug($"Setting rotation to {angle.Rad}");
            playerObject->SetRotation(angle.Rad);
        }

        private void Navigate(Vector3 destination, bool shouldFly, Angle angle = default)
        {
            if (CurrentDestination == destination && (IsPathing || IsPathGenerating))
                return;

            shouldFly |= Dalamud.Conditions[ConditionFlag.Diving];

            StopNavigation();
            CurrentDestination = destination;
            CurrentRotation    = angle;
            var correctedDestination = GetCorrectedDestination(CurrentDestination, !shouldFly);
            GatherBuddy.Log.Debug($"Navigating to {destination} (corrected to {correctedDestination})");

            LastNavigationResult = VNavmesh.SimpleMove.PathfindAndMoveToSafe(correctedDestination, shouldFly);
            _ownNavIssued        = true;
        }

        // preferReachable：地面移動時，最近的網格點確定走不到就改用附近走得到的點（同樣受下面的水平／垂直上限）。
        private static Vector3 GetCorrectedDestination(Vector3 destination, bool preferReachable)
        {
            const float MaxHorizontalSeparation = 3.0f;
            const float MaxVerticalSeparation = 2.5f;

            try
            {
                float separation;
                if (WorldData.NodeOffsets.TryGetValue(destination, out var offset))
                {
                    // 🔴 提供端回 Vector3?:null ⇒ 直接回未修正的 destination。
                    var meshOffset = VNavmesh.Query.Mesh.NearestPointSafe(offset, MaxHorizontalSeparation, MaxVerticalSeparation);
                    if (!meshOffset.HasValue)
                        return destination;

                    offset = preferReachable && Player.Available
                        ? PreferReachable(meshOffset.Value, offset, Player.Position, MaxHorizontalSeparation, destination, MaxHorizontalSeparation, MaxVerticalSeparation, "站位")
                        : meshOffset.Value;
                    if ((separation = Vector2.Distance(offset.ToVector2(), destination.ToVector2())) > MaxHorizontalSeparation)
                        GatherBuddy.Log.Warning($"Offset is ignored because the horizontal separation {separation} is too large after correcting for mesh. Maximum allowed is {MaxHorizontalSeparation}.");
                    else if ((separation = Math.Abs(offset.Y - destination.Y)) > MaxVerticalSeparation)
                        GatherBuddy.Log.Warning($"Offset is ignored because the vertical separation {separation} is too large after correcting for mesh. Maximum allowed is {MaxVerticalSeparation}.");
                    else
                        return offset;
                }

                // 🔴 null ⇒ 一樣直接回未修正的 destination。
                var meshDestination = VNavmesh.Query.Mesh.NearestPointSafe(destination, MaxHorizontalSeparation, MaxVerticalSeparation);
                if (!meshDestination.HasValue)
                    return destination;

                var correctedDestination = preferReachable && Player.Available
                    ? PreferReachable(meshDestination.Value, destination, Player.Position, MaxHorizontalSeparation, destination, MaxHorizontalSeparation, MaxVerticalSeparation, "目的地")
                    : meshDestination.Value;
                if ((separation = Vector2.Distance(correctedDestination.ToVector2(), destination.ToVector2())) > MaxHorizontalSeparation)
                    GatherBuddy.Log.Warning($"Query.Mesh.NearestPoint() returned a point with too large horizontal separation {separation}. Maximum allowed is {MaxHorizontalSeparation}.");
                else if ((separation = Math.Abs(correctedDestination.Y - destination.Y)) > MaxVerticalSeparation)
                    GatherBuddy.Log.Warning($"Query.Mesh.NearestPoint() returned a point with too large vertical separation {separation}. Maximum allowed is {MaxVerticalSeparation}.");
                else
                    return correctedDestination;
            }
            catch (Exception) { }

            return destination;
        }

        // 上一次「走不到」的判定（每幀呼叫的路徑只在 candidate／target 換了才重找，也只記一次 log）。
        private static Vector3 _reachCandidate = new(float.NaN), _reachTarget, _reachAlt;
        private static bool    _reachHasAlt, _reachToFrom;

        /// <summary>
        /// candidate 確定從 from 走不到（連通查詢回 0）時，改回 target 附近 radiusXZ 內 from 走得到、且離 limitCenter
        /// 水平 ≤ maxDxz、垂直 ≤ maxDy 的點；其餘情況（走得到、不知道、找不到、舊版 vnavmesh）一律回 candidate＝舊行為。
        /// toFrom＝true 時連通方向反過來（candidate／替代點 → from）：連通有方向（往下跳只能往下），降落點要的是落地後走得到 from。
        /// 此時替代點仍由 ReachablePointNear 從 from 出發找，再加驗「替代點 → from」＝只採用雙向都通的點。
        /// </summary>
        private static Vector3 PreferReachable(Vector3 candidate, Vector3 target, Vector3 from, float radiusXZ,
            Vector3 limitCenter, float maxDxz, float maxDy, string what, bool toFrom = false)
        {
            if (Connected(candidate, from, toFrom) != 0)
                return candidate;

            if (_reachCandidate == candidate && _reachTarget == target && _reachToFrom == toFrom)
            {
                if (!_reachHasAlt)
                    return candidate;
                if (Connected(_reachAlt, from, toFrom) == 1)
                    return _reachAlt;
            }

            var alt = VNavmesh.Query.Mesh.ReachablePointNearSafe(target, from, radiusXZ);
            var ok = alt is { } p
             && Vector2.Distance(p.ToVector2(), limitCenter.ToVector2()) <= maxDxz
             && Math.Abs(p.Y - limitCenter.Y) <= maxDy
             && Connected(p, from, toFrom) == 1;

            var changed = _reachCandidate != candidate || _reachTarget != target || _reachToFrom != toFrom
             || _reachHasAlt != ok || ok && _reachAlt != alt!.Value;
            _reachCandidate = candidate;
            _reachTarget    = target;
            _reachToFrom    = toFrom;
            _reachHasAlt    = ok;
            _reachAlt       = ok ? alt!.Value : default;
            if (changed)
            {
                var why = toFrom ? $"走不到 {from}" : "從目前位置走不到";
                GatherBuddy.Log.Information(ok
                    ? $"[導航] {what} {candidate} {why}，改走附近走得到的 {alt!.Value}。"
                    : $"[導航] {what} {candidate} {why}，附近 {radiusXZ} 米內也沒有符合條件的點，照舊前往。");
            }

            return ok ? alt!.Value : candidate;
        }

        private static int Connected(Vector3 point, Vector3 from, bool toFrom)
        {
            // 與提供端 ReachablePointNear 第一次吸附起點的範圍相同，兩支查詢才會落在同一塊網格上。
            const float SnapXZ = 5, SnapY = 5;
            return toFrom
                ? VNavmesh.Query.Mesh.IsConnectedSafe(point, from, SnapXZ, SnapY)
                : VNavmesh.Query.Mesh.IsConnectedSafe(from, point, SnapXZ, SnapY);
        }

        private void MoveToFarNode(Vector3 position)
        {
            var farNode = position;

            if (!Dalamud.Conditions[ConditionFlag.Mounted])
            {
                if (GatherBuddy.Config.AutoGatherConfig.MoveWhileMounting)
                    Navigate(farNode, false);
                EnqueueMountUp();
            }
            else
            {
                Navigate(farNode, ShouldFly(farNode));
            }
        }

        private void MoveToFishingSpot(Vector3 position, Angle angle)
        {
            if (!Dalamud.Conditions[ConditionFlag.Mounted])
            {
                if (GatherBuddy.Config.AutoGatherConfig.MoveWhileMounting)
                    Navigate(position, false, angle);
                EnqueueMountUp();
            }
            else
            {
                Navigate(position, ShouldFly(position), angle);
            }
        }

        public static Aetheryte? FindClosestAetheryte(ILocation location)
        {
            var aetheryte = location.ClosestAetheryte;

            var territory = location.Territory;
            if (ForcedAetherytes.ZonesWithoutAetherytes.FirstOrDefault(x => x.ZoneId == territory.Id).AetheryteId is var alt && alt > 0)
                territory = GatherBuddy.GameData.Aetherytes[alt].Territory;

            if (aetheryte == null || !Teleporter.IsAttuned(aetheryte.Id) || aetheryte.Territory != territory)
            {
                aetheryte = territory.Aetherytes
                    .Where(a => Teleporter.IsAttuned(a.Id))
                    .OrderBy(a => a.WorldDistance(territory.Id, location.IntegralXCoord, location.IntegralYCoord))
                    .FirstOrDefault();
            }

            return aetheryte;
        }

        private bool MoveToTerritory(ILocation location)
        {
            var aetheryte = FindClosestAetheryte(location);
            if (aetheryte == null)
            {
                Communicator.PrintError("Couldn't find an attuned aetheryte to teleport to.".Loc());
                return false;
            }

            EnqueueActionWithDelay(() => Teleporter.Teleport(aetheryte.Id));
            TaskManager.Enqueue(() => Svc.Condition[ConditionFlag.BetweenAreas]);
            TaskManager.Enqueue(() => !Svc.Condition[ConditionFlag.BetweenAreas]);
            TaskManager.DelayNext(1500);

            return true;
        }
    }
}
