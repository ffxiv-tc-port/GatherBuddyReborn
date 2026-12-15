using Dalamud.Game.ClientState.Objects.Enums;
using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using GatherBuddy.Plugin;
using Dalamud.Bindings.ImGui;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Windowing;
using ECommons.DalamudServices;
using ECommons.ImGuiMethods;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Client.UI;
using GatherBuddy.CustomInfo;
using Newtonsoft.Json;
using OtterGui;
using OtterGui.Raii;

namespace GatherBuddy.AutoGather
{
    public static class AutoGatherUI
    {
        private static bool _gatherDebug;

        public static void DrawAutoGatherStatus()
        {
            var enabled = GatherBuddy.AutoGather.Enabled;
            if (ImGui.Checkbox("Enabled".Loc(), ref enabled))
            {
                GatherBuddy.AutoGather.Enabled = enabled;
            }

            ImGui.Text($"{"Status: ".Loc()}{GatherBuddy.AutoGather.AutoStatus}");
            var lastNavString = GatherBuddy.AutoGather.LastNavigationResult.HasValue
                ? GatherBuddy.AutoGather.LastNavigationResult.Value
                    ? "Successful".Loc()
                    : "Failed (If you're seeing this you probably need to restart your game)".Loc()
                : "None".Loc();
            ImGui.Text($"{"Navigation: ".Loc()}{lastNavString}");
        }


        public static void DrawDebugTables()
        {
            if (ImGui.Button("Import Node Offsets from Clipboard"))
            {
                var settings = new JsonSerializerSettings();
                var                          text    = ImGuiUtil.GetClipboardText();
                var vectors = JsonConvert.DeserializeObject<List<OffsetPair>>(text, settings) ?? [];
                foreach (var offset in vectors)
                {
                    WorldData.NodeOffsets[offset.Original] = offset.Offset;
                    GatherBuddy.Log.Information($"Added offset {offset} to dictionary");
                }
                WorldData.SaveOffsetsToFile();
                GatherBuddy.Log.Information("Import complete");
            }
            ImGui.SameLine();
            if (ImGui.Button("Export Node Offsets to Clipboard"))
            {
                var settings = new JsonSerializerSettings();
                var offsetString = JsonConvert.SerializeObject(WorldData.NodeOffsets.Select(x => new OffsetPair(x.Key, x.Value)).ToList(), Formatting.Indented, settings);
                ImGui.SetClipboardText(offsetString);
                GatherBuddy.Log.Information("Node offsets exported to clipboard");
            }
            // First column: Nearby nodes table
            if (ImGui.BeginTable("##nearbyNodesTable", 6, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg))
            {
                ImGui.TableSetupColumn("Name");
                ImGui.TableSetupColumn("Targetable");
                ImGui.TableSetupColumn("NodeId");
                ImGui.TableSetupColumn("Position");
                ImGui.TableSetupColumn("Distance");
                ImGui.TableSetupColumn("Action");

                ImGui.TableHeadersRow();

                var playerPosition = Player.Object?.Position ?? Vector3.Zero;
                foreach (var node in Svc.Objects.Where(o => o.ObjectKind == ObjectKind.GatheringPoint)
                             .OrderBy(o => Vector3.Distance(o.Position, playerPosition)))
                {
                    ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(0);
                    ImGui.Text(node.Name.ToString());
                    ImGui.TableSetColumnIndex(1);
                    ImGui.Text(node.IsTargetable ? "Y" : "N");
                    ImGui.TableSetColumnIndex(2);
                    ImGui.Text(node.BaseId.ToString());
                    ImGui.TableSetColumnIndex(3);
                    ImGui.Text(node.Position.ToString());
                    ImGui.TableSetColumnIndex(4);
                    var distance = Vector3.Distance(playerPosition, node.Position);
                    ImGui.Text(distance.ToString());
                    ImGui.TableSetColumnIndex(5);

                    var territoryId = Dalamud.ClientState.TerritoryType;
                    var isBlacklisted = GatherBuddy.Config.AutoGatherConfig.BlacklistedNodesByTerritoryId.TryGetValue(territoryId, out var list)
                     && list.Contains(node.Position);

                    if (isBlacklisted && list != null)
                    {
                        if (ImGui.Button($"Unblacklist##{node.Position}"))
                        {
                            list.Remove(node.Position);
                            if (list.Count == 0)
                            {
                                GatherBuddy.Config.AutoGatherConfig.BlacklistedNodesByTerritoryId.Remove(territoryId);
                            }

                            GatherBuddy.Config.Save();
                        }
                    }
                    else
                    {
                        if (ImGui.Button($"Blacklist##{node.Position}"))
                        {
                            if (list == null)
                            {
                                list                                                                           = new List<Vector3>();
                                GatherBuddy.Config.AutoGatherConfig.BlacklistedNodesByTerritoryId[territoryId] = list;
                            }

                            list.Add(node.Position);
                            GatherBuddy.Config.Save();
                        }
                    }

                    if (ImGui.Button($"Navigate##{node.Position}"))
                    {
                        if (GatherBuddy.AutoGather.Enabled)
                        {
                            Communicator.PrintError("[GatherBuddyReborn] Auto-Gather is enabled! Unable to navigate.".Loc());
                            // 不可 return：會跳過下面的 EndTable。
                            break;
                        }
                        //VNavmesh_IPCSubscriber.Nav_PathfindCancelAll();
                        // 🔴 ImGui 按鈕回呼:例外會冒到 WindowSystem.Draw 變成視窗錯誤面板(沒裝 vnavmesh 的人按下「導航」就會踩到)
                        //    ⇒ 走安全版,對端不在時什麼都不做。
                        VNavmesh.Path.StopSafe();
                        VNavmesh.SimpleMove.PathfindAndMoveToSafe(node.Position, GatherBuddy.AutoGather.ShouldFlyManual(node.Position));
                    }

                    if (WorldData.NodeOffsets.TryGetValue(node.Position, out var offset))
                    {
                        if (ImGui.Button($"Remove Offset##{node.Position}"))
                        {
                            WorldData.NodeOffsets.Remove(node.Position);
                            WorldData.SaveOffsetsToFile();
                        }
                        ImGui.Text(offset.ToString());
                        if (ImGui.Button($"Navigate to Offset##{node.Position}"))
                        {
                            if (GatherBuddy.AutoGather.Enabled)
                            {
                                Communicator.PrintError("[GatherBuddyReborn] Auto-Gather is enabled! Unable to navigate.".Loc());
                                break;
                            }
                            //VNavmesh_IPCSubscriber.Nav_PathfindCancelAll();
                            // 🔴 ImGui 按鈕回呼:同樣走安全版。
                            VNavmesh.Path.StopSafe();
                            VNavmesh.SimpleMove.PathfindAndMoveToSafe(offset, GatherBuddy.AutoGather.ShouldFlyManual(offset));
                        }
                    }
                    else
                    {
                        if (ImGui.Button($"Add Offset##{node.Position}"))
                        {
                            WorldData.AddOffset(node.Position, playerPosition);
                        }
                        ImGui.Text(playerPosition.ToString());
                    }
                    
                }

                ImGui.EndTable();
            }
        }

