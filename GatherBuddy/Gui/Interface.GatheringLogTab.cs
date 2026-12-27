// 本檔假設與契約：
// - 目錄第一次開分頁才建（表掃描只做一次）；之後每幀只讀快取，列表只在篩選或登記狀態變了才重排。
// - 每幀只用常數字串；帶數字的字串在重排或按下按鈕時組好存起來，個別列的細節只在滑鼠指著時組。
// - 登記狀態讀不到時整頁照常顯示、狀態畫「?」，匯出停用（分不出哪些是缺的）。
using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using ECommons.ImGuiMethods;
using GatherBuddy.Enums;
using GatherBuddy.GatheringLog;
using OtterGui.Text;
using ImRaii = OtterGui.Raii.ImRaii;

namespace GatherBuddy.Gui;

public partial class Interface
{
    private const string GatheringLogHelp =
        "列出採掘師與園藝師的採集筆記條目，預設只顯示還沒登記的素材。\n"
      + "登記狀態直接讀遊戲的採集筆記，每 2 秒更新一次；登入角色後才讀得到。\n"
      + "「建立自動採集清單」會把目前列表中未登記的素材建成一份新的自動採集清單（每項 1 個、清單預設停用，要到自動採集分頁自己勾選）；"
      + "「複製清單代碼」複製同一份清單的代碼，可在自動採集分頁從剪貼簿匯入。\n"
      + "昇華素材匯出時會換成對應的不定性原料。傳說採集點要先讀過對應的傳承錄才採得到，本頁不檢查。";

    private const string GatheringLogAchievementHelp =
        "成就只計算各職業專屬的素材（兩職業都能採的不算）。\n"
      + "成就資料要先在遊戲裡打開過一次成就視窗才讀得到；本插件不會主動向伺服器要成就資料。";

    private static readonly string[] LogStatusLabels = ["未登記", "已登記", "全部"];
    private static readonly string[] LogJobLabels    = ["全部職業", "採掘師", "園藝師", "採掘師專屬", "園藝師專屬", "兩職業共用"];
    private static readonly string[] LogTimeLabels   = ["不限出現時間", "常駐", "有出現時間"];
    private static readonly string[] LogKindLabels   = ["全部類型", "一般", "隱藏", "收藏品", "昇華"];

    private sealed class GatheringLogView
    {
        public GatheringLogCatalog? Catalog;
        public GatheringLogState?   State;
        public string?              Error;
        public string[]             VersionLabels = [];
        public string[]             LevelTexts    = [];
        public string[]             TargetTexts   = [];

        public int    Status, Job, Version, Time, Kind;
        public string Search     = string.Empty;
        public bool   Dirty      = true;
        public int    Generation = -1;

        public readonly List<int> Rows    = [];
        public readonly List<int> Missing = [];
        public          string    Summary        = string.Empty;
        public          string    SummaryTooltip = string.Empty;
        public          string    RowCount       = string.Empty;
        public          string    Notice         = string.Empty;
        public          long      NoticeUntil;
    }

    private readonly GatheringLogView _gatheringLog = new();

    private void DrawGatheringLogTab()
    {
        using var tab = ImRaii.TabItem("採集筆記");
        if (!tab)
            return;

        var view = _gatheringLog;
        if (!EnsureGatheringLogCatalog(view))
        {
            ImGui.TextColored(ImGuiColors.DalamudRed, "讀不到採集筆記資料，詳見 dalamud.log。");
            return;
        }

        view.State!.Refresh();
        if (view.Dirty || view.Generation != view.State.Generation)
            RebuildGatheringLogRows(view);

        DrawGatheringLogHeader(view);
        DrawGatheringLogFilters(view);
        DrawGatheringLogExport(view);
        DrawGatheringLogAchievements(view);
        DrawGatheringLogTable(view);
    }

