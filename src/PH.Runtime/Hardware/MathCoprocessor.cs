namespace PH.Runtime.Hardware;

/// <summary>
/// Nintendo DS ARM9 Hardware 64-bit Divider (0x04000280..0x040002AC)
/// and Hardware Square Root unit (0x040002B0..0x040002BC).
/// </summary>
public sealed class MathCoprocessor
{
    public ushort DivCnt { get; private set; }
    public long DivNumer { get; private set; }
    public long DivDenom { get; private set; }
    public long DivResult { get; private set; }
    public long DivRemResult { get; private set; }

    public ushort SqrtCnt { get; private set; }
    public ulong SqrtParam { get; private set; }
    public uint SqrtResult { get; private set; }

    public void WriteDivCnt(ushort value)
    {
        DivCnt = (ushort)(value & 0x0003);
        RecomputeDiv();
    }

    public void WriteDivNumerLow(uint v) { DivNumer = (DivNumer & ~0xFFFFFFFFL) | v; RecomputeDiv(); }
    public void WriteDivNumerHigh(uint v) { DivNumer = (DivNumer & 0xFFFFFFFFL) | ((long)v << 32); RecomputeDiv(); }
    public void WriteDivDenomLow(uint v) { DivDenom = (DivDenom & ~0xFFFFFFFFL) | v; RecomputeDiv(); }
    public void WriteDivDenomHigh(uint v) { DivDenom = (DivDenom & 0xFFFFFFFFL) | ((long)v << 32); RecomputeDiv(); }

    private void RecomputeDiv()
    {
        int mode = DivCnt & 3;
        long numer = mode == 0 ? (int)DivNumer : DivNumer;
        long denom = mode == 2 ? DivDenom : (int)DivDenom;

        if (denom == 0)
        {
            DivCnt |= 0x4000; // Division by zero flag
            DivResult = numer < 0 ? 1 : -1;
            if (mode == 0) DivResult = (DivResult & 0xFFFFFFFFL) | (numer < 0 ? 0L : -1L << 32);
            DivRemResult = numer;
            return;
        }

        DivCnt &= unchecked((ushort)~0x4000);
        if (numer == long.MinValue && denom == -1)
        {
            DivResult = long.MinValue;
            DivRemResult = 0;
        }
        else if (mode == 0 && (int)numer == int.MinValue && (int)denom == -1)
        {
            DivResult = 0x80000000L;
            DivRemResult = 0;
        }
        else
        {
            DivResult = numer / denom;
            DivRemResult = numer % denom;
        }
    }

    public void WriteSqrtCnt(ushort value)
    {
        SqrtCnt = (ushort)(value & 0x0001);
        RecomputeSqrt();
    }

    public void WriteSqrtParamLow(uint v) { SqrtParam = (SqrtParam & ~0xFFFFFFFFUL) | v; RecomputeSqrt(); }
    public void WriteSqrtParamHigh(uint v) { SqrtParam = (SqrtParam & 0xFFFFFFFFUL) | ((ulong)v << 32); RecomputeSqrt(); }

    private void RecomputeSqrt()
    {
        ulong val = (SqrtCnt & 1) == 0 ? (uint)SqrtParam : SqrtParam;
        ulong res = 0;
        ulong bit = 1UL << 62;
        while (bit > val) bit >>= 2;
        while (bit != 0)
        {
            if (val >= res + bit)
            {
                val -= res + bit;
                res = (res >> 1) + bit;
            }
            else
            {
                res >>= 1;
            }
            bit >>= 2;
        }
        SqrtResult = (uint)res;
    }
}
