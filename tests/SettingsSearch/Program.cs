using GatherBuddy.Gui;

int checks = 0;
void Check(bool condition, string message)
{
    checks++;
    if (!condition) throw new Exception(message);
}

// 詞切分：半形與全形空白都算分隔，全空白＝沒在搜尋。
Check(SettingsSearchMatch.Terms(null).Length == 0, "null should mean no search");
Check(SettingsSearchMatch.Terms("").Length == 0, "empty should mean no search");
Check(SettingsSearchMatch.Terms("  \u3000 ").Length == 0, "whitespace-only (incl. ideographic space) should mean no search");
Check(SettingsSearchMatch.Terms(" 修理  坐騎 ").SequenceEqual(new[] { "修理", "坐騎" }), "split on ASCII spaces and trim");
Check(SettingsSearchMatch.Terms("修理\u3000坐騎").SequenceEqual(new[] { "修理", "坐騎" }), "split on ideographic space");

string[] T(string raw) => SettingsSearchMatch.Terms(raw);

// 沒有詞＝全部符合（空搜尋照原樣顯示）。
Check(SettingsSearchMatch.Matches([], "anything"), "no terms should match everything");
Check(SettingsSearchMatch.Matches([], null), "no terms should match even null text");

// 標籤或說明含該字。
Check(SettingsSearchMatch.Matches(T("延遲"), "製作選單加延遲"), "label substring");
Check(SettingsSearchMatch.Matches(T("動畫"), "製作選單加延遲", "如果卡動畫可以調高"), "help substring");
Check(!SettingsSearchMatch.Matches(T("坐騎"), "製作選單加延遲", "如果卡動畫可以調高"), "unrelated row must not match");

// 英文（未翻譯的鍵）不分大小寫。
Check(SettingsSearchMatch.Matches(T("sprint"), "Auto-Use Moon Sprint"), "case-insensitive ASCII");
Check(SettingsSearchMatch.Matches(T("TATARU"), null, "Calls TataruPraise once"), "case-insensitive in help");

// 多個詞：每個都要符合，可以分散在不同段（例如分節標題＋列標籤）。
Check(SettingsSearchMatch.Matches(T("安全 延遲"), "製作選單加延遲", null, null, null, "安全設定"), "terms may split across label and section title");
Check(!SettingsSearchMatch.Matches(T("安全 坐騎"), "製作選單加延遲", null, null, null, "安全設定"), "every term must be found somewhere");
Check(SettingsSearchMatch.Matches(T("修理"), "在商人處修理", null, null, "修理設定"), "group title match");
Check(SettingsSearchMatch.Matches(T("修理"), "門檻", null, null, "修理設定", "自動化"), "group title alone shows the row");

// null 段落一律略過，不擲例外。
Check(!SettingsSearchMatch.Matches(T("x"), null, null, null, null, null), "all-null text never matches a term");

// 以下是 GatherBuddy 自己加的：英文原文反查與標籤 ID 處理。
var ini = "Enable Teleport==啟用傳送\r\nToggle whether to automatically teleport to a chosen node.==切換是否自動傳送到選定的採集點。\r\n"
        + "Advanced##AntiStuckAdvanced==進階設定##AntiStuckAdvanced\r\nGeneral==一般\r\nUntranslated==\r\nbroken line\r\n"
        + "Line one\\nLine two==第一行\\n第二行\r\nDup A==重複\r\nDup B==重複\r\n";
var reverse = SettingsSearchText.ParseReverse(ini);
Check(reverse["啟用傳送"] == "Enable Teleport", "reverse lookup of a label");
Check(!reverse.ContainsKey(""), "empty translation is skipped (Loc shows the English key)");
Check(reverse.Count == 6, "invalid line and empty translation are skipped");
Check(reverse["第一行\n第二行"] == "Line one\nLine two", "escaped newlines are unescaped like ECommons does");
Check(reverse["重複"] == "Dup A", "first English key wins on duplicate translations");

Check(SettingsSearchText.VisiblePart("一般##autoGeneral") == "一般", "strip ImGui id");
Check(SettingsSearchText.VisiblePart("Fish Timer") == "Fish Timer", "label without id unchanged");
Check(SettingsSearchText.VisiblePart("##hidden") == "", "id-only label shows nothing");

