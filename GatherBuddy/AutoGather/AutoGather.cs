using ECommons.Automation.LegacyTaskManager;
using GatherBuddy.Plugin;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Ipc.Exceptions;
using ECommons.DalamudServices;
using ECommons.GameHelpers;
using GatherBuddy.AutoGather.Movement;
using GatherBuddy.CustomInfo;
using GatherBuddy.Enums;
using ObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using FFXIVClientStructs.FFXIV.Client.Game;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Game.Text;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Utility;
using ECommons;
using ECommons.ExcelServices;
using ECommons.LanguageHelpers;
using ECommons.Automation;
using ECommons.MathHelpers;
using GatherBuddy.Data;
using NodeType = GatherBuddy.Enums.NodeType;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.AutoGather.Helpers;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Classes;
using Lumina.Excel.Sheets;
using Fish = GatherBuddy.Classes.Fish;
using GatheringType = GatherBuddy.Enums.GatheringType;

namespace GatherBuddy.AutoGather
{
    public partial class AutoGather : IDisposable
    {
        public AutoGather(GatherBuddy plugin)
        {
            // Initialize the task manager
            TaskManager                  =  new();
            TaskManager.ShowDebug        =  false;
            _plugin                      =  plugin;
            _soundHelper                 =  new SoundHelper();
            _advancedUnstuck             =  new();
            _antiStuckManager            =  new(_advancedUnstuck);
            _activeItemList              =  new ActiveItemList(plugin.AutoGatherListsManager);
            ArtisanExporter              =  new Reflection.ArtisanExporter(plugin.AutoGatherListsManager);
            ResumeOffer                  =  new ReloadResumeOffer(this, Dalamud.PluginInterface.ConfigDirectory.FullName);
            LoadHandoffRecords();
            Svc.Chat.CheckMessageHandled += OnMessageHandled;
            Svc.Toasts.QuestToast        += OnQuestToastForFishing;
            Dalamud.ClientState.Logout   += OnLogout;
            Dalamud.ClientState.Login    += OnLogin;
            //Svc.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, "Gathering", OnGatheringFinalize);
            _plugin.FishRecorder.Parser.CaughtFish   += OnFishCaught;
            _plugin.FishRecorder.Parser.BeganFishing += OnBeganFishingForStation;
        }
        public Fish? LastCaughtFish { get; private set; }
        public Fish? PreviouslyCaughtFish { get; private set; }
        private void OnFishCaught(Fish arg1, ushort arg2, byte arg3, bool arg4, bool arg5)
        {
            PreviouslyCaughtFish = LastCaughtFish;
            LastCaughtFish       = arg1;
        }

        // Track the current gather target for robust node handling
        private GatherTarget? _currentGatherTarget;

        private void OnMessageHandled(XivChatType type, int timestamp, ref SeString sender, ref SeString message, ref bool isHandled)
        {
            try
            {
                if (type is (XivChatType)2243)
                {
                    var text = message.TextValue;
                    var known = TryGetFishLogMessageId(text, out var id);
                    if (known)
                        NoteFishWary(id, "聊天");

                    LureSuccess = GatherBuddy.GameData.Fishes.Values.FirstOrDefault(f => f.FishData?.Unknown_70_1 == text) != null;

                    if (LureSuccess)
                        return;

                    LureSuccess = known && id is 5565 or 5569;
                }
            }
            catch (Exception e)
            {
                GatherBuddy.Log.Error($"Failed to handle message: {e}");
            }
        }

        private readonly GatherBuddy     _plugin;
        private readonly SoundHelper     _soundHelper;

        /// <summary>
        /// 下一次 Enabled 被設成 false 時的「自己停下來」原因(英文原文,顯示時才 .Loc())。
        /// null = 那次是使用者主動關的(勾選框 / 採集視窗 / /gather auto / IPC),不通知。
        /// 這是白名單:只有 MarkSelfStop 會填。新增停止點忘了呼叫的預設結果是「不通知」。
        /// </summary>
        private string? _pendingStopReason;

        /// <summary>那次停止的 honk 是不是已經由 AbortAutoGather 播過了,用來避免響兩次。</summary>
        private bool _pendingStopSoundPlayed;
        private readonly AdvancedUnstuck  _advancedUnstuck;
        private readonly AntiStuckManager _antiStuckManager;
        private readonly ActiveItemList   _activeItemList;

        public Reflection.ArtisanExporter ArtisanExporter;
        internal ReloadResumeOffer        ResumeOffer { get; }
        public TaskManager                TaskManager { get; }

        private           bool             _enabled { get; set; } = false;

        public bool Waiting
        {
            get;
            private set
            {
                // 🔴 這裡刻意不寫 AutoRetainerApi.Suppressed(IPC 端點 AutoRetainer.SetSuppressed):那是無主布林、邊緣觸發,
                //    而 Enabled 的停用分支會執行「Waiting = false」⇒ Suppressed = true —— 使用者一關掉自動採集反而把 AutoRetainer 壓死;
                //    Artisan 與 ICE 也在寫同一個旗標,誰最後寫誰算數。
                // 正解是具名租約 AutoRetainerSuppression:由 DoAutoGather 每個 tick 依「Enabled && !Waiting」對齊,
                // 冪等、可計數、會逾時,停用(Enabled setter)與卸載(Dispose)都有明確的歸還點。
                field = value;
            }
        } = false;

        public unsafe bool Enabled
        {
            get => _enabled;
            set
            {
                // 先無條件取走「自己停下來」旗標(取走即消耗)。包含「已經是 false 又被設一次
                // false」這種沒有狀態邊緣的情況 —— 那次不該通知,但旗標也絕不能留到下一次。
                string? selfStopReason = _pendingStopReason;
                bool    soundPlayed    = _pendingStopSoundPlayed;
                _pendingStopReason      = null;
                _pendingStopSoundPlayed = false;

                if (_enabled == value)
                    return;

                if (!value)
                {
                    AutoStatus = "Idle...".Loc();
                    TaskManager.Abort();
                    YesAlready.Unlock();
                    TextAdvance.Unlock();
                    _diademQueuingInProgress = false;
                    // 具名壓制租約:停用就立刻還回去,不要讓 AutoRetainer 等到租約逾時(5 分鐘)才恢復。
                    AutoRetainerSuppression.ReleaseNow("自動採集已停用");
                    EndAutoHookFishing("自動採集已停用", false);
                    EndAutoGigSession("自動採集已停用", false);
                    // 借走 AutoHook 的啟用開關就要還(與啟用分支的 SuppressNow 成對)。
                    AutoHookSuppression.RestoreNow("自動採集已停用");
                    ResetTeleportBusyGate();

                    _activeItemList.Reset();
                    // 必須在 Waiting 歸零之前：讓位給 AutoRetainer 時在走的可能是 AR／Lifestream 的路，不能停。
                    StopOwnNavigation("停用自動採集時");
                    Waiting                    = false;
                    ActionSequence             = null;
                    CurrentCollectableRotation = null;

                    // 不是自己的路徑時只清本地狀態：留著舊目的地，下次啟用時 Navigate 會把別人的路徑當成自己的而不送。
                    CurrentDestination       = default;
                    CurrentRotation          = default;
                    _ownNavIssued            = false;
                    CurrentFarNodeLocation   = null;
                    _homeWorldWarning        = false;
                    FarNodesSeenSoFar.Clear();
                    VisitedNodes.Clear();
                    ResetFishStations();
                    FishingSpotData.Clear();
                    _autoHookFallbackFish.Clear();
                    ResetSkippedFishNotices();
                    ResetSpearfishing();
                }
                else
                {
                    WentHome = true; //Prevents going home right after enabling auto-gather
                    // 🔑 借:請 AutoHook 在自動採集期間別動,停用時歸還(見 AutoHookSuppression)。
                    AutoHookSuppression.SuppressNow(); //Make sure AutoHook doesn't interfere with us
                    // 具名壓制租約:請 AutoRetainer 在自動採集期間不要去跑僱員/換角色。
                    // 🔴 fail-safe:拿不到(沒安裝/舊版沒有這個端點)就照現況跑,絕不卡住這裡。
                    // 續租與「狀態被別的路徑改掉」的對齊由 DoAutoGather 每個 tick 的 Sync 負責。
                    AutoRetainerSuppression.Sync(true);
                }

                _enabled = value;
                _antiStuckManager.OnEnabledChanged(value);
                // 先拍快照再通知：訂閱端收到事件時多半會立刻回頭問 IsAutoGatherEnabled。
                GatherBuddyIpc.PublishStateSnapshot();
                PublishEnabledChanged(value);

                if (!value && selfStopReason != null)
                    NotifyStoppedItself(selfStopReason, soundPlayed);
            }
        }

        public bool GoHome()
        {
            StopNavigation();

            if (WentHome)
                return false;

            WentHome = true;

            var command = GatherBuddy.Config.AutoGatherConfig.LifestreamCommand;
            if (command.Contains("/li "))
                command = command.Replace("/li ", "");

            // 已經在家還叫 Lifestream 回家＝出門再傳回來。只有預設的 auto（或空白）才這樣判；指定了別的目的地就照指令走。
            if (Functions.AtHome() && (string.IsNullOrWhiteSpace(command) || command.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)))
            {
                GatherBuddy.Log.Information("[GoHome] 已在旅店房間或住宅內，不呼叫 Lifestream 回家");
                return false;
            }

            if (Dalamud.Conditions[ConditionFlag.BoundByDuty])
                return false;

