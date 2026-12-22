using System.Numerics;
using PH.Runtime.Memory;
using PH.Runtime.Video;

namespace PH.Runtime.Hardware;

/// <summary>
/// Full Nintendo DS 3D Geometry Engine (GXFIFO 0x04000400..0x040006A3) + Textured Widescreen Rasterizer.
/// Implements:
/// - Packed & direct GXFIFO commands, full matrix stacks + CLIPMTX/VECMTX/POS/VEC hardware query registers
/// - VTX_16, VTX_10, VTX_XY, VTX_XZ, VTX_YZ, VTX_DIFF, TEXCOORD (with TexMtx modes 0..3), NORMAL + 4-light Gouraud shading
/// - Hardware-accurate NDS texture formats 1..7 (A3I5, 4-color, 16-color, 256-color, 4x4 Compressed Texel, A5I3, Direct 16-bit)
/// - Perspective-correct UV/color interpolation, backface culling, alpha test/blending, and 16:9 widescreen aspect expansion!
/// </summary>
public sealed class GxCommandLog
{
    public long TotalCommandWrites { get; private set; }
    public long SwapBuffersCount { get; private set; }
    public int LastFramePolygonCount { get; private set; }

    // GXFIFO unpacking state
    private uint _packedCmds;
    private int _packedCount;
    private byte _curCmd;
    private int _paramsNeeded;
    private int _paramsGot;
    private readonly uint[] _paramBuf = new uint[32];

    // GXSTAT & Hardware Test Results
    private uint _gxStatIrqMode;
    private bool _boxTestPassed = true;
    private readonly int[] _posResult = new int[4];
    private readonly short[] _vecResult = new short[3];

    // Matrix stacks
    private int _mtxMode; // 0=Proj, 1=Pos, 2=Pos+Dir, 3=Tex
    private Matrix4x4 _projMtx = Matrix4x4.Identity;
    private Matrix4x4 _posMtx = Matrix4x4.Identity;
    private Matrix4x4 _dirMtx = Matrix4x4.Identity;
    private Matrix4x4 _texMtx = Matrix4x4.Identity;
    private Matrix4x4 _clipMtx = Matrix4x4.Identity;
    private bool _clipMtxDirty = true;

    private readonly Stack<Matrix4x4> _projStack = new();
    private readonly Stack<Matrix4x4> _texStack = new();
    private readonly Matrix4x4[] _posStack = new Matrix4x4[32];
    private readonly Matrix4x4[] _dirStack = new Matrix4x4[32];
    private int _posStackPtr;

    // Material & Lighting state
    private Vector3 _diffuse = Vector3.One;
    private Vector3 _ambient = Vector3.Zero;
    private Vector3 _specular = Vector3.Zero;
    private Vector3 _emission = Vector3.Zero;
    private bool _useShininessTable;
    private readonly byte[] _shininessTable = new byte[128];
    private readonly Vector3[] _lightDir = new Vector3[4];
    private readonly Vector3[] _lightColor = new Vector3[4];
    private readonly Vector3[] _toonTable = new Vector3[32];
    private ushort _disp3dCnt = 0x000D; // TexEnable + AlphaTest + AlphaBlend default
    private bool _highlightShading;
    private byte _alphaTestRef;

    // Hardware 3D Fog state (0x04000358..0x0400037F + DISP3DCNT bits 6..11)
    private uint _fogColor;
    private ushort _fogOffset;
    private readonly byte[] _fogTable = new byte[32];

    // Hardware 3D Viewport (0x60 VIEWPORT)
    private int _vpX1 = 0, _vpY1 = 0, _vpX2 = 255, _vpY2 = 191;
    private int _renderedVpX1 = 0, _renderedVpY1 = 0, _renderedVpX2 = 255, _renderedVpY2 = 191;

    // Primitive assembly
    private int _primType = -1; // 0=Tri, 1=Quad, 2=TriStrip, 3=QuadStrip
    private Vector3 _curVtx;
    private float _rawS, _rawT;
    private float _curU, _curV;
    private Vector3 _curColor = Vector3.One;
    private uint _pendingPolyAttr = 0x001F00C0; // Alpha=31, Front+Back
    private uint _activePolyAttr = 0x001F00C0;
    private uint _curTexParam;
    private uint _curPlttBase;
    private readonly List<SubmittedVertex> _primVerts = new(128);
    private readonly List<SubmittedTriangle> _buildingTris = new(4096);
    private List<SubmittedTriangle> _renderedTris = new();
    private bool _useWBuffer;

    // Reusable depth buffer, translucent polygon-ID buffer (NDS hardware self-overdraw rejection!), pre-projected triangle buffer, and tiny 1/4-res bloom buffers
    private float[] _depthBuf = Array.Empty<float>();
    private byte[] _transPolyIdBuf = Array.Empty<byte>();
    private ProjectedTri[] _projBuf = new ProjectedTri[4096];
    private int[] _bloomR = Array.Empty<int>();
    private int[] _bloomG = Array.Empty<int>();
    private int[] _bloomB = Array.Empty<int>();
    private int[] _bloomTmpR = Array.Empty<int>();
    private int[] _bloomTmpG = Array.Empty<int>();
    private int[] _bloomTmpB = Array.Empty<int>();

    private struct ProjectedTri
    {
        public float Sx0, Sy0, Sz0, Sx1, Sy1, Sz1, Sx2, Sy2, Sz2;
        public float InvWA, InvWB, InvWC;
        public float UA, VA, UB, VB, UC, VC;
        public float RA, GA, BA, RB, GB, BB, RC, GC, BC;
        public float E0Dx, E0Dy, E1Dx, E1Dy, InvArea;
        public int MinX, MaxX, MinY, MaxY;
        public uint TexParam, PlttBase, PolyAttr;
        public int PolyAlpha5;
        public bool IsTranslucent;
    }

    public record struct SubmittedVertex(Vector4 ClipPos, float R, float G, float B, float U, float V);
    public record struct SubmittedTriangle(SubmittedVertex A, SubmittedVertex B, SubmittedVertex C, uint TexParam, uint PlttBase, uint PolyAttr);

    public IReadOnlyList<SubmittedTriangle> RenderedTriangles => _renderedTris;
    public ReadOnlySpan<Vector3> ToonTable => _toonTable;
    public ushort Disp3dCnt => _disp3dCnt;
    public bool HighlightShading => _highlightShading;
    public bool TextureMappingEnabled => (_disp3dCnt & 0x0001) != 0;
    public bool AlphaTestEnabled => (_disp3dCnt & 0x0004) != 0;
    public bool AlphaBlendEnabled => (_disp3dCnt & 0x0008) != 0;
    public bool FogEnabled => (_disp3dCnt & 0x0080) != 0;
    public bool FogAlphaOnly => (_disp3dCnt & 0x0040) != 0;
    public int FogShift => (_disp3dCnt >> 8) & 0xF;
    public uint FogColor => _fogColor;
    public ushort FogOffset => _fogOffset;
    public ReadOnlySpan<byte> FogTable => _fogTable;
    public byte AlphaTestRef => _alphaTestRef;
    public bool UseWBuffer => _useWBuffer;
    public (int X1, int Y1, int X2, int Y2) RenderedViewport => (_renderedVpX1, _renderedVpY1, _renderedVpX2, _renderedVpY2);
    public float CameraZoom { get; set; } = 1.0f;
    public uint ClearColor { get; set; } = 0x00000000;

    public void WriteDisp3dCnt(ushort value)
    {
        _disp3dCnt = value;
        _highlightShading = (value & 0x0002) != 0;
    }

    public void WriteAlphaTestRef(byte value)
    {
        _alphaTestRef = (byte)(value & 0x1F);
    }

    public void WriteFogColor(uint value)
    {
        uint rgb = Ppu2dEngine.Bgr555ToArgb((ushort)(value & 0x7FFF)) & 0x00FFFFFFu;
        uint alpha5 = (value >> 16) & 0x1F;
        uint alpha8 = alpha5 * 255u / 31u;
        _fogColor = (alpha8 << 24) | rgb;
    }

    public void WriteFogOffset(ushort value)
    {
        _fogOffset = (ushort)(value & 0x7FFF);
    }

    public void WriteFogTable8(int index, byte value)
    {
        if ((uint)index < 32u) _fogTable[index] = (byte)(value & 0x7F);
    }