    private static bool EnsureGatheringLogCatalog(GatheringLogView view)
    {
        if (view.Catalog != null)
            return true;
        if (view.Error != null)
            return false;

        try
        {
            var catalog = GatheringLogCatalog.Build(Dalamud.GameData, GatherBuddy.GameData);
            view.VersionLabels = new string[catalog.ExpansionNames.Count + 1];
            view.VersionLabels[0] = "全部版本";
            for (var i = 0; i < catalog.ExpansionNames.Count; ++i)
                view.VersionLabels[i + 1] = catalog.ExpansionNames[i];

            view.LevelTexts = new string[catalog.Entries.Count];
            for (var i = 0; i < catalog.Entries.Count; ++i)
            {
                var e = catalog.Entries[i];
                view.LevelTexts[i] = e.Stars > 0 ? $"{e.Level}{new string('*', e.Stars)}" : e.Level.ToString();
            }

            view.TargetTexts = new string[catalog.Achievements.Count];
            for (var i = 0; i < catalog.Achievements.Count; ++i)
                view.TargetTexts[i] = $"{catalog.Achievements[i].Target} 種";

            view.State   = new GatheringLogState(catalog);
            view.Catalog = catalog;
            GatherBuddy.Log.Information(
                $"[採集筆記] 目錄 {catalog.Entries.Count} 項、成就 {catalog.Achievements.Count} 個；GBR 未收錄而略過 {catalog.NotInGatherBuddy} 項。");
            return true;
        }
        catch (Exception ex)
        {
            view.Error = ex.Message;
            GatherBuddy.Log.Error($"[採集筆記] 建立目錄失敗：{ex}");
            return false;
        }
    }

    private static void RebuildGatheringLogRows(GatheringLogView view)
    {
        var catalog = view.Catalog!;
        var state   = view.State!;
        view.Dirty      = false;
        view.Generation = state.Generation;
        view.Rows.Clear();
        view.Missing.Clear();

        int minerAll = 0, minerDone = 0, botanistAll = 0, botanistDone = 0, minerOwn = 0, botanistOwn = 0;
        var query = view.Search.Trim();
        for (var i = 0; i < catalog.Entries.Count; ++i)
        {
            var e    = catalog.Entries[i];
            var done = state.Known && state.IsGathered(i);
            if (e.IsAvailableTo(GatheringLogJob.Miner))
            {
                ++minerAll;
                if (done)
                {
                    ++minerDone;
                    if (e.Job == GatheringLogJob.Miner)
                        ++minerOwn;
                }
            }

            if (e.IsAvailableTo(GatheringLogJob.Botanist))
            {
                ++botanistAll;
                if (done)
                {
                    ++botanistDone;
                    if (e.Job == GatheringLogJob.Botanist)
                        ++botanistOwn;
                }
            }

            if (!MatchesGatheringLogFilter(view, e, done, state.Known, query))
                continue;

            view.Rows.Add(i);
            if (state.Known && !done)
                view.Missing.Add(i);
        }

        view.Summary = state.Known
            ? $"採掘師 已登記 {minerDone}/{minerAll}　園藝師 已登記 {botanistDone}/{botanistAll}"
            : string.Empty;
        view.SummaryTooltip = $"含兩職業共用的素材。成就只計專屬素材：採掘師專屬已登記 {minerOwn} 種、園藝師專屬已登記 {botanistOwn} 種。";
        view.RowCount       = $"列出 {view.Rows.Count} 項，其中未登記 {view.Missing.Count} 項";
    }

