using System;
using System.Numerics;
using Dalamud.Game.Text;
using Dalamud.Interface.Utility;
using ECommons.DalamudServices;
using ECommons.ImGuiMethods;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.STD;
using GatherBuddy.Alarms;
using GatherBuddy.AutoGather;
using GatherBuddy.Config;
using Dalamud.Bindings.ImGui;
using OtterGui;
using OtterGui.Widgets;
using FishRecord = GatherBuddy.FishTimer.FishRecord;
using GatheringType = GatherBuddy.Enums.GatheringType;
using ImRaii = OtterGui.Raii.ImRaii;

namespace GatherBuddy.Gui;

public partial class Interface
{
    private static class ConfigFunctions
    {
        public static Interface _base = null!;

        public static void DrawSetInput(string jobName, string oldName, Action<string> setName)
        {
            var label   = "?? Set".Loc(jobName);
            var tooltip = "Set the name of your ?? set. Can also be the numerical id instead.".Loc(jobName.ToLowerInvariant());
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var tmp = oldName;
            ImGui.SetNextItemWidth(SetInputWidth);
            if (ImGui.InputText(label, ref tmp, 15) && tmp != oldName)
            {
                setName(tmp);
                GatherBuddy.Config.Save();
            }

            ImGuiUtil.HoverTooltip(tooltip);
        }

        /// <returns>false＝被設定頁搜尋濾掉、什麼都沒畫（呼叫端同一行接的東西也別畫）。</returns>
        private static bool DrawCheckbox(string label, string description, bool oldValue, Action<bool> setter)
        {
            if (!SettingsSearch.Row(label, description))
                return false;

            if (ImGuiUtil.Checkbox(label, description, oldValue, setter))
                GatherBuddy.Config.Save();
            return true;
        }

        private static void DrawChatTypeSelector(string label, string description, XivChatType currentValue, Action<XivChatType> setter)
        {
            if (!SettingsSearch.Row(label, description))
                return;

            ImGui.SetNextItemWidth(SetInputWidth);
            if (Widget.DrawChatTypeSelector(label, description, currentValue, setter))
                GatherBuddy.Config.Save();
        }

        // Auto-Gather Config
        public static void DrawAutoGatherBox()
            => DrawCheckbox("Enable Gathering Window Interaction (DISABLING THIS IS UNSUPPORTED)".Loc(),
                "Toggle whether to automatically gather items. (Disable this for 'nav only mode')".Loc(),
                GatherBuddy.Config.AutoGatherConfig.DoGathering, b => GatherBuddy.Config.AutoGatherConfig.DoGathering = b);

        public static void DrawGoHomeBox()
        {
            if (DrawCheckbox("Go home when done".Loc(),                       "Uses the '/li auto' command to take you home when done gathering".Loc(),
                    GatherBuddy.Config.AutoGatherConfig.GoHomeWhenDone, b => GatherBuddy.Config.AutoGatherConfig.GoHomeWhenDone = b))
            {
                ImGui.SameLine();
                ImGuiEx.PluginAvailabilityIndicator([new("Lifestream")]);
            }

            if (DrawCheckbox("Go home when idle".Loc(),                       "Uses the '/li auto' command to take you home when waiting for timed nodes".Loc(),
                    GatherBuddy.Config.AutoGatherConfig.GoHomeWhenIdle, b => GatherBuddy.Config.AutoGatherConfig.GoHomeWhenIdle = b))
            {
                ImGui.SameLine();
                ImGuiEx.PluginAvailabilityIndicator([new("Lifestream")]);
            }
        }

        public static void DrawUseSkillsForFallabckBox()
            => DrawCheckbox("Use skills for fallback items".Loc(), "Use skills when gathering items from fallback presets".Loc(),
                GatherBuddy.Config.AutoGatherConfig.UseSkillsForFallbackItems,
                b => GatherBuddy.Config.AutoGatherConfig.UseSkillsForFallbackItems = b);

        public static void DrawAbandonNodesBox()
            => DrawCheckbox("Abandon nodes without needed items".Loc(),
                ("Stop gathering and abandon the node when you have gathered enough items,\n"
              + "or if the node didn't have any needed items on the first place.").Loc(),
                GatherBuddy.Config.AutoGatherConfig.AbandonNodes, b => GatherBuddy.Config.AutoGatherConfig.AbandonNodes = b);

        public static void DrawFinishTimedNodesBox()
            => DrawCheckbox("Use up timed nodes".Loc(),
                ("On timed nodes (unspoiled, legendary and ephemeral), keep gathering until the node runs out\n"
              + "of integrity even after enough items have been gathered, instead of leaving right away.\n"
              + "Their gathering attempts do not come back, so leaving early throws them away.\n"
              + "Regular nodes are not affected.").Loc(),
                GatherBuddy.Config.AutoGatherConfig.FinishTimedNodes,
                b => GatherBuddy.Config.AutoGatherConfig.FinishTimedNodes = b);

        public static void DrawCheckRetainersBox()
        {
            if (!DrawCheckbox("Check Retainer Inventories".Loc(), "Use Allagan Tools to check retainer inventories when doing inventory calculations".Loc(),
                    GatherBuddy.Config.AutoGatherConfig.CheckRetainers, b => GatherBuddy.Config.AutoGatherConfig.CheckRetainers = b))
                return;

            ImGui.SameLine();
            ImGuiEx.PluginAvailabilityIndicator([new("InventoryTools", "Allagan Tools")]);
        }

