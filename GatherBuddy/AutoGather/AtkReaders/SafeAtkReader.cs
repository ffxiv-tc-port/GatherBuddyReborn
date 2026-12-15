using System;
using ECommons.UIHelpers;

namespace GatherBuddy.AutoGather.AtkReaders;

/// <summary>
/// TC note: several "Gathering"/"GatheringMasterpiece" fields come back as a different AtkValue.Type on TC
/// (Bool-vs-UInt confirmed for ItemSlotReader.Enabled/HasGivingLandBuff). ReadUInt()/ReadBool() throw
/// InvalidCastException by design on a mismatch, which would abort the whole auto-gather tick, so a
/// mismatched uint field degrades to 0 and a mismatched bool field is read again as uint.
/// </summary>
public abstract class SafeAtkReader(nint addon, int beginOffset = 0) : AtkReader(addon, beginOffset)
{
    protected uint SafeReadUInt(int n)
    {
        try
        {
            return ReadUInt(n).GetValueOrDefault();
        }
        catch (InvalidCastException)
        {
            return 0u;
        }
    }

    protected bool SafeReadBool(int n)
    {
        try
        {
            return ReadBool(n).GetValueOrDefault();
        }
        catch (InvalidCastException)
        {
            return ReadUInt(n).GetValueOrDefault() != 0;
        }
    }
}