            // 🔴 Lifestream.Enabled 是節流過的答案(最多 5 秒舊)。它剛好在那個窗裡被卸載的話,
            //    下面三個 IPC 呼叫會擲 IpcNotReadyError。安全值＝與「找不到 Lifestream」同一條路:
            //    GoHome 回 false,自動採集不回家、照常繼續。只攔 IpcNotReadyError,
            //    參數/型別寫錯擲的其他 IpcError 照樣往上冒。
            try
            {
                if (Lifestream.Enabled && !Lifestream.IsBusy())
                {
                    Lifestream.ExecuteCommand(command);
                    // 🔴 這個 lambda 是之後才在 TaskManager 裡跑的,不在上面那個 try 的保護範圍內,
                    //    所以換成自帶保護的 IsBusySafe():對端不在時回 false(＝沒在忙),
                    //    這個等待步驟直接視為完成,不會卡到 120 秒逾時。
                    TaskManager.EnqueueImmediate(() => !Lifestream.IsBusySafe(), 120000, "Wait until Lifestream is done");
                    return true;
                }
                else
                {
                    GatherBuddy.Log.Warning("Lifestream not found or not ready");
                    return false;
                }
            }
            catch (IpcNotReadyError)
            {
                IPCSubscriber.InvalidatePresence(Lifestream.InternalName);
                return false;
            }
        }

        private class NoGatherableItemsInNodeException : Exception
        { }

        private class NoCollectableActionsException : Exception
        { }

        private bool _diademQueuingInProgress = false;
        private bool _homeWorldWarning        = false;

        // 雲冠群島報名對話分好幾輪 DoAutoGather 按（Talk、SelectString、SelectYesno），中間佇列會空。
        // 這段期間 YesAlready／TextAdvance 的暫停要留著，否則對方同幀搶按＝AVE；上限防報名卡住時一直壓著別人。
        // 起算時間與 _diademQueuingInProgress 同時設，只在那個旗標為真時有意義。
        private long _diademDialogLockSince;
        private const long DiademDialogLockMaxMs = 60_000;

        private bool HoldingDiademDialogLocks()
            => _diademQueuingInProgress
             && Environment.TickCount64 - _diademDialogLockSince < DiademDialogLockMaxMs;