    public void WriteToonTable16(int index, ushort bgr555)
    {
        if ((uint)index < 32u)
        {
            _toonTable[index] = UnpackRgb555(bgr555);
        }
    }

    public void WriteClearColor(uint value)
    {
        uint rgb = Ppu2dEngine.Bgr555ToArgb((ushort)(value & 0x7FFF)) & 0x00FFFFFFu;
        uint alpha5 = (value >> 16) & 0x1F;
        uint alpha8 = alpha5 == 0 ? 0u : (alpha5 * 255u / 31u);
        ClearColor = (alpha8 << 24) | rgb;
    }

    public void WriteGxStat(uint value, NdsBus bus)
    {
        _gxStatIrqMode = (value >> 30) & 3;
        CheckGxfifoIrq(bus);
    }

    public bool WantsGxfifoIrq => _gxStatIrqMode is 1 or 2;

    public void CheckGxfifoIrq(NdsBus bus)
    {
        // GXFIFO is consumed immediately in our engine, so it is always empty (< half full).
        // Whenever GXSTAT bits 30..31 are 1 (< half full) or 2 (empty), assert IRQ 21 (OS_IE_GXFIFO)!
        if (_gxStatIrqMode is 1 or 2)
        {
            bus.RequestInterrupt(1u << 21);
        }
    }

    public uint ReadGxStat()
    {
        // Bit 1: BoxTest result (1=inside)
        // Bits 8..12: Position matrix stack level
        // Bit 25: GXFIFO < half full (1=yes!), Bit 26: GXFIFO empty (1=yes!), Bit 27: Busy (0=idle)
        uint stat = 0x06000000u | (_gxStatIrqMode << 30) | ((uint)(_posStackPtr & 0x1F) << 8);
        if (_boxTestPassed) stat |= 0x00000002u;
        return stat;
    }

    public uint ReadClipMtxResult(int index)
    {
        EnsureClipMtx();
        float v = index switch
        {
            0 => _clipMtx.M11, 1 => _clipMtx.M12, 2 => _clipMtx.M13, 3 => _clipMtx.M14,
            4 => _clipMtx.M21, 5 => _clipMtx.M22, 6 => _clipMtx.M23, 7 => _clipMtx.M24,
            8 => _clipMtx.M31, 9 => _clipMtx.M32, 10 => _clipMtx.M33, 11 => _clipMtx.M34,
            12 => _clipMtx.M41, 13 => _clipMtx.M42, 14 => _clipMtx.M43, 15 => _clipMtx.M44,
            _ => 0f
        };
        return (uint)(int)MathF.Round(v * 4096f);
    }

    public uint ReadVecMtxResult(int index)
    {
        float v = index switch
        {
            0 => _dirMtx.M11, 1 => _dirMtx.M12, 2 => _dirMtx.M13,
            3 => _dirMtx.M21, 4 => _dirMtx.M22, 5 => _dirMtx.M23,
            6 => _dirMtx.M31, 7 => _dirMtx.M32, 8 => _dirMtx.M33,
            _ => 0f
        };
        return (uint)(int)MathF.Round(v * 4096f);
    }

    public uint ReadPosResult(int index) => (uint)index < 4u ? (uint)_posResult[index] : 0u;
    public ushort ReadVecResult(int index) => (uint)index < 3u ? (ushort)_vecResult[index] : (ushort)0;

    public void WriteRegister(uint addr, uint value)
    {
        TotalCommandWrites++;

        if (addr >= 0x04000400 && addr < 0x04000440)
        {
            WriteFifoWord(value);
            return;
        }

        if (addr >= 0x04000440 && addr < 0x04000600)
        {
            byte cmd = (byte)((addr - 0x04000400) >> 2);
            PushDirectCommand(cmd, value);
        }
    }

    private void WriteFifoWord(uint word)
    {
        if (_paramsNeeded > 0)
        {
            if (_paramsGot < _paramBuf.Length) _paramBuf[_paramsGot] = word;
            _paramsGot++;
            if (_paramsGot >= _paramsNeeded)
            {
                ExecuteCommand(_curCmd);
                _paramsNeeded = 0;
                _paramsGot = 0;
                AdvancePackedCommands();
            }
            return;
        }

        _packedCmds = word;
        _packedCount = 4;
        AdvancePackedCommands();
    }

    private void AdvancePackedCommands()
    {
        while (_packedCount > 0 && _paramsNeeded == 0)
        {
            byte cmd = (byte)(_packedCmds & 0xFF);
            _packedCmds >>= 8;
            _packedCount--;

            if (cmd == 0) continue;

            int needed = GetParamCount(cmd);
            _curCmd = cmd;
            _paramsGot = 0;
            _paramsNeeded = needed;
            if (needed == 0)
            {
                ExecuteCommand(cmd);
            }
        }
    }

    private void PushDirectCommand(byte cmd, uint value)
    {
        int needed = GetParamCount(cmd);
        if (needed == 0)
        {
            ExecuteCommand(cmd);
            return;
        }
        if (_curCmd != cmd || _paramsNeeded == 0)
        {
            _curCmd = cmd;
            _paramsNeeded = needed;
            _paramsGot = 0;
        }
        _paramBuf[_paramsGot++] = value;
        if (_paramsGot >= _paramsNeeded)
        {
            ExecuteCommand(cmd);
            _paramsNeeded = 0;
            _paramsGot = 0;
        }
    }

