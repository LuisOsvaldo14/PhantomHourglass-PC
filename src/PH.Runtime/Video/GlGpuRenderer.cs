using System.Numerics;
using System.Runtime.InteropServices;
using PH.Runtime.Hardware;
using PH.Runtime.Memory;

namespace PH.Runtime.Video;

/// <summary>
/// Native Windows OpenGL (WGL / opengl32.dll) Hardware GPU Renderer with zero external dependencies.
/// Offloads 3D triangle rasterization, Z-buffering, texture filtering, 2D/minimap compositing,
/// MASTER_BRIGHT fades, and 720p..1800p / Fullscreen scaling directly to the user's graphics card!
/// </summary>
public sealed class GlGpuRenderer : IDisposable
{
    private IntPtr _hdc;
    private IntPtr _hglrc;
    private bool _initialized;

    public bool IsInitialized => _initialized;
    public bool IsHardwareAccelerated { get; private set; }
    public bool ShadersAvailable { get; private set; }
    public string GpuName { get; private set; } = "Software CPU";

    // GLSL 1.20 hardware shader state (loaded dynamically via wglGetProcAddress)
    private uint _shaderProgram;
    private int _uTexLoc = -1;
    private int _uModeLoc = -1;
    private int _uTexelLoc = -1;
    private int _uResLoc = -1;
    private int _uPostFlagsLoc = -1;

    // Dedicated NDS 3D GLSL 1.20 shader (exact per-pixel 3D Fog + Highlight Shading + Decal + Alpha-Test + GPU Shadows!)
    private uint _3dShaderProgram;
    private int _u3dTexLoc = -1;
    private int _u3dHasTexLoc = -1;
    private int _u3dPolyModeLoc = -1;
    private int _u3dAlphaMinLoc = -1;
    private int _u3dFogOnLoc = -1;
    private int _u3dFogColorLoc = -1;
    private int _u3dFogOffsetLoc = -1;
    private int _u3dFogStepLoc = -1;
    private int _u3dFogTableLoc = -1;
    private int _u3dUseWBufLoc = -1;
    private int _u3dShadowModeLoc = -1;
    private int _u3dLightHdLoc = -1;
    private readonly float[] _fogTableUniform = new float[32];

    private GlCreateShaderDel? _glCreateShader;
    private GlShaderSourceDel? _glShaderSource;
    private GlCompileShaderDel? _glCompileShader;
    private GlGetShaderivDel? _glGetShaderiv;
    private GlDeleteShaderDel? _glDeleteShader;
    private GlCreateProgramDel? _glCreateProgram;
    private GlAttachShaderDel? _glAttachShader;
    private GlLinkProgramDel? _glLinkProgram;
    private GlGetProgramivDel? _glGetProgramiv;
    private GlUseProgramDel? _glUseProgram;
    private GlDeleteProgramDel? _glDeleteProgram;
    private GlGetUniformLocationDel? _glGetUniformLocation;
    private GlUniform1iDel? _glUniform1i;
    private GlUniform1fDel? _glUniform1f;
    private GlUniform2fDel? _glUniform2f;
    private GlUniform3fDel? _glUniform3f;
    private GlUniform1fvDel? _glUniform1fv;

    // Persistent 2D screen, 3D internal-resolution & HUD textures in GPU VRAM
    private uint _texBottom;
    private uint _texBottomBack;
    private uint _texTop;
    private uint _texHud;
    private uint _tex3dFb;
    private int _tex3dFbW;
    private int _tex3dFbH;
    private readonly byte[] _rgba256x192 = new byte[256 * 192 * 4];
    private byte[] _rgbaHud = Array.Empty<byte>();
    private byte[] _texDecodeScratch = new byte[256 * 256 * 4];

    // Cached NDS 3D textures in GPU VRAM
    private readonly Dictionary<(uint TexParam, uint PlttBase), CachedGlTex> _texCache = new();
    private readonly uint[] _tmpId = new uint[1];

    private struct CachedGlTex
    {
        public uint GlId;
        public long TexVersion;
        public bool LinearFilter;
        public int Width;
        public int Height;
        public long LastUsedFrame;
    }

    private long _frameIndex;

    public bool TryInitialize(IntPtr hdc)
    {
        if (!OperatingSystem.IsWindows() || hdc == IntPtr.Zero) return false;
        try
        {
            _hdc = hdc;
            var pfd = new PixelFormatDescriptor
            {
                nSize = (ushort)Marshal.SizeOf<PixelFormatDescriptor>(),
                nVersion = 1,
                dwFlags = 0x00000004u | 0x00000020u | 0x00000001u, // PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER
                iPixelType = 0, // PFD_TYPE_RGBA
                cColorBits = 32,
                cAlphaBits = 8,
                cDepthBits = 24,
                cStencilBits = 8, // 8-bit stencil for exact NDS hardware Translucent Polygon-ID rejection!
                iLayerType = 0 // PFD_MAIN_PLANE
            };

            int pf = ChoosePixelFormat(hdc, ref pfd);
            if (pf == 0) return false;
            if (!SetPixelFormat(hdc, pf, ref pfd)) return false;

            _hglrc = wglCreateContext(hdc);
            if (_hglrc == IntPtr.Zero) return false;
            if (!wglMakeCurrent(hdc, _hglrc))
            {
                wglDeleteContext(_hglrc);
                _hglrc = IntPtr.Zero;
                return false;
            }

            IntPtr rendererPtr = glGetString(GL_RENDERER);
            string rendererStr = rendererPtr != IntPtr.Zero ? (Marshal.PtrToStringAnsi(rendererPtr) ?? "OpenGL GPU") : "OpenGL GPU";
            GpuName = rendererStr.Trim();
            IsHardwareAccelerated = !GpuName.Contains("GDI Generic", StringComparison.OrdinalIgnoreCase);

            // Disable driver VSync so our exact 59.826 Hz Nintendo DS frame pacer stays lockstep-smooth
            IntPtr swapExtPtr = wglGetProcAddress("wglSwapIntervalEXT");
            if (swapExtPtr != IntPtr.Zero)
            {
                var setSwap = Marshal.GetDelegateForFunctionPointer<WglSwapIntervalExtDelegate>(swapExtPtr);
                setSwap(0);
            }

            _texBottom = CreateStreamingTexture(256, 192);
            _texBottomBack = CreateStreamingTexture(256, 192);
            _texTop = CreateStreamingTexture(256, 192);
            _texHud = CreateStreamingTexture(640, 360);

            TryInitGlslShaders();

            _initialized = true;
            return true;
        }
        catch
        {
            Dispose();
            return false;
        }
    }

    public void RenderFrame(
        int clientW,
        int clientH,
        NdsBus bus,
        uint[] bottomScreen256x192,
        uint[]? bottomBack256x192,
        uint[] topScreen256x192,
        uint[]? hudOverlay640x360,
        bool useDirectGpu3d,
        bool useSideBySide,
        bool showMinimap,
        bool expandMinimap,
        GraphicsSettings gfx)
    {
        if (!_initialized || clientW <= 0 || clientH <= 0) return;
        _frameIndex++;

        glViewport(0, 0, clientW, clientH);
        glDisable(GL_SCISSOR_TEST);
        glDisable(GL_STENCIL_TEST);
        glDisable(GL_CULL_FACE);
        glDisable(GL_DEPTH_TEST);
        glDisable(GL_ALPHA_TEST);
        glDisable(GL_BLEND);
        glDisable(GL_POLYGON_OFFSET_FILL);

        // Clear background (stencil 0x7F: bits 0..6 = unused polyId, bit 7 = 0 = no shadow volume)
        glClearColor(0.06f, 0.08f, 0.11f, 1.0f);
        glClearStencil(0x7F);
        glStencilMask(0xFF);
        glColorMask(1, 1, 1, 1);
        glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT | GL_STENCIL_BUFFER_BIT);

        // Keep 2D HUD, dialogues, and minimap CRISP (GL_NEAREST) — never blurry!
        // The graphics filter setting applies to 3D textures instead.
        UploadArgbTexture(_texBottom, 256, 192, bottomScreen256x192, GL_NEAREST);
        UploadArgbTexture(_texTop, 256, 192, topScreen256x192, GL_NEAREST);

