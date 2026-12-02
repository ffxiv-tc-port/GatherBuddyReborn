using System;
using System.Collections.Generic;

namespace GatherBuddy.Gui;

/// <summary>設定頁搜尋的文字處理。不碰 ImGui 與檔案，<c>tests/SettingsSearch</c> 直接連結這個檔測。</summary>
public static class SettingsSearchText
{
    /// <summary>ImGui 標籤去掉 "##" 起的 ID 部分，只留畫面上看得到的字。</summary>
    public static string VisiblePart(string label)
    {
        var idx = label.IndexOf("##", StringComparison.Ordinal);
        return idx < 0 ? label : label[..idx];
    }

    /// <summary>
    /// 把 ECommons 的 Language*.ini 內容反查成「譯文 → 英文原文」，解析規則與 ECommons <c>Localization.Init</c> 相同。
    /// 空譯文不收（Loc 對空譯文顯示英文原文）；同一譯文對到多個英文時留第一個。
    /// </summary>
    public static Dictionary<string, string> ParseReverse(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Replace("\r\n", "\n").Replace("\r", "").Split('\n'))
        {
            var entry = line.Replace("\\n", "\n");
            if (string.IsNullOrWhiteSpace(entry))
                continue;

            var parts = entry.Split("==");
            if (parts.Length != 2 || parts[1].Length == 0)
                continue;

            map.TryAdd(parts[1], parts[0]);
        }

        return map;
    }

    /// <summary>
    /// 畫面上的字（去掉 ID）再接上英文原文，以換行隔開；查不到原文就只回畫面上的字。
    /// 搜尋詞以空白切開、不含換行，所以不會跨兩段誤中。
    /// </summary>
    public static string? WithEnglish(string? text, IReadOnlyDictionary<string, string> reverse)
    {
        if (text == null)
            return null;

        var shown = VisiblePart(text);
        string? english = null;
        if (reverse.TryGetValue(text, out var full))
            english = VisiblePart(full);
        else if (shown.Length != text.Length && reverse.TryGetValue(shown, out var part))
            english = VisiblePart(part);

        return english != null && english != shown ? shown + "\n" + english : shown;
    }
}
