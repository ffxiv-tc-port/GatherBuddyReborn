namespace GatherBuddy.Data;

// 只搬靈天氣列舉供魚資料判斷；上游同檔的雲冠群島靈天氣採集點表（UmbralNodeData）
// 依賴上游改寫過的採集點類別，我方沒有，刻意不搬。
internal static class UmbralNodes
{
    public enum UmbralWeatherType : uint
    {
        UmbralFlare = 133,
        UmbralDuststorms = 134,
        UmbralLevin = 135,
        UmbralTempest = 136,
    }
}
