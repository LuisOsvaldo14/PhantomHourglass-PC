# The Legend of Zelda: Phantom Hourglass — PC Port (C# / .NET)

Port nativo para PC (Windows) en **C# / .NET 10** sin dependencias externas (cero paquetes NuGet) de *The Legend of Zelda: Phantom Hourglass* (**versión europea `AZEP`**), con recompilación estática, renderizador OpenGL por GPU, motor de audio ARM7 Nitro SDK y controles nativos de teclado/mando.

> **Aviso Legal:** Este repositorio **no incluye** ninguna ROM, BIOS, archivo de guardado (`.sav`) ni activos con derechos de autor de Nintendo. Debes aportar tu propia copia legal de la ROM europea (`AZEP`, `.nds`).

---

## Características Principales

- **Launcher PC nativo** al iniciar:
  - Arrastra y suelta tu carpeta o archivo `.nds` (la ruta queda recordada automáticamente).
  - Selector de los **5 idiomas europeos** incluidos en `AZEP`: Español, English, Français, Deutsch e Italiano.
  - Configuración gráfica, de audio y contador de FPS (`OFF` por defecto).
- **Renderizado GPU OpenGL (WGL + GLSL 1.20)**:
  - Modo pantalla panorámica **16:9** con minimapa inteligente en la esquina inferior derecha (se oculta automáticamente en menús, diálogos y escenas).
  - Escalado interno 3D de `1x` a `4x`, resoluciones de ventana de `720p` a `1800p` (incluyendo `1366x768`) y **Pantalla Completa (`F11` / `Alt+Enter`)**.
  - **Volúmenes de sombras Stencil reales de NDS** + selector **`SOMBRAS`** (`NATIVO`, `SUAVE HD`, `HD PROFUNDO`).
  - Selector de **Shaders GLSL** (`OFF`, `Wind Waker HD`, `Cel Anime`, `Nitidez HD`, `Cinema Cálido`, `Retro DS LCD`), `Luz HD`, `Bloom`, `Filtro 3D` y zoom de cámara (`100%`–`125%`).
- **Audio ARM7 fiel a Nitro SDK 4.0**:
  - Secuenciador SSEQ de 16 reproductores × 16 pistas, 16 canales hardware directos (PCM8, PCM16, IMA-ADPCM, PSG, Noise) y 8 alarmas de streaming.
  - Envolvente **ADSR de 4 etapas a 192 Hz**, curva logarítmica en dB, modulación **LFO** (vibrato/trémolo/pan), PitchBend y Tie.
  - Selección de dispositivo de audio y **micrófono real de Windows** (para mecánicas de soplar en DS).
- **Controles 100% Nativos (Teclado + Mando XInput)**:
  - Enganchados directamente a `PlayerControl` (`GetMoveAngle` / `GetMoveSpeed`) sin simular toques táctiles para caminar/correr.
  - Soporte nativo para **mandos Xbox / PC (XInput)** con stick analógico 360°.
  - Menú de opciones organizado con **`Esc`** (`Gráficos`, `Controles` con remapeo interactivo tecla por tecla, y `Audio`).

---

## Requisitos

- **Windows 10 / 11** (64-bit) con GPU compatible con OpenGL.
- **[.NET 10 SDK](https://dotnet.microsoft.com/download)** (para compilar desde el código fuente).
- Tu propia copia legal de la ROM europea: *The Legend of Zelda: Phantom Hourglass (Europe) (En,Fr,De,Es,It)* (`GameCode: AZEP`).

---

## Compilación y Ejecución

```powershell
# 1. Clonar el repositorio
git clone https://github.com/<TU_USUARIO>/<TU_REPO>.git
cd <TU_REPO>

# 2. Compilar en modo Release (sin dependencias externas)
dotnet build PhantomHourglass.sln -c Release

# 3. Ejecutar el Launcher
.\Play_PhantomHourglass.bat
```

Al abrir el Launcher:
1. Arrastra tu carpeta o archivo `.nds` sobre la ventana (o usa **`CARPETA ROM...`** / **`ARCHIVO .NDS...`**).
2. Elige el idioma y tus preferencias gráficas.
3. Pulsa **`JUGAR`**.

---

## Controles por Defecto (Personalizables en `Esc > Controles`)

| Acción | Teclado / Mouse | Mando (XInput) |
| :--- | :--- | :--- |
| Moverse (360° nativo) | `W A S D` / Flechas | Stick Izquierdo / D-Pad |
| Caminar lento | `Shift` | Inclinación suave del stick |
| Rodar | `Espacio` | `A` |
| Espadazo | `F` (o Click Izq.) | `B` |
| Ataque Circular | `R` | `X` |
| Soplar al Micrófono | Micrófono real o `V` | — |
| Botón L / R | `Q` / `E` | `LB` / `RB` |
| Minimapa (Normal / Grande / Oculto) | `M` | — |
| Pantalla Doble / Panorámica | `Tab` | — |
| Cerrar Tapa DS (puzles) | `F9` | — |
| Pantalla Completa | `F11` / `Alt+Enter` | — |
| Menú de Opciones (Gráficos / Controles / Audio) | `Esc` | — |

---

## Estructura del Proyecto

- `src/PH.RomTools` — Parser de cartuchos `.nds`, descompresor BLZ de `arm9.bin`, listado de overlays y explorador NitroFS.
- `src/PH.Recompiler` — Recompilador estático ARMv5TE a C#.
- `src/PH.Runtime` — Runtime nativo (CPU ARM9, PPU 2D, Motor 3D GX + OpenGL GPU, Audio ARM7 WinMM, Controles nativos + XInput, Launcher Win32).
