namespace GatherBuddy.Plugin;

/// <summary>右鍵選單仍寫死的位移：CS 沒有對應欄位，改版時要人工對（其餘已改讀 CS 欄位）。</summary>
public static class Offsets
{
    // AgentContext（右鍵選單 args.AgentPtr）上的選單種類：1＝地點、4＝道具。
    public const int GatheringNoteContextDiscriminator = 0x38;

    // AgentChatLog.ContextItemId 之後 8 bytes 的 uint，等於 3 時 ContextItemId 才是道具。
    public const int ChatLogContextKindFromItemId = 8;
}