    private void ExecuteCommand(byte cmd)
    {
        switch (cmd)
        {
            case 0x10: _mtxMode = (int)(_paramBuf[0] & 3); break;
            case 0x11: // MTX_PUSH
                if (_mtxMode == 0) _projStack.Push(_projMtx);
                else if (_mtxMode == 3) _texStack.Push(_texMtx);
                else if (_mtxMode is 1 or 2 && _posStackPtr < 31)
                {
                    _posStack[_posStackPtr] = _posMtx;
                    _dirStack[_posStackPtr] = _dirMtx;
                    _posStackPtr++;
                }
                break;
            case 0x12: // MTX_POP
                if (_mtxMode == 0 && _projStack.Count > 0) { _projMtx = _projStack.Pop(); _clipMtxDirty = true; }
                else if (_mtxMode == 3 && _texStack.Count > 0) { _texMtx = _texStack.Pop(); }
                else if (_mtxMode is 1 or 2)
                {
                    int off = ((int)(_paramBuf[0] << 26)) >> 26;
                    _posStackPtr = Math.Clamp(_posStackPtr - off, 0, 31);
                    _posMtx = _posStack[_posStackPtr];
                    _dirMtx = _dirStack[_posStackPtr];
                    _clipMtxDirty = true;
                }
                break;
            case 0x13: // MTX_STORE
                {
                    int idx = (int)(_paramBuf[0] & 0x1F);
                    if (_mtxMode is 1 or 2) { _posStack[idx] = _posMtx; _dirStack[idx] = _dirMtx; }
                }
                break;
            case 0x14: // MTX_RESTORE
                {
                    int idx = (int)(_paramBuf[0] & 0x1F);
                    if (_mtxMode is 1 or 2) { _posMtx = _posStack[idx]; _dirMtx = _dirStack[idx]; _clipMtxDirty = true; }
                }
                break;
            case 0x15: SetCurrentMatrix(Matrix4x4.Identity); break;
            case 0x16: SetCurrentMatrix(ReadMtx4x4(_paramBuf)); break;
            case 0x17: SetCurrentMatrix(ReadMtx4x3(_paramBuf)); break;
            case 0x18: MultiplyCurrentMatrix(ReadMtx4x4(_paramBuf)); break;
            case 0x19: MultiplyCurrentMatrix(ReadMtx4x3(_paramBuf)); break;
            case 0x1A: MultiplyCurrentMatrix(ReadMtx3x3(_paramBuf)); break;
            case 0x1B: // MTX_SCALE
                {
                    var s = Matrix4x4.CreateScale(Fx32(_paramBuf[0]), Fx32(_paramBuf[1]), Fx32(_paramBuf[2]));
                    // NDS MTX_SCALE in Mode 2 ONLY scales Position matrix, NOT Direction matrix!
                    if (_mtxMode == 2) { _posMtx = s * _posMtx; _clipMtxDirty = true; }
                    else MultiplyCurrentMatrix(s);
                }
                break;
            case 0x1C: // MTX_TRANS
                {
                    var t = Matrix4x4.CreateTranslation(Fx32(_paramBuf[0]), Fx32(_paramBuf[1]), Fx32(_paramBuf[2]));
                    MultiplyCurrentMatrix(t);
                }
                break;

            case 0x20: // COLOR
                _curColor = UnpackRgb555(_paramBuf[0]);
                break;

            case 0x21: // NORMAL
                {
                    var nLocal = new Vector3(
                        FxNormal(_paramBuf[0] & 0x3FF),
                        FxNormal((_paramBuf[0] >> 10) & 0x3FF),
                        FxNormal((_paramBuf[0] >> 20) & 0x3FF));
                    var nWorld = Vector3.TransformNormal(nLocal, _dirMtx);

                    // TexCoord mode 2 (Normal source): hardware outputs in 12.4 units -> * 0.0625f converts to texels!
                    if (((_curTexParam >> 30) & 3) == 2)
                    {
                        _curU = (nLocal.X * _texMtx.M11 + nLocal.Y * _texMtx.M21 + nLocal.Z * _texMtx.M31) * 0.0625f + _rawS;
                        _curV = (nLocal.X * _texMtx.M12 + nLocal.Y * _texMtx.M22 + nLocal.Z * _texMtx.M32) * 0.0625f + _rawT;
                    }

                    Vector3 color = _emission;
                    uint lightMask = (_primType < 0 ? _pendingPolyAttr : _activePolyAttr) & 0xF;
                    for (int i = 0; i < 4; i++)
                    {
                        if ((lightMask & (1u << i)) == 0) continue;
                        float dot = MathF.Max(0f, -Vector3.Dot(_lightDir[i], nWorld));
                        // Specular half-vector H = normalize(L + (0, 0, -1))
                        Vector3 halfV = _lightDir[i] + new Vector3(0f, 0f, -1f);
                        float hLenSq = halfV.LengthSquared();
                        float spec = 0f;
                        if (hLenSq > 1e-6f)
                        {
                            float nh = MathF.Max(0f, -Vector3.Dot(halfV * (1f / MathF.Sqrt(hLenSq)), nWorld));
                            spec = nh * nh;
                            if (_useShininessTable)
                            {
                                int si = Math.Clamp((int)(spec * 127f), 0, 127);
                                spec = _shininessTable[si] / 255f;
                            }
                        }
                        color += (_diffuse * dot + _specular * spec + _ambient) * _lightColor[i];
                    }
                    _curColor = Vector3.Clamp(color, Vector3.Zero, Vector3.One);
                }
                break;

            case 0x22: // TEXCOORD (12.4 signed fixed point S, T)
                _rawS = (short)(_paramBuf[0] & 0xFFFF) / 16f;
                _rawT = (short)(_paramBuf[0] >> 16) / 16f;
                if (((_curTexParam >> 30) & 3) == 1)
                {
                    // GBATEK DS 3D TexCoord mode 1: [s', t'] = [s, t, 1/16, 1/16] * TexMtx
                    // Row 3 & 4 translation terms are multiplied by 1/16 (0.0625f) in texel units!
                    _curU = _rawS * _texMtx.M11 + _rawT * _texMtx.M21 + (_texMtx.M31 + _texMtx.M41) * 0.0625f;
                    _curV = _rawS * _texMtx.M12 + _rawT * _texMtx.M22 + (_texMtx.M32 + _texMtx.M42) * 0.0625f;
                }
                else
                {
                    _curU = _rawS;
                    _curV = _rawT;
                }
                break;

            case 0x23: // VTX_16
                _curVtx = new Vector3(
                    Fx16((short)(_paramBuf[0] & 0xFFFF)),
                    Fx16((short)(_paramBuf[0] >> 16)),
                    Fx16((short)(_paramBuf[1] & 0xFFFF)));
                SubmitVertex();
                break;
            case 0x24: // VTX_10
                _curVtx = new Vector3(
                    Fx10((int)(_paramBuf[0] & 0x3FF)),
                    Fx10((int)((_paramBuf[0] >> 10) & 0x3FF)),
                    Fx10((int)((_paramBuf[0] >> 20) & 0x3FF)));
                SubmitVertex();
                break;
            case 0x25: // VTX_XY
                _curVtx = new Vector3(Fx16((short)(_paramBuf[0] & 0xFFFF)), Fx16((short)(_paramBuf[0] >> 16)), _curVtx.Z);
                SubmitVertex();
                break;
            case 0x26: // VTX_XZ
                _curVtx = new Vector3(Fx16((short)(_paramBuf[0] & 0xFFFF)), _curVtx.Y, Fx16((short)(_paramBuf[0] >> 16)));
                SubmitVertex();
                break;
            case 0x27: // VTX_YZ
                _curVtx = new Vector3(_curVtx.X, Fx16((short)(_paramBuf[0] & 0xFFFF)), Fx16((short)(_paramBuf[0] >> 16)));
                SubmitVertex();
                break;
            case 0x28: // VTX_DIFF (signed 10-bit delta in 1/4096 units)
                _curVtx = new Vector3(
                    _curVtx.X + FxDiff(_paramBuf[0] & 0x3FF),
                    _curVtx.Y + FxDiff((_paramBuf[0] >> 10) & 0x3FF),
                    _curVtx.Z + FxDiff((_paramBuf[0] >> 20) & 0x3FF));
                SubmitVertex();
                break;

            case 0x29: // POLYGON_ATTR (latched on BEGIN_VTXS)
                _pendingPolyAttr = _paramBuf[0];
                break;
            case 0x2A: _curTexParam = _paramBuf[0]; break;
            case 0x2B: _curPlttBase = _paramBuf[0]; break;

            case 0x30: // DIF_AMB
                _diffuse = UnpackRgb555(_paramBuf[0]);
                _ambient = UnpackRgb555(_paramBuf[0] >> 16);
                if ((_paramBuf[0] & 0x8000) != 0) _curColor = _diffuse;
                break;
            case 0x31: // SPE_EMI
                _specular = UnpackRgb555(_paramBuf[0]);
                _useShininessTable = (_paramBuf[0] & 0x8000) != 0;
                _emission = UnpackRgb555(_paramBuf[0] >> 16);
                break;
            case 0x34: // SHININESS (32 words = 128 bytes)
                for (int i = 0; i < 32; i++)
                {
                    uint w = _paramBuf[i];
                    _shininessTable[i * 4 + 0] = (byte)(w & 0xFF);
                    _shininessTable[i * 4 + 1] = (byte)((w >> 8) & 0xFF);
                    _shininessTable[i * 4 + 2] = (byte)((w >> 16) & 0xFF);
                    _shininessTable[i * 4 + 3] = (byte)((w >> 24) & 0xFF);
                }
                break;
            case 0x32: // LIGHT_VECTOR
                {
                    int idx = (int)((_paramBuf[0] >> 30) & 3);
                    var v = new Vector3(
                        FxNormal(_paramBuf[0] & 0x3FF),
                        FxNormal((_paramBuf[0] >> 10) & 0x3FF),
                        FxNormal((_paramBuf[0] >> 20) & 0x3FF));
                    _lightDir[idx] = Vector3.TransformNormal(v, _dirMtx);
                }
                break;
            case 0x33: // LIGHT_COLOR
                {
                    int idx = (int)((_paramBuf[0] >> 30) & 3);
                    _lightColor[idx] = UnpackRgb555(_paramBuf[0]);
                }
                break;

            case 0x40: // BEGIN_VTXS
                _primType = (int)(_paramBuf[0] & 3);
                _activePolyAttr = _pendingPolyAttr;
                _primVerts.Clear();
                break;
            case 0x41: // END_VTXS
                _primType = -1;
                _primVerts.Clear();
                break;

            case 0x50: // SWAP_BUFFERS
                SwapBuffersCount++;
                _useWBuffer = (_paramBuf[0] & 2) != 0;
                _renderedVpX1 = _vpX1; _renderedVpY1 = _vpY1;
                _renderedVpX2 = _vpX2; _renderedVpY2 = _vpY2;
                LastFramePolygonCount = _buildingTris.Count;
                _renderedTris = new List<SubmittedTriangle>(_buildingTris);
                _buildingTris.Clear();
                break;

            case 0x60: // VIEWPORT (x1, y1, x2, y2 in bottom-up NDS coordinates 0..255 x 0..191)
                _vpX1 = (int)(_paramBuf[0] & 0xFF);
                _vpY1 = (int)((_paramBuf[0] >> 8) & 0xFF);
                _vpX2 = (int)((_paramBuf[0] >> 16) & 0xFF);
                _vpY2 = (int)((_paramBuf[0] >> 24) & 0xFF);
                break;

            case 0x70: // BOX_TEST
                _boxTestPassed = true; // Conservative pass ensures widescreen frustum objects are never wrongly culled!
                break;
            case 0x71: // POS_TEST
                {
                    var p = new Vector3(
                        Fx16((short)(_paramBuf[0] & 0xFFFF)),
                        Fx16((short)(_paramBuf[0] >> 16)),
                        Fx16((short)(_paramBuf[1] & 0xFFFF)));
                    EnsureClipMtx();
                    var r = Vector4.Transform(new Vector4(p, 1f), _clipMtx);
                    _posResult[0] = (int)MathF.Round(r.X * 4096f);
                    _posResult[1] = (int)MathF.Round(r.Y * 4096f);
                    _posResult[2] = (int)MathF.Round(r.Z * 4096f);
                    _posResult[3] = (int)MathF.Round(r.W * 4096f);
                }
                break;
            case 0x72: // VEC_TEST
                {
                    var v = new Vector3(
                        FxNormal(_paramBuf[0] & 0x3FF),
                        FxNormal((_paramBuf[0] >> 10) & 0x3FF),
                        FxNormal((_paramBuf[0] >> 20) & 0x3FF));
                    var r = Vector3.TransformNormal(v, _dirMtx);
                    _vecResult[0] = (short)Math.Clamp((int)MathF.Round(r.X * 4096f), short.MinValue, short.MaxValue);
                    _vecResult[1] = (short)Math.Clamp((int)MathF.Round(r.Y * 4096f), short.MinValue, short.MaxValue);
                    _vecResult[2] = (short)Math.Clamp((int)MathF.Round(r.Z * 4096f), short.MinValue, short.MaxValue);
                }
                break;
        }
    }

