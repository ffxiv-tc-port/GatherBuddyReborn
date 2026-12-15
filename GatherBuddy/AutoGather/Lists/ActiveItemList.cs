using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Utility;
using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using GatherBuddy.AutoGather.Extensions;
using GatherBuddy.Classes;
using GatherBuddy.Config;
using GatherBuddy.Enums;
using GatherBuddy.Time;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Numerics;
using ECommons.DalamudServices;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;

namespace GatherBuddy.AutoGather.Lists
{
    internal class ActiveItemList : IEnumerable<GatherTarget>, IDisposable
    {
        private readonly List<GatherTarget>                      _gatherableItems = [];
        private readonly AutoGatherListsManager                  _listsManager;
        private readonly Dictionary<uint, int>                   _teleportationCosts = [];
        private readonly Dictionary<GatheringNode, TimeInterval> _visitedTimedNodes  = [];
        private          TimeStamp                               _lastUpdateTime     = TimeStamp.MinValue;
        private          uint                                    _lastTerritoryId;
        private          bool                                    _activeItemsChanged;
        private          bool                                    _gatheredSomething;

        // 自動採集每幀都走：挑選結果與「上次記過的」都放在重用的集合裡，比對不配置。
        // Verbose 診斷照舊「集合變了才記一行」；字串只在根層開到 Verbose 時才組，log 內容與原本逐字相同。
        private readonly List<uint>         _nearbyNodeIds   = [];
        private readonly List<GatherTarget> _nearbyItems     = [];
        private readonly List<uint>         _lastNearbyNodes = [];
        private readonly List<IGatherable>  _lastNearbyItems = [];
        private          bool               _nearbyItemsLogged;
        // null＝最後一次變化時 Verbose 沒開，要比對時再從 _lastNearbyItems 組回來。
        private          string?            _lastNearbyItemsText = string.Empty;

        private readonly List<Fish> _skippedFish = [];

        // 與 _skippedFish 逐項對應的略過原因；分開放是因為 SkippedFish 的型別有離線探針在讀。
        private readonly List<FishSkipReason> _skippedFishReasons = [];

        // 這一輪自動採集判定到不了或開不了視窗的刺魚場（FishingSpot.Id）、交不給 AutoHook 的刺魚（道具 id）；停用自動採集時清空。
        private readonly HashSet<uint> _blockedSpearfishSpots = [];
        private readonly HashSet<uint> _blockedSpearfish      = [];

        // 上次更新時通過目標過濾（竿釣、非靈天氣、伺服器限制）且等得到時段的魚，不論現在是否在時段內。
        private readonly List<(Fish Fish, uint Quantity)> _waitableFish = [];

        // 上次更新時至少有一個採集點通過目標過濾（伺服器限制、等級、採集職業、有出現時段）的採集品，
        // 不論現在是否在時段內、剛採過或藏寶圖配額未到。
        private readonly List<(Gatherable Item, uint Quantity)> _waitableItems = [];

        /// <summary>
        /// 上次更新清單時還要採、但自動採集做不到而不進目標清單的魚（刺魚，或沒有任何釣場）。每次更新整份重算，只在當下讀。
        /// </summary>
        internal IReadOnlyList<Fish> SkippedFish
            => _skippedFish;

        /// <summary>與 <see cref="SkippedFish"/> 同長、逐項對應。</summary>
        internal IReadOnlyList<FishSkipReason> SkippedFishReasons
            => _skippedFishReasons;

        /// <summary>這個刺魚場這一輪不再選；下次更新清單時生效。</summary>
        internal void BlockSpearfishSpot(FishingSpot spot)
        {
            if (_blockedSpearfishSpots.Add(spot.Id))
                _activeItemsChanged = true;
        }

        /// <summary>這條刺魚這一輪不再選；下次更新清單時生效。</summary>
        internal void BlockSpearfish(uint itemId)
        {
            if (_blockedSpearfish.Add(itemId))
                _activeItemsChanged = true;
        }