        private static (uint RowId, string Name)[]? _mountChoices;

        // 全部坐騎按顯示名排序，建一次；解鎖與否仍每幀判。
        private static (uint RowId, string Name)[] MountChoices
            => _mountChoices ??= [.. Dalamud.GameData.GetExcelSheet<Mount>()
                .Select(x => (x.RowId, Name: x.Singular.ToString().ToProperCase()))
                .OrderBy(x => x.Name)];

        public unsafe static void DrawMountSelector()
        {
            ImGui.PushItemWidth(300f.Scale());
            var ps = PlayerState.Instance();
            // GetRowOrDefault 是索引查詢(這裡在 Draw 路徑上);找不到時回傳空字串,落進下面既有的「Mount Roulette」後備。
            var preview = Dalamud.GameData.GetExcelSheet<Mount>()
                .GetRowOrDefault(GatherBuddy.Config.AutoGatherConfig.AutoGatherMountId)
                ?.Singular.ToString().ToProperCase() ?? "";
            if (string.IsNullOrEmpty(preview))
                preview = "Mount Roulette".Loc();
            if (ImGui.BeginCombo("Select Mount".Loc(), preview))
            {
                if (ImGui.Selectable("Mount Roulette".Loc(), GatherBuddy.Config.AutoGatherConfig.AutoGatherMountId == 0))
                {
                    GatherBuddy.Config.AutoGatherConfig.AutoGatherMountId = 0;
                    GatherBuddy.Config.Save();
                }

                foreach (var mount in MountChoices)
                {
                    if (ps->IsMountUnlocked(mount.RowId))
                    {
                        var selected = ImGui.Selectable(mount.Name,
                            GatherBuddy.Config.AutoGatherConfig.AutoGatherMountId == mount.RowId);

                        if (selected)
                        {
                            GatherBuddy.Config.AutoGatherConfig.AutoGatherMountId = mount.RowId;
                            GatherBuddy.Config.Save();
                        }
                    }
                }

                ImGui.EndCombo();
            }
        }

        /// <summary>
        /// Extension method to convert the string to Proper Case.
        /// </summary>
        /// <param name="input">The string input.</param>
        /// <returns>The string in Proper Case.</returns>
        public static string ToProperCase(this string input)
        {
            return System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(input.ToLower());
        }
    }
}