        public void DoAutoGather()
        {
            // 要在 Sync 之前：登出停用的這一幀，壓制租約就跟著還。
            HandlePendingLogout();

            // 具名壓制租約的續租/歸還。
            // 🔴 放在 !Enabled 的 early return **之前**:停用之後也要走到這裡才還得掉租約
            //    (Enabled 的 setter 已經先還過一次,這裡是「狀態被別的路徑改掉」時的補網)。
            // 📌 Waiting 代表 AutoGather 自己也沒事做(沒有可採的東西,或正在把場子讓給
            //    AutoRetainer 的 MultiMode),那時候擋著 AutoRetainer 沒有道理。
            AutoRetainerSuppression.Sync(Enabled && !Waiting);

            // AutoHook 的暫停租約續約/歸還(refcount 語意:拿到就開始壓制)。
            // 🔴 條件刻意只有 Enabled,沒有 !Waiting:等待期間仍然可能走到釣魚點,那正是要擋 AutoHook 搶竿的時候。
            // 📌 使用者手上的 AutoHook 若還沒有租約端點,Sync 走的是退回軌(舊的 SetPluginState
            //    對稱借還),那條路沒有續約這回事,只會週期性確認 AutoHook 還在不在。
            // 交棒給 AutoHook 期間不壓制它(先讓 TickAutoHookFishing 判斷要不要收尾)。
            TickAutoHookFishing();
            TickAutoGigStaleCleanup();
            AutoHookSuppression.Sync(Enabled && _autoHookFishing == null && _autoGigSession == null);

            // Always check these first
            if (!IsGathering)
                LuckUsed = false; //Reset the flag even if auto-gather was disabled mid-gathering

            if (!Enabled)
            {
                return;
            }

            // 放在所有提早 return 之前：被 CanAct 擋住的那幾幀也要記到「最後一次忙」，安靜期才從忙完那一刻起算。
            ObserveTeleportBusy();

            // 刺魚交給 AutoHook 期間只做交棒的判斷：刺魚視窗開著時 CanAct／IsGathering 的值不明，放在它們之前。
            if (TickAutoGig())
                return;

            // If we are not gathering and _currentGatherTarget is set, we just finished gathering or left the node
            if (!IsGathering && _currentGatherTarget != null)
            {
                var gatherTarget = _currentGatherTarget!;
                // Mark the node as visited if possible
                var targetNode = Svc.Targets.Target ?? Svc.Targets.PreviousTarget;
                if (targetNode != null && targetNode.ObjectKind is ObjectKind.GatheringPoint)
                {
                    _activeItemList.MarkVisited(targetNode);
                    var gatherable = gatherTarget.Value.Gatherable;
                    var node = gatherTarget.Value.Node;
                    if (gatherable != null && (gatherable.NodeType == NodeType.Regular || gatherable.NodeType == NodeType.Ephemeral)
                        && (VisitedNodes.Last?.Value != targetNode.BaseId)
                        && node != null && node.WorldPositions.ContainsKey(targetNode.BaseId))
                    {
                        FarNodesSeenSoFar.Clear();
                        VisitedNodes.AddLast(targetNode.BaseId);
                        while (VisitedNodes.Count > (node.WorldPositions.Count <= 4 ? 2 : 4))
                            VisitedNodes.RemoveFirst();
                    }
                }
                // Unset the current gather target when leaving the node
                _currentGatherTarget = null;
            }


            // 🔴 NavReady 是安全版,沒裝 vnavmesh 時回 false 而不是擲例外 ⇒ 先問在不在,
            //    否則使用者看到的會是「等待 Navmesh…」而不是「你有安裝它嗎」這則正確的診斷。
            if (!VNavmesh.Enabled)
            {
                AutoStatus = "vnavmesh communication failed. Do you have it installed??".Loc();
                return;
            }

            // ⚠️ 下面這個 catch 刻意留著:安全版只攔 IpcNotReadyError,
            //    vnavmesh 在場但用別的方式壞掉時仍然要收斂到同一則訊息(既有行為不動)。
            try
            {
                if (!NavReady)
                {
                    AutoStatus = "Waiting for Navmesh...".Loc();
                    return;
                }
            }
            catch (Exception)
            {
                //GatherBuddy.Log.Error(e.Message);
                AutoStatus = "vnavmesh communication failed. Do you have it installed??".Loc();
                return;
            }

            if (TaskManager.IsBusy)
            {
                //GatherBuddy.Log.Verbose("TaskManager has tasks, skipping DoAutoGather");
                return;
            }

            // Clean up lock that may have been left behind by cancelled or timed-out tasks.
            // Every Lock()/Unlock() pair lives inside a single task batch, so an idle task manager
            // means nothing can still be relying on the lock. This MUST stay above the CanAct gate
            // below: a task chain that timed out while the player is Occupied would otherwise never
            // reach it, and the lock is a cross-plugin flag that keeps YesAlready globally disabled.
            // Exception: the Diadem queue dialogue spans several idle passes, so it keeps both locks (bounded).
            if (!HoldingDiademDialogLocks())
            {
                YesAlready.Unlock();
                TextAdvance.Unlock();
            }

            if (!_homeWorldWarning && !Functions.OnHomeWorld())
            {
                _homeWorldWarning = true;
                Communicator.PrintError("You are not on your home world, some items will not be gatherable.".Loc());
            }

            if (DiscipleOfLand.NextTreasureMapAllowance == DateTime.MinValue)
            {
                //Wait for timer refresh
                AutoStatus = "Refreshing timers...".Loc();
                DiscipleOfLand.RefreshNextTreasureMapAllowance();
                return;
            }

            if (!CanAct && !_diademQueuingInProgress)
            {
                AutoStatus = Dalamud.Conditions[ConditionFlag.Gathering] ? "Gathering...".Loc() : "Player is busy...";
                return;
            }

            if (FreeInventorySlots == 0)
            {
                EndAutoHookFishing("背包滿了", true);
                // 釣魚沒有採集視窗，CloseGatheringAddons 收不了竿：先收竿，收完下一輪再精選或中止。
                if (Player.Job == Job.FSH && (IsGathering || IsFishing))
                {
                    QueueQuitFishingTasks();
                    return;
                }

                if (HasReducibleItems())
                {
                    if (IsGathering)
                        CloseGatheringAddons();
                    else
                        ReduceItems(false);
                }
                else
                {
                    AbortAutoGather("Inventory is full");
                }

                return;
            }

            if (IsGathering)
            {

                // Set the current gather target when entering a node
                if (_currentGatherTarget == null)
                {
                    if (!_activeItemList.IsInitialized)
                        _currentGatherTarget = _activeItemList.GetNextOrDefault(Svc.Targets.Target is { } t ? [t.BaseId] : Array.Empty<uint>()).FirstOrDefault();
                    else
                        _currentGatherTarget = _activeItemList.CurrentOrDefault;
                }

                IReadOnlyList<GatherTarget> gatherTarget = _currentGatherTarget is { } current ? SingleTargetArray(current) : Array.Empty<GatherTarget>();

                if (!GatherBuddy.Config.AutoGatherConfig.DoGathering)
                    return;

                AutoStatus = "Gathering...".Loc();
                StopNavigation();

                // 使用者自己在刺魚：竿釣的收竿、換站位與採集視窗的動作都不適用，等他刺完。
                if (Player.Job == Job.FSH && SpearfishingWindowOpen)
                    return;

                // 停用（清空清單）只經 TaskManager 排隊，這一幀內不會發生 ⇒ 算一次就等於原本惰性序列的每次列舉。
                _activeItemList.CopyNextFish(Array.Empty<uint>(), _fishTargets);
                var fish = _fishTargets;
                // 刺魚目標不走竿釣（站位、拋竿、提鉤都不適用）：正在竿釣就收竿，其餘等採集狀態退掉再分派。
                if (Player.Job == Job.FSH && fish.Count > 0 && fish[0].FishingSpot is { Spearfishing: true })
                {
                    if (IsFishing)
                    {
                        EndAutoHookFishing("下一個目標是刺魚", true);
                        QueueQuitFishingTasks();
                    }

                    return;
                }

                if (fish.Count > 0 && Player.Job == Job.FSH)
                {
                    // 魚警戒剛換了站位就不要在原地再拋一竿。
                    if (GatherBuddy.Config.AutoGatherConfig.UseNavigation && DoFishMovement(fish))
                        return;
                    DoFishingTasks(fish);
                    return;
                }

                if (fish.Count == 0 && Player.Job == Job.FSH)
                {
                    EndAutoHookFishing("沒有要釣的魚了", true);
                    QueueQuitFishingTasks();
                }

                try
                {
                    DoActionTasks(gatherTarget);
                }
                catch (NoGatherableItemsInNodeException)
                {
                    CloseGatheringAddons();
                }
                catch (NoCollectableActionsException)
                {
                    Communicator.PrintError(
                        "Unable to pick a collectability increasing action to use. Make sure that at least one of the collectable actions is enabled.".Loc());
                    AbortAutoGather(reason: "No collectability action is enabled.");
                }


                return;
            }

            // 🔴 運算元順序刻意是「先看設定,再問 AutoRetainer 在不在」:AutoRetainer.IsEnabled 走 IsReadyThrottled,
            //    節流到期的那一次要把 Dalamud 的 InstalledPlugins 整表走訪一遍,而 AutoRetainerMultiMode 只是讀一個設定欄位
            //    (預設關)⇒ 沒開多重模式的人完全不會走到那個查詢。
            //    ⚠️ IsEnabled 仍排在 AreAnyRetainers... 之前:AutoRetainer 不在時在它那裡短路,不會去打不存在的端點。
            if (GatherBuddy.Config.AutoGatherConfig.AutoRetainerMultiMode && AutoRetainer.IsEnabled && AutoRetainer.AreAnyRetainersAvailableForCurrentChara())
            {
                EndAutoHookFishing("讓位給 AutoRetainer", true);
                // 只在進入讓位那一刻停自己的路：之後在走的是 AutoRetainer／Lifestream 的路，每幀停＝停掉別人的。
                if (!Waiting)
                {
                    StopOwnNavigation("讓位給 AutoRetainer 時");
                    Waiting = true;
                    PublishWaiting();
                }
                return;
            }

            ActionSequence             = null;
            CurrentCollectableRotation = null;

            //Cache IPC call results
            var isPathGenerating = IsPathGenerating;
            var isPathing        = IsPathing;

            if (YieldToManualMovement(isPathGenerating, isPathing))
            {
                AutoStatus = "Yielding to manual movement...".Loc();
                return;
            }

            switch (CheckAntiStuck(isPathGenerating, isPathing))
            {
                case AdvancedUnstuckCheckResult.Pass: break;
                case AdvancedUnstuckCheckResult.Wait: return;
                case AdvancedUnstuckCheckResult.Fail:
                    StopNavigation();
                    AutoStatus = $"Advanced unstuck in progress!";
                    return;
            }

            if (isPathGenerating)
            {
                AutoStatus = "Generating path...".Loc();
                return;
            }

            if (Player.Job is Job.BTN or Job.MIN or Job.FSH
             && !isPathing
             && !Svc.Condition[ConditionFlag.Mounted])
            {
                if (SpiritbondMax > 0)
                {
                    EndAutoHookFishing("精製魔晶石", true);
                    if (IsGathering)
                    {
                        QueueQuitFishingTasks();
                    }

                    DoMateriaExtraction();
                    return;
                }

                if (FreeInventorySlots < 20 && HasReducibleItems())
                {
                    EndAutoHookFishing("精選", true);
                    ReduceItems(false);
                    return;
                }
            }

            // 這一幀內 next 會被讀十幾次：排好一次放進重用的清單，之後的判斷都讀同一份。
            CollectNearbyNodeIds(_nearbyNodeIds);
            _activeItemList.CopyNextOrDefault(_nearbyNodeIds, _next);
            SortByItemIdDescending(_next);
            var next = _next;
            if (!next.Any())
            {
                EndAutoHookFishing("沒有可採集的目標", true);
                if (!_activeItemList.HasItemsToGather)
                {
                    // 還有被目標過濾擋掉的採集品（等級不夠等）時不能說「只剩略過的魚」。
                    AbortAutoGather(reason: (_activeItemList.HasPendingGatherables ? null : NoticeOnlySkippedFishLeft()) ?? "Nothing left to gather.");
                    return;
                }

                NoticeSkippedFish();

                if (GatherBuddy.Config.AutoGatherConfig.GoHomeWhenIdle)
                {
                    // 只在 GoHome 真的會送的時候等（WentHome 時它直接回 false）。
                    if (!WentHome && HoldTeleportForBusyPlayer("回家", null))
                        return;
                    if (GoHome())
                        return;
                }

                if (HasReducibleItems())
                {
                    ReduceItems(true);
                    return;
                }

                if (!Waiting)
                {
                    StopOwnNavigation("沒有可採目標時");
                    Waiting = true;
                    PublishWaiting();
                }

                AutoStatus = "No available items to gather".Loc();
                return;
            }

            Waiting = false;
            NoticeSkippedFish();

            if (HasLockedCollectable(next))
            {
                AbortAutoGather(reason: "Collectables are not unlocked for this job.");
                return;
            }

            if (RepairIfNeeded())
            {
                EndAutoHookFishing("修理裝備", true);
                return;
            }

            if (!GatherBuddy.Config.AutoGatherConfig.UseNavigation)
            {
                AutoStatus = "Waiting for Gathering Point... (No Nav Mode)".Loc();
                return;
            }

            var territoryId = Svc.ClientState.TerritoryType;
            //Idyllshire to The Dravanian Hinterlands
            // 🔴 外層括號不可省:C# 的 && 綁得比 || 緊,少了它 Lifestream.Enabled 只會套到 418 那一支,
            //    田園郡(478)那一支就不檢查 Lifestream 在不在。沒裝 Lifestream 的人要落到下面 forcedAetheryte 分支的
            //    「Install Lifestream or teleport to … manually」(399 在 ForcedAetherytes.ZonesWithoutAetherytes 裡),
            //    而不是走到乙太網傳送點前面卡住。
            if (((territoryId == 478 && next.First().Location.Territory.Id == 399)
              || (territoryId == 418 && next.First().Location.Territory.Id is 901 or 929 or 939)) && Lifestream.Enabled)
            {
                var aetheryte = Svc.Objects.Where(x => x.ObjectKind == ObjectKind.Aetheryte && x.IsTargetable)
                    .OrderBy(x => x.Position.DistanceToPlayer()).FirstOrDefault();
                if (aetheryte != null)
                {
                    if (aetheryte.Position.DistanceToPlayer() > 10)
                    {
                        AutoStatus = "Moving to aetheryte...".Loc();
                        if (!isPathing && !isPathGenerating)
                            Navigate(aetheryte.Position, false);
                    }
                    // 🔴 Lifestream 可能在存在性快取的 5 秒窗內被卸載。TryIsBusy 回 false 代表
                    //    「問不到」(對端已經不在),它自己會作廢快取;那一幀就明講需要手動傳送,
                    //    不要掉進下面那個會呼叫 AethernetTeleport 的分支。
                    else if (!Lifestream.TryIsBusy(out var lifestreamBusy))
                        AutoStatus = "Manual teleporting required".Loc();
                    else if (!lifestreamBusy)
                    {
                        if (HoldTeleportForBusyPlayer("用乙太網傳送到", next.First().Location.Territory.Name))
                            return;

                        AutoStatus = "Teleporting...".Loc();
                        StopNavigation();
                        string name = string.Empty;
                        switch (territoryId)
                        {
                            case 478:
                                var exit = next.First().Location.DefaultXCoord < 2000 ? 91u : 92u;
                                name = Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>().GetRow(exit).AethernetName.Value.Name
                                    .ToString();
                                break;
                            case 418:
                                // Lifestream 在以太之光旁收到英文 "Firmament" 就走蒼天街;台服地名沒有空白、不能照國際服切字。
                                name = "Firmament";
                                break;
                        }

                        // 🔴 這個 lambda 之後才在 TaskManager 裡跑,不受任何 try 保護 ⇒ 用自帶保護的版本。
                        TaskManager.Enqueue(() => Lifestream.AethernetTeleportSafe(name));
                        TaskManager.DelayNext(1000);
                        TaskManager.Enqueue(() => GenericHelpers.IsScreenReady());
                    }

                    return;
                }
            }

            if (territoryId == 886 && next.First().Location.Territory.Id is 901 or 929 or 939)
            {
                var dutyNpc                    = Svc.Objects.FirstOrDefault(o => o.BaseId == 1031694);
                var selectStringAddon          = Dalamud.GameGui.GetAddonByName("SelectString");
                var talkAddon                  = Dalamud.GameGui.GetAddonByName("Talk");
                var selectYesNoAddon           = Dalamud.GameGui.GetAddonByName("SelectYesno");
                var contentsFinderConfirmAddon = Dalamud.GameGui.GetAddonByName("ContentsFinderConfirm");
                if (LogGate.VerboseEnabled)
                    Svc.Log.Verbose($"Addons: {selectStringAddon}, {talkAddon}, {selectYesNoAddon}, {contentsFinderConfirmAddon}");
                if (dutyNpc != null && dutyNpc.Position.DistanceToPlayer() > 3)
                {
                    // 🔴 提供端回的是 Vector3?:網格沒載入或該點不在網格上時回 null。
                    //    這條路徑外面**沒有** try/catch;取不到就這一輪不動,下一個 tick 再試。
                    var point = VNavmesh.Query.Mesh.NearestPointSafe(dutyNpc.Position, 10, 10000);
                    if (!point.HasValue)
                    {
                        GatherBuddy.Log.Debug("Query.Mesh.NearestPoint() returned null for the duty NPC position; retrying next tick.");
                        return;
                    }

                    VNavmesh.SimpleMove.PathfindAndMoveToSafe(point.Value, false);
                    _ownNavIssued = true;
                    return;
                }
                else
                    switch (Dalamud.Conditions[ConditionFlag.OccupiedInQuestEvent])
                    {
                        case false when contentsFinderConfirmAddon > 0:
                        {
                            // 🔴 不在 enqueue 那一幀捕獲原生指標:任務跑到的時候才重查位址、過守衛、再按(見 PressAddonOnce)。
                            // 🔴 Func<bool?> 多載(區塊 lambda 有回傳值):被守衛擋下回 false＝下一個 tick 再試,
                            // 不是 Enqueue(Action, …) 那種把 false 吞掉、這一輪整個跳過。
                            TaskManager.Enqueue(() =>
                            {
                                return PressAddonOnce("ContentsFinderConfirm", "Commence", AddonPressGuard.DefaultEscapeFrames,
                                    addon => new AddonMaster.ContentsFinderConfirm(addon).Commence());
                            }, "雲冠群島排隊:按下 ContentsFinderConfirm 的參加鈕");
                            // 🔴 區塊 lambda 明確 return true:寫成運算式 lambda 的話,賦值運算式**有值**(被指派的 false),
                            // lambda 會綁到 Enqueue(Func<bool?>) 而不是 Enqueue(Action);TaskManager 把 false 讀成「這一步還沒完成」,
                            // 每個 framework tick 重跑一次,直到 LegacyTaskManager 預設的 TimeLimitMS(10 秒)到期才丟掉這顆任務 ——
                            // TaskManager.IsBusy 會把整個 DoAutoGather 卡住十秒,後面的「等 BoundByDuty」與「解開 YesAlready」也一起被往後推。
                            TaskManager.Enqueue(() =>
                            {
                                _diademQueuingInProgress = false;
                                return true;
                            }, "雲冠群島排隊:清除排隊中旗標");
                            TaskManager.Enqueue(() => Dalamud.Conditions[ConditionFlag.BoundByDuty]);
                            TaskManager.Enqueue(YesAlready.Unlock);
                            TaskManager.Enqueue(TextAdvance.Unlock);
                            return;
                        }
                        case false when contentsFinderConfirmAddon == nint.Zero
                         && selectStringAddon == nint.Zero
                         && selectYesNoAddon == nint.Zero:
                            unsafe
                            {
                                var targetSystem = TargetSystem.Instance();
                                if (targetSystem == null)
                                    return;

                                // 互動在幾個 tick 後才跑:只抄 id,執行時重查(ObjectTable 包裝每格共用、就地改寫 Address)。
                                // 查不到就放棄這一步,和 EnqueueNodeInteraction 同一條失敗路徑。
                                var dutyNpcId = dutyNpc?.GameObjectId ?? 0;
                                TaskManager.Enqueue(YesAlready.Lock);
                                // 接下來要按 Talk：TextAdvance 在 OccupiedInQuestEvent 下也會按，不暫停它就是同幀搶按。
                                TaskManager.Enqueue(TextAdvance.Lock);
                                TaskManager.Enqueue(StopNavigation);
                                TaskManager.Enqueue(() =>
                                {
                                    var npc = Svc.Objects.SearchById(dutyNpcId);
                                    if (npc == null || npc.BaseId != 1031694)
                                    {
                                        GatherBuddy.Log.Warning("Diadem duty NPC is no longer in the object table; skipping the interaction.");
                                        return;
                                    }

                                    targetSystem->OpenObjectInteraction((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)npc.Address);
                                });
                                TaskManager.Enqueue(() => Dalamud.Conditions[ConditionFlag.OccupiedInQuestEvent]);
                                // 📌 這一顆的賦值值剛好是 true,所以同樣綁到 Func<bool?> 卻能立刻完成 —— 那是巧合不是設計。
                                // 一併寫成明確 return true,免得日後有人把常數翻成 false 就變成上面那種十秒空轉。
                                TaskManager.Enqueue(() =>
                                {
                                    _diademQueuingInProgress = true;
                                    _diademDialogLockSince   = Environment.TickCount64;
                                    return true;
                                }, "雲冠群島排隊:標記排隊中旗標");
                                return;
                            }
                        case true when selectStringAddon > 0:
                        {
                            TaskManager.Enqueue(() =>
                            {
                                return PressAddonOnce("SelectString", "Select|0", AddonPressGuard.DefaultEscapeFrames,
                                    addon => new AddonMaster.SelectString(addon).Entries[0].Select());
                            }, "雲冠群島排隊:選 SelectString 的第一項");
                            return;
                        }
                        case true when selectYesNoAddon > 0:
                        {
                            // 🔴 這一顆非改 Func<bool?> 不可:後面緊接著 DelayNext(5000),用 Action 多載的話
                            // 「被守衛擋下」會被吞成成功,那五秒就是對著根本沒按下去的確認框白等。
                            TaskManager.Enqueue(() =>
                            {
                                return PressAddonOnce("SelectYesno", "Yes", AddonPressGuard.DefaultEscapeFrames,
                                    addon => new AddonMaster.SelectYesno(addon).Yes());
                            }, "雲冠群島排隊:對 SelectYesno 按是");
                            TaskManager.DelayNext(5000);
                            return;
                        }
                        case true when talkAddon > 0:
                        {
                            // Talk 按一次翻一頁、窗不消失:逃生口 15 幀,走逃生口是常態寫 Debug。
                            TaskManager.Enqueue(() =>
                            {
                                // TextAdvance 的暫停剛補回的那一幀不按：它同一幀稍早可能已經按過。
                                if (!TextAdvance.MayClickTalk)
                                    return false;

                                return PressAddonOnce("Talk", "Click", AddonPressGuard.RoutineRePressEscapeFrames,
                                    addon => new AddonMaster.Talk(addon).Click());
                            }, "雲冠群島排隊:點 Talk 翻頁");
                            return;
                        }
                    }
            }

            var forcedAetheryte = FindForcedAetheryte(next);
            if (forcedAetheryte.ZoneId != 0
             && GatherBuddy.GameData.Aetherytes[forcedAetheryte.AetheryteId].Territory.Id == territoryId)
            {
                // 478 -> 399 沒裝 Lifestream 時給使用者看的訊息;ECommons 的 Loc(params) 會依序把 ?? 換成傳入的值。
                if (territoryId == 478 && !Lifestream.Enabled)
                    AutoStatus = "Install Lifestream or teleport to ?? manually".Loc(next.First().Location.Territory.Name);
                else
                    AutoStatus = "Manual teleporting required".Loc();
                return;
            }

            //At this point, we are definitely going to gather something, so we may go home after that.
            // 🔴 Enabled 是節流過的答案;Lifestream 剛被卸載時 Abort() 會擲 IpcNotReadyError,
            //    而對端不在＝本來就沒有東西要中止。AbortSafe 會吞掉那一種、作廢快取,其餘照樣往上冒。
            if (Lifestream.Enabled)
                Lifestream.AbortSafe();
            WentHome = false;

            if (next.First().Location.Territory.Id != territoryId)
            {
                if (Dalamud.Conditions[ConditionFlag.BoundByDuty] && !Functions.InTheDiadem())
                {
                    AutoStatus = "Can not teleport when bound by duty".Loc();
                    return;
                }
                else if (Functions.InTheDiadem())
                {
                    LeaveTheDiadem();
                    return;
                }

                if (HoldTeleportForBusyPlayer("傳送到", next.First().Location.Territory.Name))
                    return;

                AutoStatus = "Teleporting...".Loc();
                StopNavigation();

                if (!MoveToTerritory(next.First().Location))
                    AbortAutoGather(reason: "Could not travel to the next gathering location.");

                // Reset target to pick up closest item after teleport
                next = default;

                return;
            }

            var config = MatchConfigPreset(next.First().Gatherable);

            if (DoUseConsumablesWithoutCastTime(config))
                return;

            if (!LocationMatchesJob(next.First().Location))
            {
                if (!ChangeGearSet(next.First().Location.GatheringType.ToGroup(), 2400))
                    AbortAutoGather(reason: "Could not change to the required gear set.");
            }

            if (next.First().FishingSpot is { Spearfishing: true })
            {
                EndAutoHookFishing("下一個目標是刺魚", true);
                DoSpearfishMovement(next);
                return;
            }

            if (next.First().Fish != null)
            {
                DoFishMovement(next);
                return;
            }

            if (next.First().Gatherable != null)
            {
                DoNodeMovement(next, config);
                return;
            }

            AutoStatus = "Fell out of control loop unexpectedly. Please report this error.".Loc();
            return;
        }

