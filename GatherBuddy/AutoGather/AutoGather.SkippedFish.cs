using System.Collections.Generic;
using System.Linq;
using GatherBuddy.Classes;
using GatherBuddy.Plugin;

namespace GatherBuddy.AutoGather;

// 自動採集做不到的魚在 ActiveItemList 就排除在目標之外，這裡只負責告訴使用者。兩種：
// 刺魚——刺魚場沒有竿釣站位，也還沒有「潛水到採集點、開刺魚視窗、交給自動魚叉」的流程；
// 沒有任何釣場的魚——遊戲資料裡查不到在哪裡釣。
public partial class AutoGather
{
    private const int MaxSkippedFishNames = 5;

    // 這一次啟用期間提示過的魚；停用時清掉，下次啟用再提示一次。
    private readonly HashSet<uint> _noticedFish = [];
    private          bool          _onlySkippedFishNoticed;

    private static bool SpearfishingWindowOpen
        => Dalamud.GameGui.GetAddonByName("SpearFishing") is { IsReady: true, IsVisible: true };

    private void ResetSkippedFishNotices()
    {
        _noticedFish.Clear();
        _onlySkippedFishNoticed = false;
    }

    /// <summary>略過的魚裡有還沒提示過的就提示一次，其他項目照常採集。每幀呼叫，沒有新的就不配置。</summary>
    private void NoticeSkippedFish()
    {
        List<Fish>? added   = null;
        var         skipped = _activeItemList.SkippedFish;
        for (var i = 0; i < skipped.Count; i++)
        {
            if (_noticedFish.Add(skipped[i].ItemId))
                (added ??= []).Add(skipped[i]);
        }

        if (added == null)
            return;

        LogSkippedFish("略過自動採集做不到的魚", added);
        Communicator.PrintError($"[GatherBuddy Reborn] 有些魚自動採集做不到，已略過，清單其他項目照常採集。{SkippedFishReasons(added)}");
    }

    /// <summary>沒有別的可採、又有略過的魚時提示，並回傳停下來的原因；沒有略過的魚回 null。</summary>
    /// <remarks>在雲冠群島裡停用要先離開副本，這段期間會被重複呼叫，聊天提示只印一次。</remarks>
    private string? NoticeOnlySkippedFishLeft()
    {
        var skipped = _activeItemList.SkippedFish;
        if (skipped.Count == 0)
            return null;

        var spear  = skipped.Any(f => f.IsSpearFish);
        var noSpot = skipped.Any(f => !f.IsSpearFish);
        var kinds  = spear && noSpot ? "刺魚和查不到釣場的魚" : spear ? "刺魚" : "查不到釣場的魚";
        if (!_onlySkippedFishNoticed)
        {
            _onlySkippedFishNoticed = true;
            LogSkippedFish("現在只剩自動採集做不到的魚，停下", skipped);
            Communicator.PrintError($"[GatherBuddy Reborn] 清單裡現在只剩{kinds}沒採，自動採集已停下。{SkippedFishReasons(skipped)}");
        }

        return $"清單裡現在只剩{kinds}沒採，自動採集做不到。";
    }

    private static string SkippedFishReasons(IReadOnlyList<Fish> fish)
    {
        var spear  = fish.Where(f => f.IsSpearFish).ToList();
        var noSpot = fish.Where(f => !f.IsSpearFish).ToList();
        return (spear.Count > 0 ? $"刺魚{SkippedFishNames(spear)}不會自動刺，請自己到刺魚點刺。" : string.Empty)
          + (noSpot.Count > 0 ? $"{SkippedFishNames(noSpot)}查不到釣場，不知道要去哪裡釣。" : string.Empty);
    }

    private static string SkippedFishNames(List<Fish> fish)
    {
        var names = string.Concat(fish.Take(MaxSkippedFishNames).Select(f => $"「{f.Name[GatherBuddy.Language]}」"));
        return fish.Count > MaxSkippedFishNames ? $"{names}等 {fish.Count} 種" : names;
    }

    private static void LogSkippedFish(string what, IEnumerable<Fish> fish)
        => GatherBuddy.Log.Information($"[自動採集] {what}："
          + string.Join("、", fish.Select(f => $"{f.Name[GatherBuddy.Language]}（{f.ItemId}，{(f.IsSpearFish ? "刺魚" : "查不到釣場")}）")));
}
