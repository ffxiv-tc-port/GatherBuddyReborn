using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using GatherBuddy.Classes;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OtterGui;
using Functions = GatherBuddy.Plugin.Functions;

namespace GatherBuddy.AutoGather.Lists;

public partial class AutoGatherListsManager : IDisposable
{
    public event Action? ActiveItemsChanged;

    private const string FileName         = "auto_gather_lists.json";
    private const string FileNameFallback = "gather_window.json";

    private readonly List<AutoGatherList>                   _lists         = [];
    private readonly List<(Gatherable Item, uint Quantity)> _activeItems   = [];
    private readonly List<(Gatherable Item, uint Quantity)> _fallbackItems = [];
    private readonly List<(Fish Fish, uint Quantity)>       _activeFish    = [];
    private readonly List<JToken>                           _unreadable    = [];
    private          bool                                   _saveBlocked;

    // 唯讀外殼只包一次：它是底下那個 List 的即時檢視，每次讀屬性都重包只是多配置一個物件。
    public ReadOnlyCollection<AutoGatherList> Lists { get; }

    public ReadOnlyCollection<(Gatherable Item, uint Quantity)> ActiveItems { get; }

    public ReadOnlyCollection<(Gatherable Item, uint Quantity)> FallbackItems { get; }

    public ReadOnlyCollection<(Fish Fish, uint Quantity)> ActiveFish { get; }

    public AutoGatherListsManager()
    {
        Lists         = _lists.AsReadOnly();
        ActiveItems   = _activeItems.AsReadOnly();
        FallbackItems = _fallbackItems.AsReadOnly();
        ActiveFish    = _activeFish.AsReadOnly();
    }

    public void Dispose()
    { }

    public void SetActiveItems()
    {
        _activeItems.Clear();
        _activeFish.Clear();
        _fallbackItems.Clear();
        var items = _lists
            .Where(l => l.Enabled)
            .SelectMany(l => l.Items.Select(i => (Item: i, Quantity: l.QuantityOf(i), l.Fallback, ItemEnabled: l.IsItemEnabled(i))))
            .Where(i => i.ItemEnabled)
            .GroupBy(i => (i.Item, i.Fallback))
            .Select(x => (x.Key.Item, Quantity: (uint)Math.Min(x.Sum(g => g.Quantity), uint.MaxValue), x.Key.Fallback));

        foreach (var (item, quantity, fallback) in items)
        {
            if (item is Fish fish)
            {
                _activeFish.Add((fish, quantity));
            }

            if (item is Gatherable gatherable)
            {
                if (fallback)
                {
                    _fallbackItems.Add((gatherable, quantity));
                }
                else
                {
                    _activeItems.Add((gatherable, quantity));
                }
            }
        }

        ActiveItemsChanged?.Invoke();
    }

    public void Save()
    {
        if (_saveBlocked)
            return;

        var file = Functions.ObtainSaveFile(FileName);
        if (file == null)
            return;

        try
        {
            var text = SerializeLists();
            Functions.WriteSaveFile(file, text, "Error serializing auto-gather lists data");
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Error($"Error serializing auto-gather lists data:\n{e}");
        }
    }

    // 讀不懂的清單原文接在陣列尾端照寫：之後的版本讀得懂時就會回來。
    private string SerializeLists()
    {
        var configs = _lists.Select(p => new AutoGatherList.Config(p));
        if (_unreadable.Count == 0)
            return JsonConvert.SerializeObject(configs, Formatting.Indented);

        var array = JArray.FromObject(configs);
        foreach (var token in _unreadable)
            array.Add(token.DeepClone());
        return array.ToString(Formatting.Indented);
    }

    /// <summary>逐份解析存檔內容。Changed＝讀進來的清單有道具被略過、修正或遷移，要寫回；讀不懂的清單不算。</summary>
    /// <remarks>一份清單讀不懂只略過那一份，原文放進 Unreadable；整份不是 JSON 陣列才擲例外。</remarks>
    internal sealed record ParsedLists(List<AutoGatherList> Lists, List<JToken> Unreadable, List<string> Problems, bool Changed);