        // 捕捉 next 的 lambda 不可寫在 DoAutoGather 裡：next 宣告在方法最外層，閉包會在每幀進入方法時就配置（自動採集關著也一樣）。
        private static (uint ZoneId, uint AetheryteId) FindForcedAetheryte(List<GatherTarget> next)
        {
            var territoryId = next.First().Location.Territory.Id;
            foreach (var zone in ForcedAetherytes.ZonesWithoutAetherytes)
            {
                if (zone.ZoneId == territoryId)
                    return zone;
            }

            return default;
        }

        private readonly List<uint>         _nearbyNodeIds = [];
        private readonly List<GatherTarget> _next          = [];
        private readonly List<GatherTarget> _fishTargets   = [];
        private          GatherTarget[]     _singleTarget  = [];

        // 同一個目標沿用同一個陣列；換目標就換新陣列、不改舊的（排進佇列的工作可能還拿著舊的）。
        private GatherTarget[] SingleTargetArray(GatherTarget target)
        {
            if (_singleTarget.Length == 0 || !_singleTarget[0].Equals(target))
                _singleTarget = [target];
            return _singleTarget;
        }

        private static void CollectNearbyNodeIds(List<uint> nodeIds)
        {
            nodeIds.Clear();
            foreach (var o in Svc.Objects)
            {
                if (o.ObjectKind == ObjectKind.GatheringPoint && o.IsTargetable)
                    nodeIds.Add(o.BaseId);
            }
        }