        /// <summary>下一次取目標時重算清單（刺完一個點、背包數量可能沒觸發重算時用）。</summary>
        internal void RequestUpdate()
            => _activeItemsChanged = true;

        internal ReadOnlyDictionary<GatheringNode, TimeInterval> DebugVisitedTimedLocations
            => _visitedTimedNodes.AsReadOnly();

        /// <summary>
        /// First item on the list as of the last enumeration or default.
        /// </summary>
        public GatherTarget CurrentOrDefault
            => _gatherableItems.FirstOrDefault();

        /// <summary>
        /// Determines whether there are any items that need to be gathered,
        /// including items that are not up yet.
        /// </summary>
        /// <value>
        /// True if there are items that need to be gathered; otherwise, false.
        /// </value>
        public bool HasItemsToGather
        {
            get
            {
                // 只認目標過濾會放行的：被擋掉的（等級不夠、不在原本伺服器、刺魚、靈天氣魚、時段無效）算進來就會一直空等。
                for (var i = 0; i < _waitableItems.Count; i++)
                {
                    if (NeedsGathering(_waitableItems[i]))
                        return true;
                }

                for (var i = 0; i < _waitableFish.Count; i++)
                {
                    if (NeedsGathering(_waitableFish[i]))
                        return true;
                }

                return false;
            }
        }

        /// <summary>清單裡還有沒採夠的採集品，不論目標過濾放不放行（不含魚）。</summary>
        internal bool HasPendingGatherables
        {
            get
            {
                var items = _listsManager.ActiveItems;
                for (var i = 0; i < items.Count; i++)
                {
                    if (NeedsGathering(items[i]))
                        return true;
                }

                return false;
            }
        }

        public bool IsInitialized
            => _lastUpdateTime != TimeStamp.MinValue;

        public ActiveItemList(AutoGatherListsManager listsManager)
        {
            _listsManager                    =  listsManager;
            _listsManager.ActiveItemsChanged += OnActiveItemsChanged;
        }

        /// <summary>
        /// Returns an enumerator that iterates through the available gather targets.
        /// </summary>
        /// <returns>
        /// An enumerator for the available gather targets.
        /// </returns>
        public IEnumerator<GatherTarget> GetEnumerator()
        {
            return _gatherableItems.GetEnumerator();
        }

        /// <summary>
        /// Refreshes the list of items to gather (if needed) and returns the first item.
        /// </summary>
        /// <returns>The next item to gather. </returns>
        public IEnumerable<GatherTarget> GetNextOrDefault(IEnumerable<uint> nearbyNodes)
        {
            if (IsUpdateNeeded())
                DoUpdate();

            _nearbyNodeIds.Clear();
            _nearbyNodeIds.AddRange(nearbyNodes);
            return SelectNearby(_nearbyNodeIds) ? new List<GatherTarget>(_nearbyItems) : _gatherableItems.Where(NeedsGathering);
        }

        /// <summary>
        /// 與 <see cref="GetNextOrDefault"/> 同一套挑選，結果寫進 <paramref name="destination"/>（先清空）。
        /// 給每幀路徑用：不配置；附近有目標時是那份清單，否則是「還要採」的項目，順序都不變。
        /// </summary>
        internal void CopyNextOrDefault(IReadOnlyList<uint> nearbyNodes, List<GatherTarget> destination)
            => CopyNext(nearbyNodes, destination, false);

        /// <summary>
        /// 等同列舉一次 <c>GetNextOrDefault(nearbyNodes).Where(g => g.Fish != null)</c>，結果寫進 <paramref name="destination"/>（先清空）。
        /// 原本的惰性序列每列舉一次就重算「還要採」；同一幀內清單與背包數量不變，算一次結果相同。
        /// </summary>
        internal void CopyNextFish(IReadOnlyList<uint> nearbyNodes, List<GatherTarget> destination)
            => CopyNext(nearbyNodes, destination, true);