    private static bool MatchesGatheringLogFilter(GatheringLogView view, GatheringLogEntry e, bool done, bool known, string query)
    {
        if (known && view.Status != 2 && done != (view.Status == 1))
            return false;

        var jobOk = view.Job switch
        {
            1 => e.IsAvailableTo(GatheringLogJob.Miner),
            2 => e.IsAvailableTo(GatheringLogJob.Botanist),
            3 => e.Job == GatheringLogJob.Miner,
            4 => e.Job == GatheringLogJob.Botanist,
            5 => e.Job == GatheringLogJob.Shared,
            _ => true,
        };
        if (!jobOk)
            return false;
        if (view.Version > 0 && e.Expansion != view.Version - 1)
            return false;

        var timeOk = view.Time switch
        {
            1 => e.NodeType == NodeType.Regular,
            2 => e.NodeType is NodeType.Unspoiled or NodeType.Ephemeral or NodeType.Legendary,
            _ => true,
        };
        if (!timeOk)
            return false;
        if (view.Kind > 0 && (int)e.Kind != view.Kind - 1)
            return false;

        return query.Length == 0
         || e.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
         || e.Territory.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static void DrawGatheringLogHeader(GatheringLogView view)
    {
        if (view.State!.Known)
        {
            ImGui.TextUnformatted(view.Summary);
            if (ImGui.IsItemHovered())
                ImGuiEx.SetTooltip(view.SummaryTooltip);
        }
        else
        {
            ImGui.TextColored(ImGuiColors.DalamudOrange, "登記狀態：?（登入角色後才讀得到）");
        }

        ImGuiEx.InfoMarker(GatheringLogHelp);
    }

    private static void DrawGatheringLogFilters(GatheringLogView view)
    {
        var width = 120 * ImGui.GetFontSize() / 16;
        using (ImRaii.Disabled(!view.State!.Known))
        {
            view.Dirty |= GatheringLogCombo("##logStatus", ref view.Status, LogStatusLabels, width);
        }

        ImGui.SameLine();
        view.Dirty |= GatheringLogCombo("##logJob", ref view.Job, LogJobLabels, width);
        ImGui.SameLine();
        view.Dirty |= GatheringLogCombo("##logVersion", ref view.Version, view.VersionLabels, width);
        ImGui.SameLine();
        view.Dirty |= GatheringLogCombo("##logTime", ref view.Time, LogTimeLabels, width);
        ImGui.SameLine();
        view.Dirty |= GatheringLogCombo("##logKind", ref view.Kind, LogKindLabels, width);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(width, ImGui.GetContentRegionAvail().X));
        view.Dirty |= ImGui.InputTextWithHint("##logSearch", "搜尋名稱或地區", ref view.Search, 64);
    }

    private static bool GatheringLogCombo(string id, ref int value, string[] labels, float width)
    {
        if (value < 0 || value >= labels.Length)
            value = 0;

        ImGui.SetNextItemWidth(width);
        if (!ImGui.BeginCombo(id, labels[value]))
            return false;

        var changed = false;
        for (var i = 0; i < labels.Length; ++i)
        {
            if (!ImGui.Selectable(labels[i], i == value) || i == value)
                continue;

            value   = i;
            changed = true;
        }

        ImGui.EndCombo();
        return changed;
    }

    private void DrawGatheringLogExport(GatheringLogView view)
    {
        var canExport = view.State!.Known && view.Missing.Count > 0;
        var reason    = view.State.Known ? "目前列表裡沒有未登記的素材。" : "讀不到登記狀態，分不出哪些素材還沒登記。";
        if (GatheringLogButton("建立自動採集清單", canExport, reason))
            ExportGatheringLog(view, false);
        ImGui.SameLine();
        if (GatheringLogButton("複製清單代碼", canExport, reason))
            ExportGatheringLog(view, true);

        ImGui.SameLine();
        if (Environment.TickCount64 < view.NoticeUntil)
            ImGui.TextColored(ImGuiColors.HealerGreen, view.Notice);
        else
            ImGui.TextDisabled(view.RowCount);
    }