        if (useSideBySide)
        {
            BeginOrtho2d(640, 360);
            DrawColoredBorder(11, 59, 306, 230, 0.23f, 0.27f, 0.35f);
            DrawColoredBorder(323, 59, 306, 230, 0.83f, 0.69f, 0.22f);
            DrawTexturedQuad(_texTop, 12, 60, 304, 228, blend: false);
            DrawTexturedQuad(_texBottom, 324, 60, 304, 228, blend: false);
        }
        else
        {
            if (useDirectGpu3d)
            {
                int scale = Math.Clamp(gfx.ResolutionScale, 1, 4);
                int target3dW = Math.Min(clientW, 256 * scale);
                int target3dH = Math.Min(clientH, 192 * scale);
                int postFlags = (gfx.Bloom ? 1 : 0)
                              | (gfx.Shadows == ShadowQuality.Enhanced ? 2 : 0)
                              | (gfx.CelOutline ? 4 : 0);
                bool shaderActive = ShadersAvailable && _shaderProgram != 0 && (gfx.ShaderMode != GpuShaderMode.Off || postFlags != 0);
                bool useScaled3dPass = shaderActive || target3dW < clientW || target3dH < clientH;

                bool hasBack2d = bottomBack256x192 is not null;
                if (hasBack2d)
                {
                    UploadArgbTexture(_texBottomBack, 256, 192, bottomBack256x192!, GL_NEAREST);
                }

                if (useScaled3dPass)
                {
                    // 1. Render 3D at chosen internal resolution on GPU!
                    glViewport(0, 0, target3dW, target3dH);
                    if (hasBack2d)
                    {
                        BeginOrtho2d(640, 360);
                        DrawTexturedQuad(_texBottomBack, 0, 0, 640, 360, blend: false);
                    }
                    Render3dOnGpu(bus.Gx, bus.Vram, gfx, preserveBack2d: hasBack2d);

                    // Copy GPU backbuffer -> GPU texture (zero CPU copy!) and present with optional GLSL post-shader!
                    Ensure3dFbTexture(target3dW, target3dH);
                    glBindTexture(GL_TEXTURE_2D, _tex3dFb);
                    glCopyTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, 0, 0, target3dW, target3dH);
                    int presentFilter = (gfx.BilinearFilter || shaderActive) ? GL_LINEAR : GL_NEAREST;
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, presentFilter);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, presentFilter);