        // 「還要採」先判、再判是不是魚：與原本 Where 鏈的求值順序相同（背包數量查詢次數不變）。
        private void CopyNext(IReadOnlyList<uint> nearbyNodes, List<GatherTarget> destination, bool fishOnly)
        {
            if (IsUpdateNeeded())
                DoUpdate();

            destination.Clear();
            if (SelectNearby(nearbyNodes))
            {
                foreach (var target in _nearbyItems)
                {
                    if (!fishOnly || target.Fish != null)
                        destination.Add(target);
                }

                return;
            }

            foreach (var target in _gatherableItems)
            {
                if (NeedsGathering(target) && (!fishOnly || target.Fish != null))
                    destination.Add(target);
            }
        }

        /// <summary>目前的目標清單（列舉本物件得到的同一份、同順序），給每幀路徑用索引讀、不配置列舉器。</summary>
        internal IReadOnlyList<GatherTarget> Targets
            => _gatherableItems;

        // 把附近的目標寫進 _nearbyItems，回傳有沒有。
        private bool SelectNearby(IReadOnlyList<uint> nearbyNodes)
        {
            // Only log when the nearby set actually changes - this is polled every tick,
            // and logging unconditionally at Verbose spammed identical lines dozens of
            // times per second while idle.
            LogNearbyNodesIfChanged(nearbyNodes);

            _nearbyItems.Clear();
            if (_gatherableItems.Any(n => !n.Node?.Times.AlwaysUp() ?? false))
            {
                _nearbyItems.Add(_gatherableItems.First(n => n.Time.InRange(AutoGather.AdjustedServerTime)));
            }
            else
            {
                foreach (var target in _gatherableItems)
                {
                    if (target.Node is { } node && HasAnyNode(node.WorldPositions, nearbyNodes))
                        _nearbyItems.Add(target);
                }
            }

            LogNearbyItemsIfChanged();
            return _nearbyItems.Count > 0;
        }

        // 與 WorldPositions.Keys.Any(nearbyNodes.Contains) 同序同短路。
        private static bool HasAnyNode(Dictionary<uint, List<Vector3>> worldPositions, IReadOnlyList<uint> nearbyNodes)
        {
            foreach (var nodeId in worldPositions.Keys)
            {
                for (var i = 0; i < nearbyNodes.Count; i++)
                {
                    if (nearbyNodes[i] == nodeId)
                        return true;
                }
            }

            return false;
        }

        // 原本比的是 X8 字串；那個字串與 id 序列一一對應，所以比序列結果相同。
        private void LogNearbyNodesIfChanged(IReadOnlyList<uint> nearbyNodes)
        {
            if (nearbyNodes.Count == _lastNearbyNodes.Count)
            {
                var same = true;
                for (var i = 0; i < nearbyNodes.Count && same; i++)
                    same = nearbyNodes[i] == _lastNearbyNodes[i];
                if (same)
                    return;
            }

            _lastNearbyNodes.Clear();
            for (var i = 0; i < nearbyNodes.Count; i++)
                _lastNearbyNodes.Add(nearbyNodes[i]);

            if (LogGate.VerboseEnabled)
                Svc.Log.Verbose($"Nearby nodes: {string.Join(", ", _lastNearbyNodes.Select(x => x.ToString("X8")))}.");
        }

        // 品項序列沒變＝字串沒變（名字跟著品項物件固定）；序列變了才組字串、照原本比對字串決定記不記。
        private void LogNearbyItemsIfChanged()
        {
            if (_nearbyItemsLogged && _nearbyItems.Count == _lastNearbyItems.Count)
            {
                var same = true;
                for (var i = 0; i < _nearbyItems.Count && same; i++)
                    same = ReferenceEquals(_nearbyItems[i].Item, _lastNearbyItems[i]);
                if (same)
                    return;
            }

            if (LogGate.VerboseEnabled)
            {
                var previous = _lastNearbyItemsText ?? NearbyItemsText(_lastNearbyItems);
                var text     = NearbyItemsText(_nearbyItems.Select(x => x.Item).ToList());
                if (text != previous)
                    Svc.Log.Verbose($"Nearby items: {text}");
                _lastNearbyItemsText = text;
            }
            else
            {
                _lastNearbyItemsText = null;
            }

            _lastNearbyItems.Clear();
            foreach (var target in _nearbyItems)
                _lastNearbyItems.Add(target.Item);
            _nearbyItemsLogged = true;
        }

