using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Dalamud.Bindings.ImGui;
using ECommons.LanguageHelpers;

namespace GatherBuddy.Gui;

/// <summary>「設定」頁的搜尋：只決定哪些列與分節要畫，不讀也不寫任何設定值。</summary>
/// <remarks>
/// 只在 <see cref="BeginPage"/>～<see cref="EndPage"/> 之間生效；頁外 <see cref="Row"/> 一律回 true，
/// <see cref="Section"/>／<see cref="Group"/> 就是原本的 CollapsingHeader／TreeNodeEx（同一個標籤、同一個 ID）。
/// 搜尋字只放記憶體、不存檔。詞與每列的比對結果只在輸入改變時重算，每幀只查字典、不配置。
/// 搜尋時分節標題改由第一個符合的列補畫（另一個 ID、一律展開、不能收），使用者原本的開合狀態不動。
/// Section／Group 回 true 時一定要配 EndSection／EndGroup。只在繪製執行緒用。
/// </remarks>
internal static class SettingsSearch
{
    private struct Frame
    {
        public string Label;
        public bool   IsGroup;
        public bool   Searching;
        public float  HeaderX;
        public bool   HeaderDrawn;
    }

    private const int MaxBytes = 128;

    private static readonly byte[] Buffer = new byte[MaxBytes];
    private static string   _lastRaw = string.Empty;
    private static string[] _terms   = [];

    private static readonly Dictionary<(string?, string?, string?, string, string?, string?), bool> Hits = new();
    private static readonly Dictionary<string, string> HeaderLabels = new(StringComparer.Ordinal);
    private static IReadOnlyDictionary<string, string>? _reverse;

    private static Frame[] _frames = new Frame[8];
    private static int     _depth;
    private static bool    _inPage;
    private static int     _visibleRows;

    /// <summary>目前在設定頁裡、而且有輸入搜尋字。</summary>
    public static bool Active
        => _inPage && _terms.Length > 0;

    /// <summary>沒在搜尋，或目前這一節的標題已經畫出來（節尾的空行等只在這時候畫）。</summary>
    public static bool HeaderShown
        => !Active || _depth == 0 || !_frames[_depth - 1].Searching || _frames[_depth - 1].HeaderDrawn;

    /// <summary>搜尋框與清除鈕。放在捲動區外，往下捲也看得到。</summary>
    public static void DrawBox()
    {
        var style      = ImGui.GetStyle();
        var clearLabel = "Clear".Loc();
        var clearWidth = ImGui.CalcTextSize(clearLabel).X + style.FramePadding.X * 2;
        ImGui.SetNextItemWidth(Math.Max(120f * ImGui.GetFontSize() / 16f,
            ImGui.GetContentRegionAvail().X - clearWidth - style.ItemSpacing.X));
        if (ImGui.InputTextWithHint("###GbrSettingsSearch", "Search settings by name or description".Loc(), Buffer))
            Apply(ReadBuffer());
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(("Shows only the settings whose name or description contains the text; "
              + "separate words with spaces to require all of them.\n"
              + "The search text is not saved.").Loc());

        ImGui.SameLine();
        // 不用 ImRaii.Disabled：它每次停用都配一個結束物件，而空字串是常態。
        var empty = _terms.Length == 0;
        if (empty)
            ImGui.BeginDisabled();
        ImGui.PushID("GbrSettingsSearchClear");
        var clear = ImGui.Button(clearLabel);
        ImGui.PopID();
        if (empty)
            ImGui.EndDisabled();

        if (clear)
        {
            Array.Clear(Buffer);
            Apply(string.Empty);
        }
    }

    /// <summary>開始過濾；一定要配 <see cref="EndPage"/>（放 finally）。</summary>
    public static void BeginPage()
    {
        _inPage      = true;
        _depth       = 0;
        _visibleRows = 0;
    }

    public static void EndPage()
    {
        if (Active && _visibleRows == 0)
            ImGui.TextDisabled("No settings match the search.".Loc());

        // 正常流程這裡已經是 0；只有中途擲例外才會剩，照各自的 End 收掉，不留堆疊給後面的人。
        while (_depth > 0)
            Close();
        _inPage = false;
    }

    /// <summary>沒在搜尋時＝<c>ImGui.CollapsingHeader(label)</c>；搜尋時一律回 true，標題等有符合的列才畫。</summary>
    public static bool Section(string label)
    {
        if (!Active)
        {
            if (!ImGui.CollapsingHeader(label))
                return false;

            Push(label, false, false);
            return true;
        }

        Push(label, false, true);
        return true;
    }

    public static void EndSection()
        => Close();

    /// <summary>
    /// 沒在搜尋時＝<c>ImGui.TreeNodeEx(label)</c>；搜尋時一律回 true，標題等有符合的列才畫。
    /// 搜尋時照 TreeNodeEx 展開時的做法縮排並推入同一個 ID，節內各列的 ID 與平常相同。
    /// </summary>
    public static bool Group(string label)
    {
        if (!Active)
        {
            if (!ImGui.TreeNodeEx(label))
                return false;

            Push(label, true, false);
            return true;
        }

        Push(label, true, true);
        ImGui.Indent();
        ImGui.PushID(label);
        return true;
    }

