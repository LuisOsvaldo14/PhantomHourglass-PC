using PH.Runtime.Memory;

namespace PH.Runtime.Hardware;

/// <summary>
/// Nintendo DS ARM9 Hardware Timers 0..3 (0x04000100..0x0400010F).
/// Used by Nitro SDK OS_InitTick / OS_GetTick / OS_Sleep / Alarms.
/// </summary>
public sealed class TimerController
{
    private readonly ushort[] _reload = new ushort[4];
    private readonly ushort[] _counter = new ushort[4];
    private readonly ushort[] _control = new ushort[4];
    private readonly long[] _subCycles = new long[4];

    private static readonly int[] PrescalerDivisors = [1, 64, 256, 1024];

    public ushort ReadCounter(int index) => _counter[index];
    public ushort ReadControl(int index) => _control[index];

    public void WriteReload(int index, ushort value)
    {
        _reload[index] = value;
    }

    public void WriteControl(int index, ushort value)
    {
        bool wasEnabled = (_control[index] & 0x80) != 0;
        bool nowEnabled = (value & 0x80) != 0;
        _control[index] = value;

        if (!wasEnabled && nowEnabled)
        {
            _counter[index] = _reload[index];
            _subCycles[index] = 0;
        }
    }

    /// <summary>
    /// Advances enabled timers by the given number of 33.5 MHz bus cycles.
    /// </summary>
    public void Tick(long busCycles, NdsBus bus)
    {
        bool prevOverflow = false;
        for (int i = 0; i < 4; i++)
        {
            bool enabled = (_control[i] & 0x80) != 0;
            bool cascade = i > 0 && (_control[i] & 0x04) != 0;

            if (!enabled)
            {
                prevOverflow = false;
                continue;
            }

            long ticks;
            if (cascade)
            {
                ticks = prevOverflow ? 1 : 0;
            }
            else
            {
                int div = PrescalerDivisors[_control[i] & 3];
                _subCycles[i] += busCycles;
                ticks = _subCycles[i] / div;
                _subCycles[i] %= div;
            }

            prevOverflow = false;
            if (ticks <= 0) continue;

            long next = _counter[i] + ticks;
            if (next >= 0x10000)
            {
                prevOverflow = true;
                int period = Math.Max(1, 0x10000 - _reload[i]);
                long rem = (next - 0x10000) % period;
                _counter[i] = (ushort)(_reload[i] + rem);

                if ((_control[i] & 0x40) != 0)
                {
                    bus.RequestInterrupt(1u << (3 + i));
                }
            }
            else
            {
                _counter[i] = (ushort)next;
            }
        }
    }
}