        private static string NearbyItemsText(List<IGatherable> items)
            => $"({items.Count}): {string.Join(", ", items.Select(x => x.Name))}.";

        /// <summary>
        /// Marks a node as visited.
        /// </summary>
        /// <param name="info">The GatherTarget containing the node to mark as visited.</param>
        public void MarkVisited(IGameObject target)
        {
            _gatheredSomething = true;
            // In almost all cases, the target is the first item in the list, so it's O(1).
            var x = _gatherableItems.FirstOrDefault(x => x.Node?.WorldPositions.ContainsKey(target.BaseId) ?? false);
            if (x != default && x.Time != TimeInterval.Always && x.Node?.NodeType is NodeType.Legendary or NodeType.Unspoiled)
                _visitedTimedNodes[x.Node] = x.Time;
        }

        internal void DebugMarkVisited(GatherTarget x)
        {
            _gatheredSomething = true;
            if (x.Time != TimeInterval.Always && x.Node.NodeType is NodeType.Legendary or NodeType.Unspoiled)
                _visitedTimedNodes[x.Node] = x.Time;
        }

        private static bool CanAutoFish(Fish fish)
            => !fish.IsSpearFish && fish.FishingSpots.Count > 0;

        /// <summary>
        /// 自動刺魚要用的刺魚場：非影子、有座標、等級夠、這一輪沒被判定到不了；偏好的刺魚場可用就用它。
        /// 回 null 時 <paramref name="reason"/> 是走得最遠的那一關（沒刺魚場＜影子＜沒座標＜等級＜到不了）。
        /// </summary>
        private FishingSpot? UsableSpearfishSpot(Fish fish, int fisherLevel, out FishSkipReason reason)
        {
            if (!GatherBuddy.Config.AutoGatherConfig.AutoSpearfish)
            {
                reason = FishSkipReason.SpearfishOff;
                return null;
            }

            if (fish.ItemData.IsCollectable)
            {
                reason = FishSkipReason.SpearfishCollectable;
                return null;
            }

            if (_blockedSpearfish.Contains(fish.ItemId))
            {
                reason = FishSkipReason.SpearfishHandoffFailed;
                return null;
            }

            reason = FishSkipReason.SpearfishNoSpot;
            FishingSpot? first = null;
            var preferred = _listsManager.GetPreferredLocation(fish) as FishingSpot;
            foreach (var spot in fish.FishingSpots)
            {
                if (!spot.Spearfishing)
                    continue;

                if (spot.IsShadowNode)
                {
                    reason = Max(reason, FishSkipReason.SpearfishShadowOnly);
                    continue;
                }

                if (!HasAnyPosition(spot.WorldPositions))
                {
                    reason = Max(reason, FishSkipReason.SpearfishNoPositions);
                    continue;
                }

                if (fisherLevel < spot.GatheringLevel)
                {
                    reason = Max(reason, FishSkipReason.SpearfishLevelTooLow);
                    continue;
                }

                if (_blockedSpearfishSpots.Contains(spot.Id))
                {
                    reason = Max(reason, FishSkipReason.SpearfishUnreachable);
                    continue;
                }

                if (ReferenceEquals(spot, preferred))
                    return spot;

                first ??= spot;
            }

            return first;

            static FishSkipReason Max(FishSkipReason a, FishSkipReason b)
                => a > b ? a : b;
        }

        private static bool HasAnyPosition(Dictionary<uint, List<Vector3>> worldPositions)
        {
            foreach (var list in worldPositions.Values)
            {
                if (list.Count > 0)
                    return true;
            }

            return false;
        }

