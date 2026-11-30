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
    public const string           RemoteFishRecordsFileName = "GatherBuddy.CustomInfo.fish_records.json";
    internal     List<FishRecord> RemoteRecords             = [];

    private readonly Random _random = new();
    public (Vector3 Position, Angle Rotation)? GetPositionForFishingSpot(FishingSpot spot)
    {
        var allValidRecords = RemoteRecords.Union(Records).Where(r => r.FishingSpot == spot && r.PositionDataValid);
        if (!allValidRecords.Any())
            return null;

        var random = _random.Next(0, allValidRecords.Count());
        var selectedRecord = allValidRecords.ElementAt(random);
        return (selectedRecord.Position, selectedRecord.RotationAngle);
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
                RemoteRecords.Add(fishRecord);
            }
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Error($"Could not read fish record file {FishRecordFileName}:\n{e}");
        }
    }
}
