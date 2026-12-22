using System.Buffers.Binary;

namespace PH.RomTools.Nds;

public sealed record BlzFooterInfo(
    int CompressedRegionSize,
    int FooterSize,
    int ExtraSize,
    int UncompressedPrefixLength,
    int DecompressedLength);

/// <summary>
/// Implements Nintendo DS Backward LZ77 (BLZ / Nitro SDK MIi_UncompressBackward) decompression
/// used by arm9.bin and compressed ARM9 overlays.
/// </summary>
public static class BlzDecompressor
{
    public static BlzFooterInfo ReadFooter(ReadOnlySpan<byte> data, int compressedEndOffset)
    {
        if (compressedEndOffset < 8 || compressedEndOffset > data.Length)
        {
            throw new InvalidDataException(
                $"Invalid BLZ stream end offset 0x{compressedEndOffset:X} for buffer of length 0x{data.Length:X}.");
        }

        uint topAndBottom = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(compressedEndOffset - 8, 4));
        uint extraSizeU32 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(compressedEndOffset - 4, 4));

        int compressedRegionSize = (int)(topAndBottom & 0x00FFFFFF);
        int footerSize = (int)(topAndBottom >> 24);
        int extraSize = checked((int)extraSizeU32);

        if (footerSize < 8 || footerSize > compressedRegionSize || compressedRegionSize > compressedEndOffset)
        {
            throw new InvalidDataException(
                $"Invalid BLZ footer: regionSize=0x{compressedRegionSize:X}, footerSize=0x{footerSize:X}, endOffset=0x{compressedEndOffset:X}.");
        }

        int prefixLen = compressedEndOffset - compressedRegionSize;
        int decompressedLen = checked(compressedEndOffset + extraSize);
        return new BlzFooterInfo(compressedRegionSize, footerSize, extraSize, prefixLen, decompressedLen);
    }

    /// <summary>
    /// Decompresses a standalone BLZ-compressed buffer (such as a compressed NDS overlay).
    /// </summary>
    public static byte[] Decompress(ReadOnlySpan<byte> compressedData)
    {
        return DecompressCore(compressedData, compressedData.Length, out _);
    }

    /// <summary>
    /// Decompresses arm9.bin using its Nitro SDK ModuleParams.
    /// If arm9.bin is not compressed, returns a verbatim copy.
    /// </summary>
    public static byte[] DecompressArm9(
        ReadOnlySpan<byte> arm9Raw,
        uint arm9RamAddress,
        Arm9ModuleParams? moduleParams,
        out BlzFooterInfo? footerInfo)
    {
        if (moduleParams is null || !moduleParams.IsArm9Compressed)
        {
            footerInfo = null;
            return arm9Raw.ToArray();
        }

        long compressedEndLong = moduleParams.CompressedStaticEnd - (long)arm9RamAddress;
        if (compressedEndLong < 8 || compressedEndLong > arm9Raw.Length)
        {
            throw new InvalidDataException(
                $"ModuleParams.CompressedStaticEnd (0x{moduleParams.CompressedStaticEnd:X8}) maps to invalid offset 0x{compressedEndLong:X} within arm9.bin (size 0x{arm9Raw.Length:X}).");
        }

        int compressedEnd = (int)compressedEndLong;
        byte[] decompressed = DecompressCore(arm9Raw, compressedEnd, out footerInfo);

        // Preserve any trailing bytes that existed past CompressedStaticEnd (rare, usually 0 bytes).
        int trailingBytes = arm9Raw.Length - compressedEnd;
        if (trailingBytes > 0)
        {
            byte[] combined = new byte[decompressed.Length + trailingBytes];
            Buffer.BlockCopy(decompressed, 0, combined, 0, decompressed.Length);
            arm9Raw.Slice(compressedEnd, trailingBytes).CopyTo(combined.AsSpan(decompressed.Length));
            decompressed = combined;
        }

        // Clear CompressedStaticEnd in the decompressed ModuleParams (matching Nitro SDK crt0 behavior).
        int compEndFieldOffset = moduleParams.ParamsOffsetInArm9 + 0x14;
        if (compEndFieldOffset >= 0 && compEndFieldOffset + 4 <= decompressed.Length)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(decompressed.AsSpan(compEndFieldOffset, 4), 0);
        }

        return decompressed;
    }

    private static byte[] DecompressCore(ReadOnlySpan<byte> data, int compressedEndOffset, out BlzFooterInfo footer)
    {
        footer = ReadFooter(data, compressedEndOffset);

        int bufferTop = footer.UncompressedPrefixLength;
        int src = compressedEndOffset - footer.FooterSize;
        int dst = footer.DecompressedLength;

        byte[] output = new byte[dst];

        // Copy the uncompressed prefix verbatim (e.g., arm9 secure area / crt0 / ModuleParams).
        if (bufferTop > 0)
        {
            data.Slice(0, bufferTop).CopyTo(output);
        }

        while (src > bufferTop)
        {
            byte flags = data[--src];
            for (int bit = 0; bit < 8; bit++)
            {
                if (src <= bufferTop)
                {
                    break;
                }

                if ((flags & 0x80) == 0)
                {
                    if (dst <= bufferTop)
                    {
                        throw new InvalidDataException("BLZ decompression underflowed destination buffer on literal byte.");
                    }
                    output[--dst] = data[--src];
                }
                else
                {
                    if (src < bufferTop + 2)
                    {
                        throw new InvalidDataException("BLZ stream truncated while reading back-reference pair.");
                    }

                    byte b1 = data[--src];
                    byte b2 = data[--src];

                    int length = ((b1 >> 4) & 0x0F) + 3;
                    int displacement = (((b1 & 0x0F) << 8) | b2) + 3;

                    if (dst - length < bufferTop)
                    {
                        throw new InvalidDataException(
                            $"BLZ back-reference underflow: dst=0x{dst:X}, len={length}, bufferTop=0x{bufferTop:X}.");
                    }

                    for (int j = 0; j < length; j++)
                    {
                        dst--;
                        int copyFrom = dst + displacement;
                        if (copyFrom >= output.Length)
                        {
                            throw new InvalidDataException(
                                $"BLZ back-reference out of bounds: copyFrom=0x{copyFrom:X}, outputLen=0x{output.Length:X}.");
                        }
                        output[dst] = output[copyFrom];
                    }
                }

                flags <<= 1;
            }
        }

        if (dst != bufferTop)
        {
            throw new InvalidDataException(
                $"BLZ decompression integrity check failed: final dst=0x{dst:X} != expected bufferTop=0x{bufferTop:X}.");
        }

        return output;
    }
}