    // 停用中的說明要在 EndDisabled 之後用 AllowWhenDisabled 判斷，否則永遠不出現。
    private static bool GatheringLogButton(string label, bool enabled, string disabledReason)
    {
        bool clicked;
        using (ImRaii.Disabled(!enabled))
        {
            clicked = ImGui.Button(label);
        }

        if (!enabled && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGuiEx.SetTooltip(disabledReason);
        return clicked && enabled;
    }

    private void ExportGatheringLog(GatheringLogView view, bool toClipboard)
    {
        var entries = new List<GatheringLogEntry>(view.Missing.Count);
        foreach (var i in view.Missing)
            entries.Add(view.Catalog!.Entries[i]);

        var list = GatheringLogExport.BuildList(entries, "採集筆記缺漏", $"由採集筆記分頁產生：{entries.Count} 項未登記素材，每項 1 個。",
            out var skipped);
        var skippedText = skipped > 0 ? $"（{skipped} 項自動採集不支援，已略過）" : string.Empty;
        if (list.Items.Count == 0)
        {
            view.Notice = $"沒有可以放進清單的素材{skippedText}";
        }
        else if (toClipboard)
        {
            ImGui.SetClipboardText(GatheringLogExport.ToBase64(list));
            view.Notice = $"已複製 {list.Items.Count} 項的清單代碼{skippedText}";
        }
        else
        {
            _plugin.AutoGatherListsManager.AddList(list);
            view.Notice = $"已建立清單「{list.Name}」，共 {list.Items.Count} 項（預設停用）{skippedText}";
        }

        view.NoticeUntil = Environment.TickCount64 + 4000;
    }

    private static void DrawGatheringLogAchievements(GatheringLogView view)
    {
        var open = ImGui.CollapsingHeader("採集筆記成就");
        ImGuiEx.InfoMarker(GatheringLogAchievementHelp);
        if (!open)
            return;

        var tiers = view.Catalog!.Achievements;
        if (!ImGui.BeginTable("##logAchievements", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
            return;

        ImGui.TableSetupColumn("成就", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("需要登記");
        ImGui.TableSetupColumn("狀態");
        ImGui.TableHeadersRow();
        for (var i = 0; i < tiers.Count; ++i)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(tiers[i].Name);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(view.TargetTexts[i]);
            ImGui.TableNextColumn();
            switch (view.State!.IsAchievementComplete(i))
            {
                case true:
                    ImGui.TextColored(ImGuiColors.HealerGreen, "已完成");
                    break;
                case false:
                    ImGui.TextUnformatted("未完成");
                    break;
                default:
                    ImGui.TextDisabled("?");
                    if (ImGui.IsItemHovered())
                        ImGuiEx.SetTooltip("成就資料還沒載入：在遊戲裡打開一次成就視窗後就讀得到。");
                    break;
            }
        }

        ImGui.EndTable();
    }

    private static void DrawGatheringLogTable(GatheringLogView view)
    {
        var catalog = view.Catalog!;
        var state   = view.State!;
        if (view.Rows.Count == 0)
        {
            ImGui.TextDisabled("沒有符合條件的素材。");
            return;
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerV
          | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.Resizable;
        if (!ImGui.BeginTable("##logItems", 7, flags, ImGui.GetContentRegionAvail()))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("素材", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("等級");
        ImGui.TableSetupColumn("職業");
        ImGui.TableSetupColumn("版本");
        ImGui.TableSetupColumn("類型");
        ImGui.TableSetupColumn("採集點");
        ImGui.TableSetupColumn("狀態");
        ImGui.TableHeadersRow();

        using (var clipper = ImUtf8.ListClipper(view.Rows.Count, ImGui.GetTextLineHeightWithSpacing()))
        {
            while (clipper.Step())
            {
                for (var row = clipper.DisplayStart; row < clipper.DisplayEnd; ++row)
                {
                    if (row < 0 || row >= view.Rows.Count)
                        continue;

                    var index = view.Rows[row];
                    var e     = catalog.Entries[index];
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(e.Name);
                    if (ImGui.IsItemHovered())
                        ImGuiEx.SetTooltip(e.Territory.Length > 0
                            ? $"{e.Name}（道具 {e.ItemId}、筆記 {e.GatheringItemId}）\n{e.Territory}"
                            : $"{e.Name}（道具 {e.ItemId}、筆記 {e.GatheringItemId}）");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(view.LevelTexts[index]);
                    ImGui.TableNextColumn();
                    DrawGatheringLogCell(e.Job switch
                    {
                        GatheringLogJob.Miner    => "採掘師",
                        GatheringLogJob.Botanist => "園藝師",
                        GatheringLogJob.Shared   => "共用",
                        _                        => null,
                    });
                    ImGui.TableNextColumn();
                    DrawGatheringLogCell(e.Expansion >= 0 && e.Expansion + 1 < view.VersionLabels.Length
                        ? view.VersionLabels[e.Expansion + 1]
                        : null);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(LogKindLabels[(int)e.Kind + 1]);
                    ImGui.TableNextColumn();
                    DrawGatheringLogCell(e.NodeType switch
                    {
                        NodeType.Regular   => "常駐",
                        NodeType.Unspoiled => "未知",
                        NodeType.Ephemeral => "限時",
                        NodeType.Legendary => "傳說",
                        _                  => null,
                    });
                    ImGui.TableNextColumn();
                    if (!state.Known)
                        ImGui.TextDisabled("?");
                    else if (state.IsGathered(index))
                        ImGui.TextColored(ImGuiColors.HealerGreen, "已登記");
                    else
                        ImGui.TextColored(ImGuiColors.DalamudOrange, "未登記");
                }
            }
        }

        ImGui.EndTable();
    }

    private static void DrawGatheringLogCell(string? text)
    {
        if (text == null)
            ImGui.TextDisabled("?");
        else
            ImGui.TextUnformatted(text);
    }
}
