// 本檔假設與契約：
// - 只在框架／繪製執行緒呼叫（兩者同一條主執行緒）；不存任何原生指標，每次讀都重取。
// - 讀不到（未登入、角色資料未載入、函式對不上）＝「不知道」，不當成「未登記」或「未完成」。
// - 成就資料只有開過遊戲的成就視窗才會載入；刻意不呼叫 RequestAchievementProgress（會向伺服器要資料）。
using System;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using AchievementState = FFXIVClientStructs.FFXIV.Client.Game.UI.Achievement;

namespace GatherBuddy.GatheringLog;

public sealed class GatheringLogState
{
    private const long RefreshIntervalMs = 2000;

    private readonly GatheringLogCatalog _catalog;
    private readonly bool[]              _gathered;
    private readonly bool?[]             _achievements;
    private          long                _nextRefresh;

    public bool Known      { get; private set; }
    public int  Generation { get; private set; }

    public GatheringLogState(GatheringLogCatalog catalog)
    {
        _catalog      = catalog;
        _gathered     = new bool[catalog.Entries.Count];
        _achievements = new bool?[catalog.Achievements.Count];
    }

    /// <summary>索引對應 <see cref="GatheringLogCatalog.Entries"/>；<see cref="Known"/> 為 false 時沒有意義。</summary>
    public bool IsGathered(int index)
        => _gathered[index];

    /// <summary>索引對應 <see cref="GatheringLogCatalog.Achievements"/>；null＝成就資料還沒載入或讀不到。</summary>
    public bool? IsAchievementComplete(int index)
        => _achievements[index];

    /// <summary>距上次讀取不到間隔就什麼都不做；內容有變才遞增 <see cref="Generation"/>。</summary>
    public void Refresh(bool force = false)
    {
        var now = Environment.TickCount64;
        if (!force && now < _nextRefresh)
            return;

        _nextRefresh = now + RefreshIntervalMs;
        var changed = ReadGathered();
        changed |= ReadAchievements();
        if (changed)
            ++Generation;
    }

    private unsafe bool ReadGathered()
    {
        var known = false;
        try
        {
            known = Dalamud.ClientState.IsLoggedIn
             && QuestManager.MemberFunctionPointers.IsGatheringItemGathered != null
             && PlayerState.Instance() is var player && player != null && player->IsLoaded && player->ContentId != 0;
        }
        catch (InvalidOperationException)
        {
            // CS 解不出靜態位址時擲這個；當作讀不到。
        }

        var changed = known != Known;
        Known = known;
        if (!known)
            return changed;

        var entries = _catalog.Entries;
        for (var i = 0; i < entries.Count; ++i)
        {
            var value = QuestManager.IsGatheringItemGathered(entries[i].GatheringItemId);
            if (value == _gathered[i])
                continue;

            _gathered[i] = value;
            changed      = true;
        }

        return changed;
    }

    private unsafe bool ReadAchievements()
    {
        AchievementState* achievement = null;
        try
        {
            if (Dalamud.ClientState.IsLoggedIn && AchievementState.MemberFunctionPointers.IsComplete != null)
                achievement = AchievementState.Instance();
        }
        catch (InvalidOperationException)
        {
            achievement = null;
        }

        var loaded  = achievement != null && achievement->IsLoaded();
        var changed = false;
        var tiers   = _catalog.Achievements;
        for (var i = 0; i < tiers.Count; ++i)
        {
            bool? value = loaded ? achievement->IsComplete((int)tiers[i].Id) : null;
            if (value == _achievements[i])
                continue;

            _achievements[i] = value;
            changed          = true;
        }

        return changed;
    }
}
