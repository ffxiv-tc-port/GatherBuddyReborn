using System;
using System.IO;
using GatherBuddy.AutoGather.Helpers;
using GatherBuddy.Plugin;

namespace GatherBuddy.AutoGather;

// 本檔假設與契約：
// - 交棒記錄檔（只記一個暫用匿名 preset）與「上次沒收尾的 preset」的重試清理；釣魚與刺魚交棒各持一份。
// - 兩份只差記錄檔名、log 前綴、preset 叫法、收尾端點與「目前的交棒還佔著記錄檔」的判斷，由建構參數帶入。
// - 只在框架執行緒用。
public partial class AutoGather
{
    private AnonPresetRecord _autoHookRecord = null!;
    private AnonPresetRecord _autoGigRecord  = null!;

    /// <summary>建構子呼叫：建好兩份記錄，依序讀上次的殘留（釣魚在前）。</summary>
    private void LoadHandoffRecords()
    {
        _autoHookRecord = new AnonPresetRecord(AutoHookRecordFileName, "[AutoHook 交棒]", "暫用 preset",
            (preset, original) => AutoHookHandoff.CleanupPreset(AutoHookPort, preset, original),
            () => _autoHookFishing is { PresetName.Length: > 0 });
        _autoGigRecord = new AnonPresetRecord(AutoGigRecordFileName, "[自動刺魚交棒]", "暫用刺魚 preset",
            (preset, original) => AutoGigHandoff.CleanupPreset(AutoGigPort, preset, original),
            () => _autoGigSession != null);
        _autoHookRecord.Load();
        _autoGigRecord.Load();
    }

    private sealed class AnonPresetRecord
    {
        private readonly string                                   _fileName;
        private readonly string                                   _tag;
        private readonly string                                   _presetWord;
        private readonly string                                   _writeFailedMessage;
        private readonly Func<string, string?, AnonPresetCleanup> _cleanup;
        private readonly Func<bool>                               _sessionHoldsRecord;

        private string? _staleOriginal;
        private long    _retryAtMs;
        private int     _failures;

        public AnonPresetRecord(string fileName, string tag, string presetWord, Func<string, string?, AnonPresetCleanup> cleanup,
            Func<bool> sessionHoldsRecord)
        {
            _fileName           = fileName;
            _tag                = tag;
            _presetWord         = presetWord;
            _writeFailedMessage = $"{tag} 寫入交棒記錄失敗";
            _cleanup            = cleanup;
            _sessionHoldsRecord = sessionHoldsRecord;
        }

        /// <summary>上次沒收尾、還在等刪的暫用 preset；null＝沒有。</summary>
        public string? StalePreset { get; private set; }

        private string FilePath
            => Path.Combine(Dalamud.PluginInterface.ConfigDirectory.FullName, _fileName);

        public void Keep(string preset, string? original)
        {
            StalePreset    = preset;
            _staleOriginal = original;
        }

        public void Load()
        {
            try
            {
                var path = FilePath;
                if (!File.Exists(path))
                    return;

                var text = File.ReadAllText(path);
                if (!AutoHookHandoff.TryParseRecord(text, out var preset, out var original))
                    return;

                Keep(preset, original);
                GatherBuddy.Log.Information($"{_tag} 上次留下{_presetWord}「{preset}」沒有收尾，AutoHook 可用時會刪掉。");
            }
            catch (Exception e)
            {
                GatherBuddy.Log.Warning($"{_tag} 讀取交棒記錄失敗，上次若有殘留的{_presetWord} 不會自動刪除：{e.GetType().Name}: {e.Message}");
            }
        }

        public void Write(string text)
            => ConfigFileSafety.EnqueueWrite(FilePath, text, _writeFailedMessage, s => GatherBuddy.Log.Warning(s));

        public void WriteSession(string preset, string? original)
            => Write(AutoHookHandoff.FormatRecord(preset, original));

        /// <summary>收尾呼叫過刪除（刪到或已不在）就清記錄檔，沒呼叫成就留給殘留重試。</summary>
        public void AfterCleanup(bool deleteCalled, string preset, string? original)
        {
            if (deleteCalled)
                Write(string.Empty);
            else
                Keep(preset, original);
        }

        /// <summary>有殘留才動作；<paramref name="now"/> 為 false 時照重試間隔。連續失敗到上限就放棄並清記錄。</summary>
        public void CleanupStale(bool now)
        {
            if (StalePreset is not { } preset)
                return;

            var tick = Environment.TickCount64;
            if (!now && tick < _retryAtMs)
                return;

            _retryAtMs = tick + AutoHookStaleRetryMs;
            if (!AutoHookPresent())
                return;

            var cleanup = _cleanup(preset, _staleOriginal);
            if (!cleanup.DeleteCalled && ++_failures < AutoHookStaleMaxFailures)
                return;

            var original = _staleOriginal;
            StalePreset    = null;
            _staleOriginal = null;
            _failures      = 0;
            if (!_sessionHoldsRecord())
                Write(string.Empty);

            GatherBuddy.Log.Information(cleanup.DeleteCalled
                ? $"{_tag} 清掉上次殘留的{_presetWord}「{preset}」：{(cleanup.Deleted ? "已刪除" : "已經不在")}"
              + $"{(cleanup.Restored ? $"，已選回「{original}」" : string.Empty)}。"
                : $"{_tag} 連續 {AutoHookStaleMaxFailures} 次刪不掉上次殘留的{_presetWord}「{preset}」，放棄（{cleanup.Error}）；可以在 AutoHook 裡手動刪除。");
        }
    }
}