    private void SubmitVertex()
    {
        if (_primType < 0) return;

        EnsureClipMtx();
        var clip = Vector4.Transform(new Vector4(_curVtx, 1f), _clipMtx);
        // Configurable PC camera zoom-out (100%..125%): only affects perspective 3D cameras (M34 != 0)!
        if (CameraZoom > 1.001f && MathF.Abs(_projMtx.M34) > 0.01f)
        {
            float invZoom = 1f / CameraZoom;
            clip.X *= invZoom;
            clip.Y *= invZoom;
        }

        float u = _curU;
        float v = _curV;
        if (((_curTexParam >> 30) & 3) == 3) // Vertex source texcoord transform (12.4 -> texels via * 0.0625f)
        {
            u = (_curVtx.X * _texMtx.M11 + _curVtx.Y * _texMtx.M21 + _curVtx.Z * _texMtx.M31) * 0.0625f + _rawS;
            v = (_curVtx.X * _texMtx.M12 + _curVtx.Y * _texMtx.M22 + _curVtx.Z * _texMtx.M32) * 0.0625f + _rawT;
        }

        _primVerts.Add(new SubmittedVertex(clip, _curColor.X, _curColor.Y, _curColor.Z, u, v));

        switch (_primType)
        {
            case 0 when _primVerts.Count == 3:
                _buildingTris.Add(new(_primVerts[0], _primVerts[1], _primVerts[2], _curTexParam, _curPlttBase, _activePolyAttr));
                _primVerts.Clear();
                break;
            case 1 when _primVerts.Count == 4:
                _buildingTris.Add(new(_primVerts[0], _primVerts[1], _primVerts[2], _curTexParam, _curPlttBase, _activePolyAttr));
                _buildingTris.Add(new(_primVerts[0], _primVerts[2], _primVerts[3], _curTexParam, _curPlttBase, _activePolyAttr));
                _primVerts.Clear();
                break;
            case 2 when _primVerts.Count >= 3:
                int n = _primVerts.Count;
                if ((n & 1) == 1)
                    _buildingTris.Add(new(_primVerts[n - 3], _primVerts[n - 2], _primVerts[n - 1], _curTexParam, _curPlttBase, _activePolyAttr));
                else
                    _buildingTris.Add(new(_primVerts[n - 2], _primVerts[n - 3], _primVerts[n - 1], _curTexParam, _curPlttBase, _activePolyAttr));
                break;
            case 3 when _primVerts.Count >= 4 && (_primVerts.Count % 2) == 0:
                int m = _primVerts.Count;
                _buildingTris.Add(new(_primVerts[m - 4], _primVerts[m - 3], _primVerts[m - 1], _curTexParam, _curPlttBase, _activePolyAttr));
                _buildingTris.Add(new(_primVerts[m - 4], _primVerts[m - 1], _primVerts[m - 2], _curTexParam, _curPlttBase, _activePolyAttr));
                break;
        }
    }

