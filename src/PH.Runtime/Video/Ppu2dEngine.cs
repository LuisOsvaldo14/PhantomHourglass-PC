using System.Buffers.Binary;
using PH.Runtime.Memory;

namespace PH.Runtime.Video;

/// <summary>
/// Renders Nintendo DS 2D Engine A (Main) and Engine B (Sub) into 256x192 ARGB32 framebuffers.
/// Supports Display Mode 1 (BG0..3 Text/Extended + OAM Sprites), Display Mode 2 (VRAM direct),
/// 3D BG0 compositing hook, and MASTER_BRIGHT fade in/out.
/// </summary>
public sealed class Ppu2dEngine
{
    public const int ScreenWidth = 256;
    public const int ScreenHeight = 192;

    public GraphicsSettings Graphics { get; }
    public bool UseGpuAcceleration { get; set; }
    public uint[] FramebufferA { get; } = new uint[ScreenWidth * ScreenHeight];
    public uint[] FramebufferABack { get; } = new uint[ScreenWidth * ScreenHeight];
    public bool HasEngineABackLayers { get; private set; }
    public uint[] FramebufferB { get; } = new uint[ScreenWidth * ScreenHeight];
    private readonly byte[] _layerBuf = new byte[ScreenWidth * ScreenHeight]; // 0..3=BG0..3, 4=OBJ, 5=Backdrop
    private readonly int[] _objStampBuf = new int[ScreenWidth * ScreenHeight];
    private int _objStampToken;
    private readonly uint[] _gxCapBuf = new uint[ScreenWidth * ScreenHeight];
    private uint[] _gxHdBuf = Array.Empty<uint>();
    public int HdBufferWidth { get; private set; }
    public int HdBufferHeight { get; private set; }
    private long _lastRasterizedSwap = -1;
    private int _lastGfxVersion = -1;
    private bool _hasHdCache;
    public long DisplayCaptureCount { get; private set; }

    public Ppu2dEngine(GraphicsSettings? graphics = null)
    {
        Graphics = graphics ?? new GraphicsSettings();
    }

    public uint[]? GetOrRasterize3d(NdsBus bus)
    {
        if (bus.Gx.LastFramePolygonCount <= 0) return null;
        long curSwap = bus.Gx.SwapBuffersCount;
        int gfxVer = Graphics.Version;
        if (curSwap != _lastRasterizedSwap || gfxVer != _lastGfxVersion)
        {
            // When hardware OpenGL GPU is active, direct gameplay 3D runs on GPU at full window res (720p..1800p),
            // so CPU fallback for DISPCAPCNT/dual-screen only needs ultra-fast 1x (256x192)!
            int scale = UseGpuAcceleration ? 1 : Math.Clamp(Graphics.ResolutionScale, 1, 4);
            if (scale >= 2)
            {
                int hdW = ScreenWidth * scale;
                int hdH = ScreenHeight * scale;
                if (_gxHdBuf.Length < hdW * hdH)
                {
                    _gxHdBuf = new uint[hdW * hdH];
                }
                HdBufferWidth = hdW;
                HdBufferHeight = hdH;
                bus.Gx.RasterizeToBuffer(_gxHdBuf, hdW, hdH, bus.Vram, expandWidescreenAspect: false, gfx: Graphics);
                DownsampleNxN(_gxHdBuf, hdW, hdH, scale, _gxCapBuf);
                _hasHdCache = true;
            }
            else
            {
                HdBufferWidth = ScreenWidth;
                HdBufferHeight = ScreenHeight;
                bus.Gx.RasterizeToBuffer(_gxCapBuf, ScreenWidth, ScreenHeight, bus.Vram, expandWidescreenAspect: false, gfx: Graphics);
                _hasHdCache = false;
            }
            _lastRasterizedSwap = curSwap;
            _lastGfxVersion = gfxVer;
        }
        return _gxCapBuf;
    }

    public uint[]? GetOrRasterize3dHd(NdsBus bus)
    {
        if (Graphics.ResolutionScale < 2) return null;
        if (GetOrRasterize3d(bus) is null) return null;
        return _hasHdCache ? _gxHdBuf : null;
    }

    private static void DownsampleNxN(uint[] src, int srcW, int srcH, int scale, uint[] dst)
    {
        int dstW = ScreenWidth;
        int dstH = ScreenHeight;
        int area = scale * scale;

        if (scale == 2)
        {
            for (int y = 0; y < dstH; y++)
            {
                int sy0 = (y << 1) * srcW;
                int sy1 = sy0 + srcW;
                int dRow = y * dstW;
                for (int x = 0; x < dstW; x++)
                {
                    int sx = x << 1;
                    uint c00 = src[sy0 + sx];
                    uint c10 = src[sy0 + sx + 1];
                    uint c01 = src[sy1 + sx];
                    uint c11 = src[sy1 + sx + 1];
                    uint a = (((c00 >> 24) + (c10 >> 24) + (c01 >> 24) + (c11 >> 24)) >> 2) << 24;
                    uint r = ((((c00 >> 16) & 0xFF) + ((c10 >> 16) & 0xFF) + ((c01 >> 16) & 0xFF) + ((c11 >> 16) & 0xFF)) >> 2) << 16;
                    uint g = ((((c00 >> 8) & 0xFF) + ((c10 >> 8) & 0xFF) + ((c01 >> 8) & 0xFF) + ((c11 >> 8) & 0xFF)) >> 2) << 8;
                    uint b = ((c00 & 0xFF) + (c10 & 0xFF) + (c01 & 0xFF) + (c11 & 0xFF)) >> 2;
                    dst[dRow + x] = a | r | g | b;
                }
            }
            return;
        }

        // General 3x3 (9x SSAA) and 4x4 (16x SSAA) box filter
        for (int y = 0; y < dstH; y++)
        {
            int syBase = y * scale;
            int dRow = y * dstW;
            for (int x = 0; x < dstW; x++)
            {
                int sxBase = x * scale;
                uint sa = 0, sr = 0, sg = 0, sb = 0;
                for (int dy = 0; dy < scale; dy++)
                {
                    int row = (syBase + dy) * srcW + sxBase;
                    for (int dx = 0; dx < scale; dx++)
                    {
                        uint c = src[row + dx];
                        sa += c >> 24;
                        sr += (c >> 16) & 0xFF;
                        sg += (c >> 8) & 0xFF;
                        sb += c & 0xFF;
                    }
                }
                dst[dRow + x] = ((sa / (uint)area) << 24) | ((sr / (uint)area) << 16) | ((sg / (uint)area) << 8) | (sb / (uint)area);
            }
        }
    }