        // 等同 OrderByDescending(n => n.Item.ItemId)：同 ItemId 保持原本先後（穩定排序），所以不用 List.Sort。
        private static void SortByItemIdDescending(List<GatherTarget> targets)
        {
            for (var i = 1; i < targets.Count; i++)
            {
                var current = targets[i];
                var key     = current.Item.ItemId;
                var j       = i - 1;
                while (j >= 0 && targets[j].Item.ItemId < key)
                {
                    targets[j + 1] = targets[j];
                    j--;
                }

                targets[j + 1] = current;
            }
        }

        private bool HasLockedCollectable(List<GatherTarget> next)
        {
            foreach (var n in next)
            {
                if (n.Item.ItemData.IsCollectable
                 && !CheckCollectablesUnlocked(n.Fish != null ? GatheringType.Fisher : n.Gatherable!.GatheringType.ToGroup()))
                    return true;
            }

            return false;
        }

        public readonly Dictionary<GatherTarget, (Vector3 Position, Angle Rotation, DateTime Expiration)> FishingSpotData = new();

        /// <summary>回 true＝這一輪因魚警戒改派了站位，呼叫端不要再拋竿。</summary>
        private bool DoFishMovement(IEnumerable<GatherTarget> next)
        {
            var fish = next.First(ne => ne.Fish != null);

            if (!FishingSpotData.TryGetValue(fish, out var fishingSpotData))
            {
                EndAutoHookFishing("換了釣場", true);
                var positionData = _plugin.FishRecorder.GetPositionForFishingSpot(fish!.FishingSpot);
                if (!positionData.HasValue)
                {
                    Communicator.PrintError(
                        "No position data for fishing spot ??. Auto-Fishing cannot continue. Please, manually fish at least once at ?? so GBR can know its location."
                           .Loc(fish.FishingSpot.Name, fish.FishingSpot.Name));
                    AbortAutoGather(reason: "No recorded position for that fishing spot.");
                    return false;
                }

                DateTime spotExpiration =
                    DateTime.Now.AddMinutes(GatherBuddy.Config.AutoGatherConfig.MaxFishingSpotMinutes); //TODO: Make this configurable
                RememberFishStation(positionData.Value);
                FishingSpotData.Add(fish, (positionData.Value.Position, positionData.Value.Rotation, spotExpiration));
                return false;
            }

            if (fishingSpotData.Expiration < DateTime.Now)
            {
                Svc.Log.Debug("Time for a new fishing spot!");
                FishingSpotData.Remove(fish);
                EndAutoHookFishing("釣場停留時間到了", true);
                if (IsGathering || IsFishing)
                {
                    QueueQuitFishingTasks();
                }

                return false;
            }

            if (TryRelocateForWaryFish(fish, fishingSpotData))
            {
                EndAutoHookFishing("魚警戒換站位", true);
                return true;
            }

            if (AtFishStation(fishingSpotData.Position))
            {
                if (Dalamud.Conditions[ConditionFlag.Mounted])
                {
                    EnqueueDismount();
                    // Sneak cannot be cast mounted; wait one round for the dismount instead of fishing right away.
                    if (GatherBuddy.Config.AutoGatherConfig.UseSneakBeforeFishing)
                        return false;
                }

                if (ActivateFishingSneak())
                    return false;

                var playerAngle = new Angle(Player.Rotation);
                if (playerAngle != fishingSpotData.Rotation)
                    TaskManager.Enqueue(() => SetRotation(fishingSpotData.Rotation));
                if (LogGate.DebugEnabled)
                    Svc.Log.Debug($"Fishing Spot is valid for {(fishingSpotData.Expiration - DateTime.Now).TotalSeconds} seconds");

                if (!FishStationReady(fish, fishingSpotData))
                {
                    EndAutoHookFishing("站位要重新確認", true);
                    return false;
                }

                AutoStatus = "Fishing...".Loc();
                DoFishingTasks(next, _fishStation is { Verified: true } ? fishingSpotData.Position : null);
                return false;
            }

            EndAutoHookFishing("離開了站位", true);

            if (CurrentDestination != fishingSpotData.Position)
            {
                StopNavigation();
                AutoStatus = "Moving to fishing spot...".Loc();
                if (IsGathering || IsFishing)
                {
                    QueueQuitFishingTasks();
                }

                MoveToFishingSpot(fishingSpotData.Position, fishingSpotData.Rotation);
            }

            return false;
        }

        // Environment.TickCount64 before which Sneak is not retried, so a cast the game keeps refusing never stalls fishing.
        private long _fishingSneakRetryAtMs;

        private unsafe bool ActivateFishingSneak()
        {
            if (!GatherBuddy.Config.AutoGatherConfig.UseSneakBeforeFishing)
                return false;
            if (Player.Job != Job.FSH || Player.Level < Actions.FisherSneak.MinLevel)
                return false;
            if (IsGathering || IsFishing || Dalamud.Conditions[ConditionFlag.InCombat] || Dalamud.Conditions[ConditionFlag.Mounted])
                return false;
            if (Environment.TickCount64 < _fishingSneakRetryAtMs)
                return false;
            if (Player.Status.Any(s => s.StatusId == Actions.FisherSneak.StatusProvide![0]))
                return false;
            // Non-zero covers recast, being unable to act, and the action not being learned.
            if (ActionManager.Instance()->GetActionStatus(ActionType.Action, Actions.FisherSneak.ActionId) != 0)
                return false;

            _fishingSneakRetryAtMs = Environment.TickCount64 + 10_000;
            GatherBuddy.Log.Information("[自動採集] 釣魚前施放潛行。");
            EnqueueActionWithDelay(() => UseAction(Actions.FisherSneak));
            return true;
        }

        // 每幀重用的集合；物件包裝只在這一幀內讀，DoNodeMovement 結束一律清掉，不留到下一幀。
        private readonly HashSet<Vector3>   _allPositions = [];
        private readonly List<IGameObject> _visibleNodes = [];

        // 標記落點的替代點：只在地面算；飛行中同一個 meshNode（＝同一個標記）沿用，起飛那一刻不換目的地。
        // 沒換點（走得到、不知道、舊版 vnavmesh）不記，飛行中照舊用 meshNode。
        private Vector3 _flagAltFor = new(float.NaN), _flagAlt;

        private void DoNodeMovement(List<GatherTarget> next, ConfigPreset config)
        {
            try
            {
                DoNodeMovementCore(next, config);
            }
            finally
            {
                _visibleNodes.Clear();
            }
        }

