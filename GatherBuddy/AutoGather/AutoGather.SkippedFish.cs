using System.Collections.Generic;
using System.Linq;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Classes;
using GatherBuddy.Plugin;

namespace GatherBuddy.AutoGather;

// 自動採集做不到的魚在 ActiveItemList 就排除在目標之外，這裡只負責告訴使用者。
// 刺魚依 FishSkipReason 分句（自動刺魚沒開、收藏品、影子刺魚點、沒座標、等級、這一輪到不了）；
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
        List<(Fish, FishSkipReason)>? added = null;
        var skipped = _activeItemList.SkippedFish;
        var reasons = _activeItemList.SkippedFishReasons;
        for (var i = 0; i < skipped.Count; i++)
        {
            if (_noticedFish.Add(skipped[i].ItemId))
                (added ??= []).Add((skipped[i], reasons[i]));
        }

        if (added == null)
            return;

        LogSkippedFish("略過自動採集做不到的魚", added);
        Communicator.PrintError($"[GatherBuddy Reborn] 有些魚自動採集做不到，已略過，清單其他項目照常採集。{SkippedFishReasonText(added)}");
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
            var all = SkippedWithReasons();
            LogSkippedFish("現在只剩自動採集做不到的魚，停下", all);
            Communicator.PrintError($"[GatherBuddy Reborn] 清單裡現在只剩{kinds}沒採，自動採集已停下。{SkippedFishReasonText(all)}");
        }

        return $"清單裡現在只剩{kinds}沒採，自動採集做不到。";
    }

    private List<(Fish, FishSkipReason)> SkippedWithReasons()
    {
        var skipped = _activeItemList.SkippedFish;
        var reasons = _activeItemList.SkippedFishReasons;
        var list    = new List<(Fish, FishSkipReason)>(skipped.Count);
        for (var i = 0; i < skipped.Count; i++)
            list.Add((skipped[i], reasons[i]));
        return list;
    }

    // 依原因固定順序分句；刺魚「沒開」的句子與加入自動刺魚之前逐字相同，只在後面補一句在哪裡開。
    private static string SkippedFishReasonText(IReadOnlyList<(Fish Fish, FishSkipReason Reason)> fish)
    {
        var text = string.Empty;
        foreach (var reason in fish.Select(f => f.Reason).Distinct().Order())
        {
            var names = SkippedFishNames(fish.Where(f => f.Reason == reason).Select(f => f.Fish).ToList());
            text += reason switch
            {
                FishSkipReason.NoFishingSpot        => $"{names}查不到釣場，不知道要去哪裡釣。",
                FishSkipReason.SpearfishOff         => $"刺魚{names}不會自動刺，請自己到刺魚點刺。要自動刺可以在自動採集設定的「一般」區打開「自動刺魚」。",
                FishSkipReason.SpearfishCollectable => $"刺魚{names}是收藏品，自動刺魚還不支援，請自己到刺魚點刺。",
                FishSkipReason.SpearfishHandoffFailed => $"刺魚{names}這一輪交不給 AutoHook 自動刺，請自己去刺。",
                FishSkipReason.SpearfishNoSpot      =>$"刺魚{names}查不到刺魚點，請自己去刺。",
                FishSkipReason.SpearfishShadowOnly  => $"刺魚{names}只出在影子刺魚點，自動刺魚還不支援，請自己去刺。",
                FishSkipReason.SpearfishNoPositions => $"刺魚{names}的刺魚點還沒有座標，請自己去刺一次；到過附近之後就會記住座標。",
                FishSkipReason.SpearfishLevelTooLow => $"刺魚{names}的刺魚點捕魚人等級不夠。",
                _                                   => $"刺魚{names}的刺魚點這一輪到不了或開不了刺魚視窗，請自己去刺。",
            };
        }

        return text;
    }

    private static string SkippedFishNames(List<Fish> fish)
    {
        var names = string.Concat(fish.Take(MaxSkippedFishNames).Select(f => $"「{f.Name[GatherBuddy.Language]}」"));
        return fish.Count > MaxSkippedFishNames ? $"{names}等 {fish.Count} 種" : names;
    }

    private static void LogSkippedFish(string what, IEnumerable<(Fish Fish, FishSkipReason Reason)> fish)
        => GatherBuddy.Log.Information($"[自動採集] {what}："
          + string.Join("、", fish.Select(f => $"{f.Fish.Name[GatherBuddy.Language]}（{f.Fish.ItemId}，{(f.Fish.IsSpearFish ? "刺魚" : "查不到釣場")}，{f.Reason}）")));
}