        private bool NeedsGathering((Gatherable item, uint quantity) value)
        {
            var (item, quantity) = value;
            return item.GetInventoryCount() < (item.IsTreasureMap ? 1 : quantity);
        }

        private bool NeedsGathering((Fish fish, uint quantity) value)
        {
            var (item, quantity) = value;
            return item.GetInventoryCount() < quantity;
        }

        private bool NeedsGathering(GatherTarget target)
        {
            return target.Item.GetInventoryCount() < target.Quantity;
        }


        private void OnActiveItemsChanged()
        {
            _activeItemsChanged = true;
        }

        private void RemoveExpiredVisited(TimeStamp adjustedServerTime)
        {
            foreach (var (loc, time) in _visitedTimedNodes)
                if (time.End <= adjustedServerTime)
                    _visitedTimedNodes.Remove(loc);
        }

        internal void DebugClearVisited()
        {
            _visitedTimedNodes.Clear();
        }

        /// <summary>
        /// Updates the list of items to gather based on the current territory and player levels.
        /// </summary>
        private void UpdateItemsToGather()
        {
            // Items are unlocked in tiers of 5 levels, so we round up to the nearest 5.
            var       minerLevel         = (DiscipleOfLand.MinerLevel + 5) / 5 * 5;
            var       botanistLevel      = (DiscipleOfLand.BotanistLevel + 5) / 5 * 5;
            var       adjustedServerTime = _lastUpdateTime;
            var       territoryId        = _lastTerritoryId;
            DateTime? nextAllowance      = null;

            var nodeCandidates = _listsManager.ActiveItems
                // Filter out items that are already gathered.
                .Where(NeedsGathering)
                .Where(x => (RequiresHomeWorld(x) && Functions.OnHomeWorld()) || !RequiresHomeWorld(x))
                // Fetch preferred location.
                .Select(x => (x.Item, x.Quantity, PreferredLocation: _listsManager.GetPreferredLocation(x.Item)))
                // Flatten node list add calculate the next uptime.
                .SelectMany(x => x.Item.NodeList.Select(Node
                    => (x.Item, Node, Time: Node.Times.NextUptime(adjustedServerTime), x.Quantity, x.PreferredLocation)))
                // Remove nodes with a level higher than the player can gather.
                .Where(info => info.Node.GatheringType.ToGroup() switch
                {
                    GatheringType.Miner    => info.Node.Level <= minerLevel,
                    GatheringType.Botanist => info.Node.Level <= botanistLevel,
                    _                      => false
                })
                .ToList();

            // 藏寶圖配額與「剛採過」會隨時間解除＝要等；Never＝這個點根本沒有出現時段，等下去也不會進目標清單。
            _waitableItems.Clear();
            foreach (var candidate in nodeCandidates)
            {
                if (candidate.Time != TimeInterval.Never
                 && (_waitableItems.Count == 0 || !ReferenceEquals(_waitableItems[^1].Item, candidate.Item)))
                    _waitableItems.Add((candidate.Item, candidate.Quantity));
            }

            var nodes = nodeCandidates
                // If treasure map, only gather if the allowance is up.
                .Where(x => !x.Item.IsTreasureMap || (nextAllowance ??= DiscipleOfLand.NextTreasureMapAllowance) < adjustedServerTime.DateTime)
                // Remove nodes that are not up.
                .Where(x => x.Time.InRange(adjustedServerTime))
                // Remove nodes that are already gathered.
                .Where(x => !_visitedTimedNodes.ContainsKey(x.Node))
                // Group by item and select the best node.
                .GroupBy(x => x.Item, x => x, (_, g) => g
                    // Prioritize preferred location, then preferred job, then the rest.
                    .OrderBy(x =>
                        x.Node == x.PreferredLocation                                                 ? 0
                        : x.Node.GatheringType.ToGroup() == GatherBuddy.Config.PreferredGatheringType ? 1
                            : 2)
                    // Prioritize closest nodes in the current territory.
                    .ThenBy(x => GetHorizontalSquaredDistanceToPlayer(x.Node))
                    // Order by end time, longest first as in the original UptimeManager.NextUptime().
                    .ThenByDescending(x => x.Time.End)
                    .ThenBy(x => GatherBuddy.Config.AetherytePreference switch
                    {
                        // Order by distance to the closest aetheryte.
                        AetherytePreference.Distance => AutoGather.FindClosestAetheryte(x.Node)
                                ?.WorldDistance(x.Node.Territory.Id, x.Node.IntegralXCoord, x.Node.IntegralYCoord)
                         ?? int.MaxValue,
                        // Order by teleportation cost.
                        AetherytePreference.Cost => GetTeleportationCost(x.Node),
                        _                        => 0
                    })
                    .First()
                )
                // Prioritize timed nodes first.
                .OrderBy(x => x.Time == TimeInterval.Always);

            _skippedFish.Clear();
            _skippedFishReasons.Clear();
            var fisherLevel = DiscipleOfLand.FisherLevel;
            var spearSpots  = new Dictionary<Fish, FishingSpot>();
            foreach (var x in _listsManager.ActiveFish.Where(x => !CanAutoFish(x.Fish)).Where(NeedsGathering))
            {
                if (!x.Fish.IsSpearFish)
                {
                    _skippedFish.Add(x.Fish);
                    _skippedFishReasons.Add(FishSkipReason.NoFishingSpot);
                }
                else if (UsableSpearfishSpot(x.Fish, fisherLevel, out var reason) is { } spot)
                {
                    spearSpots[x.Fish] = spot;
                }
                else
                {
                    _skippedFish.Add(x.Fish);
                    _skippedFishReasons.Add(reason);
                }
            }

            var fishCandidates = _listsManager.ActiveFish
                // 所有採集目標都從這裡來：竿釣魚一定有釣場、刺魚一定帶著 UsableSpearfishSpot 選好的刺魚場，
                // 後面「刺魚場走刺魚、其餘走竿釣」的分派才成立。
                .Where(x => CanAutoFish(x.Fish) || spearSpots.ContainsKey(x.Fish))
                .Where(NeedsGathering)
                // 刻意不接雲冠群島靈天氣魚：上游「等到對的靈天氣才釣」的流程依賴沒移植的雲冠群島改寫，
                // 少了它會在一般天氣白釣；這些魚在補上靈天氣條件前時段是 Invalid，本來就不會被選。
                .Where(x => !x.Fish.UmbralWeather.IsUmbral)
                .Where(x => (RequiresHomeWorld(x) && Functions.OnHomeWorld()) || !RequiresHomeWorld(x))
                .Select(x => (x.Fish, x.Quantity, PreferredLocation: spearSpots.TryGetValue(x.Fish, out var spear)
                    ? spear
                    : _listsManager.GetPreferredLocation(x.Fish) ?? x.Fish.FishingSpots.First()))
                .Select(x => (x.Fish, x.PreferredLocation, Time: GatherBuddy.UptimeManager.NextUptime(x.Fish, adjustedServerTime).interval,
                    x.Quantity))
                .ToList();

            // Invalid＝資料不足或 100 天內等不到對的天氣，等下去也不會進目標清單。
            _waitableFish.Clear();
            foreach (var candidate in fishCandidates)
            {
                if (candidate.Time != TimeInterval.Invalid)
                    _waitableFish.Add((candidate.Fish, candidate.Quantity));
            }

            var fish = fishCandidates
                .Where(x => x.Time.InRange(adjustedServerTime))
                .GroupBy(x => x.Fish, x => x, (_, g) => g
                    // Order by end time, longest first as in the original UptimeManager.NextUptime().
                    .OrderByDescending(x => x.Time.End)
                    .ThenBy(x => GatherBuddy.Config.AetherytePreference switch
                    {
                        // Order by distance to the closest aetheryte.
                        AetherytePreference.Distance => AutoGather.FindClosestAetheryte(x.PreferredLocation)
                                ?.WorldDistance(x.PreferredLocation.Territory.Id, x.PreferredLocation.IntegralXCoord,
                                    x.PreferredLocation.IntegralYCoord)
                         ?? int.MaxValue,
                        // Order by teleportation cost.
                        AetherytePreference.Cost => GetTeleportationCost(x.PreferredLocation),
                        _                        => 0
                    })
                    .First()
                )
                .OrderBy(x => x.Time == TimeInterval.Always);

            if (GatherBuddy.Config.AutoGatherConfig.SortingMethod == AutoGatherConfig.SortingType.Location)
            {
                nodes = nodes
                    // Order by node type.
                    .ThenBy(x => GetNodeTypeAsPriority(x.Item))
                    // Then by teleportation cost.
                    .ThenBy(x => x.Node.Territory.Id == territoryId ? 0 : GetTeleportationCost(x.Node))
                    // Then by distance to the player (for current territory).
                    .ThenBy(x => GetHorizontalSquaredDistanceToPlayer(x.Node));
            }

            _gatherableItems.Clear();
            _gatherableItems.AddRange(nodes.Select(x => new GatherTarget(x.Item, x.Node,              x.Time, x.Quantity)));
            _gatherableItems.AddRange(fish.Select(x => new GatherTarget(x.Fish,  x.PreferredLocation, x.Time, x.Quantity)));
        }