    public void ExecuteDisplayCaptureIfEnabled(NdsBus bus)
    {
        uint capCnt = bus.Read32(0x04000064);
        if ((capCnt & 0x80000000) == 0) return;
        DisplayCaptureCount++;

        int eva = Math.Min(16, (int)(capCnt & 0x1F));
        int evb = Math.Min(16, (int)((capCnt >> 8) & 0x1F));
        int bankIdx = (int)((capCnt >> 16) & 3);
        int writeOfs = (int)(((capCnt >> 18) & 3) * 0x8000);
        int sizeCode = (int)((capCnt >> 20) & 3);
        bool srcA3dOnly = ((capCnt >> 24) & 1) != 0;
        int readOfs = (int)(((capCnt >> 26) & 3) * 0x8000);
        int capSrc = (int)((capCnt >> 29) & 3); // 0=A, 1=B, 2/3=Blend A+B

        (int capW, int capH) = sizeCode switch
        {
            0 => (128, 128),
            1 => (256, 64),
            2 => (256, 128),
            _ => (256, 192)
        };

        byte[] dstBank = bankIdx switch
        {
            0 => bus.Vram.BankA,
            1 => bus.Vram.BankB,
            2 => bus.Vram.BankC,
            _ => bus.Vram.BankD
        };

        uint dispCntA = bus.Read32(0x04000000);
        int srcBBankIdx = (int)((dispCntA >> 18) & 3);
        byte[] srcBBank = srcBBankIdx switch
        {
            0 => bus.Vram.BankA,
            1 => bus.Vram.BankB,
            2 => bus.Vram.BankC,
            _ => bus.Vram.BankD
        };
        int srcBReadOfs = ((dispCntA >> 16) & 3) == 2 ? 0 : readOfs;

        uint[]? srcPixels = null;
        if (capSrc != 1)
        {
            uint[]? gx3d = GetOrRasterize3d(bus);
            if (srcA3dOnly && gx3d is not null)
            {
                srcPixels = gx3d;
            }
            else
            {
                RenderEngine(bus, isEngineB: false, FramebufferA, gx3d, transparent3dBackdrop: false);
                srcPixels = FramebufferA;
            }
        }

        for (int y = 0; y < capH; y++)
        {
            for (int x = 0; x < capW; x++)
            {
                int pixIdx = y * capW + x;
                ushort outBgr;
                if (capSrc == 0)
                {
                    outBgr = ArgbToBgr555(srcPixels![y * ScreenWidth + x]);
                }
                else if (capSrc == 1)
                {
                    int srcPos = (srcBReadOfs + pixIdx * 2) & 0x1FFFE;
                    outBgr = BinaryPrimitives.ReadUInt16LittleEndian(srcBBank.AsSpan(srcPos, 2));
                }
                else
                {
                    // Hardware Blend Source A (eva) + Source B (evb): used for motion blur, warp vortexes & fade trails!
                    uint argbA = srcPixels![y * ScreenWidth + x];
                    int rA = (int)((argbA >> 19) & 0x1F);
                    int gA = (int)((argbA >> 11) & 0x1F);
                    int bA = (int)((argbA >> 3) & 0x1F);
                    bool aA = (argbA >> 24) != 0;

                    int srcPos = (srcBReadOfs + pixIdx * 2) & 0x1FFFE;
                    ushort bgrB = BinaryPrimitives.ReadUInt16LittleEndian(srcBBank.AsSpan(srcPos, 2));
                    int rB = bgrB & 0x1F;
                    int gB = (bgrB >> 5) & 0x1F;
                    int bB = (bgrB >> 10) & 0x1F;
                    bool aB = (bgrB & 0x8000) != 0;

                    int r = Math.Min(31, ((aA ? rA * eva : 0) + (aB ? rB * evb : 0)) >> 4);
                    int g = Math.Min(31, ((aA ? gA * eva : 0) + (aB ? gB * evb : 0)) >> 4);
                    int b = Math.Min(31, ((aA ? bA * eva : 0) + (aB ? bB * evb : 0)) >> 4);
                    uint aBit = ((aA && eva > 0) || (aB && evb > 0)) ? 0x8000u : 0u;
                    outBgr = (ushort)(aBit | ((uint)b << 10) | ((uint)g << 5) | (uint)r);
                }

                int dstPos = (writeOfs + pixIdx * 2) & 0x1FFFE;
                BinaryPrimitives.WriteUInt16LittleEndian(dstBank.AsSpan(dstPos, 2), outBgr);
            }
        }

        // Notify GPU texture cache so any 3D texture reading this capture bank immediately refreshes!
        bus.Vram.NotifyTextureModified();

        // Hardware clears bit 31 (Capture Enable) once VBlank capture completes!
        bus.Write32(0x04000064, capCnt & ~0x80000000u);
    }

