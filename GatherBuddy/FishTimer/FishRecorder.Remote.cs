using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using ECommons.MathHelpers;
using GatherBuddy.Classes;
using GatherBuddy.Models;
using Lumina.Data.Parsing;
using Newtonsoft.Json;

namespace GatherBuddy.FishTimer;

public partial class FishRecorder
{
    public const string RemoteFishRecordsFileName = "GatherBuddy.CustomInfo.fish_records.json";

    // 內嵌紀錄唯一的用途是站位：載入時只留「釣場 id → 有效站位（檔內順序）」，整份紀錄不常駐。
    internal readonly Dictionary<uint, List<FishStation>> RemoteStations = [];

    /// <summary>一筆可站的釣魚位置；<see cref="FromLocal"/>＝取自本機紀錄（否則是內嵌紀錄）。</summary>
    public readonly record struct FishStation(Vector3 Position, Angle Rotation, bool FromLocal);

    private readonly Random            _random   = new();
    private readonly List<FishStation> _stations = [];

    // 內嵌在前、本機在後，只收有站位的紀錄。重用同一份清單 ⇒ 只在框架執行緒呼叫，結果用完即丟。
    private List<FishStation> CollectStations(FishingSpot spot)
    {
        _stations.Clear();
        var id = spot.Id;
        if (RemoteStations.TryGetValue(id, out var remote))
            _stations.AddRange(remote);

        foreach (var r in Records)
        {
            if (r.FishingSpotId == id && r.PositionDataValid)
                _stations.Add(new FishStation(r.Position, r.RotationAngle, true));
        }

        return _stations;
    }

    /// <summary>從內嵌與本機紀錄裡均勻隨機挑一筆站位；沒有就回 null。</summary>
    public FishStation? GetPositionForFishingSpot(FishingSpot spot)
    {
        var all = CollectStations(spot);
        return all.Count == 0 ? null : all[_random.Next(all.Count)];
    }

    /// <summary>
    /// 挑離 <paramref name="from"/> 最近、且離每個 <paramref name="excluded"/> 都至少 <paramref name="excludeRadius"/> 米、
    /// 離 <paramref name="avoid"/> 至少 <paramref name="minDistance"/> 米的站位。
    /// 沒有夠遠的時改回離 <paramref name="avoid"/> 最遠的那筆（<c>MetMinDistance</c>＝false）；全被排除才回 null。
    /// </summary>
    public (FishStation Station, bool MetMinDistance)? GetNearestPositionForFishingSpot(FishingSpot spot, Vector3 from,
        IReadOnlyList<Vector3> excluded, float excludeRadius, Vector3 avoid, float minDistance)
    {
        FishStation? nearest = null, farthest = null;
        float nearestDist = float.MaxValue, farthestAvoid = -1;
        foreach (var s in CollectStations(spot))
        {
            var skip = false;
            foreach (var e in excluded)
            {
                if (Vector3.Distance(e, s.Position) < excludeRadius)
                {
                    skip = true;
                    break;
                }
            }

            if (skip)
                continue;

            var avoidDist = Vector3.Distance(s.Position, avoid);
            if (avoidDist > farthestAvoid)
            {
                farthestAvoid = avoidDist;
                farthest      = s;
            }

            var d = Vector3.Distance(s.Position, from);
            if (avoidDist >= minDistance && d < nearestDist)
            {
                nearestDist = d;
                nearest     = s;
            }
        }

        if (nearest.HasValue)
            return (nearest.Value, true);
        return farthest.HasValue ? (farthest.Value, false) : null;
    }

    // 刻意不把 RemoteRecords 寫進設定資料夾：這份只讀內嵌資源，不下載也不上傳。
    private void LoadRemoteFile()
    {
        try
        {
            var embeddedResource = typeof(FishRecorder).Assembly.GetManifestResourceStream(RemoteFishRecordsFileName);
            if (embeddedResource == null)
                throw new FileNotFoundException($"Could not find embedded resource {RemoteFishRecordsFileName}");
            // 等同 JsonConvert.DeserializeObject（同預設設定、檢查多餘內容），直接讀串流：這份內嵌資料約 5 MB，先讀成字串要多配置約 20 MB。
            using var reader     = new StreamReader(embeddedResource);
            using var json       = new JsonTextReader(reader);
            var       serializer = JsonSerializer.CreateDefault();
            serializer.CheckAdditionalContent = true;
            var records = serializer.Deserialize<List<SimpleFishRecord>>(json);
            if (records == null)
                throw new JsonException("Could not deserialize remote fish records.");

            foreach (var record in records)
            {
                var fishRecord = FishRecord.FromSimpleRecord(record);
                if (!fishRecord.PositionDataValid)
                    continue;

                if (!RemoteStations.TryGetValue(fishRecord.FishingSpotId, out var list))
                    RemoteStations[fishRecord.FishingSpotId] = list = [];
                list.Add(new FishStation(fishRecord.Position, fishRecord.RotationAngle, false));
            }
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Error($"Could not read fish record file {FishRecordFileName}:\n{e}");
        }
    }
}