        private bool RequiresHomeWorld((Gatherable Item, uint Quantity) valueTuple)
        {
            var item = valueTuple.Item1;
            return item.NodeType == NodeType.Legendary
             || item.NodeType == NodeType.Unspoiled
             || item.NodeList.Any(nl => nl.Territory.Id is 901 or 929 or 939); // The Diadem
        }

        private bool RequiresHomeWorld((Fish fish, uint quantity) valueTuple)
        {
            return false;
        }

        private static float GetHorizontalSquaredDistanceToPlayer(GatheringNode node)
        {
            if (node.Territory.Id != Dalamud.ClientState.TerritoryType)
                return float.MaxValue;

            // Node coordinates are map coordinates multiplied by 100.
            var playerPos3D = Player.Object.GetMapCoordinates();
            var playerPos   = new Vector2(playerPos3D.X * 100f,             playerPos3D.Y * 100f);
            return Vector2.DistanceSquared(new Vector2(node.IntegralXCoord, node.IntegralYCoord), playerPos);
        }

        /// <summary>
        /// For sorting items in the following order: Legendary, Unspoiled, Ephemeral, Regular.
        /// </summary>
        private static int GetNodeTypeAsPriority(Gatherable item)
        {
            return item.NodeType switch
            {
                NodeType.Legendary => 0,
                NodeType.Unspoiled => 1,
                NodeType.Ephemeral => 2,
                NodeType.Regular   => 9,
                _                  => 99,
            };
        }