    public static ushort ArgbToBgr555(uint argb)
    {
        uint r = (argb >> 19) & 0x1F;
        uint g = (argb >> 11) & 0x1F;
        uint b = (argb >> 3) & 0x1F;
        uint a = (argb >> 24) != 0 ? 0x8000u : 0u;
        return (ushort)(a | (b << 10) | (g << 5) | r);
    }

    public void RenderBothScreens(NdsBus bus, uint[]? gx3dLayer256x192 = null, bool transparent3dBackdropOnA = false)
    {
        RenderEngine(bus, isEngineB: false, FramebufferA, gx3dLayer256x192, transparent3dBackdropOnA);
        RenderEngine(bus, isEngineB: true, FramebufferB, null, false);
    }

    private void RenderEngine(NdsBus bus, bool isEngineB, uint[] fb, uint[]? gx3dLayer, bool transparent3dBackdrop)
    {
        uint ioBase = isEngineB ? 0x04001000u : 0x04000000u;
        uint dispCnt = bus.Read32(ioBase + 0x00);
        uint dispMode = (dispCnt >> 16) & 3;

        // Mode 0: Display off (white)
        if (dispMode == 0)
        {
            Array.Fill(fb, 0xFFFFFFFFu);
            ApplyMasterBright(bus, ioBase, fb);
            return;
        }

        // Mode 2 (Engine A only): Direct VRAM display from Bank A..D
        if (!isEngineB && dispMode == 2)
        {
            int bankIdx = (int)((dispCnt >> 18) & 3);
            uint bankOff = (uint)(bankIdx * 128 * 1024);
            for (int i = 0; i < ScreenWidth * ScreenHeight; i++)
            {
                ushort bgr = bus.Vram.ReadLcdc16(bankOff + (uint)(i * 2));
                fb[i] = Bgr555ToArgb(bgr);
            }
            ApplyMasterBright(bus, ioBase, fb);
            return;
        }

        // Backdrop color (Palette RAM entry 0) - transparent if compositing 2D HUD over GPU 3D!
        int plttBase = isEngineB ? 0x400 : 0x000;
        ushort backdropBgr = BinaryPrimitives.ReadUInt16LittleEndian(bus.PaletteRam.AsSpan(plttBase, 2));
        uint backdrop = transparent3dBackdrop ? 0x00000000u : Bgr555ToArgb(backdropBgr);
        Array.Fill(fb, backdrop);
        Array.Fill(_layerBuf, (byte)5); // 5 = Backdrop

        ushort bldCnt = bus.Read16(ioBase + 0x50);
        int bldMode = (bldCnt >> 6) & 3;
        ushort bldAlpha = bus.Read16(ioBase + 0x52);
        int bldEva = Math.Min(16, bldAlpha & 0x1F);
        int bldEvb = Math.Min(16, (bldAlpha >> 8) & 0x1F);

        uint bgMode = dispCnt & 7;
        bool enable3d = !isEngineB && (dispCnt & 0x0008) != 0;
        bool useExtBgPltt = (dispCnt & 0x40000000) != 0;
        uint charBaseGlobal = isEngineB ? 0u : (((dispCnt >> 24) & 7) * 0x10000u);
        uint scrBaseGlobal = isEngineB ? 0u : (((dispCnt >> 27) & 7) * 0x10000u);

        int bg0Prio = (!isEngineB && transparent3dBackdrop) ? (bus.Read16(ioBase + 0x08) & 3) : -1;
        if (!isEngineB)
        {
            HasEngineABackLayers = false;
            if (transparent3dBackdrop)
            {
                Array.Fill(FramebufferABack, Bgr555ToArgb(backdropBgr));
            }
        }

        // Render layers back-to-front by priority (3 -> 0)
        for (int prio = 3; prio >= 0; prio--)
        {
            bool isBackOf3d = !isEngineB && transparent3dBackdrop && prio > bg0Prio;
            uint[] targetFb = isBackOf3d ? FramebufferABack : fb;

            for (int bg = 3; bg >= 0; bg--)
            {
                if ((dispCnt & (1u << (8 + bg))) == 0) continue;

                ushort bgCnt = bus.Read16(ioBase + 0x08 + (uint)(bg * 2));
                if ((bgCnt & 3) != prio) continue;

                if (bg == 0 && enable3d && gx3dLayer is not null)
                {
                    Composite3dLayer(fb, gx3dLayer, _layerBuf);
                    continue;
                }

                if (isBackOf3d) HasEngineABackLayers = true;

                bool bgAlphaBlend = bldMode == 1 && ((bldCnt & (1 << bg)) != 0);
                // Determine BG type by BG mode (0..5): Text, 8-bit Affine, or Extended/Bitmap!
                bool isExtended = (bg == 3 && bgMode is 3 or 4 or 5) || (bg == 2 && bgMode == 5);
                bool isAffine = (bg == 3 && bgMode is 1 or 2) || (bg == 2 && bgMode is 2 or 4);
                if (isExtended)
                {
                    RenderExtendedBg(bus, isEngineB, ioBase, bg, bgCnt, charBaseGlobal, scrBaseGlobal, useExtBgPltt, targetFb, bgAlphaBlend, bldCnt, bldEva, bldEvb, transparent3dBackdrop && !isBackOf3d);
                }
                else if (isAffine)
                {
                    RenderAffineBg(bus, isEngineB, ioBase, bg, bgCnt, charBaseGlobal, scrBaseGlobal, plttBase, targetFb, bgAlphaBlend, bldCnt, bldEva, bldEvb, transparent3dBackdrop && !isBackOf3d);
                }
                else
                {
                    RenderTextBg(bus, isEngineB, ioBase, bg, bgCnt, charBaseGlobal, scrBaseGlobal, plttBase, useExtBgPltt, targetFb, bgAlphaBlend, bldCnt, bldEva, bldEvb, transparent3dBackdrop && !isBackOf3d);
                }
            }

            if ((dispCnt & (1u << 12)) != 0)
            {
                RenderSprites(bus, isEngineB, ioBase, dispCnt, prio, plttBase + 0x200, targetFb);
            }
        }

        ApplyColorEffects(bus, ioBase, fb, _layerBuf);
        if (!transparent3dBackdrop)
        {
            ApplyMasterBright(bus, ioBase, fb);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void WriteBgPixel(uint[] fb, int idx, byte bgLayer, uint argb, bool alphaBlend, ushort bldCnt, int eva, int evb, bool overGpu3d)
    {
        if (alphaBlend)
        {
            uint dst = fb[idx];
            if (overGpu3d && (dst >> 24) == 0)
            {
                // Transparent 3D backdrop underneath: if BG0 (bit 8) is a Target 2 layer, encode alpha for OpenGL!
                if ((bldCnt & 0x0100) != 0)
                {
                    uint a8 = (uint)(eva * 255 / 16);
                    fb[idx] = (a8 << 24) | (argb & 0x00FFFFFFu);
                    _layerBuf[idx] = bgLayer;
                    return;
                }
            }
            else
            {
                byte dstLayer = _layerBuf[idx];
                if ((bldCnt & (1 << (8 + dstLayer))) != 0)
                {
                    int r = Math.Min(255, (((int)((argb >> 16) & 0xFF) * eva) + ((int)((dst >> 16) & 0xFF) * evb)) >> 4);
                    int g = Math.Min(255, (((int)((argb >> 8) & 0xFF) * eva) + ((int)((dst >> 8) & 0xFF) * evb)) >> 4);
                    int b = Math.Min(255, (((int)(argb & 0xFF) * eva) + ((int)(dst & 0xFF) * evb)) >> 4);
                    fb[idx] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
                    _layerBuf[idx] = bgLayer;
                    return;
                }
            }
        }
        fb[idx] = argb;
        _layerBuf[idx] = bgLayer;
    }

    private void RenderTextBg(
        NdsBus bus,
        bool isEngineB,
        uint ioBase,
        int bg,
        ushort bgCnt,
        uint charBaseGlobal,
        uint scrBaseGlobal,
        int plttBase,
        bool useExtPltt,
        uint[] fb,
        bool alphaBlend,
        ushort bldCnt,
        int eva,
        int evb,
        bool overGpu3d)
    {
        uint charBase = charBaseGlobal + (uint)(((bgCnt >> 2) & 0xF) * 0x4000);
        uint scrBase = scrBaseGlobal + (uint)(((bgCnt >> 8) & 0x1F) * 0x800);
        bool is8bpp = (bgCnt & 0x80) != 0;
        int sizeCode = (bgCnt >> 14) & 3;
        int mapW = (sizeCode & 1) != 0 ? 512 : 256;
        int mapH = (sizeCode & 2) != 0 ? 512 : 256;

        int hOfs = bus.Read16(ioBase + 0x10 + (uint)(bg * 4)) & 0x1FF;
        int vOfs = bus.Read16(ioBase + 0x12 + (uint)(bg * 4)) & 0x1FF;

        int extSlot = (bg <= 1 && (bgCnt & 0x2000) != 0) ? bg + 2 : bg;

        for (int y = 0; y < ScreenHeight; y++)
        {
            int sy = (y + vOfs) & (mapH - 1);
            int tileY = sy >> 3;
            int fineY = sy & 7;
            int rowOff = y * ScreenWidth;

            for (int x = 0; x < ScreenWidth; x++)
            {
                int sx = (x + hOfs) & (mapW - 1);
                int tileX = sx >> 3;
                int fineX = sx & 7;

                int screenBlock = 0;
                if (tileX >= 32) { screenBlock += 1; tileX -= 32; }
                if (tileY >= 32) { screenBlock += (mapW == 512 ? 2 : 1); tileY -= 32; }

                uint mapAddr = scrBase + (uint)(screenBlock * 0x800 + (tileY * 32 + tileX) * 2);
                ushort entry = isEngineB ? bus.Vram.ReadBgB16(mapAddr) : bus.Vram.ReadBgA16(mapAddr);

                int tileNum = entry & 0x3FF;
                bool hFlip = (entry & 0x400) != 0;
                bool vFlip = (entry & 0x800) != 0;
                int palNum = (entry >> 12) & 0xF;

                int px = hFlip ? 7 - fineX : fineX;
                int py = vFlip ? 7 - fineY : fineY;

                int colorIdx;
                if (is8bpp)
                {
                    uint tileAddr = charBase + (uint)(tileNum * 64 + py * 8 + px);
                    colorIdx = isEngineB ? bus.Vram.ReadBgB8(tileAddr) : bus.Vram.ReadBgA8(tileAddr);
                }
                else
                {
                    uint tileAddr = charBase + (uint)(tileNum * 32 + py * 4 + (px >> 1));
                    byte b = isEngineB ? bus.Vram.ReadBgB8(tileAddr) : bus.Vram.ReadBgA8(tileAddr);
                    colorIdx = (px & 1) == 0 ? (b & 0xF) : (b >> 4);
                }

                if (colorIdx == 0) continue;

                ushort bgr;
                if (is8bpp && useExtPltt)
                {
                    bgr = bus.Vram.ReadBgExtPltt16(isEngineB, extSlot, palNum, colorIdx);
                }
                else
                {
                    int idx = is8bpp ? colorIdx : (palNum * 16 + colorIdx);
                    bgr = BinaryPrimitives.ReadUInt16LittleEndian(bus.PaletteRam.AsSpan(plttBase + idx * 2, 2));
                }

                WriteBgPixel(fb, rowOff + x, (byte)bg, Bgr555ToArgb(bgr), alphaBlend, bldCnt, eva, evb, overGpu3d);
            }
        }
    }

    private void RenderAffineBg(
        NdsBus bus,
        bool isEngineB,
        uint ioBase,
        int bg,
        ushort bgCnt,
        uint charBaseGlobal,
        uint scrBaseGlobal,
        int plttBase,
        uint[] fb,
        bool alphaBlend,
        ushort bldCnt,
        int eva,
        int evb,
        bool overGpu3d)
    {
        uint charBase = charBaseGlobal + (uint)(((bgCnt >> 2) & 0xF) * 0x4000);
        uint scrBase = scrBaseGlobal + (uint)(((bgCnt >> 8) & 0x1F) * 0x800);
        int sizeCode = (bgCnt >> 14) & 3;
        bool wrap = (bgCnt & 0x2000) != 0;
        int mapSize = 128 << sizeCode; // 128, 256, 512, 1024
        int tilesPerRow = mapSize >> 3;

        uint affBase = ioBase + (bg == 2 ? 0x20u : 0x30u);
        short pa = (short)bus.Read16(affBase + 0x00);
        short pb = (short)bus.Read16(affBase + 0x02);
        short pc = (short)bus.Read16(affBase + 0x04);
        short pd = (short)bus.Read16(affBase + 0x06);
        int refX = ((int)bus.Read32(affBase + 0x08) << 4) >> 4;
        int refY = ((int)bus.Read32(affBase + 0x0C) << 4) >> 4;
        if (pa == 0 && pb == 0 && pc == 0 && pd == 0) { pa = 256; pd = 256; }

        for (int y = 0; y < ScreenHeight; y++)
        {
            int rowOff = y * ScreenWidth;
            int curX = refX + pb * y;
            int curY = refY + pd * y;

            for (int x = 0; x < ScreenWidth; x++)
            {
                int sx = curX >> 8;
                int sy = curY >> 8;
                curX += pa;
                curY += pc;

                if (wrap)
                {
                    sx &= mapSize - 1;
                    sy &= mapSize - 1;
                }
                else if ((uint)sx >= (uint)mapSize || (uint)sy >= (uint)mapSize)
                {
                    continue;
                }

                uint mapAddr = scrBase + (uint)((sy >> 3) * tilesPerRow + (sx >> 3));
                int tileNum = isEngineB ? bus.Vram.ReadBgB8(mapAddr) : bus.Vram.ReadBgA8(mapAddr);
                uint tileAddr = charBase + (uint)(tileNum * 64 + (sy & 7) * 8 + (sx & 7));
                int colorIdx = isEngineB ? bus.Vram.ReadBgB8(tileAddr) : bus.Vram.ReadBgA8(tileAddr);
                if (colorIdx == 0) continue;

                ushort bgr = BinaryPrimitives.ReadUInt16LittleEndian(bus.PaletteRam.AsSpan(plttBase + colorIdx * 2, 2));
                WriteBgPixel(fb, rowOff + x, (byte)bg, Bgr555ToArgb(bgr), alphaBlend, bldCnt, eva, evb, overGpu3d);
            }
        }
    }

    private void RenderExtendedBg(
        NdsBus bus,
        bool isEngineB,
        uint ioBase,
        int bg,
        ushort bgCnt,
        uint charBaseGlobal,
        uint scrBaseGlobal,
        bool useExtPltt,
        uint[] fb,
        bool alphaBlend,
        ushort bldCnt,
        int eva,
        int evb,
        bool overGpu3d)
    {
        bool isBitmap = (bgCnt & 0x80) != 0;
        int plttBase = isEngineB ? 0x400 : 0x000;
        int sizeCode = (bgCnt >> 14) & 3;
        bool wrap = (bgCnt & 0x2000) != 0;

        // Affine parameters for BG2 (io+0x20) or BG3 (io+0x30)
        uint affBase = ioBase + (bg == 2 ? 0x20u : 0x30u);
        short pa = (short)bus.Read16(affBase + 0x00);
        short pb = (short)bus.Read16(affBase + 0x02);
        short pc = (short)bus.Read16(affBase + 0x04);
        short pd = (short)bus.Read16(affBase + 0x06);
        int refX = (int)bus.Read32(affBase + 0x08);
        int refY = (int)bus.Read32(affBase + 0x0C);
        // Sign-extend 28-bit reference point
        refX = (refX << 4) >> 4;
        refY = (refY << 4) >> 4;
        if (pa == 0 && pb == 0 && pc == 0 && pd == 0) { pa = 256; pd = 256; } // Identity fallback

        if (!isBitmap)
        {
            // Extended 16-bit Affine Tilemap (256-color tiles, H/V flip, 16 Extended Palettes)
            uint charBase = charBaseGlobal + (uint)(((bgCnt >> 2) & 0xF) * 0x4000);
            uint scrBase = scrBaseGlobal + (uint)(((bgCnt >> 8) & 0x1F) * 0x800);
            int mapSize = 128 << sizeCode; // 128, 256, 512, 1024
            int tilesPerRow = mapSize >> 3;

            for (int y = 0; y < ScreenHeight; y++)
            {
                int rowOff = y * ScreenWidth;
                int curX = refX + pb * y;
                int curY = refY + pd * y;

                for (int x = 0; x < ScreenWidth; x++)
                {
                    int sx = curX >> 8;
                    int sy = curY >> 8;
                    curX += pa;
                    curY += pc;

                    if (wrap)
                    {
                        sx &= mapSize - 1;
                        sy &= mapSize - 1;
                    }
                    else if ((uint)sx >= (uint)mapSize || (uint)sy >= (uint)mapSize)
                    {
                        continue;
                    }

                    int tileX = sx >> 3;
                    int tileY = sy >> 3;
                    int fineX = sx & 7;
                    int fineY = sy & 7;

                    uint mapAddr = scrBase + (uint)((tileY * tilesPerRow + tileX) * 2);
                    ushort entry = isEngineB ? bus.Vram.ReadBgB16(mapAddr) : bus.Vram.ReadBgA16(mapAddr);

                    int tileNum = entry & 0x3FF;
                    bool hFlip = (entry & 0x400) != 0;
                    bool vFlip = (entry & 0x800) != 0;
                    int palNum = (entry >> 12) & 0xF;

                    int px = hFlip ? 7 - fineX : fineX;
                    int py = vFlip ? 7 - fineY : fineY;

                    uint tileAddr = charBase + (uint)(tileNum * 64 + py * 8 + px);
                    int colorIdx = isEngineB ? bus.Vram.ReadBgB8(tileAddr) : bus.Vram.ReadBgA8(tileAddr);
                    if (colorIdx == 0) continue;

                    ushort bgr = useExtPltt
                        ? bus.Vram.ReadBgExtPltt16(isEngineB, bg, palNum, colorIdx)
                        : BinaryPrimitives.ReadUInt16LittleEndian(bus.PaletteRam.AsSpan(plttBase + colorIdx * 2, 2));
                    WriteBgPixel(fb, rowOff + x, (byte)bg, Bgr555ToArgb(bgr), alphaBlend, bldCnt, eva, evb, overGpu3d);
                }
            }
            return;
        }

        // Direct 16-bit bitmap or 256-color bitmap (common for NintendoLogo & Map2D!)
        bool isDirect16 = (bgCnt & 0x04) != 0;
        uint baseOff = (uint)(((bgCnt >> 8) & 0x1F) * 0x4000);
        (int bmpW, int bmpH) = sizeCode switch
        {
            0 => (128, 128),
            1 => (256, 256),
            2 => (512, 256),
            _ => (512, 512)
        };

        for (int y = 0; y < ScreenHeight; y++)
        {
            int rowOff = y * ScreenWidth;
            int curX = refX + pb * y;
            int curY = refY + pd * y;

            for (int x = 0; x < ScreenWidth; x++)
            {
                int sx = curX >> 8;
                int sy = curY >> 8;
                curX += pa;
                curY += pc;

                if (wrap)
                {
                    sx &= bmpW - 1;
                    sy &= bmpH - 1;
                }
                else if ((uint)sx >= (uint)bmpW || (uint)sy >= (uint)bmpH)
                {
                    continue;
                }

                if (isDirect16)
                {
                    uint addr = baseOff + (uint)((sy * bmpW + sx) * 2);
                    ushort bgr = isEngineB ? bus.Vram.ReadBgB16(addr) : bus.Vram.ReadBgA16(addr);
                    if ((bgr & 0x8000) == 0) continue; // Bit 15 = alpha on NDS direct bitmaps
                    WriteBgPixel(fb, rowOff + x, (byte)bg, Bgr555ToArgb(bgr), alphaBlend, bldCnt, eva, evb, overGpu3d);
                }
                else
                {
                    uint addr = baseOff + (uint)(sy * bmpW + sx);
                    byte idx = isEngineB ? bus.Vram.ReadBgB8(addr) : bus.Vram.ReadBgA8(addr);
                    if (idx == 0) continue;
                    ushort bgr = BinaryPrimitives.ReadUInt16LittleEndian(bus.PaletteRam.AsSpan(plttBase + idx * 2, 2));
                    WriteBgPixel(fb, rowOff + x, (byte)bg, Bgr555ToArgb(bgr), alphaBlend, bldCnt, eva, evb, overGpu3d);
                }
            }
        }
    }

    private void RenderSprites(NdsBus bus, bool isEngineB, uint ioBase, uint dispCnt, int prio, int objPlttBase, uint[] fb)
    {
        int oamBase = isEngineB ? 0x400 : 0x000;
        bool mapping1D = (dispCnt & 0x10) != 0;
        int tileBoundaryShift = mapping1D ? (int)((dispCnt >> 20) & 3) : 0;
        int tileStep = 32 << tileBoundaryShift;

        ushort bldAlpha = bus.Read16(ioBase + 0x52);
        int eva = Math.Min(16, bldAlpha & 0x1F);
        int evb = Math.Min(16, (bldAlpha >> 8) & 0x1F);

        if (++_objStampToken == int.MaxValue) { Array.Clear(_objStampBuf); _objStampToken = 1; }
        int objToken = _objStampToken;
        // Iterate front-to-back (OAM 0 -> 127) with per-pixel stamp so overlapping semi-transparent
        // sprites at the same priority (like dialog boxes!) NEVER double-blend with each other!
        for (int i = 0; i < 128; i++)
        {
            int off = oamBase + i * 8;
            ushort attr0 = BinaryPrimitives.ReadUInt16LittleEndian(bus.Oam.AsSpan(off, 2));
            ushort attr1 = BinaryPrimitives.ReadUInt16LittleEndian(bus.Oam.AsSpan(off + 2, 2));
            ushort attr2 = BinaryPrimitives.ReadUInt16LittleEndian(bus.Oam.AsSpan(off + 4, 2));

            int objMode = (attr0 >> 8) & 3;
            if (objMode == 2) continue; // Disabled
            if (((attr2 >> 10) & 3) != prio) continue;

            int gfxMode = (attr0 >> 10) & 3;
            if (gfxMode == 2) continue; // OBJ Window mask (not a visible sprite!)

            int shape = (attr0 >> 14) & 3;
            int size = (attr1 >> 14) & 3;
            (int w, int h) = GetSpriteDimensions(shape, size);
            if (w == 0) continue;

            int y = attr0 & 0xFF;
            if (y >= 192) y -= 256;
            int x = attr1 & 0x1FF;
            if (x >= 256) x -= 512;

            bool isAffine = (objMode & 1) != 0;
            bool isDouble = objMode == 3;
            int bw = isDouble ? w * 2 : w;
            int bh = isDouble ? h * 2 : h;

            short pa = 256, pb = 0, pc = 0, pd = 256;
            if (isAffine)
            {
                int affIdx = (attr1 >> 9) & 0x1F;
                int affBase = oamBase + affIdx * 32;
                pa = (short)BinaryPrimitives.ReadUInt16LittleEndian(bus.Oam.AsSpan(affBase + 0x06, 2));
                pb = (short)BinaryPrimitives.ReadUInt16LittleEndian(bus.Oam.AsSpan(affBase + 0x0E, 2));
                pc = (short)BinaryPrimitives.ReadUInt16LittleEndian(bus.Oam.AsSpan(affBase + 0x16, 2));
                pd = (short)BinaryPrimitives.ReadUInt16LittleEndian(bus.Oam.AsSpan(affBase + 0x1E, 2));
            }

            bool is8bpp = (attr0 & 0x2000) != 0;
            bool hFlip = !isAffine && (attr1 & 0x1000) != 0;
            bool vFlip = !isAffine && (attr1 & 0x2000) != 0;
            int baseTile = attr2 & 0x3FF;
            int palNum = (attr2 >> 12) & 0xF;

            bool isBitmapObj = gfxMode == 3;
            if (isBitmapObj && palNum == 0) continue; // Bitmap OBJ alpha == 0 -> invisible

            bool bmp1D = (dispCnt & 0x40) != 0;
            int bmpStride = (dispCnt & 0x20) != 0 ? 256 : 128;
            int bmp1DBoundary = (dispCnt & 0x400000) != 0 ? 256 : 128;
            int bTileX = bmpStride == 256 ? (baseTile & 0x1F) : (baseTile & 0xF);
            int bTileY = bmpStride == 256 ? (baseTile >> 5) : (baseTile >> 4);

            int halfBw = bw >> 1;
            int halfBh = bh >> 1;
            int halfW = w >> 1;
            int halfH = h >> 1;

            // Determine sprite alpha (0..255): Bitmap OBJ uses palNum (1..15 -> alpha 1..15/15); Semi-transparent OBJ uses BLDALPHA eva
            int spriteAlpha = 255;
            if (isBitmapObj && palNum < 15) spriteAlpha = (palNum + 1) * 255 / 16;
            else if (gfxMode == 1) spriteAlpha = eva * 255 / 16;

            for (int sy = 0; sy < bh; sy++)
            {
                int dy = y + sy;
                if ((uint)dy >= ScreenHeight) continue;
                int rowOff = dy * ScreenWidth;
                int relY = sy - halfBh;

                for (int sx = 0; sx < bw; sx++)
                {
                    int dx = x + sx;
                    if ((uint)dx >= ScreenWidth) continue;

                    int px, py;
                    if (isAffine)
                    {
                        int relX = sx - halfBw;
                        px = ((pa * relX + pb * relY) >> 8) + halfW;
                        py = ((pc * relX + pd * relY) >> 8) + halfH;
                        if ((uint)px >= (uint)w || (uint)py >= (uint)h) continue;
                    }
                    else
                    {
                        px = hFlip ? w - 1 - sx : sx;
                        py = vFlip ? h - 1 - sy : sy;
                    }

                    uint argb;
                    if (isBitmapObj)
                    {
                        uint addr = bmp1D
                            ? (uint)(baseTile * bmp1DBoundary + (py * w + px) * 2)
                            : (uint)(((bTileY * 8 + py) * bmpStride + (bTileX * 8 + px)) * 2);
                        ushort bgr = isEngineB ? bus.Vram.ReadObjB16(addr) : bus.Vram.ReadObjA16(addr);
                        if ((bgr & 0x8000) == 0) continue;
                        argb = Bgr555ToArgb(bgr);
                    }
                    else
                    {
                        int tx = px >> 3;
                        int ty = py >> 3;
                        int fx = px & 7;
                        int fy = py & 7;

                        int colorIdx;
                        if (is8bpp)
                        {
                            uint tileByte = mapping1D
                                ? (uint)(baseTile * tileStep + (ty * (w >> 3) + tx) * 64)
                                : (uint)((baseTile & ~1) * 32 + ty * 1024 + tx * 64);
                            uint addr = tileByte + (uint)(fy * 8 + fx);
                            colorIdx = isEngineB ? bus.Vram.ReadObjB8(addr) : bus.Vram.ReadObjA8(addr);
                        }
                        else
                        {
                            uint tileByte = mapping1D
                                ? (uint)(baseTile * tileStep + (ty * (w >> 3) + tx) * 32)
                                : (uint)(baseTile * 32 + ty * 1024 + tx * 32);
                            uint addr = tileByte + (uint)(fy * 4 + (fx >> 1));
                            byte b = isEngineB ? bus.Vram.ReadObjB8(addr) : bus.Vram.ReadObjA8(addr);
                            colorIdx = (fx & 1) == 0 ? (b & 0xF) : (b >> 4);
                        }

                        if (colorIdx == 0) continue;
                        ushort bgr;
                        if (is8bpp && (dispCnt & 0x80000000) != 0)
                        {
                            bgr = bus.Vram.ReadObjExtPltt16(isEngineB, palNum, colorIdx);
                        }
                        else
                        {
                            int idx = is8bpp ? colorIdx : (palNum * 16 + colorIdx);
                            bgr = BinaryPrimitives.ReadUInt16LittleEndian(bus.PaletteRam.AsSpan(objPlttBase + idx * 2, 2));
                        }
                        argb = Bgr555ToArgb(bgr);
                    }

                    int dstIdx = rowOff + dx;
                    if (_objStampBuf[dstIdx] == objToken) continue;
                    _objStampBuf[dstIdx] = objToken;

                    if (spriteAlpha >= 250)
                    {
                        fb[dstIdx] = argb;
                        _layerBuf[dstIdx] = 4;
                    }
                    else if (spriteAlpha > 0)
                    {
                        uint dst = fb[dstIdx];
                        if ((dst >> 24) == 0)
                        {
                            // Transparent 3D backdrop underneath: store alpha for Win32GameWindow to blend over HD 3D!
                            fb[dstIdx] = ((uint)spriteAlpha << 24) | (argb & 0x00FFFFFFu);
                            _layerBuf[dstIdx] = 4;
                        }
                        else
                        {
                            int a = spriteAlpha;
                            int invA = gfxMode == 1 ? (evb * 255 / 16) : (255 - a);
                            int r = Math.Min(255, (((int)((argb >> 16) & 0xFF) * a) + ((int)((dst >> 16) & 0xFF) * invA)) >> 8);
                            int g = Math.Min(255, (((int)((argb >> 8) & 0xFF) * a) + ((int)((dst >> 8) & 0xFF) * invA)) >> 8);
                            int b = Math.Min(255, (((int)(argb & 0xFF) * a) + ((int)(dst & 0xFF) * invA)) >> 8);
                            fb[dstIdx] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
                            _layerBuf[dstIdx] = 4;
                        }
                    }
                }
            }
        }
    }

    private static void ApplyColorEffects(NdsBus bus, uint ioBase, uint[] fb, byte[] layerBuf)
    {
        ushort bldCnt = bus.Read16(ioBase + 0x50);
        int mode = (bldCnt >> 6) & 3;
        if (mode is not (2 or 3)) return; // Brightness inc/dec

        int target1 = bldCnt & 0x3F;
        if (target1 == 0) return;
        int evy = Math.Min(16, bus.Read16(ioBase + 0x54) & 0x1F);
        if (evy == 0) return;

        for (int i = 0; i < fb.Length; i++)
        {
            uint c = fb[i];
            uint a = c & 0xFF000000u;
            if (a == 0) continue;
            if ((target1 & (1 << layerBuf[i])) == 0) continue;
            int r = (int)((c >> 16) & 0xFF);
            int g = (int)((c >> 8) & 0xFF);
            int b = (int)(c & 0xFF);
            if (mode == 2)
            {
                r += ((255 - r) * evy) >> 4;
                g += ((255 - g) * evy) >> 4;
                b += ((255 - b) * evy) >> 4;
            }
            else
            {
                r -= (r * evy) >> 4;
                g -= (g * evy) >> 4;
                b -= (b * evy) >> 4;
            }
            fb[i] = a | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
        }
    }

    private static void Composite3dLayer(uint[] fb, uint[] gx3d, byte[] layerBuf)
    {
        for (int i = 0; i < fb.Length; i++)
        {
            uint px = gx3d[i];
            if ((px & 0xFF000000) != 0)
            {
                fb[i] = px;
                layerBuf[i] = 0; // BG0 = 3D!
            }
        }
    }

    public static void ApplyMasterBright(NdsBus bus, uint ioBase, uint[] fb)
    {
        ushort mb = bus.Read16(ioBase + 0x6C);
        int mode = (mb >> 14) & 3;
        int factor = Math.Min(16, mb & 0x1F);
        if (mode == 0 || mode == 3 || factor == 0) return;

        for (int i = 0; i < fb.Length; i++)
        {
            uint c = fb[i];
            int r = (int)((c >> 16) & 0xFF);
            int g = (int)((c >> 8) & 0xFF);
            int b = (int)(c & 0xFF);

            if (mode == 1) // Increase (fade to white)
            {
                r += ((255 - r) * factor) >> 4;
                g += ((255 - g) * factor) >> 4;
                b += ((255 - b) * factor) >> 4;
            }
            else if (mode == 2) // Decrease (fade to black)
            {
                r -= (r * factor) >> 4;
                g -= (g * factor) >> 4;
                b -= (b * factor) >> 4;
            }

            fb[i] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
        }
    }

    private static (int W, int H) GetSpriteDimensions(int shape, int size) => (shape, size) switch
    {
        (0, 0) => (8, 8), (0, 1) => (16, 16), (0, 2) => (32, 32), (0, 3) => (64, 64),
        (1, 0) => (16, 8), (1, 1) => (32, 8), (1, 2) => (32, 16), (1, 3) => (64, 32),
        (2, 0) => (8, 16), (2, 1) => (8, 32), (2, 2) => (16, 32), (2, 3) => (32, 64),
        _ => (0, 0)
    };

    public static readonly uint[] Bgr555Lut = BuildBgr555Lut();

    private static uint[] BuildBgr555Lut()
    {
        var lut = new uint[32768];
        for (int bgr = 0; bgr < 32768; bgr++)
        {
            uint r = (uint)(((bgr & 0x1F) * 255) / 31);
            uint g = (uint)((((bgr >> 5) & 0x1F) * 255) / 31);
            uint b = (uint)((((bgr >> 10) & 0x1F) * 255) / 31);
            lut[bgr] = 0xFF000000u | (r << 16) | (g << 8) | b;
        }
        return lut;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static uint Bgr555ToArgb(ushort bgr) => Bgr555Lut[bgr & 0x7FFF];
}