    public static void EndGroup()
        => Close();

    /// <summary>
    /// 一列設定要不要畫；要在這一列推入任何東西之前呼叫。<paramref name="label"/>／<paramref name="help"/> 傳畫面上那份已在地化的字，
    /// <paramref name="more"/> 給同一列裡其他看得到的字。比對時另外帶上英文原文與所在各節的標題。
    /// </summary>
    public static bool Row(string label, string? help = null, string? more = null)
    {
        if (!Active)
            return true;

        var key = (Ancestor(0), Ancestor(1), Ancestor(2), label, help, more);
        if (!Hits.TryGetValue(key, out var hit))
            Hits[key] = hit = Match(label, help, more);
        if (!hit)
            return false;

        _visibleRows++;
        for (var i = 0; i < _depth; ++i)
        {
            if (_frames[i].Searching && !_frames[i].HeaderDrawn)
                DrawHeader(ref _frames[i]);
        }

        return true;
    }

    private static string? Ancestor(int index)
        => index < _depth ? _frames[index].Label : null;

    private static bool Match(string label, string? help, string? more)
    {
        var reverse = _reverse ??= LoadReverse();
        string? ancestors = null;
        for (var i = 0; i < _depth; ++i)
        {
            var title = SettingsSearchText.WithEnglish(_frames[i].Label, reverse);
            ancestors = ancestors == null ? title : ancestors + "\n" + title;
        }

        return SettingsSearchMatch.Matches(_terms, SettingsSearchText.WithEnglish(label, reverse),
            SettingsSearchText.WithEnglish(help, reverse), SettingsSearchText.WithEnglish(more, reverse), ancestors);
    }

    /// <summary>
    /// 第一個符合的列可能在節內更深的縮排裡：標題退回這一節開始時的位置再畫，畫完恢復原縮排。
    /// Leaf＝沒有箭頭、點了也不收；NoTreePushOnOpen＝不推入任何東西，回傳值不用。
    /// </summary>
    private static void DrawHeader(ref Frame frame)
    {
        frame.HeaderDrawn = true;
        var dx = ImGui.GetCursorPosX() - frame.HeaderX;
        if (dx > 0)
            ImGui.Unindent(dx);
        if (frame.IsGroup)
            ImGui.TreeNodeEx(HeaderLabel(frame.Label),
                ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.DefaultOpen);
        else
            ImGui.CollapsingHeader(HeaderLabel(frame.Label), ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.DefaultOpen);
        if (dx > 0)
            ImGui.Indent(dx);
    }

    private static string HeaderLabel(string label)
    {
        // 和平常的標題用不同 ID，搜尋期間不碰使用者記住的開合狀態。
        if (!HeaderLabels.TryGetValue(label, out var cached))
            HeaderLabels[label] = cached = SettingsSearchText.VisiblePart(label) + "###GbrSearch_" + label;
        return cached;
    }

    private static void Push(string label, bool isGroup, bool searching)
    {
        if (_depth == _frames.Length)
            Array.Resize(ref _frames, _depth * 2);
        _frames[_depth++] = new Frame
        {
            Label     = label,
            IsGroup   = isGroup,
            Searching = searching,
            HeaderX   = ImGui.GetCursorPosX(),
        };
    }

    private static void Close()
    {
        if (_depth == 0)
            return;

        var frame = _frames[--_depth];
        _frames[_depth] = default;
        if (!frame.IsGroup)
            return;

        if (frame.Searching)
        {
            ImGui.PopID();
            ImGui.Unindent();
        }
        else
        {
            ImGui.TreePop();
        }
    }

    private static string ReadBuffer()
    {
        var length = Array.IndexOf(Buffer, (byte)0);
        if (length < 0)
            length = Buffer.Length;
        return Encoding.UTF8.GetString(Buffer, 0, length);
    }

    private static void Apply(string raw)
    {
        if (string.Equals(raw, _lastRaw, StringComparison.Ordinal))
            return;

        _lastRaw = raw;
        _terms   = SettingsSearchMatch.Terms(raw);
        Hits.Clear();
    }

    /// <summary>英文原文只能從語言檔反查（ECommons 的對照表不公開）；讀不到就只比對畫面上的字。</summary>
    private static IReadOnlyDictionary<string, string> LoadReverse()
    {
        var language = Localization.CurrentLanguage;
        if (language == null)
            return new Dictionary<string, string>();

        try
        {
            return SettingsSearchText.ParseReverse(File.ReadAllText(Localization.GetLocFileLocation(language), Encoding.UTF8));
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Information($"[SettingsSearch] Could not read the language file, search only matches the displayed text: {ex.Message}");
            return new Dictionary<string, string>();
        }
    }
}