        private int GetTeleportationCost(ILocation location)
        {
            var aetheryte = AutoGather.FindClosestAetheryte(location);
            if (aetheryte == null)
                return int.MaxValue; // If there's no aetheryte, put it at the end

            return _teleportationCosts.GetValueOrDefault(aetheryte.Id, int.MaxValue);
        }

        /// <summary>
        /// Stores teleportation costs in the dictionary.
        /// </summary>
        private unsafe void UpdateTeleportationCosts()
        {
            _teleportationCosts.Clear();

            // 費用表留空時 GetTeleportationCost 退回 int.MaxValue，排序照樣能跑。
            if (!global::GatherBuddy.SeFunctions.Teleporter.IsTelepoAvailable())
                return;

            var telepo = Telepo.Instance();
            if (telepo == null)
                return;

            telepo->UpdateAetheryteList();
            _teleportationCosts.EnsureCapacity(telepo->TeleportList.Count);

            for (var i = 0; i < telepo->TeleportList.Count; i++)
            {
                var entry = telepo->TeleportList[i];
                _teleportationCosts[entry.AetheryteId] = (int)entry.GilCost;
            }
        }

        /// <summary>
        /// Returns true in the following cases:
        /// 1) The active item list has changed.
        /// 2) The Eorzea hour has changed.
        /// 3) The territory has changed.
        /// 4) The player has gathered enough of an item or it can no longer be gathered in the current territory.
        /// </summary>
        /// <returns>
        /// True if an update is needed; otherwise, false.
        /// </returns>
        private bool IsUpdateNeeded()
        {
            if (_activeItemsChanged
             || _lastUpdateTime.TotalEorzeaHours() != AutoGather.AdjustedServerTime.TotalEorzeaHours()
             || _lastTerritoryId != Dalamud.ClientState.TerritoryType)
                return true;

            if (_gatheredSomething)
            {
                _gatheredSomething = false;
                var current = CurrentOrDefault;
                foreach (var item in _gatherableItems.Where(NeedsGathering).Where(x => x.Node is not { } node || !_visitedTimedNodes.ContainsKey(node)))
                {
                    if (item == current)
                        return false;

                    if (item.Location.Territory.Id != _lastTerritoryId)
                        break;
                }

                return true;
            }

            return false;
        }

