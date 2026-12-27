// 「匯出未登記素材成 GBR 清單、昇華素材換成不定性原料、每項 1 個」的做法改寫自 GatheringLogHelper
// （Copyright (c) 2026, Kaede；BSD-3-Clause，全文見 THIRD-PARTY-NOTICES.md）。
// 一律經 GBR 自己的 AutoGatherList／Config 產生，版本位元組因此恆等於本插件 FromBase64 認得的值。
using System.Collections.Generic;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Classes;

namespace GatherBuddy.GatheringLog;

public static class GatheringLogExport
{
    /// <summary>清單預設停用：建立後要使用者自己勾選才會被自動採集使用。</summary>
    public static AutoGatherList BuildList(IEnumerable<GatheringLogEntry> entries, string name, string description, out int skipped)
    {
        skipped = 0;
        var list  = new AutoGatherList
        {
            Name        = name,
            Description = description,
            Enabled     = false,
        };
        var added = new HashSet<Gatherable>();
        foreach (var entry in entries)
        {
            if (entry.ExportTarget is not { } target)
            {
                ++skipped;
                continue;
            }

            if (added.Add(target))
                list.Add(target, 1);
        }

        return list;
    }

    public static string ToBase64(AutoGatherList list)
        => new AutoGatherList.Config(list).ToBase64();
}
