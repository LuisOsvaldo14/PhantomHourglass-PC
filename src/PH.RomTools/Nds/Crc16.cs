namespace PH.RomTools.Nds;

/// <summary>
/// Nintendo DS CRC-16 (CRC-16/MODBUS: polynomial 0xA001, initial value 0xFFFF, no final XOR).
/// Used for header CRC, Nintendo logo CRC, and secure area CRC.
/// </summary>
public static class Crc16
{
    public static ushort Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                if ((crc & 1) != 0)
                {
                    crc = (crc >> 1) ^ 0xA001;
                }
                else
                {
                    crc >>= 1;
                }
            }
        }
        return (ushort)crc;
    }
}
