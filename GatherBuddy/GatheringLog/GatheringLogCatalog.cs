// 筆記目錄與成就門檻的讀法改寫自 GatheringLogHelper（Copyright (c) 2026, Kaede；BSD-3-Clause，全文見 THIRD-PARTY-NOTICES.md）。
// 本檔假設與契約：
// - 只讀遊戲表與 GBR 已建好的 GameData，不碰角色狀態；建一次、整個插件期間共用（表不會在執行中改變）。
// - GatheringItemId 是筆記位元的索引（GatheringItem 列號），不是道具 id；判已登記一律用它。
using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Services;
using GatherBuddy.Classes;
using GatherBuddy.Enums;
using Lumina.Excel.Sheets;
using AchievementRow = Lumina.Excel.Sheets.Achievement;
using GatheringType = GatherBuddy.Enums.GatheringType;

namespace GatherBuddy.GatheringLog;

public enum GatheringLogJob : byte
{
    Miner,
    Botanist,
    Shared,
    Unknown,
}

public enum GatheringLogKind : byte
{
    Normal,
    Hidden,
    Collectable,
    Sublime,
}

public sealed class GatheringLogEntry
{
    public required ushort           GatheringItemId { get; init; }
    public required uint             ItemId          { get; init; }
    public required string           Name            { get; init; }
    public required int              Level           { get; init; }
    public required int              Stars           { get; init; }
    public required GatheringLogJob  Job             { get; init; }
    public required GatheringLogKind Kind            { get; init; }

    /// <summary>-1＝GBR 找不到任何採集點，版本不明。</summary>
    public required int Expansion { get; init; }

    /// <summary>GBR 的採集點類型；Unknown＝GBR 沒有這個道具的採集點。</summary>
    public required NodeType NodeType { get; init; }

    /// <summary>匯出到自動採集清單時用的道具；昇華素材換成對應的不定性原料。null＝GBR 沒收錄，不能匯出。</summary>
    public required Gatherable? ExportTarget { get; init; }

    public required string Territory { get; init; }

    public bool IsAvailableTo(GatheringLogJob job)
        => Job == job || Job == GatheringLogJob.Shared;
}

public sealed record GatheringLogAchievement(uint Id, GatheringLogJob Job, string Name, int Target, int Points);

public sealed class GatheringLogCatalog
{
    // 筆記裡 10000 起的另一組列是復興、工具任務等特殊收藏品，沒有確認過的一般登記位元。
    private const uint SpecialSeriesStart = 10000;

    private const uint MinerLogAchievementKey    = 200;
    private const uint BotanistLogAchievementKey = 201;

    public required IReadOnlyList<GatheringLogEntry>       Entries        { get; init; }
    public required IReadOnlyList<GatheringLogAchievement> Achievements   { get; init; }
    public required IReadOnlyList<string>                  ExpansionNames { get; init; }

    /// <summary>筆記有、但 GBR 沒收錄成採集物的條目數（不列出、不能匯出）。</summary>
    public required int NotInGatherBuddy { get; init; }

    public static GatheringLogCatalog Build(IDataManager data, GameData gameData)
    {
        var gatheringItems = data.GetExcelSheet<GatheringItem>();
        var sources        = new Dictionary<uint, uint>();
        foreach (var row in gatheringItems)
        {
            var variant = row.SublimeVariant.RowId;
            if (variant != 0)
                sources.TryAdd(variant, row.RowId);
        }

        var seen    = new HashSet<uint>();
        var entries = new List<GatheringLogEntry>();
        var missing = 0;
        foreach (var page in data.GetExcelSheet<GatheringNotebookList>())
        {
            foreach (var reference in page.GatheringItem)
            {
                var id = reference.RowId;
                if (id is 0 or >= SpecialSeriesStart || !seen.Add(id) || !gatheringItems.TryGetRow(id, out var row))
                    continue;

                var itemId = row.Item.RowId;
                if (itemId == 0 || !gameData.Gatherables.TryGetValue(itemId, out var gatherable))
                {
                    ++missing;
                    continue;
                }

                var sublime = sources.TryGetValue(id, out var sourceId);
                var export = sublime
                    ? gatheringItems.TryGetRow(sourceId, out var source) ? gameData.Gatherables.GetValueOrDefault(source.Item.RowId) : null
                    : gatherable;
                // 昇華素材本身不掛在採集點上，職業、版本、採集點類型改看不定性原料。
                var located = sublime && export != null ? export : gatherable;
                entries.Add(new GatheringLogEntry
                {
                    GatheringItemId = checked((ushort)id),
                    ItemId          = itemId,
                    Name            = gatherable.Name[GatherBuddy.Language],
                    Level           = gatherable.Level,
                    Stars           = gatherable.Stars,
                    Job             = JobOf(located.GatheringType),
                    Kind = sublime                           ? GatheringLogKind.Sublime
                        : gatherable.ItemData.IsCollectable ? GatheringLogKind.Collectable
                        : row.IsHidden                      ? GatheringLogKind.Hidden
                                                              : GatheringLogKind.Normal,
                    Expansion    = located.ExpansionIdx == uint.MaxValue ? -1 : (int)located.ExpansionIdx,
                    NodeType     = located.NodeType,
                    ExportTarget = export,
                    Territory    = located.NodeList.Count > 0 ? located.NodeList[0].Territory.Name : string.Empty,
                });
            }
        }

        var achievements = data.GetExcelSheet<AchievementRow>()
            .Where(a => a.Type == 1 && a.Key.RowId is MinerLogAchievementKey or BotanistLogAchievementKey && a.Data[0].RowId > 0)
            .Select(a => new GatheringLogAchievement(a.RowId,
                a.Key.RowId == MinerLogAchievementKey ? GatheringLogJob.Miner : GatheringLogJob.Botanist,
                a.Name.ExtractText(), (int)a.Data[0].RowId, a.Points))
            .OrderBy(a => a.Job).ThenBy(a => a.Target)
            .ToArray();

        var expansions = data.GetExcelSheet<ExVersion>().OrderBy(v => v.RowId).Select(v => v.Name.ExtractText()).ToArray();

        return new GatheringLogCatalog
        {
            Entries        = entries.OrderBy(e => e.Level).ThenBy(e => e.Stars).ThenBy(e => e.GatheringItemId).ToArray(),
            Achievements   = achievements,
            ExpansionNames = expansions,
            NotInGatherBuddy = missing,
        };
    }

    private static GatheringLogJob JobOf(GatheringType type)
        => type.ToGroup() switch
        {
            GatheringType.Miner    => GatheringLogJob.Miner,
            GatheringType.Botanist => GatheringLogJob.Botanist,
            GatheringType.Multiple => GatheringLogJob.Shared,
            _                      => GatheringLogJob.Unknown,
        };
}