        public static void DrawHonkVolumeSlider()
        {
            var tooltip = "The volume of the sound played when auto-gathering shuts down because your list is complete.\nHold CTRL and click to enter custom value".Loc();
            if (!SettingsSearch.Row("Playback Volume".Loc(), tooltip))
                return;

            ImGui.SetNextItemWidth(150f.Scale());
            var volume = GatherBuddy.Config.AutoGatherConfig.SoundPlaybackVolume;
            if (ImGui.DragInt("Playback Volume".Loc(), ref volume, 1, 0, 100))
            {
                if (volume < 0)
                    volume = 0;
                else if (volume > 100)
                    volume = 100;
                GatherBuddy.Config.AutoGatherConfig.SoundPlaybackVolume = volume;
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
                GatherBuddy.Config.Save();

            ImGuiUtil.HoverTooltip(tooltip);
        }

        public static void DrawHonkModeBox()
            => DrawCheckbox("Play a sound when done gathering".Loc(), "Play a sound when auto-gathering shuts down because your list is complete".Loc(),
                GatherBuddy.Config.AutoGatherConfig.HonkMode,   b => GatherBuddy.Config.AutoGatherConfig.HonkMode = b);

        public static void DrawStopNotifyBox()
            => DrawCheckbox("Notify when auto-gather stops on its own".Loc(),
                "Show a notification when auto-gathering stops because it finished or ran into a problem. Turning it off yourself never notifies.".Loc(),
                GatherBuddy.Config.AutoGatherConfig.NotifyWhenStoppedItself,
                b => GatherBuddy.Config.AutoGatherConfig.NotifyWhenStoppedItself = b);

        // 與 DrawStopNotifyBox / DrawHonkModeBox 刻意分開：桌面通知、喇叭聲、語音是三件事。
        public static void DrawTataruPraiseBox()
            => DrawCheckbox("Ask Tataru to speak on auto-stop###GbrTataruPraiseOnStoppedItself".Loc(),
                ("Ask Tataru to speak when auto-gather stops on its own (requires TataruPraise)" + "\n\n"
              + "Needs the TataruPraise plugin installed and its own master switch turned on. Without it this option does nothing at all - no error, no sound. Turning auto-gather off yourself never speaks.").Loc(),
                GatherBuddy.Config.AutoGatherConfig.TataruPraiseOnStoppedItself,
                b => GatherBuddy.Config.AutoGatherConfig.TataruPraiseOnStoppedItself = b);

        public static void DrawAutoResumeAfterReloadBox()
            => DrawCheckbox("Resume auto-gather automatically after the plugin is reloaded".Loc(),
                "If auto-gather was running when the plugin was reloaded (disabled and re-enabled, or updated), start it again within 2 minutes instead of only showing a \"Resume\" prompt. Closing the game and starting it again never resumes or prompts.".Loc(),
                GatherBuddy.Config.AutoGatherConfig.AutoResumeAfterReload,
                b => GatherBuddy.Config.AutoGatherConfig.AutoResumeAfterReload = b);

        public static void DrawRepairBox()
            => DrawCheckbox("Repair gear when needed".Loc(),        "Repair gear when it is almost broken".Loc(),
                GatherBuddy.Config.AutoGatherConfig.DoRepair, b => GatherBuddy.Config.AutoGatherConfig.DoRepair = b);

        public static void DrawRepairThreshold()
        {
            var label   = "Repair Threshold".Loc();
            var tooltip = "The percentage of durability at which you will repair your gear.".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var tmp = GatherBuddy.Config.AutoGatherConfig.RepairThreshold;
            if (ImGui.DragInt(label, ref tmp, 1, 1, 100))
                GatherBuddy.Config.AutoGatherConfig.RepairThreshold = tmp;

            if (ImGui.IsItemDeactivatedAfterEdit())
                GatherBuddy.Config.Save();

            ImGuiUtil.HoverTooltip(tooltip);
        }

        public static void DrawFishingSpotMinutes()
        {
            var label   = "Max Fishing Spot Minutes".Loc();
            var tooltip = "The maximum number of minutes you will fish at a fishing spot.".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var tmp = GatherBuddy.Config.AutoGatherConfig.MaxFishingSpotMinutes;
            if (ImGui.DragInt(label, ref tmp, 1, 1, 40))
                GatherBuddy.Config.AutoGatherConfig.MaxFishingSpotMinutes = tmp;

            if (ImGui.IsItemDeactivatedAfterEdit())
                GatherBuddy.Config.Save();

            ImGuiUtil.HoverTooltip(tooltip);
        }

        public static void DrawAutoretainerBox()
        {
            if (!DrawCheckbox("Wait for AutoRetainer Multi-mode".Loc(), "Pause GBR automatically when AutoRetainer has retainers to process during Multi-mode".Loc(),
                    GatherBuddy.Config.AutoGatherConfig.AutoRetainerMultiMode, b => GatherBuddy.Config.AutoGatherConfig.AutoRetainerMultiMode = b))
                return;

            ImGui.SameLine();
            ImGuiEx.PluginAvailabilityIndicator([new ImGuiEx.RequiredPluginInfo("AutoRetainer")]);
        }

        public static void DrawLifestreamCommandTextInput()
        {
            var label   = "Lifestream Command".Loc();
            var tooltip = "The command used when idling or done gathering. DO NOT include '/li'\nBe careful when changing this, GBR does not validate this command!".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var tmp = GatherBuddy.Config.AutoGatherConfig.LifestreamCommand;
            if (ImGui.InputText(label, ref tmp, 100))
            {
                if (string.IsNullOrEmpty(tmp))
                    tmp = "auto";
                GatherBuddy.Config.AutoGatherConfig.LifestreamCommand = tmp;
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
                GatherBuddy.Config.Save();

            ImGuiUtil.HoverTooltip(tooltip);
        }

        public static void DrawFishWithAutoHookBox()
        {
            if (DrawCheckbox("Fish with AutoHook".Loc(),
                    "After arriving at the fishing spot and confirming you can cast, let AutoHook cast and hook. A temporary AutoHook preset is made for the target fish and deleted afterwards, and your AutoHook settings are restored.\nIf AutoHook is missing, too old, has no data for the fish, or is paused by another plugin, GatherBuddy fishes by itself and tells you in chat.".Loc(),
                    GatherBuddy.Config.AutoGatherConfig.FishWithAutoHook, b => GatherBuddy.Config.AutoGatherConfig.FishWithAutoHook = b))
            {
                ImGui.SameLine();
                ImGuiEx.PluginAvailabilityIndicator([new ImGuiEx.RequiredPluginInfo("AutoHook")]);
            }

            if (!GatherBuddy.Config.AutoGatherConfig.FishWithAutoHook)
                return;

            using var indent = ImRaii.PushIndent();
            DrawCheckbox("Keep AutoHook's selected preset###GbrAutoHookUseSelectedPreset".Loc(),
                ("Use the preset currently selected in AutoHook" + "\n\n"
              + "Do not make a preset; AutoHook fishes with the preset you selected there. Make sure that preset casts automatically, otherwise GatherBuddy takes over after 15 seconds.").Loc(),
                GatherBuddy.Config.AutoGatherConfig.AutoHookUseSelectedPreset, b => GatherBuddy.Config.AutoGatherConfig.AutoHookUseSelectedPreset = b);
        }

        public static void DrawAutoSpearfishBox()
        {
            if (DrawCheckbox("Auto spearfishing###GbrAutoSpearfish".Loc(),
                    "Spearfish on the list is handed to AutoHook's auto gig: GatherBuddy goes to the spearfishing node and opens the window, AutoHook does the gigging. A temporary gig preset is made for the target fish and deleted afterwards, and your AutoHook settings are restored.\nNot supported yet: shadow nodes and collectable spearfish. If AutoHook is missing or too old, a node cannot be reached, or the window stays open without catching anything, the fish is skipped or auto-gather stops, and you are told in chat.".Loc(),
                    GatherBuddy.Config.AutoGatherConfig.AutoSpearfish, b => GatherBuddy.Config.AutoGatherConfig.AutoSpearfish = b))
            {
                ImGui.SameLine();
                ImGuiEx.PluginAvailabilityIndicator([new ImGuiEx.RequiredPluginInfo("AutoHook")]);
            }
        }

        public static void DrawSneakBeforeFishingBox()
            => DrawCheckbox("Use Sneak before fishing".Loc(),
                "When auto-fishing as a Fisher, cast Sneak after arriving at the fishing spot if it is not already active.\nNot cast while in combat, while mounted, or when the action cannot be used.".Loc(),
                GatherBuddy.Config.AutoGatherConfig.UseSneakBeforeFishing,
                b => GatherBuddy.Config.AutoGatherConfig.UseSneakBeforeFishing = b);

        public static void DrawMaterialExtraction()
            => DrawCheckbox("Enable materia extraction".Loc(),
                "Automatically extract materia from items with a complete spiritbond".Loc(),
                GatherBuddy.Config.AutoGatherConfig.DoMaterialize,
                b => GatherBuddy.Config.AutoGatherConfig.DoMaterialize = b);

        public static void DrawAetherialReduction()
            => DrawCheckbox("Enable Aetherial Reduction".Loc(),
                "Automatically perform Aetherial Reduction when idling or the inventory is full".Loc(),
                GatherBuddy.Config.AutoGatherConfig.DoReduce,
                b => GatherBuddy.Config.AutoGatherConfig.DoReduce = b);

        public static void DrawUseFlagBox()
            => DrawCheckbox("Disable map marker navigation".Loc(),            "Whether or not to navigate using map markers (timed nodes only)".Loc(),
                GatherBuddy.Config.AutoGatherConfig.DisableFlagPathing, b => GatherBuddy.Config.AutoGatherConfig.DisableFlagPathing = b);

        public static void DrawFarNodeFilterDistance()
        {
            var tmp = GatherBuddy.Config.AutoGatherConfig.FarNodeFilterDistance;
            if (ImGui.DragFloat("Far Node Filter Distance".Loc(), ref tmp, 0.1f, 0.1f, 100f))
                GatherBuddy.Config.AutoGatherConfig.FarNodeFilterDistance = tmp;

            if (ImGui.IsItemDeactivatedAfterEdit())
                GatherBuddy.Config.Save();

            ImGuiUtil.HoverTooltip(
                "When looking for non-empty nodes GBR will filter out any nodes that are closer to you than this. Prevents checking nodes you can already see are empty.".Loc());
        }

        public static void DrawTimedNodePrecog()
        {
            var label   = "Timed Node Precognition (Seconds)".Loc();
            var tooltip = "How far in advance of the node actually being up GBR should consider the node to be up".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var tmp = GatherBuddy.Config.AutoGatherConfig.TimedNodePrecog;
            if (ImGui.DragInt(label, ref tmp, 1, 0, 600))
                GatherBuddy.Config.AutoGatherConfig.TimedNodePrecog = tmp;

            if (ImGui.IsItemDeactivatedAfterEdit())
                GatherBuddy.Config.Save();

            ImGuiUtil.HoverTooltip(tooltip);
        }

        public static void DrawExecutionDelay()
        {
            var label   = "Execution delay (Milliseconds)".Loc();
            var tooltip = "Delay executing each action by the specified amount.".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var tmp = (int)GatherBuddy.Config.AutoGatherConfig.ExecutionDelay;
            if (ImGui.DragInt(label, ref tmp, 1, 0, 1500))
                GatherBuddy.Config.AutoGatherConfig.ExecutionDelay = (uint)Math.Min(Math.Max(0, tmp), 10000);

            if (ImGui.IsItemDeactivatedAfterEdit())
                GatherBuddy.Config.Save();

            ImGuiUtil.HoverTooltip(tooltip);
        }

        public static void DrawUseGivingLandOnCooldown()
            => DrawCheckbox("Gather any crystals when The Giving Land is off cooldown".Loc(),
                "Gather random crystals on any regular node when The Giving Land is avaiable regardles of current target item.".Loc(),
                GatherBuddy.Config.AutoGatherConfig.UseGivingLandOnCooldown,
                b => GatherBuddy.Config.AutoGatherConfig.UseGivingLandOnCooldown = b);

        public static void DrawMountUpDistance()
        {
            var label   = "Mount Up Distance".Loc();
            var tooltip = "The distance at which you will mount up to move to a node.".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var tmp = GatherBuddy.Config.AutoGatherConfig.MountUpDistance;
            if (ImGui.DragFloat(label, ref tmp, 0.1f, 0.1f, 100f))
                GatherBuddy.Config.AutoGatherConfig.MountUpDistance = tmp;

            if (ImGui.IsItemDeactivatedAfterEdit())
                GatherBuddy.Config.Save();

            ImGuiUtil.HoverTooltip(tooltip);
        }

        public static void DrawMoveWhileMounting()
            => DrawCheckbox("Move while mounting up".Loc(),
                "Begin pathfinding to the next node while summoning a mount".Loc(),
                GatherBuddy.Config.AutoGatherConfig.MoveWhileMounting,
                b => GatherBuddy.Config.AutoGatherConfig.MoveWhileMounting = b);

        public static void DrawAntiStuckCooldown()
        {
            var label   = "Anti-Stuck Cooldown".Loc();
            var tooltip = "The time in seconds before the navigation system will reset if you are stuck.".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var tmp = GatherBuddy.Config.AutoGatherConfig.NavResetCooldown;
            if (ImGui.DragFloat(label, ref tmp, 0.1f, 0.1f, 10f))
                GatherBuddy.Config.AutoGatherConfig.NavResetCooldown = tmp;

            if (ImGui.IsItemDeactivatedAfterEdit())
                GatherBuddy.Config.Save();

            ImGuiUtil.HoverTooltip(tooltip);
        }

        public static void DrawForceWalkingBox()
            => DrawCheckbox("Force Walking".Loc(),                      "Force walking to nodes instead of using mounts.".Loc(),
                GatherBuddy.Config.AutoGatherConfig.ForceWalking, b => GatherBuddy.Config.AutoGatherConfig.ForceWalking = b);

        public static void DrawUseNavigationBox()
            => DrawCheckbox("Use vnavmesh Navigation".Loc(),             "Use vnavmesh Navigation to move your character automatically".Loc(),
                GatherBuddy.Config.AutoGatherConfig.UseNavigation, b => GatherBuddy.Config.AutoGatherConfig.UseNavigation = b);

        public static void DrawStuckThreshold()
        {
            var label   = "Stuck Threshold".Loc();
            var tooltip = "The time in seconds before the navigation system will consider you stuck.".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var tmp = GatherBuddy.Config.AutoGatherConfig.NavResetThreshold;
            if (ImGui.DragFloat(label, ref tmp, 0.1f, 0.1f, 10f))
                GatherBuddy.Config.AutoGatherConfig.NavResetThreshold = tmp;

            if (ImGui.IsItemDeactivatedAfterEdit())
                GatherBuddy.Config.Save();

            ImGuiUtil.HoverTooltip(tooltip);
        }

        public static void DrawAntiStuckSettings()
        {
            var config = GatherBuddy.Config.AutoGatherConfig.AntiStuck;
            DrawCheckbox("Enable Anti-Stuck".Loc(),
                "Recover from being stuck with a short random movement. If that keeps failing and the character never leaves the area, an escalation action can be taken."
                    .Loc(),
                config.Enabled, b => config.Enabled = b);
            if (!config.Enabled)
                return;

            ImGui.Indent();
            DrawCheckbox("Enable Local Recovery".Loc(),
                "Attempt a short random movement whenever vnavmesh appears to be stuck.".Loc(),
                config.LocalRecoveryEnabled, b => config.LocalRecoveryEnabled = b);
            DrawCheckbox("Enable Escalation".Loc(),
                "Only after local recovery has failed the configured number of times does the area stagnation timer start. Disabled by default.".Loc(),
                config.EscalationEnabled, b => config.EscalationEnabled = b);

            if (config.EscalationEnabled)
            {
                ImGui.Indent();
                var failuresTip = "How many local recoveries must fire before escalation is allowed at all.".Loc();
                if (SettingsSearch.Row("Recovery Failures".Loc(), failuresTip))
                {
                    var failures = config.EscalationAfterFails;
                    ImGui.SetNextItemWidth(SetInputWidth);
                    if (ImGui.SliderInt("Recovery Failures".Loc(), ref failures, 1, 10))
                    {
                        config.EscalationAfterFails = Math.Clamp(failures, 1, 10);
                        GatherBuddy.Config.Save();
                    }

                    ImGuiUtil.HoverTooltip(failuresTip);
                }

                var radiusTip = "Leaving a circle of this radius counts as real progress and cancels the escalation.".Loc();
                if (SettingsSearch.Row("Stagnation Radius".Loc(), radiusTip))
                {
                    var radius = config.AreaRadius;
                    ImGui.SetNextItemWidth(SetInputWidth);
                    if (ImGui.SliderFloat("Stagnation Radius".Loc(), ref radius, 10, 100, "%.0f yalms"))
                    {
                        config.AreaRadius = Math.Clamp(radius, 10, 100);
                        GatherBuddy.Config.Save();
                    }

                    ImGuiUtil.HoverTooltip(radiusTip);
                }

                if (SettingsSearch.Row("Stagnation Time (seconds)".Loc()))
                {
                    var seconds = config.AreaTimeSeconds;
                    ImGui.SetNextItemWidth(SetInputWidth);
                    if (ImGui.SliderInt("Stagnation Time (seconds)".Loc(), ref seconds, 30, 600))
                    {
                        config.AreaTimeSeconds = Math.Clamp(seconds, 30, 600);
                        GatherBuddy.Config.Save();
                    }
                }

                var actionTip = "What to do once the character has been stuck in the same area for the configured time.".Loc();
                if (SettingsSearch.Row("Escalation Action".Loc(), actionTip))
                {
                    var action = (int)config.DrasticAction;
                    var actions = new[]
                    {
                        "Do nothing".Loc(),
                        "Force one unstuck movement".Loc(),
                        "Stop auto-gather".Loc(),
                    };
                    ImGui.SetNextItemWidth(SetInputWidth * 1.5f);
                    if (ImGui.Combo("Escalation Action".Loc(), ref action, actions, actions.Length))
                    {
                        config.DrasticAction = (AutoGatherConfig.PositionUnstuckAction)action;
                        GatherBuddy.Config.Save();
                    }

                    ImGuiUtil.HoverTooltip(actionTip);
                }

                if (SettingsSearch.Group("Advanced##AntiStuckAdvanced".Loc()))
                {
                    if (SettingsSearch.Row("Escalation Cooldown (seconds)".Loc()))
                    {
                        var cooldown = config.DrasticCooldownSeconds;
                        ImGui.SetNextItemWidth(SetInputWidth);
                        if (ImGui.SliderInt("Escalation Cooldown (seconds)".Loc(), ref cooldown, 60, 1800))
                        {
                            config.DrasticCooldownSeconds = Math.Clamp(cooldown, 60, 1800);
                            GatherBuddy.Config.Save();
                        }
                    }

                    var maximumTip = "The budget is replenished every time auto-gather is turned on again.".Loc();
                    if (SettingsSearch.Row("Max Escalations Per Session".Loc(), maximumTip))
                    {
                        var maximum = config.MaxDrasticPerSession;
                        ImGui.SetNextItemWidth(SetInputWidth);
                        if (ImGui.SliderInt("Max Escalations Per Session".Loc(), ref maximum, 1, 10))
                        {
                            config.MaxDrasticPerSession = Math.Clamp(maximum, 1, 10);
                            GatherBuddy.Config.Save();
                        }

                        ImGuiUtil.HoverTooltip(maximumTip);
                    }

                    SettingsSearch.EndGroup();
                }

                ImGui.Unindent();
            }

            ImGui.Unindent();
        }

        public static void DrawSortingMethodCombo()
        {
            var label   = "Item Sorting Method".Loc();
            var tooltip = "What method to use when sorting items internally".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var v = GatherBuddy.Config.AutoGatherConfig.SortingMethod;
            ImGui.SetNextItemWidth(SetInputWidth);

            using var combo = ImRaii.Combo(label, v.ToString());
            ImGuiUtil.HoverTooltip(tooltip);
            if (!combo)
                return;

            if (ImGui.Selectable(AutoGatherConfig.SortingType.Location.ToString(), v == AutoGatherConfig.SortingType.Location))
            {
                GatherBuddy.Config.AutoGatherConfig.SortingMethod = AutoGatherConfig.SortingType.Location;
                GatherBuddy.Config.Save();
            }

            if (ImGui.Selectable(AutoGatherConfig.SortingType.None.ToString(), v == AutoGatherConfig.SortingType.None))
            {
                GatherBuddy.Config.AutoGatherConfig.SortingMethod = AutoGatherConfig.SortingType.None;
                GatherBuddy.Config.Save();
            }
        }

        // General Config
        public static void DrawOpenOnStartBox()
            => DrawCheckbox("Open Config UI On Start".Loc(),
                "Toggle whether the GatherBuddy GUI should be visible after you start the game.".Loc(),
                GatherBuddy.Config.OpenOnStart, b => GatherBuddy.Config.OpenOnStart = b);

        public static void DrawLockPositionBox()
            => DrawCheckbox("Lock Config UI Movement".Loc(),
                "Toggle whether the GatherBuddy GUI movement should be locked.".Loc(),
                GatherBuddy.Config.MainWindowLockPosition, b =>
                {
                    GatherBuddy.Config.MainWindowLockPosition = b;
                    _base.UpdateFlags();
                });

        public static void DrawLockResizeBox()
            => DrawCheckbox("Lock Config UI Size".Loc(),
                "Toggle whether the GatherBuddy GUI size should be locked.".Loc(),
                GatherBuddy.Config.MainWindowLockResize, b =>
                {
                    GatherBuddy.Config.MainWindowLockResize = b;
                    _base.UpdateFlags();
                });

        // 上游為了不吃掉 Esc 拔掉了讀取端，主視窗沿用 Dalamud 預設（有焦點時 Esc 關閉）；刻意不接回。
        // 欄位與使用者的值保留不動，只把勾選停用並標示無作用。
        public static void DrawRespectEscapeBox()
        {
            var note  = "This option currently has no effect: pressing Escape while the main window is focused always closes it.".Loc();
            if (!SettingsSearch.Row("Escape Closes Main Window".Loc(), note, "(No effect)".Loc()))
                return;

            var value = GatherBuddy.Config.CloseOnEscape;
            ImGui.BeginDisabled();
            ImGui.Checkbox("Escape Closes Main Window".Loc(), ref value);
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(note);

            ImGui.SameLine();
            ImGui.TextColored(global::Dalamud.Interface.Colors.ImGuiColors.DalamudGrey, "(No effect)".Loc());
            global::Dalamud.Interface.Components.ImGuiComponents.HelpMarker(note);
        }

        public static void DrawGearChangeBox()
            => DrawCheckbox("Enable Gear Change".Loc(),
                "Toggle whether to automatically switch gear to the correct job gear for a node.\nUses Miner Set, Botanist Set and Fisher Set.".Loc(),
                GatherBuddy.Config.UseGearChange, b => GatherBuddy.Config.UseGearChange = b);

        public static void DrawTeleportBox()
            => DrawCheckbox("Enable Teleport".Loc(),
                "Toggle whether to automatically teleport to a chosen node.".Loc(),
                GatherBuddy.Config.UseTeleport, b => GatherBuddy.Config.UseTeleport = b);

        public static void DrawMapOpenBox()
            => DrawCheckbox("Open Map With Location".Loc(),
                "Toggle whether to automatically open the map of the territory of the chosen node with its gathering location highlighted.".Loc(),
                GatherBuddy.Config.UseCoordinates, b => GatherBuddy.Config.UseCoordinates = b);

        public static void DrawPlaceMarkerBox()
            => DrawCheckbox("Place Flag Marker on Map".Loc(),
                "Toggle whether to automatically set a red flag marker on the approximate location of the chosen node without opening the map.".Loc(),
                GatherBuddy.Config.UseFlag, b => GatherBuddy.Config.UseFlag = b);

        public static void DrawMapMarkerPrintBox()
            => DrawCheckbox("Print Map Location".Loc(),
                "Toggle whether to automatically write a map link to the approximate location of the chosen node to chat.".Loc(),
                GatherBuddy.Config.WriteCoordinates, b => GatherBuddy.Config.WriteCoordinates = b);

        public static void DrawPlaceWaymarkBox()
            => DrawCheckbox("Place Custom Waymarks".Loc(),
                "Toggle whether to place custom Waymarks you set manually set up for certain locations.".Loc(),
                GatherBuddy.Config.PlaceCustomWaymarks, b => GatherBuddy.Config.PlaceCustomWaymarks = b);

        public static void DrawPrintUptimesBox()
            => DrawCheckbox("Print Node Uptimes On Gather".Loc(),
                "Print the uptimes of nodes you try to /gather in the chat if they are not always up.".Loc(),
                GatherBuddy.Config.PrintUptime, b => GatherBuddy.Config.PrintUptime = b);

        public static void DrawSkipTeleportBox()
            => DrawCheckbox("Skip Nearby Teleports".Loc(),
                "Skips teleports if you are in the same map and closer to the target than the selected aetheryte already.".Loc(),
                GatherBuddy.Config.SkipTeleportIfClose, b => GatherBuddy.Config.SkipTeleportIfClose = b);

        public static void DrawShowStatusLineBox()
            => DrawCheckbox("Show Status Line".Loc(),
                "Show a status line below the gatherables and fish tables.".Loc(),
                GatherBuddy.Config.ShowStatusLine, v => GatherBuddy.Config.ShowStatusLine = v);

        public static void DrawHideClippyBox()
            => DrawCheckbox("Hide GatherClippy Button".Loc(),
                "Permanently hide the GatherClippy Button in the Gatherables and Fish tabs.".Loc(),
                GatherBuddy.Config.HideClippy, v => GatherBuddy.Config.HideClippy = v);

        public static void DrawShowDebugTabBox()
            => DrawCheckbox("Show Debug Tab".Loc(),
                "Show the Debug tab in this window. It only holds developer diagnostics; hiding it does not turn off any feature or command.".Loc(),
                GatherBuddy.Config.ShowDebugTab, v => GatherBuddy.Config.ShowDebugTab = v);

        private static string ChatInformationString
            => ("Note that the message only gets printed to your chat log, regardless of the selected channel"
          + " - other people will not see your 'Say' message.").Loc();

        public static void DrawPrintTypeSelector()
            => DrawChatTypeSelector("Chat Type for Messages".Loc(),
                "The chat type used to print regular messages issued by GatherBuddy.\n".Loc()
              + ChatInformationString,
                GatherBuddy.Config.ChatTypeMessage, t => GatherBuddy.Config.ChatTypeMessage = t);

        public static void DrawErrorTypeSelector()
            => DrawChatTypeSelector("Chat Type for Errors".Loc(),
                "The chat type used to print error messages issued by GatherBuddy.\n".Loc()
              + ChatInformationString,
                GatherBuddy.Config.ChatTypeError, t => GatherBuddy.Config.ChatTypeError = t);

        public static void DrawContextMenuBox()
            => DrawCheckbox("Add In-Game Context Menus".Loc(),
                "Add a 'Gather' entry to in-game right-click context menus for gatherable items.".Loc(),
                GatherBuddy.Config.AddIngameContextMenus, b =>
                {
                    GatherBuddy.Config.AddIngameContextMenus = b;
                    if (b)
                        _plugin.ContextMenu.Enable();
                    else
                        _plugin.ContextMenu.Disable();
                });

        public static void DrawPreferredJobSelect()
        {
            var label = "Preferred Job".Loc();
            var tooltip = ("Choose your job preference when gathering items that can be gathered by miners as well as botanists.\n"
              + "This effectively turns the regular gather command to /gathermin or /gatherbtn when an item can be gathered by both, "
              + "ignoring the other options even on successive tries.").Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var v       = GatherBuddy.Config.PreferredGatheringType;
            var current = v == GatheringType.Multiple ? "No Preference".Loc() : v.ToString();
            ImGui.SetNextItemWidth(SetInputWidth);
            using var combo = ImRaii.Combo(label, current);
            ImGuiUtil.HoverTooltip(tooltip);
            if (!combo)
                return;

            if (ImGui.Selectable("No Preference".Loc(), v == GatheringType.Multiple) && v != GatheringType.Multiple)
            {
                GatherBuddy.Config.PreferredGatheringType = GatheringType.Multiple;
                GatherBuddy.Config.Save();
            }

            if (ImGui.Selectable(GatheringType.Miner.ToString(), v == GatheringType.Miner) && v != GatheringType.Miner)
            {
                GatherBuddy.Config.PreferredGatheringType = GatheringType.Miner;
                GatherBuddy.Config.Save();
            }

            if (ImGui.Selectable(GatheringType.Botanist.ToString(), v == GatheringType.Botanist) && v != GatheringType.Botanist)
            {
                GatherBuddy.Config.PreferredGatheringType = GatheringType.Botanist;
                GatherBuddy.Config.Save();
            }
        }

        public static void DrawPrintClipboardBox()
            => DrawCheckbox("Print Clipboard Information".Loc(),
                "Print to the chat whenever you save an object to the clipboard. Failures will be printed regardless.".Loc(),
                GatherBuddy.Config.PrintClipboardMessages, b => GatherBuddy.Config.PrintClipboardMessages = b);

        // Weather Tab
        public static void DrawWeatherTabNamesBox()
            => DrawCheckbox("Show Names in Weather Tab".Loc(),
                "Toggle whether to write the names in the table for the weather tab, or just the icons with names on hover.".Loc(),
                GatherBuddy.Config.ShowWeatherNames, b => GatherBuddy.Config.ShowWeatherNames = b);

        // Alarms
        public static void DrawAlarmToggle()
            => DrawCheckbox("Enable Alarms".Loc(), "Toggle all alarms on or off.".Loc(), GatherBuddy.Config.AlarmsEnabled,
                b =>
                {
                    if (b)
                        _plugin.AlarmManager.Enable();
                    else
                        _plugin.AlarmManager.Disable();
                });

        private static bool _gatherDebug = false;

        public static void DrawAlarmsInDutyToggle()
            => DrawCheckbox("Enable Alarms in Duty".Loc(), "Set whether alarms should trigger while you are bound by a duty.".Loc(),
                GatherBuddy.Config.AlarmsInDuty,     b => GatherBuddy.Config.AlarmsInDuty = b);

        public static void DrawAlarmsOnlyWhenLoggedInToggle()
            => DrawCheckbox("Enable Alarms Only In-Game".Loc(),  "Set whether alarms should trigger while you are not logged into any character.".Loc(),
                GatherBuddy.Config.AlarmsOnlyWhenLoggedIn, b => GatherBuddy.Config.AlarmsOnlyWhenLoggedIn = b);

        private static void DrawAlarmPicker(string label, string description, Sounds current, Action<Sounds> setter)
        {
            if (!SettingsSearch.Row(label, description))
                return;

            var cur = (int)current;
            ImGui.SetNextItemWidth(90f.Scale());
            if (ImGui.Combo(label, ref cur, AlarmCache.SoundIdNames))
                setter((Sounds)cur);
            ImGuiUtil.HoverTooltip(description);
        }

        public static void DrawWeatherAlarmPicker()
            => DrawAlarmPicker("Weather Change Alarm".Loc(), "Choose a sound that is played every 8 Eorzea hours on regular weather changes.".Loc(),
                GatherBuddy.Config.WeatherAlarm,       _plugin.AlarmManager.SetWeatherAlarm);

        public static void DrawHourAlarmPicker()
            => DrawAlarmPicker("Eorzea Hour Change Alarm".Loc(), "Choose a sound that is played every time the current Eorzea hour changes.".Loc(),
                GatherBuddy.Config.HourAlarm,              _plugin.AlarmManager.SetHourAlarm);

        // Fish Timer
        public static void DrawFishTimerBox()
            => DrawCheckbox("Show Fish Timer".Loc(),
                "Toggle whether to show the fish timer window while fishing.".Loc(),
                GatherBuddy.Config.ShowFishTimer, b => GatherBuddy.Config.ShowFishTimer = b);

        public static void DrawFishTimerEditBox()
            => DrawCheckbox("Edit Fish Timer".Loc(),
                "Enable editing the fish timer window.".Loc(),
                GatherBuddy.Config.FishTimerEdit, b => GatherBuddy.Config.FishTimerEdit = b);

        public static void DrawFishTimerClickthroughBox()
            => DrawCheckbox("Enable Fish Timer Clickthrough".Loc(),
                "Allow clicking through the fish timer and disabling the context menus instead.".Loc(),
                GatherBuddy.Config.FishTimerClickthrough, b => GatherBuddy.Config.FishTimerClickthrough = b);

        public static void DrawFishTimerHideBox()
            => DrawCheckbox("Hide Uncaught Fish in Fish Timer".Loc(),
                "Hide all fish from the fish timer window that have not been recorded with the given combination of snagging and bait.".Loc(),
                GatherBuddy.Config.HideUncaughtFish, b => GatherBuddy.Config.HideUncaughtFish = b);

        public static void DrawFishTimerHideBox2()
            => DrawCheckbox("Hide Unavailable Fish in Fish Timer".Loc(),
                "Hide all fish from the fish timer window that have have known requirements that are unfulfilled, like Fisher's Intuition or Snagging.".Loc(),
                GatherBuddy.Config.HideUnavailableFish, b => GatherBuddy.Config.HideUnavailableFish = b);

        public static void DrawFishTimerUptimesBox()
            => DrawCheckbox("Show Uptimes in Fish Timer".Loc(),
                "Show the uptimes for restricted fish in the fish timer window.".Loc(),
                GatherBuddy.Config.ShowFishTimerUptimes, b => GatherBuddy.Config.ShowFishTimerUptimes = b);

        public static void DrawKeepRecordsBox()
            => DrawCheckbox("Keep Fish Records".Loc(),
                "Store Fish Records on your computer. This is necessary for bite timings for the fish timer window.".Loc(),
                GatherBuddy.Config.StoreFishRecords, b => GatherBuddy.Config.StoreFishRecords = b);

        public static void DrawShowLocalTimeInRecordsBox()
            => DrawCheckbox("Use Local Time in Records".Loc(),
                "When displaying timestamps in the Fish Records Tab, use local time instead of Unix time.".Loc(),
                GatherBuddy.Config.UseUnixTimeFishRecords, b => GatherBuddy.Config.UseUnixTimeFishRecords = b);
        
        public static void DrawFishTimerScale()
        {
            var label = "Fish Timer Bite Time Scale".Loc();
            var tooltip = ("The fishing timer window bite times are scaled to this value.\n"
              + "If your bite time exceeds the value, the progress bar and bite windows will not be displayed.\n"
              + "You should probably keep this as high as your highest bite window and as low as possible. About 40 seconds is usually enough.").Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var value = GatherBuddy.Config.FishTimerScale / 1000f;
            ImGui.SetNextItemWidth(SetInputWidth);
            var ret = ImGui.DragFloat(label, ref value, 0.1f, FishRecord.MinBiteTime / 500f,
                FishRecord.MaxBiteTime / 1000f,
                "%2.3f Seconds".Loc());
            var deactivated = ImGui.IsItemDeactivatedAfterEdit();

            ImGuiUtil.HoverTooltip(tooltip);

            if (ret)
            {
                var newValue = (ushort)Math.Clamp((int)(value * 1000f + 0.9), FishRecord.MinBiteTime * 2, FishRecord.MaxBiteTime);
                if (newValue != GatherBuddy.Config.FishTimerScale)
                    GatherBuddy.Config.FishTimerScale = newValue;
            }

            if (deactivated)
                GatherBuddy.Config.Save();
        }

        public static void DrawFishTimerIntervals()
        {
            var label = "Fish Timer Interval Separators".Loc();
            var tooltip = ("The fishing timer window can show a number of interval lines and corresponding seconds between 0 and 16.\n"
              + "Set to 0 to turn this feature off.").Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            int value = GatherBuddy.Config.ShowSecondIntervals;
            ImGui.SetNextItemWidth(SetInputWidth);
            var ret         = ImGui.DragInt(label, ref value, 0.01f, 0, 16);
            var deactivated = ImGui.IsItemDeactivatedAfterEdit();
            ImGuiUtil.HoverTooltip(tooltip);
            if (ret)
            {
                var newValue = (byte)Math.Clamp(value, 0, 16);
                if (newValue != GatherBuddy.Config.ShowSecondIntervals)
                    GatherBuddy.Config.ShowSecondIntervals = newValue;
            }

            if (deactivated)
                GatherBuddy.Config.Save();
        }

        public static void DrawFishTimerIntervalsRounding()
        {
            var label = "Fish Timer Interval Rounding".Loc();
            var tooltip = ("Round the displayed second value to this number of digits past the decimal. \n"
                + "Set to 0 to display only whole numbers.").Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            var value = GatherBuddy.Config.SecondIntervalsRounding;
            ImGui.SetNextItemWidth(SetInputWidth);
            var ret         = ImGui.DragInt(label, ref value, 0.01f, 0, 3);
            var deactivated = ImGui.IsItemDeactivatedAfterEdit();
            ImGuiUtil.HoverTooltip(tooltip);
            if (ret)
            {
                var newValue = (byte)Math.Clamp(value, 0, 3);
                if (newValue != GatherBuddy.Config.SecondIntervalsRounding)
                    GatherBuddy.Config.SecondIntervalsRounding = newValue;
            }

            if (deactivated)
                GatherBuddy.Config.Save();
        }

        public static void DrawHideFishPopupBox()
            => DrawCheckbox("Hide Catch Popup".Loc(),
                "Prevents the popup window that shows you your caught fish and its size, amount and quality from being shown.".Loc(),
                GatherBuddy.Config.HideFishSizePopup, b => GatherBuddy.Config.HideFishSizePopup = b);

        public static void DrawCollectableHintPopupBox()
            => DrawCheckbox("Show Collectable Hints".Loc(),
                "Show if a fish is collectable in the fish timer window.".Loc(),
                GatherBuddy.Config.ShowCollectableHints, b => GatherBuddy.Config.ShowCollectableHints = b);

        public static void DrawDoubleHookHintPopupBox()
            => DrawCheckbox("Show Multi Hook Hints".Loc(),
                "Show if a fish can be double or triple hooked in Cosmic Exploration and Ocean Fishing".Loc(),
                GatherBuddy.Config.ShowMultiHookHints, b => GatherBuddy.Config.ShowMultiHookHints = b);

        public static void DrawOceanTypeHintPopupBox()
            => DrawCheckbox("Show Ocean Type Hints".Loc(),
                "Show what type of fish in Ocean Fishing".Loc(),
                GatherBuddy.Config.ShowOceanTypeHints, b => GatherBuddy.Config.ShowOceanTypeHints = b);


        // Fish Stats Window
        public static void DrawEnableFishStats()
            => DrawCheckbox("Enable Fish Stats".Loc(),
                "New tab for aggregating and reporting fish stats based on local records. Currently in testing.".Loc(),
                GatherBuddy.Config.EnableFishStats, b => GatherBuddy.Config.EnableFishStats = b);
        public static void DrawEnableReportTime()
            => DrawCheckbox("Copy Time Stats when reporting.".Loc(),
                "When copying the report, add min and max times to the report.".Loc(),
                GatherBuddy.Config.EnableReportTime, b => GatherBuddy.Config.EnableReportTime = b);
        public static void DrawEnableReportSize()
            => DrawCheckbox("Copy Sizes Stats when reporting.".Loc(),
                "When copying the report, add min and max sizes to the report.".Loc(),
                GatherBuddy.Config.EnableReportSize, b => GatherBuddy.Config.EnableReportSize = b);
        public static void DrawEnableReportMulti()
            => DrawCheckbox("Copy Multi Hook Stats when reporting.".Loc(),
                "When copying the report, add stats about multi-hook yields to the report.".Loc(),
                GatherBuddy.Config.EnableReportMulti, b => GatherBuddy.Config.EnableReportMulti = b);
        public static void DrawEnableGraphs()
            => DrawCheckbox("Enable Graphs.".Loc(),
                "When viewing a fishing spot, enable visualization of fish report data. Extreme Testing!".Loc(),
                GatherBuddy.Config.EnableFishStatsGraphs, b => GatherBuddy.Config.EnableFishStatsGraphs = b);

        // Spearfishing Helper
        public static void DrawSpearfishHelperBox()
            => DrawCheckbox("Show Spearfishing Helper".Loc(),
                "Toggle whether to show the Spearfishing Helper while spearfishing.".Loc(),
                GatherBuddy.Config.ShowSpearfishHelper, b => GatherBuddy.Config.ShowSpearfishHelper = b);

        public static void DrawSpearfishNamesBox()
            => DrawCheckbox("Show Fish Name Overlay".Loc(),
                "Toggle whether to show the identified names of fish in the spearfishing window.".Loc(),
                GatherBuddy.Config.ShowSpearfishNames, b => GatherBuddy.Config.ShowSpearfishNames = b);

        public static void DrawAvailableSpearfishBox()
            => DrawCheckbox("Show List of Available Fish".Loc(),
                "Toggle whether to show the list of fish available in your current spearfishing spot on the side of the spearfishing window.".Loc(),
                GatherBuddy.Config.ShowAvailableSpearfish, b => GatherBuddy.Config.ShowAvailableSpearfish = b);

        public static void DrawSpearfishSpeedBox()
            => DrawCheckbox("Show Speed of Fish in Overlay".Loc(),
                "Toggle whether to show the speed of fish in the spearfishing window in addition to their names.".Loc(),
                GatherBuddy.Config.ShowSpearfishSpeed, b => GatherBuddy.Config.ShowSpearfishSpeed = b);

        public static void DrawSpearfishCenterLineBox()
            => DrawCheckbox("Show Center Line".Loc(),
                "Toggle whether to show a straight line up from the center of the spearfishing gig in the spearfishing window.".Loc(),
                GatherBuddy.Config.ShowSpearfishCenterLine, b => GatherBuddy.Config.ShowSpearfishCenterLine = b);

        public static void DrawSpearfishIconsAsTextBox()
            => DrawCheckbox("Show Speed and Size as Text".Loc(),
                "Toggle whether to show the speed and size of available fish as text instead of icons.".Loc(),
                GatherBuddy.Config.ShowSpearfishListIconsAsText, b => GatherBuddy.Config.ShowSpearfishListIconsAsText = b);

        public static void DrawSpearfishFishNameFixed()
            => DrawCheckbox("Show Fish Names in Fixed Position".Loc(),
                "Toggle whether to show the identified names of fish on the moving fish themselves or in a fixed position.".Loc(),
                GatherBuddy.Config.FixNamesOnPosition, b => GatherBuddy.Config.FixNamesOnPosition = b);

        public static void DrawSpearfishFishNamePercentage()
        {
            if (!GatherBuddy.Config.FixNamesOnPosition)
                return;
            if (!SettingsSearch.Row("Fish Name Position Percentage".Loc()))
                return;

            var tmp = (int)GatherBuddy.Config.FixNamesPercentage;
            ImGui.SetNextItemWidth(SetInputWidth);
            var ret         = ImGui.DragInt("Fish Name Position Percentage".Loc(), ref tmp, 0.1f, 0, 100, "%i%%");
            var deactivated = ImGui.IsItemDeactivatedAfterEdit();
            if (ret)
            {
                tmp = Math.Clamp(tmp, 0, 100);
                if (tmp != GatherBuddy.Config.FixNamesPercentage)
                    GatherBuddy.Config.FixNamesPercentage = (byte)tmp;
            }

            if (deactivated)
                GatherBuddy.Config.Save();
        }

        // Gather Window
        public static void DrawShowGatherWindowBox()
            => DrawCheckbox("Show Gather Window".Loc(),
                "Show a small window with pinned Gatherables and their uptimes.".Loc(),
                GatherBuddy.Config.ShowGatherWindow, b => GatherBuddy.Config.ShowGatherWindow = b);

        public static void DrawGatherWindowAnchorBox()
            => DrawCheckbox("Anchor Gather Window to Bottom Left".Loc(),
                "Lets the Gather Window grow to the top and shrink from the top instead of the bottom.".Loc(),
                GatherBuddy.Config.GatherWindowBottomAnchor, b => GatherBuddy.Config.GatherWindowBottomAnchor = b);

        public static void DrawGatherWindowTimersBox()
            => DrawCheckbox("Show Gather Window Timers".Loc(),
                "Show the uptimes for gatherables in the gather window.".Loc(),
                GatherBuddy.Config.ShowGatherWindowTimers, b => GatherBuddy.Config.ShowGatherWindowTimers = b);

        public static void DrawGatherWindowAlarmsBox()
            => DrawCheckbox("Show Active Alarms in Gather Window".Loc(),
                "Additionally show active alarms as a last gather window preset, obeying the regular rules for the window.".Loc(),
                GatherBuddy.Config.ShowGatherWindowAlarms, b =>
                {
                    GatherBuddy.Config.ShowGatherWindowAlarms = b;
                    _plugin.GatherWindowManager.SetShowGatherWindowAlarms(b);
                });

        public static void DrawSortGatherWindowBox()
            => DrawCheckbox("Sort Gather Window by Uptime".Loc(),
                "Sort the items selected for the gather window by their uptimes.".Loc(),
                GatherBuddy.Config.SortGatherWindowByUptime, b => GatherBuddy.Config.SortGatherWindowByUptime = b);

        public static void DrawGatherWindowShowOnlyAvailableBox()
            => DrawCheckbox("Show Only Available Items".Loc(),
                "Show only those items from your gather window setup that are currently available.".Loc(),
                GatherBuddy.Config.ShowGatherWindowOnlyAvailable, b => GatherBuddy.Config.ShowGatherWindowOnlyAvailable = b);

        public static void DrawHideGatherWindowCompletedItemsBox()
            => DrawCheckbox("Hide Completed Items".Loc(),
                "Hide items that have the required inventory amount present in inventory.".Loc(),
                GatherBuddy.Config.HideGatherWindowCompletedItems, b => GatherBuddy.Config.HideGatherWindowCompletedItems = b);

        public static void DrawHideGatherWindowInDutyBox()
            => DrawCheckbox("Hide Gather Window in Duty".Loc(),
                "Hide the gather window when bound by any duty.".Loc(),
                GatherBuddy.Config.HideGatherWindowInDuty, b => GatherBuddy.Config.HideGatherWindowInDuty = b);

        public static void DrawGatherWindowHoldKey()
        {
            DrawCheckbox("Only Show Gather Window if Holding Key".Loc(),
                "Only show the gather window if you are holding your selected key.".Loc(),
                GatherBuddy.Config.OnlyShowGatherWindowHoldingKey, b => GatherBuddy.Config.OnlyShowGatherWindowHoldingKey = b);

            if (!GatherBuddy.Config.OnlyShowGatherWindowHoldingKey)
                return;

            var label   = "Hotkey to Hold".Loc();
            var tooltip = "Set the hotkey to hold to keep the window visible.".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            ImGui.SetNextItemWidth(SetInputWidth);
            Widget.KeySelector(label, tooltip,
                GatherBuddy.Config.GatherWindowHoldKey,
                k => GatherBuddy.Config.GatherWindowHoldKey = k, Configuration.ValidKeys);
        }

        public static void DrawGatherWindowLockBox()
            => DrawCheckbox("Lock Gather Window Position".Loc(),
                "Prevent moving the gather window by dragging it around.".Loc(),
                GatherBuddy.Config.LockGatherWindow, b => GatherBuddy.Config.LockGatherWindow = b);


        public static void DrawGatherWindowHotkeyInput()
        {
            var label   = "Hotkey to Open Gather Window".Loc();
            var tooltip = "Set a hotkey to open the Gather Window.".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            if (Widget.ModifiableKeySelector(label, tooltip, SetInputWidth,
                    GatherBuddy.Config.GatherWindowHotkey, k => GatherBuddy.Config.GatherWindowHotkey = k, Configuration.ValidKeys))
                GatherBuddy.Config.Save();
        }

        public static void DrawMainInterfaceHotkeyInput()
        {
            var label   = "Hotkey to Open Main Interface".Loc();
            var tooltip = "Set a hotkey to open the main GatherBuddy interface.".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            if (Widget.ModifiableKeySelector(label, tooltip,
                    SetInputWidth,
                    GatherBuddy.Config.MainInterfaceHotkey, k => GatherBuddy.Config.MainInterfaceHotkey = k, Configuration.ValidKeys))
                GatherBuddy.Config.Save();
        }


        public static void DrawGatherWindowDeleteModifierInput()
        {
            var label   = "Modifier to Delete Items on Right-Click".Loc();
            var tooltip = "Set the modifier key to be used while right-clicking items in the gather window to delete them.".Loc();
            if (!SettingsSearch.Row(label, tooltip))
                return;

            ImGui.SetNextItemWidth(SetInputWidth);
            if (Widget.ModifierSelector(label, tooltip,
                    GatherBuddy.Config.GatherWindowDeleteModifier, k => GatherBuddy.Config.GatherWindowDeleteModifier = k))
                GatherBuddy.Config.Save();
        }


        public static void DrawAetherytePreference()
        {
            var cheaper = "Prefer Cheaper Aetherytes".Loc();
            var shorter = "Prefer Less Travel Time".Loc();
            var tooltip = ("Specify whether you prefer aetherytes that are closer to your target (less travel time)"
              + " or aetherytes that are cheaper to teleport to when scanning through all available nodes for an item."
              + " Only matters if the item is not timed and has multiple sources.").Loc();
            if (!SettingsSearch.Row(cheaper, tooltip, shorter))
                return;

            var tmp     = GatherBuddy.Config.AetherytePreference == AetherytePreference.Cost;
            var oldPref = GatherBuddy.Config.AetherytePreference;
            if (ImGui.RadioButton(cheaper, tmp))
                GatherBuddy.Config.AetherytePreference = AetherytePreference.Cost;
            var hovered = ImGui.IsItemHovered();
            ImGui.SameLine();
            if (ImGui.RadioButton(shorter, !tmp))
                GatherBuddy.Config.AetherytePreference = AetherytePreference.Distance;
            hovered |= ImGui.IsItemHovered();
            if (hovered)
                ImGui.SetTooltip(tooltip);

            if (oldPref != GatherBuddy.Config.AetherytePreference)
            {
                GatherBuddy.UptimeManager.ResetLocations();
                GatherBuddy.Config.Save();
            }
        }

        public static void DrawAlarmFormatInput()
            => DrawFormatInput("Alarm Chat Format".Loc(),
                "Keep empty to have no chat output.\nCan replace:\n- {Alarm} with the alarm name in brackets.\n- {Item} with the item link.\n- {Offset} with the alarm offset in seconds.\n- {DurationString} with 'will be up for the next ...' or 'is currently up for ...'.\n- {Location} with the map flag link and location name.".Loc(),
                GatherBuddy.Config.AlarmFormat, Configuration.DefaultAlarmFormat, s => GatherBuddy.Config.AlarmFormat = s);

        public static void DrawIdentifiedGatherableFormatInput()
            => DrawFormatInput("Identified Gatherable Chat Format".Loc(),
                "Keep empty to have no chat output.\nCan replace:\n- {Input} with the entered search text.\n- {Item} with the item link.".Loc(),
                GatherBuddy.Config.IdentifiedGatherableFormat, Configuration.DefaultIdentifiedGatherableFormat,
                s => GatherBuddy.Config.IdentifiedGatherableFormat = s);

        public static void DrawAlwaysMapsBox()
            => DrawCheckbox("Always gather maps when available".Loc(),      "GBR will always grab maps first if it sees one in a node".Loc(),
                GatherBuddy.Config.AutoGatherConfig.AlwaysGatherMaps, b => GatherBuddy.Config.AutoGatherConfig.AlwaysGatherMaps = b);
    }


    private void DrawConfigTab()
    {
        using var id  = ImRaii.PushId("Config");
        using var tab = ImRaii.TabItem("Config".Loc());
        ImGuiUtil.HoverTooltip(("Set up your very own GatherBuddy to your meticulous specifications.\n"
          + "If you treat him well, he might even become a real boy.").Loc());

        if (!tab)
            return;

        SettingsSearch.DrawBox();
        using var child = ImRaii.Child("ConfigTab");
        if (!child)
            return;

        SettingsSearch.BeginPage();
        try
        {
            DrawSearchableConfigSections();
        }
        finally
        {
            SettingsSearch.EndPage();
        }

        // 顏色整節刻意不參與搜尋：搜尋時照原樣留在最後、開合照使用者的。
        if (ImGui.CollapsingHeader("Colors".Loc()))
        {
            foreach (var color in Enum.GetValues<ColorId>())
            {
                var (defaultColor, name, description) = color.Data();
                var currentColor = GatherBuddy.Config.Colors.TryGetValue(color, out var current) ? current : defaultColor;
                if (Widget.ColorPicker(name, description, currentColor, c => GatherBuddy.Config.Colors[color] = c, defaultColor))
                    GatherBuddy.Config.Save();
            }

            ImGui.NewLine();

            if (Widget.PaletteColorPicker("Names in Chat".Loc(), Vector2.One * ImGui.GetFrameHeight(), GatherBuddy.Config.SeColorNames,
                    Configuration.DefaultSeColorNames, Configuration.ForegroundColors, out var idx))
                GatherBuddy.Config.SeColorNames = idx;
            if (Widget.PaletteColorPicker("Commands in Chat".Loc(), Vector2.One * ImGui.GetFrameHeight(), GatherBuddy.Config.SeColorCommands,
                    Configuration.DefaultSeColorCommands, Configuration.ForegroundColors, out idx))
                GatherBuddy.Config.SeColorCommands = idx;
            if (Widget.PaletteColorPicker("Arguments in Chat".Loc(), Vector2.One * ImGui.GetFrameHeight(), GatherBuddy.Config.SeColorArguments,
                    Configuration.DefaultSeColorArguments, Configuration.ForegroundColors, out idx))
                GatherBuddy.Config.SeColorArguments = idx;
            if (Widget.PaletteColorPicker("Alarm Message in Chat".Loc(), Vector2.One * ImGui.GetFrameHeight(), GatherBuddy.Config.SeColorAlarm,
                    Configuration.DefaultSeColorAlarm, Configuration.ForegroundColors, out idx))
                GatherBuddy.Config.SeColorAlarm = idx;

            ImGui.NewLine();
        }
    }

    /// <summary>可搜尋的各節。每個 Section／Group 回 true 時都要配對應的 End。</summary>
    private void DrawSearchableConfigSections()
    {
        if (SettingsSearch.Section("Auto-Gather".Loc()))
        {
            if (SettingsSearch.Group("General".Loc() + "##autoGeneral"))
            {
                ConfigFunctions.DrawAutoResumeAfterReloadBox();
                if (SettingsSearch.Row("Select Mount".Loc()))
                    AutoGatherUI.DrawMountSelector();
                ConfigFunctions.DrawMountUpDistance();
                ConfigFunctions.DrawMoveWhileMounting();
                ConfigFunctions.DrawSortingMethodCombo();
                ConfigFunctions.DrawUseGivingLandOnCooldown();
                ConfigFunctions.DrawGoHomeBox();
                ConfigFunctions.DrawUseSkillsForFallabckBox();
                ConfigFunctions.DrawAbandonNodesBox();
                ConfigFunctions.DrawFinishTimedNodesBox();
                ConfigFunctions.DrawCheckRetainersBox();
                ConfigFunctions.DrawSneakBeforeFishingBox();
                ConfigFunctions.DrawFishWithAutoHookBox();
                ConfigFunctions.DrawAutoSpearfishBox();
                ConfigFunctions.DrawAlwaysMapsBox();
                SettingsSearch.EndGroup();
            }

            // 標籤只用 "##"：SettingsSearch 的搜尋標題會在標籤後接 "###"，標籤自帶 "###" 會和平常的節點同 ID。
            if (SettingsSearch.Group("Notifications##autoNotifications".Loc()))
            {
                ConfigFunctions.DrawHonkModeBox();
                ConfigFunctions.DrawHonkVolumeSlider();
                ConfigFunctions.DrawStopNotifyBox();
                ConfigFunctions.DrawTataruPraiseBox();
                SettingsSearch.EndGroup();
            }

            if (SettingsSearch.Group("Advanced".Loc()))
            {
                ConfigFunctions.DrawAutoGatherBox();
                ConfigFunctions.DrawUseFlagBox();
                ConfigFunctions.DrawUseNavigationBox();
                ConfigFunctions.DrawForceWalkingBox();
                ConfigFunctions.DrawRepairBox();
                ConfigFunctions.DrawAutoretainerBox();
                if (GatherBuddy.Config.AutoGatherConfig.DoRepair)
                {
                    ConfigFunctions.DrawRepairThreshold();
                }

                ConfigFunctions.DrawFishingSpotMinutes();
                ConfigFunctions.DrawMaterialExtraction();
                ConfigFunctions.DrawAetherialReduction();
                ConfigFunctions.DrawLifestreamCommandTextInput();
                ConfigFunctions.DrawAntiStuckCooldown();
                ConfigFunctions.DrawStuckThreshold();
                ConfigFunctions.DrawAntiStuckSettings();
                ConfigFunctions.DrawTimedNodePrecog();
                ConfigFunctions.DrawExecutionDelay();
                SettingsSearch.EndGroup();
            }

            SettingsSearch.EndSection();
        }

        if (SettingsSearch.Section("General".Loc()))
        {
            if (SettingsSearch.Group("Gather Command".Loc()))
            {
                ConfigFunctions.DrawPreferredJobSelect();
                ConfigFunctions.DrawGearChangeBox();
                ConfigFunctions.DrawTeleportBox();
                ConfigFunctions.DrawMapOpenBox();
                ConfigFunctions.DrawPlaceMarkerBox();
                ConfigFunctions.DrawPlaceWaymarkBox();
                ConfigFunctions.DrawAetherytePreference();
                ConfigFunctions.DrawSkipTeleportBox();
                ConfigFunctions.DrawContextMenuBox();
                SettingsSearch.EndGroup();
            }

            if (SettingsSearch.Group("Set Names".Loc()))
            {
                ConfigFunctions.DrawSetInput("Miner".Loc(),    GatherBuddy.Config.MinerSetName,    s => GatherBuddy.Config.MinerSetName    = s);
                ConfigFunctions.DrawSetInput("Botanist".Loc(), GatherBuddy.Config.BotanistSetName, s => GatherBuddy.Config.BotanistSetName = s);
                ConfigFunctions.DrawSetInput("Fisher".Loc(),   GatherBuddy.Config.FisherSetName,   s => GatherBuddy.Config.FisherSetName   = s);
                SettingsSearch.EndGroup();
            }

            if (SettingsSearch.Group("Alarms".Loc()))
            {
                ConfigFunctions.DrawAlarmToggle();
                ConfigFunctions.DrawAlarmsInDutyToggle();
                ConfigFunctions.DrawAlarmsOnlyWhenLoggedInToggle();
                ConfigFunctions.DrawWeatherAlarmPicker();
                ConfigFunctions.DrawHourAlarmPicker();
                SettingsSearch.EndGroup();
            }

            if (SettingsSearch.Group("Messages".Loc()))
            {
                ConfigFunctions.DrawPrintTypeSelector();
                ConfigFunctions.DrawErrorTypeSelector();
                ConfigFunctions.DrawMapMarkerPrintBox();
                ConfigFunctions.DrawPrintUptimesBox();
                ConfigFunctions.DrawPrintClipboardBox();
                ConfigFunctions.DrawAlarmFormatInput();
                ConfigFunctions.DrawIdentifiedGatherableFormatInput();
                SettingsSearch.EndGroup();
            }

            if (SettingsSearch.HeaderShown)
                ImGui.NewLine();
            SettingsSearch.EndSection();
        }

        if (SettingsSearch.Section("Interface".Loc()))
        {
            if (SettingsSearch.Group("Config Window".Loc()))
            {
                ConfigFunctions._base = this;
                ConfigFunctions.DrawOpenOnStartBox();
                ConfigFunctions.DrawRespectEscapeBox();
                ConfigFunctions.DrawLockPositionBox();
                ConfigFunctions.DrawLockResizeBox();
                ConfigFunctions.DrawWeatherTabNamesBox();
                ConfigFunctions.DrawShowStatusLineBox();
                ConfigFunctions.DrawHideClippyBox();
                ConfigFunctions.DrawMainInterfaceHotkeyInput();
                ConfigFunctions.DrawShowDebugTabBox();
                SettingsSearch.EndGroup();
            }

            if (SettingsSearch.Group("Fish Timer".Loc()))
            {
                ConfigFunctions.DrawKeepRecordsBox();
                ConfigFunctions.DrawShowLocalTimeInRecordsBox();
                ConfigFunctions.DrawFishTimerBox();
                ConfigFunctions.DrawFishTimerEditBox();
                ConfigFunctions.DrawFishTimerClickthroughBox();
                ConfigFunctions.DrawFishTimerHideBox();
                ConfigFunctions.DrawFishTimerHideBox2();
                ConfigFunctions.DrawFishTimerUptimesBox();
                ConfigFunctions.DrawFishTimerScale();
                ConfigFunctions.DrawFishTimerIntervals();
                ConfigFunctions.DrawFishTimerIntervalsRounding();
                ConfigFunctions.DrawHideFishPopupBox();
                ConfigFunctions.DrawCollectableHintPopupBox();
                ConfigFunctions.DrawDoubleHookHintPopupBox();
                ConfigFunctions.DrawOceanTypeHintPopupBox();
                SettingsSearch.EndGroup();
            }

            if (SettingsSearch.Group("Fish Stats [Testing]".Loc()))
            {
                ConfigFunctions.DrawEnableFishStats();
                ConfigFunctions.DrawEnableReportTime();
                ConfigFunctions.DrawEnableReportSize();
                ConfigFunctions.DrawEnableReportMulti();
                ConfigFunctions.DrawEnableGraphs();
                SettingsSearch.EndGroup();
            }

            if (SettingsSearch.Group("Gather Window".Loc()))
            {
                ConfigFunctions.DrawShowGatherWindowBox();
                ConfigFunctions.DrawGatherWindowAnchorBox();
                ConfigFunctions.DrawGatherWindowTimersBox();
                ConfigFunctions.DrawGatherWindowAlarmsBox();
                ConfigFunctions.DrawSortGatherWindowBox();
                ConfigFunctions.DrawGatherWindowShowOnlyAvailableBox();
                ConfigFunctions.DrawHideGatherWindowCompletedItemsBox();
                ConfigFunctions.DrawHideGatherWindowInDutyBox();
                ConfigFunctions.DrawGatherWindowHoldKey();
                ConfigFunctions.DrawGatherWindowLockBox();
                ConfigFunctions.DrawGatherWindowHotkeyInput();
                ConfigFunctions.DrawGatherWindowDeleteModifierInput();
                SettingsSearch.EndGroup();
            }

            if (SettingsSearch.Group("Spearfishing Helper".Loc()))
            {
                ConfigFunctions.DrawSpearfishHelperBox();
                ConfigFunctions.DrawSpearfishNamesBox();
                ConfigFunctions.DrawSpearfishSpeedBox();
                ConfigFunctions.DrawAvailableSpearfishBox();
                ConfigFunctions.DrawSpearfishIconsAsTextBox();
                ConfigFunctions.DrawSpearfishCenterLineBox();
                ConfigFunctions.DrawSpearfishFishNameFixed();
                ConfigFunctions.DrawSpearfishFishNamePercentage();
                SettingsSearch.EndGroup();
            }

            if (SettingsSearch.HeaderShown)
                ImGui.NewLine();
            SettingsSearch.EndSection();
        }
    }
}