    internal static ParsedLists ParseLists(string text)
    {
        // 不讓 JToken 把像日期的清單名稱轉成 DateTime（寫回時格式會變）。
        using var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None };
        if (JToken.ReadFrom(reader) is not JArray array)
            throw new JsonSerializationException("最外層不是清單陣列");

        var lists      = new List<AutoGatherList>(array.Count);
        var unreadable = new List<JToken>();
        var problems   = new List<string>();
        var changed    = false;
        for (var i = 0; i < array.Count; ++i)
        {
            try
            {
                changed |= AutoGatherList.FromConfig(array[i].ToObject<AutoGatherList.Config>(), out var list);
                lists.Add(list);
            }
            catch (Exception e)
            {
                unreadable.Add(array[i]);
                problems.Add($"第 {i + 1} 份「{ListNameOf(array[i])}」（{e.GetType().Name}: {e.Message}）");
            }
        }

        return new ParsedLists(lists, unreadable, problems, changed);
    }

    private static string ListNameOf(JToken token)
        => token is JObject obj && obj["Name"] is JValue { Type: JTokenType.String } name ? (string)name! : "?";

    public static AutoGatherListsManager Load()
    {
        var ret    = new AutoGatherListsManager();
        var file   = Functions.ObtainSaveFile(FileName);
        var change = false;
        if (file is not { Exists: true })
        {
            file = Functions.ObtainSaveFile(FileNameFallback);
            if (file is not { Exists: true })
            {
                ret.Save();
                return ret;
            }

            change = true;
        }

        // 從舊檔名遷移時寫回的是新檔名、不會覆寫那個舊檔（它屬於採集視窗），所以讀壞或部分載入都不必備份。
        var fromFallback = change;
        try
        {
            var text   = File.ReadAllText(file.FullName);
            var parsed = ParseLists(text);
            ret._lists.AddRange(parsed.Lists);
            ret._unreadable.AddRange(parsed.Unreadable);
            change |= parsed.Changed;

            if (parsed.Problems.Count > 0)
            {
                GatherBuddy.Log.Information($"[設定] {file.Name}：{parsed.Problems.Count} 份清單讀不進來，這次略過、不顯示；"
                  + $"原內容留在存檔裡，存檔時照原樣寫回。{string.Join("；", parsed.Problems)}");
                Communicator.PrintError($"[GatherBuddy Reborn] 自動採集清單有 {parsed.Problems.Count} 份讀不進來，這次先不顯示："
                  + $"{string.Join("、", parsed.Unreadable.Select(t => $"「{ListNameOf(t)}」"))}。原內容仍保留在存檔裡，不會被刪掉。");
            }

            if (change)
            {
                if (!fromFallback)
                    Functions.BackupBeforeRewriteSaveFile(file, text, ret.SerializeLists, "載入時有清單項目被略過或修正",
                        "這次會用讀進來的結果立即覆寫原檔。");
                ret.Save();
            }
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Error($"Error deserializing auto gather lists:\n{e}");
            if (fromFallback)
            {
                Communicator.PrintError($"[GatherBuddy Reborn] Auto gather lists failed to load and have been reset.");
                ret.Save();
            }
            else
            {
                // 刻意不立即寫回：原檔留著，修好後的版本還讀得回來；備份不成就整個載入期間都不寫它。
                var backup = Functions.BackupUnreadableSaveFile(file, e, "這次不寫回；之後新增或修改清單時才會用當時的清單整份覆寫原檔。");
                ret._saveBlocked = backup == null;
                Communicator.PrintError(backup == null
                    ? "[GatherBuddy Reborn] 自動採集清單整份讀不進來，這次以空白清單啟動；備份原檔失敗，所以這次載入期間不會寫入清單存檔（這段期間新增或修改的清單重開後不會保留）。"
                    : $"[GatherBuddy Reborn] 自動採集清單整份讀不進來，這次以空白清單啟動；原檔沒有被覆寫，並已備份為 {backup}。");
            }
        }

        ret.SetActiveItems();
        return ret;
    }
}