        /// <summary>
        /// Updates the active item list, teleportation costs, and clears expired visited nodes.
        /// </summary>
        private void DoUpdate()
        {
            var territoryId        = Dalamud.ClientState.TerritoryType;
            var adjustedServerTime = AutoGather.AdjustedServerTime;
            var eorzeaHour         = adjustedServerTime.TotalEorzeaHours();
            var lastTerritoryId    = _lastTerritoryId;
            var lastEorzeaHour     = _lastUpdateTime.TotalEorzeaHours();

            _activeItemsChanged = false;
            _gatheredSomething  = false;
            _lastUpdateTime     = adjustedServerTime;
            _lastTerritoryId    = territoryId;

            if (territoryId != lastTerritoryId)
                UpdateTeleportationCosts();

            if (eorzeaHour != lastEorzeaHour)
                RemoveExpiredVisited(adjustedServerTime);

            UpdateItemsToGather();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        internal void Reset()
        {
            _lastTerritoryId = 0;
            _lastUpdateTime  = TimeStamp.MinValue;
            _gatherableItems.Clear();
            _gatherableItems.TrimExcess();
            _skippedFish.Clear();
            _skippedFishReasons.Clear();
            _blockedSpearfishSpots.Clear();
            _blockedSpearfish.Clear();
            _waitableFish.Clear();
            _waitableItems.Clear();
            _teleportationCosts.Clear();
            _teleportationCosts.TrimExcess();
        }

        public void Dispose()
        {
            if (_listsManager != null)
            {
                _listsManager.ActiveItemsChanged -= OnActiveItemsChanged;
            }
        }
    }

    /// <summary>自動採集略過一條魚的原因；刺魚的幾種依判斷順序排列，數值越大＝走得越遠。</summary>
    internal enum FishSkipReason : byte
    {
        NoFishingSpot,
        SpearfishOff,
        SpearfishCollectable,
        SpearfishHandoffFailed,
        SpearfishNoSpot,
        SpearfishShadowOnly,
        SpearfishNoPositions,
        SpearfishLevelTooLow,
        SpearfishUnreachable,
    }

    public record struct GatherTarget(IGatherable Item, ILocation Location, TimeInterval Time, uint Quantity)
    {
        public readonly uint         Quantity = Quantity;
        public readonly TimeInterval Time     = Time;
        public readonly ILocation    Location = Location;
        public readonly IGatherable  Item     = Item;

        public GatheringNode? Node
            => Location as GatheringNode;

        public Gatherable? Gatherable
            => Item as Gatherable;

        public FishingSpot? FishingSpot
            => Location as FishingSpot;

        public Fish? Fish
            => Item as Fish;
    }
}