    /// <summary>
    /// Rasterizes the latest swapped 3D frame into an arbitrary-resolution widescreen framebuffer
    /// using multi-core horizontal band parallelism, perspective-correct NDS VRAM texture mapping,
    /// Toon/Gouraud shading, and alpha blending!
    /// </summary>
    public void RasterizeToBuffer(uint[] fb, int width, int height, VramController vram, bool expandWidescreenAspect = true, GraphicsSettings? gfx = null)
    {
        Array.Fill(fb, ClearColor);
        int triCount = _renderedTris.Count;
        if (triCount == 0) return;

        int pixelCount = width * height;
        if (_depthBuf.Length < pixelCount) _depthBuf = new float[pixelCount];
        if (_transPolyIdBuf.Length < pixelCount) _transPolyIdBuf = new byte[pixelCount];
        Array.Fill(_depthBuf, float.PositiveInfinity, 0, pixelCount);
        Array.Fill(_transPolyIdBuf, (byte)0xFF, 0, pixelCount);

        if (_projBuf.Length < triCount) _projBuf = new ProjectedTri[triCount * 2];

        float dsAspect = 256f / 192f;
        float targetAspect = (float)width / height;
        float xScale = expandWidescreenAspect ? (dsAspect / targetAspect) : 1f;

        // Always render full 16:9 widescreen without flickering 4:3 black sidebars!
        int clipMinX = 0;
        int clipMaxX = width - 1;

        // Stage 1: Near-plane clip (W >= 0.02f), project, cull, and precompute edge equations once per triangle
        int visibleCount = 0;
        const float NearW = 0.02f;
        Span<SubmittedVertex> poly = stackalloc SubmittedVertex[4];
        for (int i = 0; i < triCount; i++)
        {
            var tri = _renderedTris[i];
            // Skip NDS Shadow Volume mask polygons (polyMode == 3): invisible stencil volumes!
            if (((tri.PolyAttr >> 4) & 3) == 3) continue;

            bool inA = tri.A.ClipPos.W >= NearW;
            bool inB = tri.B.ClipPos.W >= NearW;
            bool inC = tri.C.ClipPos.W >= NearW;

            if (inA && inB && inC)
            {
                AddProjectedTriangle(tri.A, tri.B, tri.C, tri.TexParam, tri.PlttBase, tri.PolyAttr,
                    width, height, xScale, clipMinX, clipMaxX, ref visibleCount);
            }
            else if (inA || inB || inC)
            {
                // Sutherland-Hodgman near-plane clip (prevents disappearing floors/decks/water near camera!)
                int n = 0;
                SubmittedVertex prev = tri.C;
                bool prevIn = inC;
                for (int e = 0; e < 3; e++)
                {
                    SubmittedVertex curr = e == 0 ? tri.A : (e == 1 ? tri.B : tri.C);
                    bool currIn = e == 0 ? inA : (e == 1 ? inB : inC);
                    if (currIn != prevIn)
                    {
                        float t = (NearW - prev.ClipPos.W) / (curr.ClipPos.W - prev.ClipPos.W);
                        poly[n++] = LerpVertex(prev, curr, t);
                    }
                    if (currIn) poly[n++] = curr;
                    prev = curr;
                    prevIn = currIn;
                }
                if (n >= 3)
                {
                    AddProjectedTriangle(poly[0], poly[1], poly[2], tri.TexParam, tri.PlttBase, tri.PolyAttr,
                        width, height, xScale, clipMinX, clipMaxX, ref visibleCount);
                    if (n == 4)
                    {
                        AddProjectedTriangle(poly[0], poly[2], poly[3], tri.TexParam, tri.PlttBase, tri.PolyAttr,
                            width, height, xScale, clipMinX, clipMaxX, ref visibleCount);
                    }
                }
            }
        }

        if (visibleCount == 0) return;

        // Stage 2: Low-power parallel horizontal band rasterization (cap to 2-3 threads so CPU stays cool!)
        int bandHeight = height <= 256 ? 64 : 60;
        int bandCount = (height + bandHeight - 1) / bandHeight;

        if (bandCount <= 2 || visibleCount < 64)
        {
            RasterizeBand(0, height - 1, visibleCount, fb, width, vram);
        }
        else
        {
            int count = visibleCount;
            var opts = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 3) };
            Parallel.For(0, bandCount, opts, band =>
            {
                int yStart = band * bandHeight;
                int yEnd = Math.Min(height - 1, yStart + bandHeight - 1);
                RasterizeBand(yStart, yEnd, count, fb, width, vram);
            });
        }

        // Stage 3: Optional PC-enhanced 3D post-processing (directional lighting, cel outline, bloom; shadows stay 100% native)
        if (gfx is not null && (gfx.EnhancedLighting || gfx.CelOutline || gfx.Bloom))
        {
            Apply3dEnhancements(fb, width, height, gfx);
        }
    }

    private void Apply3dEnhancements(uint[] fb, int width, int height, GraphicsSettings gfx)
    {
        bool doLight = gfx.EnhancedLighting;
        bool doOutline = gfx.CelOutline;
        int resScale = Math.Max(1, width / 256);
        int r1 = resScale * 2;
        bool useW = _useWBuffer;

        if (doLight || doOutline)
        {
            int maxThreads = resScale >= 3 ? Math.Clamp(Environment.ProcessorCount / 2, 1, 4) : Math.Clamp(Environment.ProcessorCount / 2, 1, 3);
            var opts = new ParallelOptions { MaxDegreeOfParallelism = maxThreads };
            Parallel.For(1, height - 1, opts, y =>
            {
                int row = y * width;
                int yUp = Math.Max(0, y - r1) * width;
                int yDn = Math.Min(height - 1, y + r1) * width;

                for (int x = 1; x < width - 1; x++)
                {
                    int idx = row + x;
                    float z = _depthBuf[idx];
                    if (z > 1e7f) continue;

                    uint px = fb[idx];
                    uint aMask = px & 0xFF000000u;
                    if (aMask == 0) continue;

                    float r = (px >> 16) & 0xFF;
                    float g = (px >> 8) & 0xFF;
                    float b = px & 0xFF;

                    float scale = useW ? MathF.Max(z, 0.25f) : 0.12f;
                    float invScale = 1f / scale;

                    int xL = Math.Max(0, x - r1);
                    int xR = Math.Min(width - 1, x + r1);

                    float zL = _depthBuf[row + xL];
                    float zR = _depthBuf[row + xR];
                    float zU = _depthBuf[yUp + x];
                    float zD = _depthBuf[yDn + x];

                    // 1. Enhanced Directional Depth-Normal Sun/Sky Lighting + Subtle Vibrance
                    if (doLight)
                    {
                        float dx = (zR < 1e7f && zL < 1e7f) ? (zR - zL) * invScale : 0f;
                        float dy = (zD < 1e7f && zU < 1e7f) ? (zD - zU) * invScale : 0f;
                        if (MathF.Abs(dx) < 0.08f && MathF.Abs(dy) < 0.08f)
                        {
                            float sunDot = Math.Clamp((-dx * 11f - dy * 13f), -1f, 1f);
                            if (sunDot > 0f)
                            {
                                r *= 1f + sunDot * 0.12f;
                                g *= 1f + sunDot * 0.09f;
                                b *= 1f + sunDot * 0.04f;
                            }
                            else
                            {
                                float sh = -sunDot;
                                r *= 1f - sh * 0.10f;
                                g *= 1f - sh * 0.07f;
                                b *= 1f - sh * 0.03f;
                            }
                        }

                        float luma = r * 0.299f + g * 0.587f + b * 0.114f;
                        r = luma + (r - luma) * 1.10f;
                        g = luma + (g - luma) * 1.10f;
                        b = luma + (b - luma) * 1.10f;
                    }

                    // 2. Subtle Cel-Shaded Silhouette Outline (Ultra)
                    if (doOutline)
                    {
                        float dMax = 0f;
                        if (zL < 1e7f) dMax = MathF.Max(dMax, (zL - z) * invScale);
                        if (zR < 1e7f) dMax = MathF.Max(dMax, (zR - z) * invScale);
                        if (zU < 1e7f) dMax = MathF.Max(dMax, (zU - z) * invScale);
                        if (zD < 1e7f) dMax = MathF.Max(dMax, (zD - z) * invScale);
                        if (dMax > 0.16f)
                        {
                            r *= 0.66f;
                            g *= 0.66f;
                            b *= 0.72f;
                        }
                    }

                    int ir = Math.Clamp((int)r, 0, 255);
                    int ig = Math.Clamp((int)g, 0, 255);
                    int ib = Math.Clamp((int)b, 0, 255);
                    fb[idx] = aMask | ((uint)ir << 16) | ((uint)ig << 8) | (uint)ib;
                }
            });
        }

        // 3. Ultra-fast 1/4-res Soft Additive Bloom (sun, sea speculars, fairies, magic)
        if (gfx.Bloom)
        {
            ApplySoftBloom(fb, width, height);
        }
    }

    private void ApplySoftBloom(uint[] fb, int width, int height)
    {
        int bw = Math.Max(1, width >> 2);
        int bh = Math.Max(1, height >> 2);
        int bCount = bw * bh;
        if (_bloomR.Length < bCount)
        {
            _bloomR = new int[bCount];
            _bloomG = new int[bCount];
            _bloomB = new int[bCount];
            _bloomTmpR = new int[bCount];
            _bloomTmpG = new int[bCount];
            _bloomTmpB = new int[bCount];
        }

        // Bright-pass downsample 4x4
        for (int by = 0; by < bh; by++)
        {
            int sy = (by << 2) * width;
            int brow = by * bw;
            for (int bx = 0; bx < bw; bx++)
            {
                uint px = fb[sy + (bx << 2)];
                int r = (int)((px >> 16) & 0xFF);
                int g = (int)((px >> 8) & 0xFF);
                int b = (int)(px & 0xFF);
                int luma = (r * 77 + g * 150 + b * 29) >> 8;
                if (luma > 195 && (px >> 24) != 0)
                {
                    int boost = luma - 195;
                    _bloomR[brow + bx] = (r * boost) >> 6;
                    _bloomG[brow + bx] = (g * boost) >> 6;
                    _bloomB[brow + bx] = (b * boost) >> 6;
                }
                else
                {
                    _bloomR[brow + bx] = 0;
                    _bloomG[brow + bx] = 0;
                    _bloomB[brow + bx] = 0;
                }
            }
        }

        // Fast separable 3-tap box blur (horizontal + vertical)
        for (int by = 0; by < bh; by++)
        {
            int brow = by * bw;
            for (int bx = 0; bx < bw; bx++)
            {
                int xl = Math.Max(0, bx - 1);
                int xr = Math.Min(bw - 1, bx + 1);
                _bloomTmpR[brow + bx] = (_bloomR[brow + xl] + (_bloomR[brow + bx] << 1) + _bloomR[brow + xr]) >> 2;
                _bloomTmpG[brow + bx] = (_bloomG[brow + xl] + (_bloomG[brow + bx] << 1) + _bloomG[brow + xr]) >> 2;
                _bloomTmpB[brow + bx] = (_bloomB[brow + xl] + (_bloomB[brow + bx] << 1) + _bloomB[brow + xr]) >> 2;
            }
        }
        for (int by = 0; by < bh; by++)
        {
            int yu = Math.Max(0, by - 1) * bw;
            int yc = by * bw;
            int yd = Math.Min(bh - 1, by + 1) * bw;
            for (int bx = 0; bx < bw; bx++)
            {
                _bloomR[yc + bx] = (_bloomTmpR[yu + bx] + (_bloomTmpR[yc + bx] << 1) + _bloomTmpR[yd + bx]) >> 2;
                _bloomG[yc + bx] = (_bloomTmpG[yu + bx] + (_bloomTmpG[yc + bx] << 1) + _bloomTmpG[yd + bx]) >> 2;
                _bloomB[yc + bx] = (_bloomTmpB[yu + bx] + (_bloomTmpB[yc + bx] << 1) + _bloomTmpB[yd + bx]) >> 2;
            }
        }

        // Soft additive composite back onto 3D framebuffer
        for (int y = 0; y < height; y++)
        {
            int by = Math.Min(bh - 1, y >> 2) * bw;
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                int bi = by + Math.Min(bw - 1, x >> 2);
                int br = _bloomR[bi];
                int bg = _bloomG[bi];
                int bb = _bloomB[bi];
                if ((br | bg | bb) == 0) continue;

                uint px = fb[row + x];
                uint aMask = px & 0xFF000000u;
                if (aMask == 0) continue;
                int r = Math.Min(255, (int)((px >> 16) & 0xFF) + (br >> 2));
                int g = Math.Min(255, (int)((px >> 8) & 0xFF) + (bg >> 2));
                int b = Math.Min(255, (int)(px & 0xFF) + (bb >> 2));
                fb[row + x] = aMask | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
            }
        }
    }

    private static SubmittedVertex LerpVertex(SubmittedVertex a, SubmittedVertex b, float t) => new(
        Vector4.Lerp(a.ClipPos, b.ClipPos, t),
        a.R + (b.R - a.R) * t,
        a.G + (b.G - a.G) * t,
        a.B + (b.B - a.B) * t,
        a.U + (b.U - a.U) * t,
        a.V + (b.V - a.V) * t);

    private void AddProjectedTriangle(
        SubmittedVertex vA, SubmittedVertex vB, SubmittedVertex vC,
        uint texParam, uint plttBase, uint polyAttr,
        int width, int height, float xScale, int clipMinX, int clipMaxX,
        ref int visibleCount)
    {
        float invWA = 1f / vA.ClipPos.W;
        float invWB = 1f / vB.ClipPos.W;
        float invWC = 1f / vC.ClipPos.W;

        float sx0 = (vA.ClipPos.X * invWA * xScale * 0.5f + 0.5f) * width;
        float sy0 = (0.5f - vA.ClipPos.Y * invWA * 0.5f) * height;
        float sx1 = (vB.ClipPos.X * invWB * xScale * 0.5f + 0.5f) * width;
        float sy1 = (0.5f - vB.ClipPos.Y * invWB * 0.5f) * height;
        float sx2 = (vC.ClipPos.X * invWC * xScale * 0.5f + 0.5f) * width;
        float sy2 = (0.5f - vC.ClipPos.Y * invWC * 0.5f) * height;

        float area = (sx2 - sx0) * (sy1 - sy0) - (sy2 - sy0) * (sx1 - sx0);
        if (MathF.Abs(area) < 0.01f) return;

        bool showBack = (polyAttr & (1u << 6)) != 0;
        bool showFront = (polyAttr & (1u << 7)) != 0;
        bool isFront = area > 0;
        if ((isFront && !showFront) || (!isFront && !showBack)) return;

        int minX = Math.Clamp((int)MathF.Floor(MathF.Min(sx0, MathF.Min(sx1, sx2))), clipMinX, clipMaxX);
        int maxX = Math.Clamp((int)MathF.Ceiling(MathF.Max(sx0, MathF.Max(sx1, sx2))), clipMinX, clipMaxX);
        int minY = Math.Clamp((int)MathF.Floor(MathF.Min(sy0, MathF.Min(sy1, sy2))), 0, height - 1);
        int maxY = Math.Clamp((int)MathF.Ceiling(MathF.Max(sy0, MathF.Max(sy1, sy2))), 0, height - 1);
        if (minX > maxX || minY > maxY) return;

        if (visibleCount >= _projBuf.Length) Array.Resize(ref _projBuf, _projBuf.Length * 2);

        float invArea = 1f / area;
        int polyAlpha5 = (int)((polyAttr >> 16) & 0x1F);
        int texFmt = (int)((texParam >> 26) & 7);
        // NDS A3I5 (fmt 1) and A5I3 (fmt 6) textures carry per-texel alpha (used for vortex swirls, water, soft shadows!)
        bool isTranslucent = (polyAlpha5 is > 0 and < 31) || texFmt == 1 || texFmt == 6;

        _projBuf[visibleCount++] = new ProjectedTri
        {
            Sx0 = sx0, Sy0 = sy0, Sz0 = _useWBuffer ? vA.ClipPos.W : (vA.ClipPos.Z * invWA),
            Sx1 = sx1, Sy1 = sy1, Sz1 = _useWBuffer ? vB.ClipPos.W : (vB.ClipPos.Z * invWB),
            Sx2 = sx2, Sy2 = sy2, Sz2 = _useWBuffer ? vC.ClipPos.W : (vC.ClipPos.Z * invWC),
            InvWA = invWA, InvWB = invWB, InvWC = invWC,
            UA = vA.U * invWA, VA = vA.V * invWA,
            UB = vB.U * invWB, VB = vB.V * invWB,
            UC = vC.U * invWC, VC = vC.V * invWC,
            RA = vA.R, GA = vA.G, BA = vA.B,
            RB = vB.R, GB = vB.G, BB = vB.B,
            RC = vC.R, GC = vC.G, BC = vC.B,
            E0Dx = (sy2 - sy1) * invArea, E0Dy = -(sx2 - sx1) * invArea,
            E1Dx = (sy0 - sy2) * invArea, E1Dy = -(sx0 - sx2) * invArea,
            InvArea = invArea,
            MinX = minX, MaxX = maxX, MinY = minY, MaxY = maxY,
            TexParam = texParam, PlttBase = plttBase, PolyAttr = polyAttr,
            PolyAlpha5 = polyAlpha5 == 0 ? 31 : polyAlpha5,
            IsTranslucent = isTranslucent
        };
    }

    private void RasterizeBand(int yStart, int yEnd, int visibleCount, uint[] fb, int width, VramController vram)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            bool wantTrans = pass == 1;
            for (int i = 0; i < visibleCount; i++)
            {
                ref readonly var t = ref _projBuf[i];
                if (t.IsTranslucent != wantTrans) continue;
                if (t.MaxY < yStart || t.MinY > yEnd) continue;

                int minY = Math.Max(t.MinY, yStart);
                int maxY = Math.Min(t.MaxY, yEnd);
                RasterizeProjectedTriangleBand(in t, minY, maxY, fb, width, vram);
            }
        }
    }

    private void RasterizeProjectedTriangleBand(in ProjectedTri tri, int minY, int maxY, uint[] fb, int width, VramController vram)
    {
        int minX = tri.MinX;
        int maxX = tri.MaxX;
        int texFmt = (int)((tri.TexParam >> 26) & 7);
        int polyMode = (int)((tri.PolyAttr >> 4) & 3);
        int texW = 8 << (int)((tri.TexParam >> 20) & 7);
        int texH = 8 << (int)((tri.TexParam >> 23) & 7);
        bool repeatS = (tri.TexParam & (1u << 16)) != 0;
        bool repeatT = (tri.TexParam & (1u << 17)) != 0;
        bool flipS = (tri.TexParam & (1u << 18)) != 0;
        bool flipT = (tri.TexParam & (1u << 19)) != 0;
        bool color0Trans = (tri.TexParam & (1u << 29)) != 0;
        uint texOff = (tri.TexParam & 0xFFFF) << 3;
        uint plttOff = texFmt == 2 ? (tri.PlttBase << 3) : (tri.PlttBase << 4);
        int polyAlpha5 = tri.PolyAlpha5;
        byte polyId = (byte)((tri.PolyAttr >> 24) & 0x3F);
        bool isTrans = tri.IsTranslucent;
        bool depthEqual = (tri.PolyAttr & (1u << 14)) != 0;
        bool updateDepth = !isTrans || ((tri.PolyAttr & (1u << 11)) != 0);
        bool applyFog = FogEnabled && ((tri.PolyAttr & (1u << 15)) != 0);
        bool alphaBlendOn = AlphaBlendEnabled;
        int minAlpha8 = AlphaTestEnabled ? (_alphaTestRef * 255 / 31) : 0;
        if (minAlpha8 < 4) minAlpha8 = 4;
        int fogR = (int)((_fogColor >> 16) & 0xFF);
        int fogG = (int)((_fogColor >> 8) & 0xFF);
        int fogB = (int)(_fogColor & 0xFF);
        bool fogAlphaOnly = FogAlphaOnly;
        int fogStep = Math.Max(1, 0x400 >> Math.Min(10, FogShift));
        if (!TextureMappingEnabled) texFmt = 0;

        float startPx = minX + 0.5f;
        float startPy = minY + 0.5f;
        float rowB0 = ((startPx - tri.Sx1) * (tri.Sy2 - tri.Sy1) - (startPy - tri.Sy1) * (tri.Sx2 - tri.Sx1)) * tri.InvArea;
        float rowB1 = ((startPx - tri.Sx2) * (tri.Sy0 - tri.Sy2) - (startPy - tri.Sy2) * (tri.Sx0 - tri.Sx2)) * tri.InvArea;

        for (int y = minY; y <= maxY; y++)
        {
            int rowIdx = y * width;
            float b0 = rowB0;
            float b1 = rowB1;

            for (int x = minX; x <= maxX; x++, b0 += tri.E0Dx, b1 += tri.E1Dx)
            {
                const float EdgeEps = -1e-4f;
                if (b0 < EdgeEps || b1 < EdgeEps) continue;
                float b2 = 1f - b0 - b1;
                if (b2 < EdgeEps) continue;

                float z = b0 * tri.Sz0 + b1 * tri.Sz1 + b2 * tri.Sz2;
                if (!_useWBuffer && (z < -1f || z > 1f)) continue;

                int idx = rowIdx + x;
                // NDS hardware translucent self-overdraw rejection: never double-blend same Polygon ID!
                if (isTrans && _transPolyIdBuf[idx] == polyId) continue;

                if (depthEqual)
                {
                    if (MathF.Abs(z - _depthBuf[idx]) > 0.002f) continue;
                }
                else if (z > _depthBuf[idx]) continue;

                float vr = b0 * tri.RA + b1 * tri.RB + b2 * tri.RC;
                float vg = b0 * tri.GA + b1 * tri.GB + b2 * tri.GC;
                float vb = b0 * tri.BA + b1 * tri.BB + b2 * tri.BC;

                // NDS Toon / Highlight Shading (Polygon Mode 2)
                Vector3 highlightAdd = Vector3.Zero;
                if (polyMode == 2)
                {
                    int toonIdx = Math.Clamp((int)(vr * 31f), 0, 31);
                    Vector3 tc = _toonTable[toonIdx];
                    if (_highlightShading)
                    {
                        highlightAdd = tc;
                        vg = vr;
                        vb = vr;
                    }
                    else
                    {
                        vr = tc.X;
                        vg = tc.Y;
                        vb = tc.Z;
                    }
                }

                int r, g, b, a;
                if (texFmt == 0)
                {
                    r = (int)((vr + highlightAdd.X) * 255f);
                    g = (int)((vg + highlightAdd.Y) * 255f);
                    b = (int)((vb + highlightAdd.Z) * 255f);
                    a = polyAlpha5 * 255 / 31;
                }
                else
                {
                    float invW = b0 * tri.InvWA + b1 * tri.InvWB + b2 * tri.InvWC;
                    float w = 1f / invW;
                    int tx = WrapTexCoord((int)MathF.Floor((b0 * tri.UA + b1 * tri.UB + b2 * tri.UC) * w), texW, repeatS, flipS);
                    int ty = WrapTexCoord((int)MathF.Floor((b0 * tri.VA + b1 * tri.VB + b2 * tri.VC) * w), texH, repeatT, flipT);

                    uint texel = SampleTexture(vram, texFmt, texOff, plttOff, texW, tx, ty, color0Trans);
                    int ta = (int)(texel >> 24);
                    if (ta < 8) continue;

                    int tr = (int)((texel >> 16) & 0xFF);
                    int tg = (int)((texel >> 8) & 0xFF);
                    int tb = (int)(texel & 0xFF);

                    if (polyMode == 1)
                    {
                        r = (tr * ta + (int)(vr * 255f) * (255 - ta)) >> 8;
                        g = (tg * ta + (int)(vg * 255f) * (255 - ta)) >> 8;
                        b = (tb * ta + (int)(vb * 255f) * (255 - ta)) >> 8;
                        a = polyAlpha5 * 255 / 31;
                    }
                    else
                    {
                        r = (int)(tr * vr + highlightAdd.X * 255f);
                        g = (int)(tg * vg + highlightAdd.Y * 255f);
                        b = (int)(tb * vb + highlightAdd.Z * 255f);
                        a = (ta * polyAlpha5) / 31;
                    }
                }

                if (a <= minAlpha8) continue;

                r = Math.Clamp(r, 0, 255);
                g = Math.Clamp(g, 0, 255);
                b = Math.Clamp(b, 0, 255);

                // Apply hardware-accurate NDS 3D Fog when enabled on both DISP3DCNT and PolyAttr bit 15
                if (applyFog)
                {
                    float d15 = _useWBuffer ? Math.Clamp(z * 8f, 0f, 32767f) : Math.Clamp((z * 0.5f + 0.5f) * 32767f, 0f, 32767f);
                    int fDens;
                    if (d15 <= _fogOffset) fDens = _fogTable[0];
                    else
                    {
                        float fPos = (d15 - _fogOffset) / fogStep;
                        int fi = (int)fPos;
                        if (fi >= 31) fDens = _fogTable[31];
                        else
                        {
                            float frac = fPos - fi;
                            fDens = (int)(_fogTable[fi] + (_fogTable[fi + 1] - _fogTable[fi]) * frac);
                        }
                    }
                    if (fDens > 0 && !fogAlphaOnly)
                    {
                        int invF = 127 - fDens;
                        r = (r * invF + fogR * fDens) / 127;
                        g = (g * invF + fogG * fDens) / 127;
                        b = (b * invF + fogB * fDens) / 127;
                    }
                }

                if (a >= 250 || !alphaBlendOn)
                {
                    if (updateDepth) _depthBuf[idx] = z;
                    if (isTrans) _transPolyIdBuf[idx] = polyId;
                    fb[idx] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
                }
                else
                {
                    uint dst = fb[idx];
                    int invA = 255 - a;
                    int dr = (int)((dst >> 16) & 0xFF);
                    int dg = (int)((dst >> 8) & 0xFF);
                    int db = (int)(dst & 0xFF);
                    int outR = (r * a + dr * invA) >> 8;
                    int outG = (g * a + dg * invA) >> 8;
                    int outB = (b * a + db * invA) >> 8;
                    if (updateDepth) _depthBuf[idx] = z;
                    if (isTrans) _transPolyIdBuf[idx] = polyId;
                    fb[idx] = 0xFF000000u | ((uint)outR << 16) | ((uint)outG << 8) | (uint)outB;
                }
            }

            rowB0 += tri.E0Dy;
            rowB1 += tri.E1Dy;
        }
    }

    private static int WrapTexCoord(int c, int size, bool repeat, bool flip)
    {
        if (!repeat) return Math.Clamp(c, 0, size - 1);
        int mask = size - 1;
        if (!flip) return c & mask;
        int period = c & ((size << 1) - 1);
        return period >= size ? ((size << 1) - 1 - period) : period;
    }

    public static uint SampleTexture(VramController vram, int fmt, uint texOff, uint plttOff, int texW, int x, int y, bool color0Trans)
    {
        switch (fmt)
        {
            case 1: // A3I5 Translucent
                {
                    byte b = vram.ReadTex8(texOff + (uint)(y * texW + x));
                    int idx = b & 0x1F;
                    int a = ((b >> 5) * 255) / 7;
                    ushort bgr = vram.ReadTexPltt16(plttOff + (uint)(idx * 2));
                    return ((uint)a << 24) | (Ppu2dEngine.Bgr555ToArgb(bgr) & 0x00FFFFFFu);
                }
            case 2: // 4-color palette (2 bpp)
                {
                    int pix = y * texW + x;
                    byte b = vram.ReadTex8(texOff + (uint)(pix >> 2));
                    int idx = (b >> ((pix & 3) * 2)) & 3;
                    if (idx == 0 && color0Trans) return 0;
                    return Ppu2dEngine.Bgr555ToArgb(vram.ReadTexPltt16(plttOff + (uint)(idx * 2)));
                }
            case 3: // 16-color palette (4 bpp)
                {
                    int pix = y * texW + x;
                    byte b = vram.ReadTex8(texOff + (uint)(pix >> 1));
                    int idx = (pix & 1) == 0 ? (b & 0xF) : (b >> 4);
                    if (idx == 0 && color0Trans) return 0;
                    return Ppu2dEngine.Bgr555ToArgb(vram.ReadTexPltt16(plttOff + (uint)(idx * 2)));
                }
            case 4: // 256-color palette (8 bpp)
                {
                    int idx = vram.ReadTex8(texOff + (uint)(y * texW + x));
                    if (idx == 0 && color0Trans) return 0;
                    return Ppu2dEngine.Bgr555ToArgb(vram.ReadTexPltt16(plttOff + (uint)(idx * 2)));
                }
            case 5: // 4x4 Compressed Texel
                {
                    int bx = x >> 2;
                    int by = y >> 2;
                    uint blockByteAddr = texOff + (uint)((by * (texW >> 2) + bx) * 4);
                    byte rowByte = vram.ReadTex8(blockByteAddr + (uint)(y & 3));
                    int code = (rowByte >> ((x & 3) * 2)) & 3;

                    uint slot1Addr = 0x20000u + ((blockByteAddr & 0x1FFFFu) >> 1) + (blockByteAddr >= 0x40000u ? 0x10000u : 0u);
                    ushort palInfo = vram.ReadTex16(slot1Addr);
                    uint blockPltt = plttOff + ((uint)(palInfo & 0x3FFF) << 2);
                    int mode = (palInfo >> 14) & 3;

                    if (code == 0) return Ppu2dEngine.Bgr555ToArgb(vram.ReadTexPltt16(blockPltt));
                    if (code == 1) return Ppu2dEngine.Bgr555ToArgb(vram.ReadTexPltt16(blockPltt + 2));
                    if (code == 2)
                    {
                        if (mode is 0 or 2) return Ppu2dEngine.Bgr555ToArgb(vram.ReadTexPltt16(blockPltt + 4));
                        uint c0 = Ppu2dEngine.Bgr555ToArgb(vram.ReadTexPltt16(blockPltt));
                        uint c1 = Ppu2dEngine.Bgr555ToArgb(vram.ReadTexPltt16(blockPltt + 2));
                        return mode == 1 ? LerpArgb(c0, c1, 4, 4) : LerpArgb(c0, c1, 5, 3);
                    }
                    else // code == 3
                    {
                        if (mode is 0 or 1) return 0; // Transparent!
                        if (mode == 2) return Ppu2dEngine.Bgr555ToArgb(vram.ReadTexPltt16(blockPltt + 6));
                        uint c0 = Ppu2dEngine.Bgr555ToArgb(vram.ReadTexPltt16(blockPltt));
                        uint c1 = Ppu2dEngine.Bgr555ToArgb(vram.ReadTexPltt16(blockPltt + 2));
                        return LerpArgb(c0, c1, 3, 5);
                    }
                }
            case 6: // A5I3 Translucent
                {
                    byte b = vram.ReadTex8(texOff + (uint)(y * texW + x));
                    int idx = b & 7;
                    int a = ((b >> 3) * 255) / 31;
                    ushort bgr = vram.ReadTexPltt16(plttOff + (uint)(idx * 2));
                    return ((uint)a << 24) | (Ppu2dEngine.Bgr555ToArgb(bgr) & 0x00FFFFFFu);
                }
            case 7: // Direct 16-bit BGR555
                {
                    ushort bgr = vram.ReadTex16(texOff + (uint)((y * texW + x) * 2));
                    if ((bgr & 0x8000) == 0) return 0;
                    return Ppu2dEngine.Bgr555ToArgb(bgr);
                }
            default:
                return 0xFFFFFFFFu;
        }
    }

    private static uint LerpArgb(uint c0, uint c1, int w0, int w1)
    {
        int r = ((int)((c0 >> 16) & 0xFF) * w0 + (int)((c1 >> 16) & 0xFF) * w1) >> 3;
        int g = ((int)((c0 >> 8) & 0xFF) * w0 + (int)((c1 >> 8) & 0xFF) * w1) >> 3;
        int b = ((int)(c0 & 0xFF) * w0 + (int)(c1 & 0xFF) * w1) >> 3;
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }

    private void EnsureClipMtx()
    {
        if (_clipMtxDirty)
        {
            _clipMtx = _posMtx * _projMtx;
            _clipMtxDirty = false;
        }
    }

    private void SetCurrentMatrix(Matrix4x4 m)
    {
        switch (_mtxMode)
        {
            case 0: _projMtx = m; _clipMtxDirty = true; break;
            case 1: _posMtx = m; _clipMtxDirty = true; break;
            case 2: _posMtx = m; _dirMtx = m; _clipMtxDirty = true; break;
            case 3: _texMtx = m; break;
        }
    }

    private void MultiplyCurrentMatrix(Matrix4x4 m)
    {
        switch (_mtxMode)
        {
            case 0: _projMtx = m * _projMtx; _clipMtxDirty = true; break;
            case 1: _posMtx = m * _posMtx; _clipMtxDirty = true; break;
            case 2: _posMtx = m * _posMtx; _dirMtx = m * _dirMtx; _clipMtxDirty = true; break;
            case 3: _texMtx = m * _texMtx; break;
        }
    }

    private static Vector3 UnpackRgb555(uint v) => new(
        (v & 0x1F) / 31f,
        ((v >> 5) & 0x1F) / 31f,
        ((v >> 10) & 0x1F) / 31f);

    private static float Fx32(uint v) => (int)v / 4096f;
    private static float Fx16(short v) => v / 4096f;
    private static float Fx10(int v) => ((v << 22) >> 22) / 64f;
    private static float FxDiff(uint v) => ((int)(v << 22) >> 22) / 4096f;
    private static float FxNormal(uint v) => ((int)(v << 22) >> 22) / 512f;

    private static Matrix4x4 ReadMtx4x4(uint[] p) => new(
        Fx32(p[0]), Fx32(p[1]), Fx32(p[2]), Fx32(p[3]),
        Fx32(p[4]), Fx32(p[5]), Fx32(p[6]), Fx32(p[7]),
        Fx32(p[8]), Fx32(p[9]), Fx32(p[10]), Fx32(p[11]),
        Fx32(p[12]), Fx32(p[13]), Fx32(p[14]), Fx32(p[15]));

    private static Matrix4x4 ReadMtx4x3(uint[] p) => new(
        Fx32(p[0]), Fx32(p[1]), Fx32(p[2]), 0,
        Fx32(p[3]), Fx32(p[4]), Fx32(p[5]), 0,
        Fx32(p[6]), Fx32(p[7]), Fx32(p[8]), 0,
        Fx32(p[9]), Fx32(p[10]), Fx32(p[11]), 1);

    private static Matrix4x4 ReadMtx3x3(uint[] p) => new(
        Fx32(p[0]), Fx32(p[1]), Fx32(p[2]), 0,
        Fx32(p[3]), Fx32(p[4]), Fx32(p[5]), 0,
        Fx32(p[6]), Fx32(p[7]), Fx32(p[8]), 0,
        0, 0, 0, 1);

    private static int GetParamCount(byte cmd) => cmd switch
    {
        0x10 => 1, 0x11 => 0, 0x12 => 1, 0x13 => 1, 0x14 => 1, 0x15 => 0,
        0x16 => 16, 0x17 => 12, 0x18 => 16, 0x19 => 12, 0x1A => 9, 0x1B => 3, 0x1C => 3,
        0x20 => 1, 0x21 => 1, 0x22 => 1, 0x23 => 2, 0x24 => 1, 0x25 => 1, 0x26 => 1, 0x27 => 1, 0x28 => 1,
        0x29 => 1, 0x2A => 1, 0x2B => 1,
        0x30 => 1, 0x31 => 1, 0x32 => 1, 0x33 => 1, 0x34 => 32,
        0x40 => 1, 0x41 => 0, 0x50 => 1, 0x60 => 1,
        0x70 => 3, 0x71 => 2, 0x72 => 1,
        _ => 0
    };
}