                    glViewport(0, 0, clientW, clientH);
                    BeginOrtho2d(640, 360);
                    if (shaderActive)
                    {
                        BindPostShader((int)gfx.ShaderMode, postFlags, target3dW, target3dH);
                        DrawTexturedQuadFlippedY(_tex3dFb, 0, 0, 640, 360, blend: false);
                        UnbindPostShader();
                    }
                    else
                    {
                        DrawTexturedQuadFlippedY(_tex3dFb, 0, 0, 640, 360, blend: false);
                    }
                }
                else
                {
                    // Full window native resolution on GPU!
                    glViewport(0, 0, clientW, clientH);
                    if (hasBack2d)
                    {
                        BeginOrtho2d(640, 360);
                        DrawTexturedQuad(_texBottomBack, 0, 0, 640, 360, blend: false);
                    }
                    Render3dOnGpu(bus.Gx, bus.Vram, gfx, preserveBack2d: hasBack2d);
                    BeginOrtho2d(640, 360);
                }

                // 2. Apply Engine A BLDY brightness effect on BG0 (3D layer) if targeted before HUD overlay
                DrawBg0BldyOverlay(bus, 0x04000000u);

                // 3. Composite crisp 2D HUD/sprites from Engine A (priority <= BG0) transparently over GPU 3D (unaffected by shader!)
                DrawTexturedQuad(_texBottom, 0, 0, 640, 360, blend: true);

                // 4. Apply Engine A MASTER_BRIGHT fade on GPU
                DrawMasterBrightOverlay(bus, 0x04000000u);
            }
            else
            {
                BeginOrtho2d(640, 360);
                bool shader2d = ShadersAvailable && _shaderProgram != 0 && gfx.ShaderMode == GpuShaderMode.RetroDs;
                if (shader2d)
                {
                    BindPostShader((int)gfx.ShaderMode, 0, 256, 192);
                    DrawTexturedQuad(_texBottom, 0, 0, 640, 360, blend: false);
                    UnbindPostShader();
                }
                else
                {
                    DrawTexturedQuad(_texBottom, 0, 0, 640, 360, blend: false);
                }
            }

            // 4. Secondary screen (Top Screen Map!) in bottom-right corner (hidden on logos, file select, menus, and mouse hover)
            if (showMinimap)
            {
                int mapW = expandMinimap ? 224 : 144;
                int mapH = expandMinimap ? 168 : 108;
                int mapX = 640 - mapW - 8;
                int mapY = 360 - mapH - 8;
                DrawColoredBorder(mapX - 2, mapY - 2, mapW + 4, mapH + 4, 0.83f, 0.69f, 0.22f);
                DrawTexturedQuad(_texTop, mapX, mapY, mapW, mapH, blend: false);
            }
        }

        // 5. Crisp FPS / [F2 GFX] / Options menu overlay
        if (hudOverlay640x360 is not null)
        {
            UploadArgbTexture(_texHud, 640, 360, hudOverlay640x360, GL_NEAREST);
            BeginOrtho2d(640, 360);
            DrawTexturedQuad(_texHud, 0, 0, 640, 360, blend: true);
        }

        SwapBuffers(_hdc);

        // Periodically prune old cached NDS textures so GPU VRAM stays tiny
        if ((_frameIndex & 255) == 0 && _texCache.Count > 384)
        {
            PruneTextureCache();
        }
    }

    private void Render3dOnGpu(GxCommandLog gx, VramController vram, GraphicsSettings gfx, bool preserveBack2d)
    {
        uint cc = gx.ClearColor;
        float ca = ((cc >> 24) & 0xFF) / 255f;
        glClearStencil(0x7F);
        glStencilMask(0xFF);
        glColorMask(1, 1, 1, 1);
        if (!preserveBack2d || ca > 0.05f)
        {
            float cr = ((cc >> 16) & 0xFF) / 255f;
            float cg = ((cc >> 8) & 0xFF) / 255f;
            float cb = (cc & 0xFF) / 255f;
            glClearColor(cr, cg, cb, 1.0f);
            glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT | GL_STENCIL_BUFFER_BIT);
        }
        else
        {
            glClear(GL_DEPTH_BUFFER_BIT | GL_STENCIL_BUFFER_BIT);
        }

        var tris = gx.RenderedTriangles;
        if (tris.Count == 0) return;

        glMatrixMode(GL_PROJECTION);
        glLoadIdentity();
        glMatrixMode(GL_MODELVIEW);
        glLoadIdentity();

        glEnable(GL_DEPTH_TEST);
        glEnable(GL_ALPHA_TEST);
        glAlphaFunc(GL_GREATER, 0.02f);
        // NDS screen-space front winding (area > 0 in Y-down) corresponds to GL_CCW in OpenGL Y-up!
        glFrontFace(GL_CCW);

        ReadOnlySpan<Vector3> toonTable = gx.ToonTable;
        bool highlightShading = gx.HighlightShading;
        bool texMapEnabled = gx.TextureMappingEnabled;
        bool alphaBlendOn = gx.AlphaBlendEnabled;
        bool fogMasterOn = gx.FogEnabled && !gx.FogAlphaOnly;
        bool linearFilter = gfx.BilinearFilter;
        float lightBoost = gfx.EnhancedLighting ? 1.08f : 1.0f;
        float hwAlphaRef = gx.AlphaTestEnabled ? (gx.AlphaTestRef / 31.0f) : 0.01f;

        bool use3dShader = _3dShaderProgram != 0;
        if (use3dShader)
        {
            _glUseProgram?.Invoke(_3dShaderProgram);
            if (_u3dTexLoc >= 0) _glUniform1i?.Invoke(_u3dTexLoc, 0);
            if (_u3dUseWBufLoc >= 0) _glUniform1i?.Invoke(_u3dUseWBufLoc, gx.UseWBuffer ? 1 : 0);
            if (_u3dShadowModeLoc >= 0) _glUniform1i?.Invoke(_u3dShadowModeLoc, (int)gfx.Shadows);
            if (_u3dLightHdLoc >= 0) _glUniform1i?.Invoke(_u3dLightHdLoc, gfx.EnhancedLighting ? 1 : 0);
            if (fogMasterOn)
            {
                uint fc = gx.FogColor;
                if (_u3dFogColorLoc >= 0) _glUniform3f?.Invoke(_u3dFogColorLoc, ((fc >> 16) & 0xFF) / 255f, ((fc >> 8) & 0xFF) / 255f, (fc & 0xFF) / 255f);
                if (_u3dFogOffsetLoc >= 0) _glUniform1f?.Invoke(_u3dFogOffsetLoc, gx.FogOffset);
                if (_u3dFogStepLoc >= 0) _glUniform1f?.Invoke(_u3dFogStepLoc, Math.Max(1, 0x400 >> Math.Min(10, gx.FogShift)));
                ReadOnlySpan<byte> ft = gx.FogTable;
                for (int k = 0; k < 32; k++) _fogTableUniform[k] = ft[k] / 127f;
                if (_u3dFogTableLoc >= 0) _glUniform1fv?.Invoke(_u3dFogTableLoc, 32, _fogTableUniform);
            }
        }

        for (int pass = 0; pass < 2; pass++)
        {
            bool wantTrans = pass == 1;
            if (wantTrans)
            {
                if (alphaBlendOn)
                {
                    glEnable(GL_BLEND);
                    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
                }
                else
                {
                    glDisable(GL_BLEND);
                }
                glEnable(GL_STENCIL_TEST);
                glStencilOp(GL_KEEP, GL_KEEP, GL_STENCIL_REPLACE);
            }
            else
            {
                glDisable(GL_BLEND);
                glDisable(GL_STENCIL_TEST);
                glDepthMask(1);
            }

            for (int i = 0; i < tris.Count; i++)
            {
                var tri = tris[i];
                uint polyAttr = tri.PolyAttr;
                int polyMode = (int)((polyAttr >> 4) & 3);
                int polyId = (int)((polyAttr >> 24) & 0x3F);

                // Exact NDS Hardware Stencil Shadow Volumes (polyMode == 3)!
                // Drawn during Pass 1 (after all opaque geometry has written the depth buffer):
                //   polyId == 0 -> Mask Volume: sets stencil bit 0x80 on Z-fail (no color/depth write)
                //   polyId != 0 -> Shadow Fill: shades only where stencil bit 0x80 is set, then clears bit 0x80
                if (polyMode == 3)
                {
                    if (!wantTrans) continue;

                    bool shShowBack = (polyAttr & (1u << 6)) != 0;
                    bool shShowFront = (polyAttr & (1u << 7)) != 0;
                    if (!shShowFront && !shShowBack) continue;
                    if (shShowFront && shShowBack) glDisable(GL_CULL_FACE);
                    else { glEnable(GL_CULL_FACE); glCullFace(shShowFront ? GL_BACK : GL_FRONT); }

                    glDepthFunc(GL_LEQUAL);
                    glDepthMask(0);
                    glDisable(GL_TEXTURE_2D);

                    if (polyId == 0)
                    {
                        // Shadow Mask Volume: mark stencil bit 0x80 where depth fails!
                        glColorMask(0, 0, 0, 0);
                        glStencilMask(0x80);
                        glStencilFunc(GL_ALWAYS, 0x80, 0x80);
                        glStencilOp(GL_KEEP, GL_STENCIL_REPLACE, GL_KEEP);
                        if (use3dShader)
                        {
                            if (_u3dHasTexLoc >= 0) _glUniform1i?.Invoke(_u3dHasTexLoc, 0);
                            if (_u3dPolyModeLoc >= 0) _glUniform1i?.Invoke(_u3dPolyModeLoc, 0);
                            if (_u3dAlphaMinLoc >= 0) _glUniform1f?.Invoke(_u3dAlphaMinLoc, 0.0f);
                            if (_u3dFogOnLoc >= 0) _glUniform1i?.Invoke(_u3dFogOnLoc, 0);
                        }
                        glBegin(GL_TRIANGLES);
                        EmitVertex(tri.A, 0, toonTable, false, 1.0f, 1.0f, false, 1f, 1f, use3dShader);
                        EmitVertex(tri.B, 0, toonTable, false, 1.0f, 1.0f, false, 1f, 1f, use3dShader);
                        EmitVertex(tri.C, 0, toonTable, false, 1.0f, 1.0f, false, 1f, 1f, use3dShader);
                        glEnd();
                        glColorMask(1, 1, 1, 1);
                    }
                    else
                    {
                        // Shadow Fill Volume: shade pixels marked with bit 0x80, then clear bit 0x80!
                        int shAlpha5 = (int)((polyAttr >> 16) & 0x1F);
                        float shAlpha = shAlpha5 == 0 ? 0.5f : (shAlpha5 / 31.0f);
                        if (gfx.Shadows == ShadowQuality.Soft) shAlpha *= 0.88f;
                        else if (gfx.Shadows == ShadowQuality.Enhanced) shAlpha = MathF.Min(0.85f, shAlpha * 1.12f);

                        glColorMask(1, 1, 1, 1);
                        glStencilMask(0x80);
                        glStencilFunc(GL_EQUAL, 0x80, 0x80);
                        glStencilOp(GL_KEEP, GL_KEEP, GL_ZERO);
                        if (use3dShader)
                        {
                            if (_u3dHasTexLoc >= 0) _glUniform1i?.Invoke(_u3dHasTexLoc, 0);
                            if (_u3dPolyModeLoc >= 0) _glUniform1i?.Invoke(_u3dPolyModeLoc, 0);
                            if (_u3dAlphaMinLoc >= 0) _glUniform1f?.Invoke(_u3dAlphaMinLoc, 0.01f);
                            if (_u3dFogOnLoc >= 0) _glUniform1i?.Invoke(_u3dFogOnLoc, 0);
                        }
                        glBegin(GL_TRIANGLES);
                        EmitVertex(tri.A, 0, toonTable, false, shAlpha, 1.0f, false, 1f, 1f, use3dShader);
                        EmitVertex(tri.B, 0, toonTable, false, shAlpha, 1.0f, false, 1f, 1f, use3dShader);
                        EmitVertex(tri.C, 0, toonTable, false, shAlpha, 1.0f, false, 1f, 1f, use3dShader);
                        glEnd();
                    }
                    continue;
                }

                int texFmt = texMapEnabled ? (int)((tri.TexParam >> 26) & 7) : 0;
                int polyAlpha5 = (int)((polyAttr >> 16) & 0x1F);
                // NDS A3I5 (fmt 1) and A5I3 (fmt 6) textures carry per-texel alpha (used for vortex swirls, water, soft shadows!)
                bool isTrans = (polyAlpha5 is > 0 and < 31) || texFmt == 1 || texFmt == 6;
                if (isTrans != wantTrans) continue;

                // Backface / Frontface culling
                bool showBack = (polyAttr & (1u << 6)) != 0;
                bool showFront = (polyAttr & (1u << 7)) != 0;
                if (!showFront && !showBack) continue;
                if (showFront && showBack)
                {
                    glDisable(GL_CULL_FACE);
                }
                else
                {
                    glEnable(GL_CULL_FACE);
                    glCullFace(showFront ? GL_BACK : GL_FRONT);
                }

                // Exact NDS Translucent Polygon-ID rejection via Stencil Buffer bits 0..6 (cleared to 0x7F; polyId is 0..63!)
                if (wantTrans)
                {
                    glStencilMask(0x7F);
                    glStencilFunc(GL_NOTEQUAL, polyId, 0x7F);
                    glStencilOp(GL_KEEP, GL_KEEP, GL_STENCIL_REPLACE);
                }

                // Depth test mode & depth write mask:
                // Use exact GL_EQUAL for NDS DepthTestEqual (never pull background storybook cards forward with polygon offset!)
                bool depthEqual = (polyAttr & (1u << 14)) != 0;
                glDepthFunc(depthEqual ? GL_EQUAL : GL_LEQUAL);
                glDisable(GL_POLYGON_OFFSET_FILL);

                float alphaMin;
                if (wantTrans)
                {
                    bool updateDepth = (polyAttr & (1u << 11)) != 0;
                    glDepthMask(updateDepth ? (byte)1 : (byte)0);
                    alphaMin = MathF.Max(0.015f, hwAlphaRef);
                }
                else
                {
                    // Clean cutout alpha threshold prevents dark bilinear fringes on trees/grass/fences
                    alphaMin = MathF.Max(linearFilter ? 0.45f : 0.10f, hwAlphaRef);
                }
                glAlphaFunc(GL_GREATER, alphaMin);

                float alpha = polyAlpha5 == 0 ? 1.0f : (polyAlpha5 / 31.0f);

                float invTexW = 1f;
                float invTexH = 1f;

                if (texFmt != 0)
                {
                    // Soft/Enhanced shadows smoothly filter A3I5/A5I3 drop-shadow textures even if global filter is Pixel Native!
                    bool useTexLinear = linearFilter || (gfx.Shadows != ShadowQuality.Native && (texFmt == 1 || texFmt == 6));
                    var cached = GetOrUploadNdsTexture(vram, tri.TexParam, tri.PlttBase, useTexLinear);
                    invTexW = 1f / cached.Width;
                    invTexH = 1f / cached.Height;
                    glEnable(GL_TEXTURE_2D);
                    glBindTexture(GL_TEXTURE_2D, cached.GlId);
                    if (!use3dShader) glTexEnvi(GL_TEXTURE_ENV, GL_TEXTURE_ENV_MODE, polyMode == 1 ? GL_DECAL : GL_MODULATE);
                }
                else
                {
                    glDisable(GL_TEXTURE_2D);
                }

                if (use3dShader)
                {
                    if (_u3dHasTexLoc >= 0) _glUniform1i?.Invoke(_u3dHasTexLoc, texFmt != 0 ? 1 : 0);
                    if (_u3dPolyModeLoc >= 0) _glUniform1i?.Invoke(_u3dPolyModeLoc, polyMode == 2 && highlightShading ? 2 : (polyMode == 1 ? 1 : 0));
                    if (_u3dAlphaMinLoc >= 0) _glUniform1f?.Invoke(_u3dAlphaMinLoc, alphaMin);
                    bool polyFog = fogMasterOn && ((polyAttr & (1u << 15)) != 0);
                    if (_u3dFogOnLoc >= 0) _glUniform1i?.Invoke(_u3dFogOnLoc, polyFog ? 1 : 0);
                }

                glBegin(GL_TRIANGLES);
                EmitVertex(tri.A, polyMode, toonTable, highlightShading, alpha, lightBoost, texFmt != 0, invTexW, invTexH, use3dShader);
                EmitVertex(tri.B, polyMode, toonTable, highlightShading, alpha, lightBoost, texFmt != 0, invTexW, invTexH, use3dShader);
                EmitVertex(tri.C, polyMode, toonTable, highlightShading, alpha, lightBoost, texFmt != 0, invTexW, invTexH, use3dShader);
                glEnd();
            }
        }

        if (use3dShader)
        {
            _glUseProgram?.Invoke(0);
        }

        glColorMask(1, 1, 1, 1);
        glStencilMask(0xFF);
        glDepthMask(1);
        glDepthFunc(GL_LEQUAL);
        glDisable(GL_STENCIL_TEST);
        glDisable(GL_POLYGON_OFFSET_FILL);
        glDisable(GL_CULL_FACE);
        glDisable(GL_DEPTH_TEST);
        glDisable(GL_ALPHA_TEST);
        glDisable(GL_BLEND);
    }

    private static void EmitVertex(
        in GxCommandLog.SubmittedVertex v,
        int polyMode,
        ReadOnlySpan<Vector3> toonTable,
        bool highlightShading,
        float alpha,
        float lightBoost,
        bool hasTex,
        float invTexW,
        float invTexH,
        bool use3dShader)
    {
        float r = v.R;
        float g = v.G;
        float b = v.B;
        float hr = 0f, hg = 0f, hb = 0f;

        if (polyMode == 2 && toonTable.Length >= 32)
        {
            float baseR = r;
            int toonIdx = Math.Clamp((int)(baseR * 31f), 0, 31);
            Vector3 tc = toonTable[toonIdx];
            if (highlightShading)
            {
                if (use3dShader)
                {
                    // Exact NDS Highlight Shading: modulate by baseR, then ADD toon highlight in fragment shader!
                    r = baseR; g = baseR; b = baseR;
                    hr = tc.X; hg = tc.Y; hb = tc.Z;
                }
                else
                {
                    r = MathF.Min(1f, baseR + tc.X);
                    g = MathF.Min(1f, baseR + tc.Y);
                    b = MathF.Min(1f, baseR + tc.Z);
                }
            }
            else
            {
                r = tc.X;
                g = tc.Y;
                b = tc.Z;
            }
        }

        if (lightBoost > 1f)
        {
            r = MathF.Min(1f, r * lightBoost);
            g = MathF.Min(1f, g * lightBoost);
            b = MathF.Min(1f, b * lightBoost);
        }

        if (use3dShader)
        {
            // Pass additive highlight RGB via glNormal3f (zero extra VAO/attrib overhead in GLSL 1.20!)
            glNormal3f(hr, hg, hb);
        }
        if (hasTex)
        {
            glTexCoord2f(v.U * invTexW, v.V * invTexH);
        }
        glColor4f(r, g, b, alpha);
        glVertex4f(v.ClipPos.X, v.ClipPos.Y, v.ClipPos.Z, v.ClipPos.W);
    }

    private CachedGlTex GetOrUploadNdsTexture(VramController vram, uint texParam, uint plttBase, bool linearFilter)
    {
        int texFmt = (int)((texParam >> 26) & 7);
        int texW = 8 << (int)((texParam >> 20) & 7);
        int texH = 8 << (int)((texParam >> 23) & 7);
        uint texOff = (texParam & 0xFFFF) << 3;
        uint plttOff = texFmt == 2 ? (plttBase << 3) : (plttBase << 4);
        bool color0Trans = (texParam & (1u << 29)) != 0;

        // Exact VRAM TexVersion invalidation: guarantees animated/swapped storybook cards ALWAYS refresh on GPU!
        long vramVer = vram.TexVersion;
        var key = (texParam, plttBase);
        if (_texCache.TryGetValue(key, out var cached) && cached.TexVersion == vramVer && cached.LinearFilter == linearFilter)
        {
            cached.LastUsedFrame = _frameIndex;
            _texCache[key] = cached;
            return cached;
        }

        int byteCount = texW * texH * 4;
        if (_texDecodeScratch.Length < byteCount) _texDecodeScratch = new byte[byteCount];

        int p = 0;
        for (int y = 0; y < texH; y++)
        {
            for (int x = 0; x < texW; x++)
            {
                uint argb = GxCommandLog.SampleTexture(vram, texFmt, texOff, plttOff, texW, x, y, color0Trans);
                _texDecodeScratch[p++] = (byte)((argb >> 16) & 0xFF);
                _texDecodeScratch[p++] = (byte)((argb >> 8) & 0xFF);
                _texDecodeScratch[p++] = (byte)(argb & 0xFF);
                _texDecodeScratch[p++] = (byte)(argb >> 24);
            }
        }

        uint glId = cached.GlId;
        if (glId == 0)
        {
            glGenTextures(1, _tmpId);
            glId = _tmpId[0];
        }

        glBindTexture(GL_TEXTURE_2D, glId);
        // Apply 3D texture filtering to ALL 3D textures (including 4x4 compressed!) when BilinearFilter is ON
        int glFilter = linearFilter ? GL_LINEAR : GL_NEAREST;
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, glFilter);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, glFilter);

        bool repeatS = (texParam & (1u << 16)) != 0;
        bool repeatT = (texParam & (1u << 17)) != 0;
        bool flipS = (texParam & (1u << 18)) != 0;
        bool flipT = (texParam & (1u << 19)) != 0;
        int wrapS = !repeatS ? GL_CLAMP_TO_EDGE : (flipS ? GL_MIRRORED_REPEAT : GL_REPEAT);
        int wrapT = !repeatT ? GL_CLAMP_TO_EDGE : (flipT ? GL_MIRRORED_REPEAT : GL_REPEAT);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, wrapS);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, wrapT);

        GCHandle pin = GCHandle.Alloc(_texDecodeScratch, GCHandleType.Pinned);
        try
        {
            glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, texW, texH, 0, GL_RGBA, GL_UNSIGNED_BYTE, pin.AddrOfPinnedObject());
        }
        finally
        {
            pin.Free();
        }

        var entry = new CachedGlTex
        {
            GlId = glId,
            TexVersion = vramVer,
            LinearFilter = linearFilter,
            Width = texW,
            Height = texH,
            LastUsedFrame = _frameIndex
        };
        _texCache[key] = entry;
        return entry;
    }

    private void PruneTextureCache()
    {
        long cutoff = _frameIndex - 180;
        var toRemove = new List<(uint, uint)>();
        foreach (var kv in _texCache)
        {
            if (kv.Value.LastUsedFrame < cutoff)
            {
                _tmpId[0] = kv.Value.GlId;
                glDeleteTextures(1, _tmpId);
                toRemove.Add(kv.Key);
            }
        }
        foreach (var k in toRemove) _texCache.Remove(k);
    }

    private void Ensure3dFbTexture(int w, int h)
    {
        if (_tex3dFb != 0 && _tex3dFbW == w && _tex3dFbH == h) return;
        if (_tex3dFb == 0)
        {
            glGenTextures(1, _tmpId);
            _tex3dFb = _tmpId[0];
        }
        _tex3dFbW = w;
        _tex3dFbH = h;
        glBindTexture(GL_TEXTURE_2D, _tex3dFb);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, IntPtr.Zero);
    }

    private static void DrawTexturedQuadFlippedY(uint texId, float x, float y, float w, float h, bool blend)
    {
        glEnable(GL_TEXTURE_2D);
        glBindTexture(GL_TEXTURE_2D, texId);
        glTexEnvi(GL_TEXTURE_ENV, GL_TEXTURE_ENV_MODE, GL_REPLACE);
        if (blend)
        {
            glEnable(GL_BLEND);
            glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
        }
        else
        {
            glDisable(GL_BLEND);
        }

        glColor4f(1f, 1f, 1f, 1f);
        glBegin(GL_QUADS);
        glTexCoord2f(0f, 1f); glVertex2f(x, y);
        glTexCoord2f(1f, 1f); glVertex2f(x + w, y);
        glTexCoord2f(1f, 0f); glVertex2f(x + w, y + h);
        glTexCoord2f(0f, 0f); glVertex2f(x, y + h);
        glEnd();
    }

    private uint CreateStreamingTexture(int w, int h)
    {
        glGenTextures(1, _tmpId);
        uint id = _tmpId[0];
        glBindTexture(GL_TEXTURE_2D, id);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, IntPtr.Zero);
        return id;
    }

    private void UploadArgbTexture(uint texId, int w, int h, uint[] argb, int filter)
    {
        byte[] dst;
        if (w == 256 && h == 192)
        {
            dst = _rgba256x192;
        }
        else
        {
            int needed = w * h * 4;
            if (_rgbaHud.Length < needed) _rgbaHud = new byte[needed];
            dst = _rgbaHud;
        }

        int count = w * h;
        for (int i = 0, p = 0; i < count; i++)
        {
            uint c = argb[i];
            dst[p++] = (byte)((c >> 16) & 0xFF);
            dst[p++] = (byte)((c >> 8) & 0xFF);
            dst[p++] = (byte)(c & 0xFF);
            dst[p++] = (byte)(c >> 24);
        }

        glBindTexture(GL_TEXTURE_2D, texId);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, filter);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, filter);

        GCHandle pin = GCHandle.Alloc(dst, GCHandleType.Pinned);
        try
        {
            glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, w, h, GL_RGBA, GL_UNSIGNED_BYTE, pin.AddrOfPinnedObject());
        }
        finally
        {
            pin.Free();
        }
    }

    private static void BeginOrtho2d(int w, int h)
    {
        glMatrixMode(GL_PROJECTION);
        glLoadIdentity();
        glOrtho(0, w, h, 0, -1, 1);
        glMatrixMode(GL_MODELVIEW);
        glLoadIdentity();
    }

    private static void DrawTexturedQuad(uint texId, float x, float y, float w, float h, bool blend)
    {
        glEnable(GL_TEXTURE_2D);
        glBindTexture(GL_TEXTURE_2D, texId);
        glTexEnvi(GL_TEXTURE_ENV, GL_TEXTURE_ENV_MODE, GL_REPLACE);
        if (blend)
        {
            glEnable(GL_BLEND);
            glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
        }
        else
        {
            glDisable(GL_BLEND);
        }

        glColor4f(1f, 1f, 1f, 1f);
        glBegin(GL_QUADS);
        glTexCoord2f(0f, 0f); glVertex2f(x, y);
        glTexCoord2f(1f, 0f); glVertex2f(x + w, y);
        glTexCoord2f(1f, 1f); glVertex2f(x + w, y + h);
        glTexCoord2f(0f, 1f); glVertex2f(x, y + h);
        glEnd();
    }

    private static void DrawColoredBorder(float x, float y, float w, float h, float r, float g, float b)
    {
        glDisable(GL_TEXTURE_2D);
        glDisable(GL_BLEND);
        glColor4f(r, g, b, 1f);
        glBegin(GL_QUADS);
        glVertex2f(x, y); glVertex2f(x + w, y); glVertex2f(x + w, y + h); glVertex2f(x, y + h);
        glEnd();
    }

    private static void DrawBg0BldyOverlay(NdsBus bus, uint ioBase)
    {
        ushort bldCnt = bus.Read16(ioBase + 0x50);
        int mode = (bldCnt >> 6) & 3;
        if (mode is not (2 or 3) || (bldCnt & 0x0001) == 0) return; // Only when BG0 (3D) is in Target 1!
        int evy = Math.Min(16, bus.Read16(ioBase + 0x54) & 0x1F);
        if (evy == 0) return;

        float a = evy / 16f;
        float c = mode == 2 ? 1f : 0f;
        glDisable(GL_TEXTURE_2D);
        glEnable(GL_BLEND);
        glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
        glColor4f(c, c, c, a);
        glBegin(GL_QUADS);
        glVertex2f(0, 0); glVertex2f(640, 0); glVertex2f(640, 360); glVertex2f(0, 360);
        glEnd();
    }

    private static void DrawMasterBrightOverlay(NdsBus bus, uint ioBase)
    {
        ushort mb = bus.Read16(ioBase + 0x6C);
        int mode = (mb >> 14) & 3;
        int factor = Math.Min(16, mb & 0x1F);
        if (mode is not (1 or 2) || factor == 0) return;

        float a = factor / 16f;
        float c = mode == 1 ? 1f : 0f;
        glDisable(GL_TEXTURE_2D);
        glEnable(GL_BLEND);
        glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
        glColor4f(c, c, c, a);
        glBegin(GL_QUADS);
        glVertex2f(0, 0); glVertex2f(640, 0); glVertex2f(640, 360); glVertex2f(0, 360);
        glEnd();
    }

    private void TryInitGlslShaders()
    {
        try
        {
            _glCreateShader = LoadGlProc<GlCreateShaderDel>("glCreateShader");
            _glShaderSource = LoadGlProc<GlShaderSourceDel>("glShaderSource");
            _glCompileShader = LoadGlProc<GlCompileShaderDel>("glCompileShader");
            _glGetShaderiv = LoadGlProc<GlGetShaderivDel>("glGetShaderiv");
            _glDeleteShader = LoadGlProc<GlDeleteShaderDel>("glDeleteShader");
            _glCreateProgram = LoadGlProc<GlCreateProgramDel>("glCreateProgram");
            _glAttachShader = LoadGlProc<GlAttachShaderDel>("glAttachShader");
            _glLinkProgram = LoadGlProc<GlLinkProgramDel>("glLinkProgram");
            _glGetProgramiv = LoadGlProc<GlGetProgramivDel>("glGetProgramiv");
            _glUseProgram = LoadGlProc<GlUseProgramDel>("glUseProgram");
            _glDeleteProgram = LoadGlProc<GlDeleteProgramDel>("glDeleteProgram");
            _glGetUniformLocation = LoadGlProc<GlGetUniformLocationDel>("glGetUniformLocation");
            _glUniform1i = LoadGlProc<GlUniform1iDel>("glUniform1i");
            _glUniform1f = LoadGlProc<GlUniform1fDel>("glUniform1f");
            _glUniform2f = LoadGlProc<GlUniform2fDel>("glUniform2f");
            _glUniform3f = LoadGlProc<GlUniform3fDel>("glUniform3f");
            _glUniform1fv = LoadGlProc<GlUniform1fvDel>("glUniform1fv");

            if (_glCreateShader is null || _glShaderSource is null || _glCompileShader is null ||
                _glCreateProgram is null || _glAttachShader is null || _glLinkProgram is null ||
                _glUseProgram is null || _glGetUniformLocation is null || _glUniform1i is null || _glUniform2f is null)
            {
                return;
            }

            const string vertSrc = """
                #version 120
                void main() {
                    gl_TexCoord[0] = gl_MultiTexCoord0;
                    gl_Position = gl_ModelViewProjectionMatrix * gl_Vertex;
                }
                """;

            const string fragSrc = """
                #version 120
                uniform sampler2D uTex;
                uniform int uMode;
                uniform int uPostFlags;
                uniform vec2 uTexel;
                uniform vec2 uRes;

                float luma(vec3 c) { return dot(c, vec3(0.299, 0.587, 0.114)); }

                vec3 sampleBright(vec2 uv) {
                    vec3 c = texture2D(uTex, uv).rgb;
                    float l = luma(c);
                    float w = smoothstep(0.68, 0.96, l);
                    return c * w;
                }

                vec3 casSharpen(vec2 uv, float strength) {
                    vec3 c = texture2D(uTex, uv).rgb;
                    vec3 n = texture2D(uTex, uv + vec2(0.0, -uTexel.y)).rgb;
                    vec3 s = texture2D(uTex, uv + vec2(0.0,  uTexel.y)).rgb;
                    vec3 e = texture2D(uTex, uv + vec2( uTexel.x, 0.0)).rgb;
                    vec3 w = texture2D(uTex, uv + vec2(-uTexel.x, 0.0)).rgb;
                    vec3 mn = min(c, min(min(n, s), min(e, w)));
                    vec3 mx = max(c, max(max(n, s), max(e, w)));
                    vec3 amp = clamp(min(mn, 1.0 - mx) / max(mx, vec3(0.001)), 0.0, 1.0);
                    amp = sqrt(amp);
                    vec3 weight = -amp * (0.125 + 0.075 * strength);
                    vec3 outC = (c + (n + s + e + w) * weight) / (1.0 + 4.0 * weight);
                    return clamp(outC, 0.0, 1.0);
                }

                void main() {
                    vec2 uv = gl_TexCoord[0].xy;
                    vec3 col = texture2D(uTex, uv).rgb;

                    if (uMode == 1) {
                        // WIND WAKER HD: Subtle CAS + Sunny 9-tap Bloom + Filmic Vibrance
                        vec3 base = casSharpen(uv, 0.55);
                        vec2 r1 = uTexel * 2.5;
                        vec2 r2 = uTexel * 5.0;
                        vec3 bloom = sampleBright(uv) * 0.20;
                        bloom += (sampleBright(uv + vec2( r1.x, 0.0)) + sampleBright(uv + vec2(-r1.x, 0.0)) +
                                  sampleBright(uv + vec2(0.0,  r1.y)) + sampleBright(uv + vec2(0.0, -r1.y))) * 0.12;
                        bloom += (sampleBright(uv + vec2( r2.x,  r2.y)) + sampleBright(uv + vec2(-r2.x,  r2.y)) +
                                  sampleBright(uv + vec2( r2.x, -r2.y)) + sampleBright(uv + vec2(-r2.x, -r2.y))) * 0.08;
                        vec3 c = base + bloom * vec3(0.42, 0.39, 0.32);
                        // Sunny vibrance & gentle S-curve contrast
                        float l = luma(c);
                        c = mix(vec3(l), c, 1.18);
                        c = c * vec3(1.03, 1.01, 0.98);
                        c = clamp((c - 0.5) * 1.06 + 0.5, 0.0, 1.0);
                        gl_FragColor = vec4(c, 1.0);
                        return;
                    }

                    if (uMode == 2) {
                        // CEL ANIME: Soft Sobel ink outlines + crisp cel vibrance
                        vec2 t = uTexel * 1.15;
                        float tl = luma(texture2D(uTex, uv + vec2(-t.x, -t.y)).rgb);
                        float tc = luma(texture2D(uTex, uv + vec2( 0.0, -t.y)).rgb);
                        float tr = luma(texture2D(uTex, uv + vec2( t.x, -t.y)).rgb);
                        float ml = luma(texture2D(uTex, uv + vec2(-t.x,  0.0)).rgb);
                        float mr = luma(texture2D(uTex, uv + vec2( t.x,  0.0)).rgb);
                        float bl = luma(texture2D(uTex, uv + vec2(-t.x,  t.y)).rgb);
                        float bc = luma(texture2D(uTex, uv + vec2( 0.0,  t.y)).rgb);
                        float br = luma(texture2D(uTex, uv + vec2( t.x,  t.y)).rgb);
                        float gx = -tl - 2.0 * ml - bl + tr + 2.0 * mr + br;
                        float gy = -tl - 2.0 * tc - tr + bl + 2.0 * bc + br;
                        float edge = smoothstep(0.24, 0.62, sqrt(gx * gx + gy * gy));
                        vec3 c = casSharpen(uv, 0.4);
                        float l = luma(c);
                        c = mix(vec3(l), c, 1.24);
                        vec3 ink = vec3(0.11, 0.09, 0.14);
                        c = mix(c, ink, edge * 0.62);
                        gl_FragColor = vec4(clamp(c, 0.0, 1.0), 1.0);
                        return;
                    }

                    if (uMode == 3) {
                        // NITIDEZ HD: Contrast Adaptive Sharpening (CAS)
                        vec3 c = casSharpen(uv, 1.0);
                        float l = luma(c);
                        c = mix(vec3(l), c, 1.06);
                        gl_FragColor = vec4(clamp(c, 0.0, 1.0), 1.0);
                        return;
                    }

                    if (uMode == 4) {
                        // CINEMA CALIDO: Golden highlights + cool shadows + soft bloom + gentle vignette
                        vec2 r1 = uTexel * 3.5;
                        vec3 bloom = (sampleBright(uv + vec2( r1.x,  r1.y)) + sampleBright(uv + vec2(-r1.x,  r1.y)) +
                                      sampleBright(uv + vec2( r1.x, -r1.y)) + sampleBright(uv + vec2(-r1.x, -r1.y))) * 0.16;
                        vec3 c = col + bloom * vec3(0.45, 0.34, 0.22);
                        float l = luma(c);
                        vec3 shadows = c * vec3(0.92, 0.96, 1.06);
                        vec3 highs   = c * vec3(1.08, 1.02, 0.90);
                        c = mix(shadows, highs, smoothstep(0.2, 0.8, l));
                        c = clamp((c - 0.5) * 1.08 + 0.5, 0.0, 1.0);
                        vec2 d = (uv - 0.5) * vec2(1.15, 1.0);
                        float vig = 1.0 - smoothstep(0.42, 0.86, dot(d, d)) * 0.24;
                        gl_FragColor = vec4(c * vig, 1.0);
                        return;
                    }

                    if (uMode == 5) {
                        // RETRO DS LCD: Subtle Nintendo DS Lite pixel grid + authentic gamma
                        vec2 cell = fract(uv * vec2(256.0, 192.0));
                        float gx = smoothstep(0.0, 0.14, cell.x) * smoothstep(1.0, 0.86, cell.x);
                        float gy = smoothstep(0.0, 0.14, cell.y) * smoothstep(1.0, 0.86, cell.y);
                        float mask = mix(0.84, 1.0, gx * gy);
                        vec3 c = pow(clamp(col, 0.0, 1.0), vec3(1.06)) * mask;
                        gl_FragColor = vec4(c, 1.0);
                        return;
                    }

                    // Default mode (uMode == 0): apply individual GPU toggles (Bloom / Enhanced Shadow AO / Cel Outline)
                    vec3 c = col;
                    if ((uPostFlags - (uPostFlags / 4) * 4) >= 2) {
                        // Subtle GPU Contact Ambient Grounding (Enhanced Shadows): gently deepens shadow crevices without darkening bright areas
                        vec2 r = uTexel * 2.0;
                        float avgL = (luma(texture2D(uTex, uv + vec2( r.x, 0.0)).rgb) +
                                      luma(texture2D(uTex, uv + vec2(-r.x, 0.0)).rgb) +
                                      luma(texture2D(uTex, uv + vec2(0.0,  r.y)).rgb) +
                                      luma(texture2D(uTex, uv + vec2(0.0, -r.y)).rgb)) * 0.25;
                        float curL = luma(c);
                        float ao = clamp((avgL - curL) * 1.45, 0.0, 0.22);
                        c = mix(c, c * vec3(0.74, 0.78, 0.88), ao);
                    }
                    if ((uPostFlags - (uPostFlags / 2) * 2) == 1) {
                        // Soft GPU Bloom on sunlit highlights & magic
                        vec2 r1 = uTexel * 3.0;
                        vec3 bloom = sampleBright(uv) * 0.18;
                        bloom += (sampleBright(uv + vec2( r1.x, 0.0)) + sampleBright(uv + vec2(-r1.x, 0.0)) +
                                  sampleBright(uv + vec2(0.0,  r1.y)) + sampleBright(uv + vec2(0.0, -r1.y))) * 0.11;
                        c = clamp(c + bloom * vec3(0.36, 0.34, 0.28), 0.0, 1.0);
                    }
                    if (uPostFlags >= 4) {
                        // Subtle Wind Waker cel outline
                        vec2 t = uTexel * 1.1;
                        float gx = -luma(texture2D(uTex, uv + vec2(-t.x, 0.0)).rgb) + luma(texture2D(uTex, uv + vec2(t.x, 0.0)).rgb);
                        float gy = -luma(texture2D(uTex, uv + vec2(0.0, -t.y)).rgb) + luma(texture2D(uTex, uv + vec2(0.0, t.y)).rgb);
                        float edge = smoothstep(0.22, 0.55, sqrt(gx * gx + gy * gy));
                        c = mix(c, vec3(0.10, 0.09, 0.14), edge * 0.48);
                    }
                    gl_FragColor = vec4(clamp(c, 0.0, 1.0), 1.0);
                }
                """;

            uint vs = CompileShader(GL_VERTEX_SHADER, vertSrc);
            uint fs = CompileShader(GL_FRAGMENT_SHADER, fragSrc);
            if (vs == 0 || fs == 0)
            {
                if (vs != 0) _glDeleteShader?.Invoke(vs);
                if (fs != 0) _glDeleteShader?.Invoke(fs);
                return;
            }

            uint prog = _glCreateProgram();
            _glAttachShader(prog, vs);
            _glAttachShader(prog, fs);
            _glLinkProgram(prog);

            int linked = 0;
            _glGetProgramiv?.Invoke(prog, GL_LINK_STATUS, out linked);
            _glDeleteShader?.Invoke(vs);
            _glDeleteShader?.Invoke(fs);

            if (linked == 0)
            {
                _glDeleteProgram?.Invoke(prog);
                return;
            }

            _shaderProgram = prog;
            _uTexLoc = _glGetUniformLocation(prog, "uTex");
            _uModeLoc = _glGetUniformLocation(prog, "uMode");
            _uPostFlagsLoc = _glGetUniformLocation(prog, "uPostFlags");
            _uTexelLoc = _glGetUniformLocation(prog, "uTexel");
            _uResLoc = _glGetUniformLocation(prog, "uRes");
            ShadersAvailable = true;

            TryInit3dShader();
        }
        catch
        {
            ShadersAvailable = false;
            _shaderProgram = 0;
        }
    }

    private void TryInit3dShader()
    {
        if (_glCreateShader is null || _glCreateProgram is null || _glUniform1f is null || _glUniform3f is null || _glUniform1fv is null) return;

        const string v3d = """
            #version 120
            varying vec4 vColor;
            varying vec3 vHighlight;
            varying vec2 vUv;
            varying float vClipW;
            void main() {
                vColor = gl_Color;
                vHighlight = gl_Normal;
                vUv = gl_MultiTexCoord0.xy;
                vClipW = gl_Vertex.w;
                gl_Position = gl_Vertex;
            }
            """;

        const string f3d = """
            #version 120
            uniform sampler2D uTex;
            uniform int uHasTex;
            uniform int uPolyMode;
            uniform float uAlphaMin;
            uniform int uFogOn;
            uniform vec3 uFogColor;
            uniform float uFogOffset;
            uniform float uFogStep;
            uniform float uFogTable[32];
            uniform int uUseWBuf;
            uniform int uShadowMode;
            uniform int uLightHd;
            varying vec4 vColor;
            varying vec3 vHighlight;
            varying vec2 vUv;
            varying float vClipW;

            void main() {
                vec4 outC;
                if (uHasTex != 0) {
                    vec4 tex = texture2D(uTex, vUv);
                    if (uPolyMode == 1) {
                        outC.rgb = mix(vColor.rgb, tex.rgb, tex.a);
                        outC.a = vColor.a;
                    } else {
                        outC.rgb = tex.rgb * vColor.rgb;
                        if (uPolyMode == 2) outC.rgb = min(vec3(1.0), outC.rgb + vHighlight);
                        outC.a = tex.a * vColor.a;
                    }
                } else {
                    outC = vColor;
                    if (uPolyMode == 2) outC.rgb = min(vec3(1.0), outC.rgb + vHighlight);
                }

                if (outC.a <= uAlphaMin) discard;

                // GPU Enhanced Shadow styling (Soft / Enhanced): warm Wind Waker-style deep-indigo tint & smooth falloff on dark translucent shadows
                if (uShadowMode > 0 && outC.a < 0.96) {
                    float lum = dot(outC.rgb, vec3(0.299, 0.587, 0.114));
                    if (lum < 0.24) {
                        outC.rgb = mix(outC.rgb, vec3(0.05, 0.07, 0.15), 0.35);
                        if (uShadowMode == 1) {
                            outC.a = pow(clamp(outC.a, 0.0, 1.0), 1.12);
                        } else {
                            outC.a = clamp(pow(clamp(outC.a, 0.0, 1.0), 0.92) * 1.14, 0.0, 0.86);
                        }
                    }
                }

                // Gentle sunlit key contrast when LUZ HD is active
                if (uLightHd != 0 && outC.a >= 0.96) {
                    float lum = dot(outC.rgb, vec3(0.299, 0.587, 0.114));
                    outC.rgb = mix(vec3(lum), outC.rgb, 1.07);
                    outC.rgb = clamp((outC.rgb - 0.5) * 1.04 + 0.5, 0.0, 1.0);
                }

                if (uFogOn != 0) {
                    float d15 = (uUseWBuf != 0) ? clamp(vClipW * 8.0, 0.0, 32767.0) : clamp(gl_FragCoord.z * 32767.0, 0.0, 32767.0);
                    float fDens;
                    if (d15 <= uFogOffset) {
                        fDens = uFogTable[0];
                    } else {
                        float fPos = (d15 - uFogOffset) / uFogStep;
                        int fi = int(fPos);
                        if (fi >= 31) fDens = uFogTable[31];
                        else fDens = mix(uFogTable[fi], uFogTable[fi + 1], fract(fPos));
                    }
                    outC.rgb = mix(outC.rgb, uFogColor, clamp(fDens, 0.0, 1.0));
                }

                gl_FragColor = outC;
            }
            """;

        uint vs = CompileShader(GL_VERTEX_SHADER, v3d);
        uint fs = CompileShader(GL_FRAGMENT_SHADER, f3d);
        if (vs == 0 || fs == 0)
        {
            if (vs != 0) _glDeleteShader?.Invoke(vs);
            if (fs != 0) _glDeleteShader?.Invoke(fs);
            return;
        }
        uint prog = _glCreateProgram();
        _glAttachShader!(prog, vs);
        _glAttachShader(prog, fs);
        _glLinkProgram!(prog);
        int linked = 0;
        _glGetProgramiv?.Invoke(prog, GL_LINK_STATUS, out linked);
        _glDeleteShader?.Invoke(vs);
        _glDeleteShader?.Invoke(fs);
        if (linked == 0)
        {
            _glDeleteProgram?.Invoke(prog);
            return;
        }
        _3dShaderProgram = prog;
        _u3dTexLoc = _glGetUniformLocation!(prog, "uTex");
        _u3dHasTexLoc = _glGetUniformLocation(prog, "uHasTex");
        _u3dPolyModeLoc = _glGetUniformLocation(prog, "uPolyMode");
        _u3dAlphaMinLoc = _glGetUniformLocation(prog, "uAlphaMin");
        _u3dFogOnLoc = _glGetUniformLocation(prog, "uFogOn");
        _u3dFogColorLoc = _glGetUniformLocation(prog, "uFogColor");
        _u3dFogOffsetLoc = _glGetUniformLocation(prog, "uFogOffset");
        _u3dFogStepLoc = _glGetUniformLocation(prog, "uFogStep");
        _u3dFogTableLoc = _glGetUniformLocation(prog, "uFogTable");
        _u3dUseWBufLoc = _glGetUniformLocation(prog, "uUseWBuf");
        _u3dShadowModeLoc = _glGetUniformLocation(prog, "uShadowMode");
        _u3dLightHdLoc = _glGetUniformLocation(prog, "uLightHd");
    }

    private uint CompileShader(uint type, string source)
    {
        uint sh = _glCreateShader!(type);
        if (sh == 0) return 0;
        string[] srcs = [source];
        int[] lens = [source.Length];
        _glShaderSource!(sh, 1, srcs, lens);
        _glCompileShader!(sh);
        int ok = 0;
        _glGetShaderiv?.Invoke(sh, GL_COMPILE_STATUS, out ok);
        if (ok == 0)
        {
            _glDeleteShader?.Invoke(sh);
            return 0;
        }
        return sh;
    }

    private void BindPostShader(int mode, int postFlags, int texW, int texH)
    {
        _glUseProgram?.Invoke(_shaderProgram);
        if (_uTexLoc >= 0) _glUniform1i?.Invoke(_uTexLoc, 0);
        if (_uModeLoc >= 0) _glUniform1i?.Invoke(_uModeLoc, mode);
        if (_uPostFlagsLoc >= 0) _glUniform1i?.Invoke(_uPostFlagsLoc, postFlags);
        if (_uTexelLoc >= 0) _glUniform2f?.Invoke(_uTexelLoc, 1f / Math.Max(1, texW), 1f / Math.Max(1, texH));
        if (_uResLoc >= 0) _glUniform2f?.Invoke(_uResLoc, texW, texH);
    }

    private void UnbindPostShader()
    {
        _glUseProgram?.Invoke(0);
    }

    private static T? LoadGlProc<T>(string name) where T : Delegate
    {
        IntPtr ptr = wglGetProcAddress(name);
        return ptr == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }

    public void Dispose()
    {
        if (_hglrc != IntPtr.Zero)
        {
            try
            {
                wglMakeCurrent(_hdc, _hglrc);
                foreach (var kv in _texCache)
                {
                    _tmpId[0] = kv.Value.GlId;
                    glDeleteTextures(1, _tmpId);
                }
                _texCache.Clear();
                if (_texBottom != 0) { _tmpId[0] = _texBottom; glDeleteTextures(1, _tmpId); _texBottom = 0; }
                if (_texBottomBack != 0) { _tmpId[0] = _texBottomBack; glDeleteTextures(1, _tmpId); _texBottomBack = 0; }
                if (_texTop != 0) { _tmpId[0] = _texTop; glDeleteTextures(1, _tmpId); _texTop = 0; }
                if (_texHud != 0) { _tmpId[0] = _texHud; glDeleteTextures(1, _tmpId); _texHud = 0; }
                if (_tex3dFb != 0) { _tmpId[0] = _tex3dFb; glDeleteTextures(1, _tmpId); _tex3dFb = 0; }
                if (_shaderProgram != 0) { _glDeleteProgram?.Invoke(_shaderProgram); _shaderProgram = 0; }
                if (_3dShaderProgram != 0) { _glDeleteProgram?.Invoke(_3dShaderProgram); _3dShaderProgram = 0; }
                wglMakeCurrent(IntPtr.Zero, IntPtr.Zero);
                wglDeleteContext(_hglrc);
            }
            catch { }
            _hglrc = IntPtr.Zero;
        }
        _initialized = false;
    }

    // OpenGL 1.1 constants
    private const uint GL_COLOR_BUFFER_BIT = 0x00004000;
    private const uint GL_DEPTH_BUFFER_BIT = 0x00000100;
    private const uint GL_STENCIL_BUFFER_BIT = 0x00000400;
    private const uint GL_TRIANGLES = 0x0004;
    private const uint GL_QUADS = 0x0007;
    private const uint GL_DEPTH_TEST = 0x0B71;
    private const uint GL_STENCIL_TEST = 0x0B90;
    private const uint GL_ALPHA_TEST = 0x0BC0;
    private const uint GL_BLEND = 0x0BE2;
    private const uint GL_SCISSOR_TEST = 0x0C11;
    private const uint GL_CULL_FACE = 0x0B44;
    private const uint GL_TEXTURE_2D = 0x0DE1;
    private const uint GL_FRONT = 0x0404;
    private const uint GL_BACK = 0x0405;
    private const uint GL_CCW = 0x0901;
    private const uint GL_POLYGON_OFFSET_FILL = 0x8037;
    private const uint GL_EQUAL = 0x0202;
    private const uint GL_LEQUAL = 0x0203;
    private const uint GL_GREATER = 0x0204;
    private const uint GL_NOTEQUAL = 0x0205;
    private const uint GL_ALWAYS = 0x0207;
    private const uint GL_ZERO = 0x0000;
    private const uint GL_KEEP = 0x1E00;
    private const uint GL_STENCIL_REPLACE = 0x1E01;
    private const uint GL_SRC_ALPHA = 0x0302;
    private const uint GL_ONE_MINUS_SRC_ALPHA = 0x0303;
    private const uint GL_MODELVIEW = 0x1700;
    private const uint GL_PROJECTION = 0x1701;
    private const uint GL_RENDERER = 0x1F01;
    private const uint GL_RGBA = 0x1908;
    private const uint GL_UNSIGNED_BYTE = 0x1401;
    private const uint GL_TEXTURE_ENV = 0x2300;
    private const uint GL_TEXTURE_ENV_MODE = 0x2200;
    private const int GL_MODULATE = 0x2100;
    private const int GL_DECAL = 0x2101;
    private const int GL_REPLACE = 0x1E01;
    private const uint GL_TEXTURE_MAG_FILTER = 0x2800;
    private const uint GL_TEXTURE_MIN_FILTER = 0x2801;
    private const uint GL_TEXTURE_WRAP_S = 0x2802;
    private const uint GL_TEXTURE_WRAP_T = 0x2803;
    private const int GL_NEAREST = 0x2600;
    private const int GL_LINEAR = 0x2601;
    private const int GL_REPEAT = 0x2901;
    private const int GL_CLAMP_TO_EDGE = 0x812F;
    private const int GL_MIRRORED_REPEAT = 0x8370;
    private const uint GL_FRAGMENT_SHADER = 0x8B30;
    private const uint GL_VERTEX_SHADER = 0x8B31;
    private const uint GL_COMPILE_STATUS = 0x8B81;
    private const uint GL_LINK_STATUS = 0x8B82;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate bool WglSwapIntervalExtDelegate(int interval);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint GlCreateShaderDel(uint type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)] private delegate void GlShaderSourceDel(uint shader, int count, string[] str, int[] length);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlCompileShaderDel(uint shader);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlGetShaderivDel(uint shader, uint pname, out int param);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlDeleteShaderDel(uint shader);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint GlCreateProgramDel();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlAttachShaderDel(uint program, uint shader);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlLinkProgramDel(uint program);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlGetProgramivDel(uint program, uint pname, out int param);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlUseProgramDel(uint program);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlDeleteProgramDel(uint program);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)] private delegate int GlGetUniformLocationDel(uint program, string name);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlUniform1iDel(int location, int v0);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlUniform1fDel(int location, float v0);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlUniform2fDel(int location, float v0, float v1);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlUniform3fDel(int location, float v0, float v1, float v2);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GlUniform1fvDel(int location, int count, float[] value);

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelFormatDescriptor
    {
        public ushort nSize, nVersion;
        public uint dwFlags;
        public byte iPixelType, cColorBits, cRedBits, cRedShift, cGreenBits, cGreenShift, cBlueBits, cBlueShift;
        public byte cAlphaBits, cAlphaShift, cAccumBits, cAccumRedBits, cAccumGreenBits, cAccumBlueBits, cAccumAlphaBits;
        public byte cDepthBits, cStencilBits, cAuxBuffers, iLayerType, bReserved;
        public uint dwLayerMask, dwVisibleMask, dwDamageMask;
    }

    [DllImport("gdi32.dll")] private static extern int ChoosePixelFormat(IntPtr hdc, ref PixelFormatDescriptor ppfd);
    [DllImport("gdi32.dll")] private static extern bool SetPixelFormat(IntPtr hdc, int iPixelFormat, ref PixelFormatDescriptor ppfd);
    [DllImport("gdi32.dll")] private static extern bool SwapBuffers(IntPtr hdc);

    [DllImport("opengl32.dll")] private static extern IntPtr wglCreateContext(IntPtr hdc);
    [DllImport("opengl32.dll")] private static extern bool wglMakeCurrent(IntPtr hdc, IntPtr hglrc);
    [DllImport("opengl32.dll")] private static extern bool wglDeleteContext(IntPtr hglrc);
    [DllImport("opengl32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr wglGetProcAddress(string procName);
    [DllImport("opengl32.dll")] private static extern IntPtr glGetString(uint name);
    [DllImport("opengl32.dll")] private static extern void glViewport(int x, int y, int width, int height);
    [DllImport("opengl32.dll")] private static extern void glClearColor(float r, float g, float b, float a);
    [DllImport("opengl32.dll")] private static extern void glClearStencil(int s);
    [DllImport("opengl32.dll")] private static extern void glClear(uint mask);
    [DllImport("opengl32.dll")] private static extern void glStencilFunc(uint func, int refVal, uint mask);
    [DllImport("opengl32.dll")] private static extern void glStencilOp(uint fail, uint zfail, uint zpass);
    [DllImport("opengl32.dll")] private static extern void glStencilMask(uint mask);
    [DllImport("opengl32.dll")] private static extern void glColorMask(byte red, byte green, byte blue, byte alpha);
    [DllImport("opengl32.dll")] private static extern void glEnable(uint cap);
    [DllImport("opengl32.dll")] private static extern void glDisable(uint cap);
    [DllImport("opengl32.dll")] private static extern void glFrontFace(uint mode);
    [DllImport("opengl32.dll")] private static extern void glCullFace(uint mode);
    [DllImport("opengl32.dll")] private static extern void glDepthFunc(uint func);
    [DllImport("opengl32.dll")] private static extern void glPolygonOffset(float factor, float units);
    [DllImport("opengl32.dll")] private static extern void glDepthMask(byte flag);
    [DllImport("opengl32.dll")] private static extern void glAlphaFunc(uint func, float refVal);
    [DllImport("opengl32.dll")] private static extern void glBlendFunc(uint sfactor, uint dfactor);
    [DllImport("opengl32.dll")] private static extern void glMatrixMode(uint mode);
    [DllImport("opengl32.dll")] private static extern void glLoadIdentity();
    [DllImport("opengl32.dll")] private static extern void glOrtho(double left, double right, double bottom, double top, double zNear, double zFar);
    [DllImport("opengl32.dll")] private static extern void glGenTextures(int n, uint[] textures);
    [DllImport("opengl32.dll")] private static extern void glDeleteTextures(int n, uint[] textures);
    [DllImport("opengl32.dll")] private static extern void glBindTexture(uint target, uint texture);
    [DllImport("opengl32.dll")] private static extern void glTexParameteri(uint target, uint pname, int param);
    [DllImport("opengl32.dll")] private static extern void glTexEnvi(uint target, uint pname, int param);
    [DllImport("opengl32.dll")] private static extern void glTexImage2D(uint target, int level, uint internalFormat, int width, int height, int border, uint format, uint type, IntPtr pixels);
    [DllImport("opengl32.dll")] private static extern void glTexSubImage2D(uint target, int level, int xoffset, int yoffset, int width, int height, uint format, uint type, IntPtr pixels);
    [DllImport("opengl32.dll")] private static extern void glCopyTexSubImage2D(uint target, int level, int xoffset, int yoffset, int x, int y, int width, int height);
    [DllImport("opengl32.dll")] private static extern void glBegin(uint mode);
    [DllImport("opengl32.dll")] private static extern void glEnd();
    [DllImport("opengl32.dll")] private static extern void glNormal3f(float nx, float ny, float nz);
    [DllImport("opengl32.dll")] private static extern void glTexCoord2f(float s, float t);
    [DllImport("opengl32.dll")] private static extern void glColor4f(float r, float g, float b, float a);
    [DllImport("opengl32.dll")] private static extern void glVertex2f(float x, float y);
    [DllImport("opengl32.dll")] private static extern void glVertex4f(float x, float y, float z, float w);
}