        private void DoNodeMovementCore(List<GatherTarget> next, ConfigPreset config)
        {
            // 採集技能的 ID 依職業決定，園藝師／採掘師以外取不到（GetJobValue 會擲）。
            // 套裝剛切換、職業還沒換過來時這一輪整個略過：不移動、不排技能，套裝切換的等待結束後下一輪再判。
            var job = Player.Job;
            if (job is not (Job.BTN or Job.MIN))
            {
                GatherBuddy.Log.Debug($"[自動採集] 目前職業是 {job}，不是園藝師／採掘師（多半是套裝剛切換還沒生效），這一輪略過採集點處理。");
                return;
            }

            var allPositions = CollectAllPositions(next);
            var visibleNodes = CollectVisibleNodes();
            var closestTargetableNode = FindClosestTargetable();

            if (ActivateGatheringBuffs(next.First().Gatherable.NodeType is NodeType.Unspoiled or NodeType.Legendary))
                return;

            if (closestTargetableNode != null)
            {
                AutoStatus = "Moving to node...".Loc();
                var targetItem = FindTargetForNode(next, closestTargetableNode.BaseId).Gatherable;
                MoveToCloseNode(closestTargetableNode, targetItem, config);
                return;
            }

            AutoStatus = "Moving to far node...".Loc();

            if (CurrentDestination != default)
            {
                IGameObject? currentNode = null;
                foreach (var o in visibleNodes)
                {
                    if (o.Position == CurrentDestination)
                    {
                        currentNode = o;
                        break;
                    }
                }

                if (currentNode != null && !currentNode.IsTargetable)
                    GatherBuddy.Log.Verbose($"Far node is not targetable, distance {currentNode.Position.DistanceToPlayer()}.");

                //It takes some time (roundtrip to the server) before a node becomes targetable after it becomes visible,
                //so we need to delay excluding it. But instead of measuring time, we use distance, since character is traveling at a constant speed.
                //Value 50 was determined empirically.
                foreach (var node in allPositions)
                {
                    if (node.DistanceToPlayer() < 50)
                        FarNodesSeenSoFar.Add(node);
                }

                if (CurrentDestination.DistanceToPlayer() < 50)
                {
                    GatherBuddy.Log.Verbose("Far node is not targetable, choosing another");
                }
                else
                {
                    return;
                }
            }

            Vector3 selectedFarNode;

            // only Legendary and Unspoiled show marker
            var timedNode = next.FirstOrDefault(n => n.Time.Start > GatherBuddy.Time.ServerTime.AddSeconds(-8));
            if (ShouldUseFlag && timedNode != default)
            {
                var pos = TimedNodePosition;
                // marker not yet loaded on game
                if (pos == null || timedNode.Time.Start > GatherBuddy.Time.ServerTime.AddSeconds(-8))
                {
                    AutoStatus = "Waiting on flag show up".Loc();
                    return;
                }

                selectedFarNode = allPositions
                    .Where(o => Vector2.Distance(pos.Value, new Vector2(o.X, o.Z)) < 10)
                    .OrderBy(o => Vector2.Distance(pos.Value, new Vector2(o.X, o.Z)))
                    .FirstOrDefault();
                if (selectedFarNode == default)
                {
                    // 🔴 提供端回 Vector3?。取不到就這一輪不動 —— 這裡**絕不能**寫 ?? default,
                    //    那會讓 MoveToFarNode 拿到 Vector3.Zero 然後真的往地圖原點跑。
                    var meshNode = VNavmesh.Query.Mesh.NearestPointSafe(new Vector3(pos.Value.X, 0, pos.Value.Y), 10, 10000);
                    if (!meshNode.HasValue)
                    {
                        GatherBuddy.Log.Debug("Query.Mesh.NearestPoint() returned null for the flag position; retrying next tick.");
                        return;
                    }

                    selectedFarNode = meshNode.Value;
                    if (!Dalamud.Conditions[ConditionFlag.InFlight] && !Dalamud.Conditions[ConditionFlag.Diving])
                    {
                        var flagSpot = new Vector3(pos.Value.X, selectedFarNode.Y, pos.Value.Y);
                        var landing  = PreferReachable(selectedFarNode, flagSpot, Player.Position, 10, flagSpot, 10, float.MaxValue, "標記落點");
                        _flagAltFor = landing != selectedFarNode ? selectedFarNode : new Vector3(float.NaN);
                        _flagAlt    = landing;
                        selectedFarNode = landing;
                    }
                    else if (!Dalamud.Conditions[ConditionFlag.Diving] && _flagAltFor == selectedFarNode)
                    {
                        selectedFarNode = _flagAlt;
                    }
                }
            }
            else
            {
                //Select the closest node
                selectedFarNode = allPositions
                    // 讀欄位而不是區域變數：捕捉方法層的區域變數會讓閉包在每幀進入方法時就配置。
                    .Where(fn => !_visibleNodes.Select(vn => vn.Position).Contains(fn))
                    .OrderBy(v => Vector3.Distance(Player.Position, v))
                    .FirstOrDefault(n => !FarNodesSeenSoFar.Contains(n));

                if (selectedFarNode == default)
                {
                    FarNodesSeenSoFar.Clear();
                    GatherBuddy.Log.Verbose($"Selected node was null and far node filters have been cleared");
                    return;
                }
            }

            MoveToFarNode(selectedFarNode);
        }

        // 等同 next.Where(同區域).SelectMany(Node.WorldPositions.ExceptBy(VisitedNodes).SelectMany.Where(!IsBlacklisted)).ToHashSet()：
        // 加入順序相同；HashSet 只加不刪時依加入順序列舉，後面「選最近的遠處點」平手時才會選到同一個。
        private HashSet<Vector3> CollectAllPositions(List<GatherTarget> next)
        {
            _allPositions.Clear();
            foreach (var n in next)
            {
                if (n.Location.Territory.Id != Player.Territory || n.Node is not { } node)
                    continue;

                foreach (var (nodeId, positions) in node.WorldPositions)
                {
                    if (VisitedNodes.Contains(nodeId))
                        continue;

                    foreach (var v in positions)
                    {
                        if (!IsBlacklisted(v))
                            _allPositions.Add(v);
                    }
                }
            }

            return _allPositions;
        }

        // 等同 Svc.Objects.Where(o => allPositions.Contains(o.Position)).ToList()。
        private List<IGameObject> CollectVisibleNodes()
        {
            _visibleNodes.Clear();
            foreach (var o in Svc.Objects)
            {
                if (_allPositions.Contains(o.Position))
                    _visibleNodes.Add(o);
            }

            return _visibleNodes;
        }

        // 等同 visibleNodes.Where(o => o.IsTargetable).MinBy(o => Vector3.Distance(Player.Position, o.Position))：同距離取先出現的。
        private IGameObject? FindClosestTargetable()
        {
            IGameObject? closest         = null;
            var          closestDistance = 0f;
            foreach (var o in _visibleNodes)
            {
                if (!o.IsTargetable)
                    continue;

                var distance = Vector3.Distance(Player.Position, o.Position);
                if (closest == null || Comparer<float>.Default.Compare(distance, closestDistance) < 0)
                {
                    closest         = o;
                    closestDistance = distance;
                }
            }

            return closest;
        }

        // 等同 next.First(ti => ti.Node != null && ti.Node.WorldPositions.ContainsKey(nodeId))，找不到時擲同一種例外。
        private static GatherTarget FindTargetForNode(List<GatherTarget> next, uint nodeId)
        {
            foreach (var ti in next)
            {
                if (ti.Node != null && ti.Node.WorldPositions.ContainsKey(nodeId))
                    return ti;
            }

            throw new InvalidOperationException("Sequence contains no matching element");
        }

