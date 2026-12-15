using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace GatherBuddy.AutoGather.Helpers;

/// <summary>
/// 每幀路徑的例外記錄節流：同一簽章（例外型別＋第一個堆疊框）第一次記完整內容，之後每 <see cref="SummaryMs"/> 最多一行次數彙總。
/// 純邏輯、不碰遊戲、不改記錄等級；只在 framework 執行緒用。
/// </summary>
public sealed class RepeatedErrorThrottle
{
    public const long SummaryMs = 30_000;

    // 這麼久沒再發生＝當成新的錯誤，再記一次完整內容。
    public const long ForgetMs = 60_000;

    private const int MaxSignatures = 32;

    /// <summary><see cref="Full"/>＝記完整內容；否則 <see cref="RepeatCount"/> 大於 0＝記一行彙總，等於 0＝這次不記。</summary>
    public readonly record struct Verdict(bool Full, int RepeatCount);

    private sealed class Entry
    {
        public long LastSeen;
        public long LastReport;
        public int  Pending;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public Verdict Observe(string signature, long now)
    {
        if (!_entries.TryGetValue(signature, out var e) || now - e.LastSeen > ForgetMs)
        {
            if (e == null && _entries.Count >= MaxSignatures)
                _entries.Clear();
            _entries[signature] = new Entry { LastSeen = now, LastReport = now };
            return new Verdict(true, 0);
        }

        e.LastSeen = now;
        e.Pending++;
        if (now - e.LastReport < SummaryMs)
            return default;

        var count = e.Pending;
        e.Pending    = 0;
        e.LastReport = now;
        return new Verdict(false, count);
    }

    public static string SignatureOf(Exception e)
    {
        var frame  = new StackTrace(e, false).GetFrame(0);
        var method = frame?.GetMethod();
        return $"{e.GetType().FullName}@{method?.DeclaringType?.FullName}.{method?.Name}+{frame?.GetILOffset()}";
    }
}