Check(SettingsSearchText.WithEnglish(null, reverse) == null, "null stays null");
Check(SettingsSearchText.WithEnglish("啟用傳送", reverse) == "啟用傳送\nEnable Teleport", "shown text plus English");
Check(SettingsSearchText.WithEnglish("進階設定##AntiStuckAdvanced", reverse) == "進階設定\nAdvanced", "full label with id found, ids stripped");
Check(SettingsSearchText.WithEnglish("一般##autoGeneral", reverse) == "一般\nGeneral", "visible part found when the id was appended outside Loc");
Check(SettingsSearchText.WithEnglish("Not in file", reverse) == "Not in file", "untranslated text is returned as is");

// 中文與英文搜同一件事要得到同一個結果。
var teleportRow = SettingsSearchText.WithEnglish("啟用傳送", reverse);
var teleportHelp = SettingsSearchText.WithEnglish("切換是否自動傳送到選定的採集點。", reverse);
Check(SettingsSearchMatch.Matches(T("傳送"), teleportRow, teleportHelp), "Chinese term hits");
Check(SettingsSearchMatch.Matches(T("teleport"), teleportRow, teleportHelp), "English term hits through the reverse map");
Check(SettingsSearchMatch.Matches(T("Enable 傳送"), teleportRow, teleportHelp), "mixed-language terms");
Check(!SettingsSearchMatch.Matches(T("送Tele"), "傳送\nTele"), "a term never spans the shown text and the English text");

// 可選：給 repo 根目錄，拿真的語言檔與設定頁原始碼核對「傳送」與「Teleport」命中同一批字串。
if (args.Length > 0)
{
    var root = args[0];
    var realReverse = SettingsSearchText.ParseReverse(File.ReadAllText(Path.Combine(root, "GatherBuddy/LanguageChineseTraditional.ini")));
    var forward = new Dictionary<string, string>();
    foreach (var (zh, en) in realReverse)
        forward.TryAdd(en, zh);

    var source = File.ReadAllText(Path.Combine(root, "GatherBuddy/Gui/Interface.ConfigTab.cs"));
    var literal = "\"(?:[^\"\\\\]|\\\\.)*\"";
    var locCall = new System.Text.RegularExpressions.Regex(
        "(?:\\(\\s*(" + literal + "(?:\\s*\\+\\s*" + literal + ")*)\\s*\\)|(" + literal + "))\\.Loc\\(");
    var english = new List<string>();
    foreach (System.Text.RegularExpressions.Match m in locCall.Matches(source))
    {
        var raw = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        var pieces = System.Text.RegularExpressions.Regex.Matches(raw, literal)
            .Select(p => System.Text.RegularExpressions.Regex.Unescape(p.Value[1..^1]));
        english.Add(string.Concat(pieces));
    }

    var shown = english.Select(e => forward.TryGetValue(e, out var zh) ? zh : e).ToList();
    var translated = english.Count(forward.ContainsKey);
    Check(english.Count > 100 && translated > english.Count * 9 / 10, $"calibration: {english.Count} Loc strings, {translated} translated");

    List<string> Hit(string query) => shown.Where(s => SettingsSearchMatch.Matches(T(query), SettingsSearchText.WithEnglish(s, realReverse))).ToList();
    var zhHits = Hit("傳送");
    var enHits = Hit("Teleport");
    Console.WriteLine($"傳送 → {zhHits.Count}, Teleport → {enHits.Count}");
    foreach (var s in zhHits.Union(enHits))
        Console.WriteLine($"  {(zhHits.Contains(s) ? "zh" : "  ")} {(enHits.Contains(s) ? "en" : "  ")} {realReverse.GetValueOrDefault(s, s).Split('\n')[0]}");
    Check(zhHits.Count > 0, "real data: 傳送 finds something");
    Check(zhHits.SequenceEqual(enHits), "real data: 傳送 and Teleport hit the same strings");
}

Console.WriteLine($"SettingsSearchMatch: {checks} checks passed");