        private unsafe void LeaveTheDiadem()
        {
            // AgentModule.Instance() 走 UIModule，UI 尚未建立時回 null（CS 手寫實作逐字是
            // uiModule == null ? null : uiModule->GetAgentModule()），GetAgentByInternalId 也可能回 null。
            // 取不到就不開選單直接返回——與同 repo Plugin/ContextMenu.cs HandleItemSearch 相同的失敗形式。
            var agentModule = AgentModule.Instance();
            if (agentModule == null)
                return;

            var contentsFinderMenu = agentModule->GetAgentByInternalId(AgentId.ContentsFinderMenu);
            if (contentsFinderMenu == null)
                return;

            contentsFinderMenu->Show();
            if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("ContentsFinderMenu", out _))
            {
                TaskManager.Enqueue(YesAlready.Lock);
                // 🔴 這三顆一律走 Func<bool?> 多載(區塊 lambda 有回傳值)而不是 Action:ECommons LegacyTaskManager 把
                // Enqueue(Action, …) 包成 () => { task(); return true; },被守衛擋下的 false 會被吞掉,
                // 後面的 DelayNext(1000) 與 SelectYesno 那一顆照樣往下跑(對著根本沒被按過的選單去等確認框)。
                // 語意:送出了、或視窗根本不在 → true;被守衛擋下 → false(下一個 tick 再試;守衛的 90 幀逃生口一到必放行,
                // 任務的逾時預算 10 秒 > 90 個 framework tick)。🔴 絕不回 null —— bool? 三態裡 null 是 Abort(),會清掉整條佇列。
                TaskManager.Enqueue(() => { return FireOnAddon("ContentsFinderMenu", true, 0); },
                    "離開雲冠群島:對 ContentsFinderMenu 送出 (true,0)");
                TaskManager.Enqueue(() => { return FireOnAddon("ContentsFinderMenu", false, -2); },
                    "離開雲冠群島:對 ContentsFinderMenu 送出 (false,-2)");
                TaskManager.DelayNext(1000);
                TaskManager.Enqueue(() => { return FireOnAddon("SelectYesno", true, 0); },
                    "離開雲冠群島:對 SelectYesno 送出 (true,0)");
                TaskManager.Enqueue(YesAlready.Unlock);
                return;
            }
        }

        /// <remarks>
        /// 🔴 ECommons 的 <c>Callback.Fire</c> 在送出之前先做
        /// <c>PluginLog.Verbose($"Firing callback: {Base->Name.Read()} …")</c> ——
        /// <c>Base</c> 為 null 時**第一行就解參考 null**（內插字串在 log 等級閘門之外求值，Verbose 關著也一樣）。
        /// AccessViolationException 在 .NET Core 是 corrupted-state exception，<c>try</c>/<c>catch</c> 與 <c>ExecuteSafe</c> 一律攔不到。
        /// <para>
        /// 所以這裡**存名字、跑到的時候重新查**（絕不跨幀保存原生指標）；找不到視窗是常態
        /// （確認對話框沒跳出來：網路延遲、遊戲直接省略確認），而且它是 <c>DelayNext(1000)</c> 之後才跑的延遲工作。
        /// 這是動作型路徑（自動採集離開雲冠群島），不是每幀路徑，所以取不到時記一行 <c>Information</c>（要使用者回報的診斷）再跳過。
        /// </para>
        /// </remarks>
        /// <returns>
        /// <see langword="true"/> ＝這一步已經處理完（送出去了，或視窗根本不在），鏈可以往下走；
        /// <see langword="false"/> ＝被 <see cref="AddonPressGuard"/> 擋下，<b>下一個 tick 再試</b>。
        /// 🔴 呼叫端必須用 <c>Func&lt;bool?&gt;</c> 多載（區塊 lambda 有回傳值）接這個回傳值：
        /// <c>Enqueue(Action, …)</c> 會把它包成 <c>() =&gt; { task(); return true; }</c> 而<b>吞掉 false</b>，
        /// 那樣「被守衛擋下」就變成「這一輪整個跳過」而不是「下一個 tick 再來」。
        /// </returns>
        private static unsafe bool FireOnAddon(string addonName, bool updateState, params object[] values)
        {
            if (GenericHelpers.TryGetAddonByName(addonName, out AtkUnitBase* addon))
            {
                // 同一扇窗的同一組參數在它走完生命週期前只送一次(ContentsFinderMenu 的 (true,0) 與 (false,-2) 是不同參數組,
                // 照常各送一次;SelectYesno 是單答終結窗,不管參數一律併成同一次)。
                // 🔴 被擋下回 false（不是吞掉）:呼叫端是 Func<bool?> 任務,下一個 tick 會再進來一次,
                // 直到守衛的 90 幀逃生口放行為止 —— 這一發沒送出去,後面的 DelayNext 與確認框那一顆就不該先跑。
                if (!AddonPressGuard.TryBeginPress(addonName, addon, AddonPressGuard.BuildPressKey(updateState, values)))
                    return false;

                Callback.Fire(addon, updateState, values);
                return true;
            }

            GatherBuddy.Log.Information(
                $"LeaveTheDiadem: 視窗 \"{addonName}\" 已經不在了，這一步當作完成往下走（不送出，避免解參考空指標）。");
            return true;
        }

        /// <summary>
        /// Diadem 排隊分支用:enqueue 那一幀<b>只記名字</b>,任務跑到的時候才重查位址、過 <see cref="AddonPressGuard"/>、再按。
        /// </summary>
        /// <remarks>
        /// 🔴 不可以在 enqueue 那一幀 <c>new AddonMaster.X(位址)</c> 再把方法群組排進 TaskManager:指標被閉包捕獲、
        /// 1~2 個 tick 之後才用 —— 對「按下即關、正在關閉中」的 SelectString/SelectYesno/ContentsFinderConfirm 與
        /// 翻到最後一頁的 Talk 都是拿舊位址送第二發(攔不到的存取違規)。
        /// 視窗跑到時已不在就跳過(正常結果,寫 Debug,回 true 讓鏈往下走)。
        /// </remarks>
        /// <returns>
        /// <see langword="true"/> ＝這一步已經處理完（按下去了，或視窗根本不在）；
        /// <see langword="false"/> ＝被 <see cref="AddonPressGuard"/> 擋下，<b>下一個 tick 再試</b>。
        /// 🔴 四個呼叫端一律用 <c>Func&lt;bool?&gt;</c> 多載（區塊 lambda 有回傳值）:<c>Enqueue(Action, …)</c>
        /// 會把 false 吞掉，那樣被擋下就變成「這一輪永久跳過」—— 最明顯的是 SelectYesno 那顆，
        /// 後面接著 <c>DelayNext(5000)</c>，等於對著<b>根本沒按下去</b>的確認框白等五秒。
        /// </returns>
        private static bool PressAddonOnce(string addonName, string pressKey, int escapeFrames, Action<nint> press)
        {
            var addon = Dalamud.GameGui.GetAddonByName(addonName).Address;
            if (addon == nint.Zero)
            {
                GatherBuddy.Log.Debug($"Diadem 排隊:視窗「{addonName}」跑到時已經不在了,略過這次按壓(不對已釋放的視窗送事件)。");
                return true;
            }

            // Talk 是常駐窗:收起後位址仍非 0,當作「跑到時已經不在」,不對隱藏的窗送事件。
            if (AddonPressGuard.IsPersistentHidden(addonName, addon))
            {
                GatherBuddy.Log.Debug($"Diadem 排隊:常駐視窗「{addonName}」跑到時已經收起,略過這次按壓。");
                return true;
            }

            // 🔴 絕不回 null —— LegacyTaskManager 的 bool? 三態裡 null 是 Abort(),那會清掉整條佇列。
            if (!AddonPressGuard.TryBeginPress(addonName, addon, pressKey, escapeFrames))
                return false;

            press(addon);
            return true;
        }

        private void AbortAutoGather(string? status = null, string? reason = null)
        {
            if (Functions.InTheDiadem())
            {
                LeaveTheDiadem();
                return;
            }

            if (!string.IsNullOrEmpty(status))
                AutoStatus = status;
            if (GatherBuddy.Config.AutoGatherConfig.HonkMode)
                Task.Run(() => _soundHelper.StartHonkSoundTask(3));
            if (Player.Job == Job.FSH && (IsGathering || IsFishing))
                QueueQuitFishingTasks();
            CloseGatheringAddons();
            if (GatherBuddy.Config.AutoGatherConfig.GoHomeWhenDone)
            {
                // 停止流程是一串排好的任務、不會再回到主迴圈 ⇒ 在佇列裡等；上限給到 int.MaxValue，結束只靠忙完放行或停用時 Abort。
                TaskManager.Enqueue(() => WentHome || !HoldTeleportForBusyPlayer("回家", null), int.MaxValue, "等使用者忙完再回家");
                EnqueueActionWithDelay(() => { GoHome(); });
            }
            TaskManager.Enqueue(() =>
            {
                // 必須在 Enabled = false 之前:setter 的停用分支第一件事就是把 AutoStatus
                // 蓋成 "Idle...",所以通知端絕對不能等到那裡再去讀 AutoStatus。
                // AbortAutoGather 走到這裡時 honk 已經播過(若 HonkMode 開著),記下來避免重複。
                MarkSelfStop(reason ?? status ?? "Auto-gather could not continue.",
                             GatherBuddy.Config.AutoGatherConfig.HonkMode);
                Enabled    = false;
                AutoStatus = status ?? AutoStatus;
            });
        }

        /// <summary>
        /// 標記「接下來這一次 Enabled = false 是自動採集自己停的」並附上原因。
        /// 使用者勾掉勾選框、點採集視窗、下 /gather auto(off)、或別的外掛叫 IPC 端點
        /// SetAutoGatherEnabled 都不可以呼叫 —— 那些不算「自己停了」。
        /// </summary>
        private void MarkSelfStop(string reason, bool soundAlreadyPlayed = false)
        {
            _pendingStopReason      = reason;
            _pendingStopSoundPlayed = soundAlreadyPlayed;
        }

        /// <summary>
        /// 發出「自動化不是被你停掉、是自己停了」的通知。純顯示,不做任何遊戲動作。
        /// </summary>
        private void NotifyStoppedItself(string reason, bool soundAlreadyPlayed)
        {
            // 純顯示的方法：卸載窗內轉派會就地在背景執行緒跑，通知與 IPC 都不該在那裡發。
            if (FrameworkUnloadGuard.ShouldSkip("自動採集停止通知"))
                return;

            // 🔴 刻意放在 NotifyWhenStoppedItself 的閘門「之前」：那個旗標是「Dalamud 桌面通知」的開關而且預設關；
            //    語音通知是另一件事、有自己的開關，兩者不該互相牽連。
            // 🔴 TataruPraise 的 IPC 實作跑在呼叫端（我們）的執行緒上 ⇒ 一律丟回主執行緒再叫（已經在主執行緒時就地同步執行）。
            // 🔴 fail-safe：TataruPraise 沒裝／關著／池裡沒句子都只是安靜的 no-op，絕不影響採集流程本身。
            if (GatherBuddy.Config.AutoGatherConfig.TataruPraiseOnStoppedItself)
                _ = Svc.Framework.RunOnFrameworkThread(() => TataruPraiseIpc.TryPraise(reason));

            if (!GatherBuddy.Config.AutoGatherConfig.NotifyWhenStoppedItself)
                return;

            // 要使用者回報的診斷。
            GatherBuddy.Log.Information($"[StopNotify] 自動採集自己停了:{reason}");

            var headline = "Auto-gather stopped on its own.".Loc();
            var body     = reason.Loc();
            // 幾乎總是已經在主執行緒上(TaskManager、AntiStuck、經 IpcFrameworkGate 進來的 IPC 端點都是),那時這個呼叫是同步的;
            // 包起來是保險:通知一律在主執行緒上發。
            _ = Svc.Framework.RunOnFrameworkThread(() =>
            {
                Svc.NotificationManager.AddNotification(new Notification
                {
                    Title           = "GatherBuddy Reborn",
                    Content         = headline + "\n" + body,
                    MinimizedText   = headline,
                    Type            = NotificationType.Warning,
                    InitialDuration = TimeSpan.FromSeconds(30),
                    Minimized       = false,
                });
            });

            // 沿用既有的 honk,不另外做播放層。AbortAutoGather 已經播過就不重複。
            if (GatherBuddy.Config.AutoGatherConfig.HonkMode && !soundAlreadyPlayed)
                Task.Run(() => _soundHelper.StartHonkSoundTask(3));
        }

        private unsafe void CloseGatheringAddons(bool closeGathering = true)
        {
            var masterpieceOpen = MasterpieceAddon != null;
            var gatheringOpen   = GatheringAddon != null;
            if (masterpieceOpen)
            {
                EnqueueActionWithDelay(() =>
                {
                    if (MasterpieceAddon is var addon and not null
                     && AddonPressGuard.TryBeginPress("GatheringMasterpiece", &addon->AtkUnitBase, AddonPressGuard.ClosePressKey))
                    {
                        Callback.Fire(&addon->AtkUnitBase, true, -1);
                    }
                });
                TaskManager.Enqueue(() => MasterpieceAddon == null,                 "Wait until GatheringMasterpiece addon is closed");
                TaskManager.Enqueue(() => GatheringAddon is var addon and not null, "Wait until Gathering addon pops up");
                TaskManager.DelayNext(
                    300); //There is some delay after the moment the addon pops up (and is ready) before the callback can be used to close it. We wait some time and retry the callback.
            }

            if (closeGathering && (gatheringOpen || masterpieceOpen))
            {
                TaskManager.Enqueue(() =>
                {
                    if (GatheringAddon is var gathering and not null && gathering->IsReady)
                    {
                        // 🔴 刻意的重試迴圈也要罩:IsReady 擋不住「關閉中」的那幾幀 —— Fire(-1) 被接受後窗進入關閉幀,
                        // 下一 tick 重跑仍見 IsReady 就會再送一發 = 攔不到的存取違規。同一扇窗(位址)在它走完生命週期前
                        // 只送一次;真的沒生效(剛出現時 callback 被忽略)由守衛的逃生口(90 幀)放行補送,重試語意保留。
                        if (AddonPressGuard.TryBeginPress("Gathering", &gathering->AtkUnitBase, AddonPressGuard.ClosePressKey))
                        {
                            Callback.Fire(&gathering->AtkUnitBase, true, -1);
                            TaskManager.DelayNextImmediate(100);
                        }

                        return false;
                    }

                    var addon = SelectYesnoAddon;
                    if (addon != null)
                    {
                        EnqueueActionWithDelay(() =>
                        {
                            if (SelectYesnoAddon is var addon and not null
                             && AddonPressGuard.TryBeginPress("SelectYesno", (AtkUnitBase*)addon, "Yes"))
                            {
                                var master = new AddonMaster.SelectYesno(addon);
                                master.Yes();
                            }
                        }, true);
                        TaskManager.EnqueueImmediate(() => !IsGathering, "Wait until Gathering addon is closed");
                        return true;
                    }

                    return !IsGathering;
                }, "Wait until Gathering addon is closed or SelectYesno addon pops up");
            }
        }

        private bool CheckCollectablesUnlocked(GatheringType gatheringType)
        {
            var level = gatheringType switch
            {
                GatheringType.Miner    => DiscipleOfLand.MinerLevel,
                GatheringType.Botanist => DiscipleOfLand.BotanistLevel,
                GatheringType.Fisher   => DiscipleOfLand.FisherLevel,
                GatheringType.Multiple => Math.Max(DiscipleOfLand.MinerLevel, DiscipleOfLand.BotanistLevel),
                _                      => 0
            };
            if (level < Actions.Collect.MinLevel)
            {
                Communicator.PrintError("You've put a collectable on the gathering list, but your level is not high enough to gather it.".Loc());
                return false;
            }

            var questId = gatheringType switch
            {
                GatheringType.Miner    => Actions.Collect.QuestIds.Miner,
                GatheringType.Botanist => Actions.Collect.QuestIds.Botanist,
                _                      => 0u
            };

            if (questId != 0 && !QuestManager.IsQuestComplete(questId))
            {
                Communicator.PrintError("You've put a collectable on the gathering list, but you haven't unlocked the collectables.".Loc());
                var sheet      = Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.Quest>()!;
                var row        = sheet.GetRow(questId)!;
                var loc        = row.IssuerLocation.Value!;
                var map        = loc.Map.Value!;
                var pos        = MapUtil.WorldToMap(new Vector2(loc.X, loc.Z), map);
                var mapPayload = new MapLinkPayload(loc.Territory.RowId, loc.Map.RowId, pos.X, pos.Y);
                var text       = new SeStringBuilder();
                text.AddText("Collectables are unlocked by ")
                    .AddUiForeground(0x0225)
                    .AddUiGlow(0x0226)
                    .AddQuestLink(questId)
                    .AddUiForeground(500)
                    .AddUiGlow(501)
                    .AddText($"{(char)SeIconChar.LinkMarker}")
                    .AddUiGlowOff()
                    .AddUiForegroundOff()
                    .AddText(row.Name.ToString())
                    .Add(RawPayload.LinkTerminator)
                    .AddUiGlowOff()
                    .AddUiForegroundOff()
                    .AddText(" quest, which can be started in ")
                    .AddUiForeground(0x0225)
                    .AddUiGlow(0x0226)
                    .Add(mapPayload)
                    .AddUiForeground(500)
                    .AddUiGlow(501)
                    .AddText($"{(char)SeIconChar.LinkMarker}")
                    .AddUiGlowOff()
                    .AddUiForegroundOff()
                    .AddText($"{mapPayload.PlaceName} {mapPayload.CoordinateString}")
                    .Add(RawPayload.LinkTerminator)
                    .AddUiGlowOff()
                    .AddUiForegroundOff()
                    .AddText(".");
                Communicator.Print(text.BuiltString);
                return false;
            }

            return true;
        }

        private bool ChangeGearSet(GatheringType job, int delay)
        {
            var set = job switch
            {
                GatheringType.Miner    => GatherBuddy.Config.MinerSetName,
                GatheringType.Botanist => GatherBuddy.Config.BotanistSetName,
                GatheringType.Fisher   => GatherBuddy.Config.FisherSetName,
                _                      => null,
            };
            if (string.IsNullOrEmpty(set))
            {
                Communicator.PrintError($"No gear set for {job} configured.");
                return false;
            }

            Chat.ExecuteCommand($"/gearset change \"{set}\"");
            TaskManager.DelayNext(Random.Shared.Next(delay, delay + 500)); //Add a random delay to be less suspicious
            return true;
        }

        internal void DebugClearVisited()
        {
            _activeItemList.DebugClearVisited();
        }

        internal void DebugMarkVisited(GatherTarget target)
        {
            _activeItemList.DebugMarkVisited(target);
        }

        public void Dispose()
        {
            // 🔴 最先做:卸載時一定要把壓制租約還回去,否則 AutoRetainer 要等到逾時(5 分鐘)才會恢復。
            AutoRetainerSuppression.ReleaseNow("GatherBuddyReborn 正在卸載");
            EndAutoHookFishing("GatherBuddyReborn 正在卸載", false);
            EndAutoGigSession("GatherBuddyReborn 正在卸載", false);
            AutoHookSuppression.RestoreNow("GatherBuddyReborn 正在卸載");
            StopOwnNavigation("卸載時");
            YesAlready.Unlock();
            TextAdvance.Unlock();
            _antiStuckManager.Dispose();
            _advancedUnstuck.Dispose();
            _activeItemList.Dispose();
            Svc.Chat.CheckMessageHandled -= OnMessageHandled;
            Svc.Toasts.QuestToast        -= OnQuestToastForFishing;
            Dalamud.ClientState.Logout   -= OnLogout;
            Dalamud.ClientState.Login    -= OnLogin;
            _plugin.FishRecorder.Parser.CaughtFish   -= OnFishCaught;
            _plugin.FishRecorder.Parser.BeganFishing -= OnBeganFishingForStation;
            AddonPressGuard.ForceTeardown();
            //Svc.AddonLifecycle.UnregisterListener(AddonEvent.PreFinalize, "Gathering", OnGatheringFinalize);
            // Dispose 本身不改 _enabled，這裡讀到的就是卸載前的狀態。
            ResumeOffer.Dispose(_enabled, _plugin.AutoGatherListsManager);
        }

        internal void ShowUnhandledErrorStatus()
            => AutoStatus = "自動採集出錯，詳見 dalamud.log";

        // 訂閱端擲的例外會經 SendMessage 原樣丟回來（Dalamud 不攔）：只記第一次，不讓別的插件打斷停用與讓位流程。
        private bool _ipcEventFailureLogged;

        private void PublishEnabledChanged(bool value)
        {
            try
            {
                _plugin.Ipc.AutoGatherEnabledChanged(value);
            }
            catch (Exception e)
            {
                LogIpcEventFailure(nameof(GatherBuddyIpc.AutoGatherEnabledChanged), e);
            }
        }

        private void PublishWaiting()
        {
            try
            {
                _plugin.Ipc.AutoGatherWaiting();
            }
            catch (Exception e)
            {
                LogIpcEventFailure(nameof(GatherBuddyIpc.AutoGatherWaiting), e);
            }
        }

        private void LogIpcEventFailure(string name, Exception e)
        {
            if (_ipcEventFailureLogged)
                return;

            _ipcEventFailureLogged = true;
            GatherBuddy.Log.Error($"[IPC] 通知訂閱端 {name} 失敗（之後同類失敗不再記）：{e}");
        }

        // 只停自己發起、還沒停掉的那條路徑（VNAV-OWN）：主迴圈在跑、沒在讓位給 AutoRetainer（Waiting），且路徑是自己送的。
        // 算路取消是全域的，只在佇列裡沒有別人那一筆時才取消。對端可能已經不在，失敗吞掉、只記一行（停用時呼叫端是 ImGui 回呼，不能擲）。
        private void StopOwnNavigation(string when)
        {
            if (!_enabled || Waiting || !_ownNavIssued)
                return;

            Exception? failure = null;
            try
            {
                if (IsPathGenerating && VNavmesh.Nav.PathfindNumQueued() == 0)
                    VNavmesh.Nav.PathfindCancelAllSafe();
            }
            catch (Exception e)
            {
                failure = e;
            }

            try
            {
                StopNavigation();
            }
            catch (Exception e)
            {
                failure ??= e;
            }

            if (failure != null)
                GatherBuddy.Log.Warning(
                    $"[自動採集] {when}停止自己發起的導航失敗，vnavmesh 可能會把剩下的路走完：{failure.GetType().Name}: {failure.Message}");
        }
    }
}
