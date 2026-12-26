# ShadowDusk — Compilation Pipeline

How a `.fx` source becomes loadable shader bytes, stage by stage, with what each
component is, how it works, and **why** it is done that way.

ShadowDusk is **one faithful compiler** with five backend tails. The front half (read
the FX file, resolve includes, inject platform macros) is shared. The back half forks by
target: **OpenGL/WebGL**, **DirectX 11**, **DirectX 12**, **Vulkan**, and **FNA**. The
headline pipeline is the OpenGL branch:

Additive, distinct axes sit outside this fork: a **Slang frontend** runs *before*
Stage 1, converting `.slang` source to `.fx` text so it joins the ordinary pipeline below;
and two **source-text emitters**, SkSL (SkiaSharp) and raylib `glsl330` (Raylib-cs), fork
*off* the OpenGL branch, after SPIRV-Cross but before the GL rewriter, producing shader text
instead of a `.mgfx`. They are covered after the main stages, since none is one of the five
`.mgfx`/`.fxb`-producing tails.

```
HLSL  →[DXC]→  SPIR-V  →[SPIRV-Cross]→  GLSL  →[MonoGameGlslRewriter]→  .mgfx
```

The principle behind every stage: each host runs the *same* faithful components, and the
output is **deterministic** (same source + version + target ⇒ byte-identical bytes on every
OS, pinned by `CrossHostByteIdentityTests`). "Faithful" means the result **loads and renders
like the reference compiler** (`mgfxc` for MonoGame/KNI, `fxc /T fx_2_0` for FNA), not that
it is byte-identical to it (byte-identity to `mgfxc` is a non-goal).

```
INPUT  shader.fx  (HLSL + FX9 effect blocks)
   │
   ▼
┌──────────────────────────────┐   Stage 1
│  FX9 pre-parser (lexer +     │   strips technique/pass/sampler_state/render-state/
│  flat token scanner)         │   annotation blocks (not valid HLSL); rewrites legacy
└───────────────┬──────────────┘   texture/sampler/tex2D forms
        ┌────────┴────────┐
        ▼                 ▼
   StrippedHLSL       Metadata (techniques, passes [VS/PS entry + profile],
   (pure HLSL)        samplers, render states, annotations)
        │
        ▼
┌──────────────────────────────┐   Stage 2
│  Preprocessor                │   flatten #includes; inject platform macros
│  (managed; leaves #if to DXC)│   (DX: MGFX,HLSL,SM4 · GL: MGFX,GLSL,OPENGL · FNA: FNA,HLSL,SM3
└───────────────┬──────────────┘    · Vulkan: MGFX,HLSL,VULKAN,SM6)
                ▼
        ┌───────────────── compile fork (by target) ────────────────────────────────────────┐
        ▼                          ▼                                  ▼                     ▼
   DirectX 11                 OpenGL / WebGL                        FNA                  Vulkan
        │                          │                                  │                     │
   vkd3d-shader               DXC (Vortice.Dxc)                  vkd3d-shader       DXC (Vortice.Dxc)
   (or d3dcompiler_47)        -spirv                             D3D_BYTECODE       -spirv
        │                          │                                  │                     │
        ▼                          ▼                                  ▼                     ▼
   DXBC (SM≤5)               SPIR-V ──[SPIRV-Cross]──► GLSL 140    D3D9 token stream  SPIR-V (as-is)
        │                          │                                  │                     │
        │                          ▼                                  │                     ▼
        │                  MonoGameGlslRewriter                       │              SpirvReflector
        │                  (MojoShader-dialect GLSL)                  │               (reflection;
        │                          │                                  │          slot = binding - 32)
        │                          │                                  │                     │
        └────────────┬─────────────┘                                  │                     ▼
                     ▼                                                 ▼         VulkanShaderCodeWrapper
              Reflection (RdefReader / DXIL oracle /            CTAB reflection  (descriptor-layout header)
              SpirvReflector → one ReflectedEffect)                   │                     │
                     │                                                 ▼                    ▼
                     ▼                                          Fx2EffectWriter   MgfxWriter (v11-shaped
              MgfxWriter (.mgfx v10)                            (fx_2_0 .fxb)     record, profile byte 80)
                     │
            ┌────────┴────────┐
            ▼                 ▼
      file on disk      byte[] in memory
      (CLI)             (library / WASM / KNI)
```

The fifth tail, **DirectX 12** (Phase 54), forks at the same Stage 2 preprocessor output but
is its own short branch — DXC emits SM6 DXIL directly, so unlike DirectX 11 there is no
DXBC backend and unlike OpenGL/Vulkan there is no SPIR-V/SPIRV-Cross step:

```
        Preprocessor output (target = DirectX12)
                     │
                     ▼
              DXC (Vortice.Dxc), -T sm6 profile
                     │
                     ▼
              DXIL (raw, no transpile — this IS the shader payload)
                     │
                     ▼
              DxilReflectionExtractor (ID3D12ShaderReflection oracle)
                     │
                     ▼
              DirectX12ShaderCodeWrapper (folds sampler+texture pairs into one
              texture parameter, matching the real mgfxc DirectX_12 golden)
                     │
                     ▼
              MgfxWriter (v11-shaped record, profile byte 2)
```

---

## Stage 0 — the Slang frontend (pre-Stage-1 input transform)

**What it is.** `ShadowDusk.Compiler.Slang.SlangFrontend` (`src/ShadowDusk.Compiler/Slang/`)
accepts `.slang` source as an alternative to `.fx`, alongside the existing ShaderToy/`.glsl`
frontend. It runs *before* Stage 1 and is not one of the five backend tails: its only job
is producing `.fx` text that the unchanged pipeline below then compiles exactly like any
other `.fx`.

**How it works.** It is a **pure managed text transform** — this free subset tier ships and
invokes no Slang toolchain, anywhere. Entry points come from Slang's own `[shader("vertex")]` /
`[shader("fragment")]` attributes (found by `SlangEntryScanner`); a technique/pass block is
synthesized, since Slang has no technique/pass concept; the attributes are stripped; and the
body — near-HLSL by Slang's own design — passes through untouched into the same DXC every
`.fx` uses. Slang-only language features (`import`, `module`, `extension`, `associatedtype`,
generics) are rejected by name (`SD0600`) rather than approximated; an unloadable stage
(compute/mesh/raytracing) is `SD0602`; ambiguous or missing entry points are `SD0603`/`SD0604`.

**Why.** There is no `mgfxc` oracle for Slang (`mgfxc` cannot read Slang at all), so this is
never an `mgfxc`-equivalence claim — it is reach: `.slang` becomes another accepted input to
the same faithful pipeline, on every host the pipeline already runs on (browser included),
with the supply chain unchanged.

**The real-`slangc` tier (opt-in).** Genuine Slang (`import`, generics, `interface`
conformances) takes a different Stage 0, never this frontend: the separate, opt-in
**`ShadowDusk.Slang`** package (`SlangCompiler`, Phase 66)
bundles the pinned real `slangc` for win-x64, linux-x64, osx-x64 and osx-arm64, runs it as
`slangc -target hlsl` once per entry point, merges the HLSL, assembles an `.fx`, and hands it to
the same unchanged pipeline below. slangc is an input-language front end only; it never
replaces DXC. In the browser, where no process can be spawned, the same pinned slangc runs
in the page as WebAssembly (**`src/ShadowDusk.Slang.Wasm`**, `WasmSlangCompiler`,
Phase 67) through an in-process seam that reuses
`SlangCompiler`'s own argument list and assembly code; that project lives in the repo and is
proven in CI but is not a published package yet (packaging tracked in
[issue #366](https://github.com/kaltinril/ShadowDusk/issues/366)). A consumer who adds neither
gets exactly the subset tier above.

---

## Stage 1 — FX9 pre-parser

**What it is.** A lexer plus a flat, single-pass token scanner (`src/ShadowDusk.HLSL/Lexer/FxLexer.cs`,
`src/ShadowDusk.HLSL/FxPreParser.cs`). FX9 *effect* blocks (`technique`, `pass`,
`sampler_state`, render states, FX annotations) are a legacy D3DX format inherited by XNA
and MonoGame. No HLSL compiler can parse them, so they must be removed before any compiler
sees the file.

**How it works.** The lexer turns the source into tokens, emitting single-character tokens
for `{ } < > ( ) ; = , / * . -` and **silently dropping** the operator characters
`: + [ ] & | ! ? % ^ ~` (they only ever occur inside code bodies). The scanner then walks
the token stream and:

- extracts the technique/pass tree (each pass's VS and PS entry-point names and shader
  profiles), the samplers, the render states, and the parameter annotations into a metadata
  object; and
- emits **StrippedHlsl**: the original source text with the FX blocks erased and a handful
  of legacy constructs rewritten forward so a modern compiler accepts them.

The stripped output is **rebuilt from the original source characters** (erase/replace spans),
never regenerated from tokens, so the dropped operator characters never corrupt emitted code,
they only affect the scanner's own pattern matching.

It runs in one of two modes. `RewriteToSm4` (MonoGame/KNI, the default) rewrites legacy D3D9
forms forward for DXC/vkd3d: legacy `texture`/`sampler` declarations to `Texture2D`/`SamplerState`,
`tex2D(s, uv)` to `T.Sample(s, uv)` (`tex2Dgrad` to `T.SampleGrad`), `tex2Dlod` / `tex2Dbias` /
`tex2Dproj` to a call of a helper defined before the calling declaration (returning
`T.SampleLevel(s, t.xy, t.w)` / `T.SampleBias(s, t.xy, t.w)` / `T.Sample(s, t.xy / t.w)`, so the
coordinate is evaluated once), and a `: COLOR` pixel return semantic to `: SV_Target`. The 1D, 3D and
cube intrinsic families are refused with `FX0012`.
`PreserveSm3` (FNA) leaves all of that **verbatim** so vkd3d compiles the D3D9 source natively.

**Why.** Stripping FX syntax up front means every downstream compiler sees plain HLSL, and
keeping the transform a text-span edit preserves line numbers for diagnostics. The forward
rewrites are what let a single classic `#if OPENGL … #else …` shader compile on the modern
SM4-level GL/DX path *and* the SM3 FNA path from one source.

> The flat, scope-unaware design is also the source of a known bug class: because operator
> characters are dropped, a fragmented token stream inside a function body can look like an FX
> construct. The annotation, sampler, render-state, and legacy-texture heuristics each carry a
> discriminator to avoid mis-firing on valid HLSL. See `docs/glsl-uniform-naming.md` and the
> per-heuristic guards in `FxPreParser.cs`.

---

## Stage 2 — Preprocessor

**What it is.** A pure-managed include-flattener and macro-injector
(`src/ShadowDusk.Core/Preprocessor/Preprocessor.cs`). It deliberately does **not** evaluate
`#if`/`#define`/macro expansion, it inlines `#include`s and prepends `#define` lines, leaving
all conditional evaluation to the native compiler downstream.

**How it works.** `Preprocessor.Flatten` runs over the StrippedHlsl from Stage 1. It resolves
each `#include` against the including file's own directory first, then the configured search
paths (first match wins), honors `#pragma once`, and emits `#line` directives so downstream
diagnostics point at the original files. Cycle detection uses an include **stack**: a diamond
(two paths reaching one common header) is legal and the header is emitted twice; a true cycle
fails with `SD0002`. A missing include fails with `SD0001`. Directive scanning is comment- and
string-aware, so a commented-out `#include` is never honored. De-duplication and cycle
detection compare resolved paths the way the file system that holds them actually spells them
(ordinal by default, case-only variants merged only when confirmed to be the same file on
disk) rather than guessing case-sensitivity from the OS; an `#include` that only resolves
because the file system happens to ignore case warns with `SD0008`, since it silently breaks on
a case-sensitive volume (Android, a case-sensitive APFS format) even though it compiles here.

It then prepends the platform macro set for the target. The macros are simple presence flags
(each defined as `1`):

| Target | Macros injected |
|---|---|
| **DirectX** | `MGFX`, `HLSL`, `SM4` |
| **OpenGL** | `MGFX`, `GLSL`, `OPENGL` |
| **DirectX 12** | `MGFX`, `HLSL`, `SM6` (deliberately **no** `VULKAN` — matches mgfxc's own `DirectX12ShaderProfile.AddMacros`) |
| **Vulkan** | `MGFX`, `HLSL`, `VULKAN`, `SM6` |
| **FNA** | `FNA`, `HLSL`, `SM3` (intentionally no `MGFX`) |

> **Gate a modern branch on `#if SM6`, not `#if VULKAN`.** `SM6` is defined by BOTH SM6 targets;
> `VULKAN` is Vulkan-only, so a `#if VULKAN … #else /* legacy SM2/SM3 */ #endif` shader silently
> falls into its legacy branch on a `DirectX_12` compile.

**Why.** Flattening to one self-contained translation unit means no include handler has to be
threaded into the native compilers, and all three backends see identical pre-resolved source.
The macro sets are load-bearing: the **OpenGL** set must stay free of `SM4`/`SM6`, or every
`#if OPENGL` / `#if SM4` shader would take the wrong branch and the legacy DX9/SM2 branch fed
to the GL DXC→SPIR-V backend crashes DXC's SPIR-V codegen. The **FNA** set omits `MGFX` and
the SM4/SM6 flags so the standard MonoGame `Macros.fxh` falls through to its D3D9/SM2 branch.

---

## Stage 3 — the compile fork

The same StrippedHlsl is handed to a different backend per target, because the three runtimes
load different bytecode:

| Target | Frontend / backend | Produces | Loaded by |
|---|---|---|---|
| **OpenGL / WebGL** | DXC → SPIR-V → SPIRV-Cross → GLSL → rewriter | MojoShader-dialect GLSL text | MonoGame/KNI GL runtime |
| **DirectX 11** | vkd3d-shader (default) or `d3dcompiler_47` | DXBC (SM ≤ 5) | MonoGame/KNI DX11 runtime |
| **DirectX 12** | DXC, direct DXIL emission (no transpile) | SM6 DXIL | MonoGame WindowsDX12 runtime (3.8.5+) |
| **FNA** | vkd3d-shader (D3D_BYTECODE) | D3D9 token stream in an fx_2_0 container | FNA3D + MojoShader |

A pass's VS and PS entry points are compiled **separately**, one native invocation per
(stage, entry-point).

### Stage 3a — DXC (the HLSL frontend, OpenGL and Vulkan)

**What it is.** Microsoft's DirectXShaderCompiler at v1.9.2607, the DXC MonoGame 3.8.6 bundles,
driven through the managed `Vortice.Dxc` wrapper (`src/ShadowDusk.HLSL/Dxc/DxcShaderCompiler.cs`).
Its language version is stated per target: HLSL 2021 for DirectX 12 and Vulkan, as `mgfxc` runs
them, with a retry at 2018 for a source 2021 refuses; 2018 for OpenGL and the DirectX 11
reflection companion, whose reference is `fxc`. It is the faithful HLSL → SPIR-V frontend.
It is used **only** on the GL/Vulkan/Metal paths (and to produce a DXIL blob for reflection on
GL); it never produces the DX11 shader payload.

**How it works.** Each entry point is compiled with `-T <profile>` and `-E <entry>` (the
`.fx`-declared name flows straight through, no mangling). For OpenGL the profile is `ps_5_0` /
`vs_5_0` with `-spirv -fvk-use-gl-layout` (and `-auto-binding-space 1` for the pixel stage):
the uniform block is laid out **std140**, the only layout SPIRV-Cross's `#version 140` GLSL can
express (issue #425: HLSL cbuffer packing put a `float3` declared after a `float` at byte 4, and
SPIRV-Cross refused the block with `SD0100`). Those byte offsets never reach the GL output, which
gives every uniform its own `{vs,ps}_uniforms_vec4[]` register (see the GLSL rewrite below). The
**Vulkan** path ships its SPIR-V, so it keeps the HLSL packing (`-fvk-use-dx-layout`). On the **OpenGL** path
matrices are packed **row-major** (`-Zpr`), which is what the GL rewriter's uniform upload assumes.
The **Vulkan** path deliberately omits `-Zpr`, keeping HLSL's column-major default: that is what
`mgfxc` emits and what MonoGame's runtime uploads a `Matrix` parameter for, so forcing row-major
there transposed every vertex transform and rendered nothing.
On the desktop GL path the source is actually compiled **twice**: once
to DXIL (used only to feed the native reflection oracle) and once to SPIR-V (fed to SPIRV-Cross);
the DXIL compile is skipped when a managed SPIR-V reflector is injected (the browser path). That
reflection-only DXIL compile passes DXC's `-Vd` (skip validation) flag, since its bytes are
discarded after reflection and never shipped: hosted CI runners can carry a version-skewed
`dxil.dll`/`dxcompiler.dll` on PATH that rejects an otherwise-correct module (issue #185), and
skipping validation on a blob that is never loaded cannot ship an invalid one. Every shipped
compile (OpenGL SPIR-V, DirectX DXBC, DirectX 12 DXIL) still validates fully. DXC
is constructed lazily and invoked through a per-platform raw vtable call rather than Vortice's
string wrapper, which is what makes it run on Linux and macOS at all.

**Before DXC compiles: two guards against DXC crashes.** Both exist because DXC could end the
host process on the v1.7.2212 pin, which for a library compiled into a game is never acceptable.
v1.9.2607 fixed the entry-prototype fault; the guards stay until they are retired on their own.

- **Entry-point prototypes are blanked, proven by DXC's own preprocessor**
  (`src/ShadowDusk.HLSL/Dxc/DxcSpirvEntryRedeclarations.cs`). DXC's SPIR-V back end faults with an
  access violation whenever the ENTRY function is declared more than once (a prototype before or
  after its definition). So for every SPIR-V compile (OpenGL, Vulkan, the raylib and SkSL
  converters) and the OpenGL target's `-Vd` DXIL reflection companion, `DxcShaderCompiler` first
  runs DXC with `-P` (preprocess only, which never reaches a back end) and the compile's own
  `-D` macros, profile and `-spirv`, so every macro DXC predefines takes the value the compile
  sees. When that text declares the entry once, the source goes to DXC unchanged. When it
  declares it more than once, each redundant prototype whose types match the single definition
  is replaced by spaces in the raw source (every line break kept, so no diagnostic moves), and
  each blanked range is accepted only when a second `-P` run produces exactly the original token
  stream minus the prototype's tokens. A prototype that says more than its definition (an
  attribute, a modifier, a default value), a call to the entry between prototype and definition,
  or a shape no proven range removes is refused with **`SD0236`**. DirectX 12's validated DXIL
  and the DXBC backends never had the fault and keep their input. **The browser** has no
  preprocess-only DXC export, so it cannot prove the edit: it compiles the source as written,
  and the browser DXC's own "entry points cannot share the same name" error is reported as
  `SD0236` with DXC's text kept.
- **`__TIMESTAMP__` is always defined** (`src/ShadowDusk.HLSL/Dxc/DxcFlagBuilder.cs`, issue #444).
  The pinned DXC fail-fasts (`0xC0000409`) whenever its preprocessor expands the built-in
  `__TIMESTAMP__` (it cannot stat the in-memory input), in a `-P` run as in a compile, also when
  the name is pasted together (`__TIME ## STAMP__`), so no reading of the source can find every
  use. Every DXC call, compile and `-P` alike, on every target and on the desktop and in the
  browser, therefore passes `-Wno-builtin-macro-redefined -D__TIMESTAMP__="??? ??? ?? ??:??:?? ????"`
  (clang's own text for an unknown file time; the `-W` flag keeps `-WX` from failing on the
  redefinition). A used `__TIMESTAMP__` is then an ordinary string literal. Release bytes do not
  change; DirectX 12 `Debug` bytes do, because DXC records its arguments in the DXIL debug
  information.

**Why.** DXC is the canonical, cross-platform HLSL compiler, the whole "no Wine, no Windows
SDK" promise rests on it running natively everywhere. The DX-layout flags keep reflection and
the transpiled GLSL in agreement about cbuffer offsets.

### Stage 3b — the DXBC backend (DirectX 11)

**What it is.** A native D3D-bytecode backend behind the `IDxbcShaderCompiler` seam, with two
implementations: **vkd3d-shader** (the default, cross-platform;
`src/ShadowDusk.HLSL/Vkd3d/Vkd3dShaderCompiler.cs`) and **`d3dcompiler_47`** (a Windows-only
correctness oracle, opt-in via `CompilerOptions.DxbcBackend`).

**How it works and why DXC is not used here.** MonoGame 3.8's DX11 runtime loads **DXBC**
(Shader Model ≤ 5), but DXC's minimum DirectX output is **SM6 DXIL**, which that runtime
rejects. So the DX11 payload comes from a real DXBC producer. vkd3d-shader compiles the
StrippedHlsl to DXBC on every OS; the same DXBC bytes are **also** the reflection source
(parsed as DXBC, see Stage 4). One subtlety: the `d3dcompiler` oracle packs matrices
**column-major** (matching `fxc`, the runtime, and vkd3d), while the DXC/GL path uses
row-major, this is intentional and the two paths are validated independently.

**One compile option is set here, and only here:** vkd3d's `BACKWARD_COMPATIBILITY`, with two
bits, the vkd3d halves of the fxc `D3DCOMPILE_ENABLE_BACKWARDS_COMPATIBILITY` flag `mgfxc`'s
DirectX_11 build always sets. `ALLOW_HALF_GLOBALS` makes a `half`/`halfN`/`halfNxM` global or
cbuffer member a `float` (XNA-era `half4 Tint = ...;`), where vkd3d would otherwise refuse it with
`E5002`; the reflected type, defaults and code are the `float` declaration's, and only the RDEF
type-name string keeps `half4`, as in fxc's blob. `MAP_SEMANTIC_NAMES` maps the SM1-3 semantics to their System
Value equivalents (`COLOR`*n* to `SV_Target`*n* on pixel-shader outputs, `POSITION` to
`SV_Position`, `DEPTH`, `VFACE`, `VPOS`) when compiling for an SM4+ target. `fxc` accepts those
semantics at `ps_4_0`, which is how MonoGame `.fx` files written against SM3 still build;
vkd3d rejects them outright without the option. Stage 1's `RewriteToSm4` already rewrites the
`) : COLOR<n>` **return** semantic, but by design it cannot touch the same semantic on a struct
**field** (the struct may be a vertex-shader output, where `COLOR` is legal), so the option is
what covers a pixel shader returning `struct { float4 c : COLOR0; }`. It is deliberately NOT
set on the Stage 3c target, where those are the native semantics and where the FNA reference
(`fxc /T fx_2_0`, default flags) refuses a `half` global itself (`X3650`), so vkd3d's `E5002`
there is parity.

**Legacy samplers' texture slots are fxc's, not the backend's.** The backend numbers the
rewritten `Texture2D` declarations in declaration order; fxc gives a LEGACY sampler's texture the
slot of the shader's first read of it (evaluation order), ahead of every modern resource without a
register, around every explicit `t` register (a register on the texture a `sampler_state` names
only reserves). SpriteBatch binds the sprite to `t0`, so the difference picks which sampler reads
the sprite. After each DX11 compile of an effect with a legacy sampler, `DxTextureSlotOrder` reads
the evaluation order from the preprocessed source (`HlslReadOrder`; no compiled stream carries
it: `d3dcompiler_47` schedules its reads and vkd3d swaps the operands of `>` and `<=`) and the
surviving resources off the shipped compile's RDEF, and when the slots differ recompiles with every
resource pinned by an explicit `register(tN)`; a shader whose slots already agree is not
recompiled. The walk follows straight-line evaluation order (a `switch`'s `default` arm last, a read
after an unconditional `return`/`break`/`continue` removed, as fxc does) and never evaluates a
condition: when a read fxc might fold away (under an `if`, a `switch` arm, a loop that may not run,
a later iteration, after a `return` that may not run) could change the order, it warns `SD0230`.
What it cannot check or pin keeps the old slots and warns `SD0230`.

**Every host passes the same list.** The options are chosen in one place
(`Vkd3dCompileContract.ResolveCompileOptions`): the desktop backend marshals the list into the
native call, and the browser backend sends the same list through its JS shim into the vkd3d
WebAssembly module, whose wrapper forwards it untouched. The wrapper once carried its own (empty)
list, so a browser compile of a shader with `POSITION0` / `COLOR0` on struct fields differed from
the desktop's (issue #295); `Sm3SemanticStructs.fx` is the corpus fixture that now catches that.

**Every host hands vkd3d the same text.** Before either host calls vkd3d, the preprocessed
source goes through `Vkd3dCompileContract.PrepareSource`, which blanks every `#line` directive
line: vkd3d's preprocessor ignores the directive and prints a fixme to stderr (the browser
console) for each one, and blanking rather than deleting keeps the line count so the source
locator can map vkd3d's coordinates back through the directives. The browser host once handed
vkd3d the directives and wrote one console line per directive on every DirectX or FNA compile
(issue #319); the directives were measured to change no output byte and no diagnostic position.

**Every host surfaces the same warnings.** vkd3d's message buffer is populated on a successful
compile too (both hosts compile at `LOG_WARNING`): a `float4` assigned to a `float3` compiles with
`W5300: Implicit truncation of vector type.` Each host hands that text to
`Vkd3dCompileContract.MapCompileWarnings`, the one place it becomes warnings (verbatim, never
fatal), and relocates them with the same source locator that moves a failure's diagnostic onto the
author's line; the pipeline returns them as `CompiledShader.Warnings`. The browser shim once returned
the bytecode alone and dropped the text on success, so a browser compile had the desktop's exact
bytes and no warnings (issue #335); its `compile()` now returns the code and the text together, and
`ImplicitTruncationWarning.fx` is the corpus fixture whose warnings the cross-host manifest and the
browser gates compare.

### Stage 3c — the FNA fx_2_0 path

**What it is.** A wholly separate path for `PlatformTarget.Fna`
(`CompilationPipeline.RunFna`), producing a D3D9 Effects-framework binary (`fx_2_0`).

**How it works.** Stage 1 runs in `PreserveSm3` mode, so D3D9 constructs (`sampler2D`, `tex2D`,
`: COLOR` outputs) pass through unchanged. vkd3d compiles each SM2–3 stage to a **D3D9 token
stream** (`VKD3D_SHADER_TARGET_D3D_BYTECODE`); a small patch canonicalizes a few instruction
forms MojoShader is strict about. A second pass (`D3d9TempInitializer`) zeroes every temporary
register component the shader can read before writing it: vkd3d lowers `if (c) n = a;` to
`n = c ? a : n`, and MojoShader refuses to load a shader that reads an unwritten register. A shader
with no such read keeps its bytes, and if no constant register is free to hold the zero, the
compile fails with `SD0305`. The per-shader constant table (CTAB) is reflected, and
`Fx2EffectWriter` assembles the `.fxb`. Sampler parameters are typed from what the source
**declared** (`sampler` to `D3DXPT_SAMPLER`, `sampler2D` to `D3DXPT_SAMPLER2D`, and so on),
which is `fxc`'s rule; vkd3d infers a dimensioned type from usage instead, and FNA binds off
this table, so the CTAB type is only the fallback for declarations ShadowDusk does not model. SM4+ is rejected (`SD0300`, MojoShader's ceiling is
`vs_3_0`/`ps_3_0`). This path shares nothing with the MGFX path, which guarantees that adding
FNA cannot change the GL/DX output.

**Why.** FNA consumes one `fx_2_0` `.fxb` for all of its backends via FNA3D + MojoShader, a
different container and a different shader model from MGFX, so it gets its own pipeline.

---

## Stage 4 — Reflection

**What it is.** Three interchangeable reflectors that each parse a different bytecode format
into the **same** `ReflectedEffect` shape (constant buffers, textures, samplers, signatures):

- `RdefReader` — DXBC RDEF (SM5), **pure-managed**, proven deeply equal to the Windows
  `D3DReflect` oracle.
- `DxilReflectionExtractor` — DXIL (SM6), the native `ID3D12ShaderReflection` oracle (runs
  inside the bundled `dxcompiler`; the one piece WASM cannot run).
- `SpirvReflector` — SPIR-V, **pure-managed**, mirrors the DXIL oracle's field semantics for
  the browser path.

**How it works.** A `ConstantBufferReflection` carries its variables in offset order, and each
`VariableReflection` records its `StartOffset` (byte offset within the buffer), size, and type
shape. A shared `ParameterListBuilder` flattens those cbuffer variables into the user-settable
`ParameterReflection` list (merging the FX annotations from Stage 1) and appends the texture
(and, on GL, sampler) object parameters. The managed SPIR-V reflector reads byte offsets
directly from the SPIR-V `Offset` decorations. Vulkan's SPIR-V is emitted with
`-fvk-use-dx-layout`, so there all three reflectors report the same HLSL layout. OpenGL's is
std140 (`-fvk-use-gl-layout`, issue #425): the same layout for every std140-legal block, with a
member HLSL would pack mid-register moved to its own register. The GL cbuffer records come from
the GLSL rewriter's register layout, and the one GL step that reads reflected variables for them
(the bridge for a uniform SPIRV-Cross renamed off a GLSL reserved word, `noise` to `_noise`)
matches by declaration order, never by byte offset, so the browser host's `.mgfx` stays
byte-identical to the desktop's. (SPIR-V discards HLSL semantic strings, so its
input/output signatures are intentionally empty, which is why it only serves the PS-only browser
corpus.)

**Parameter defaults (issue #413).** None of the three reflectors carries a global's initializer
(`float Scale = 2.0;`): DXC's DXIL reflection reports a null default value and DXC drops the
initializer from the SPIR-V. `GlobalInitializerReader` evaluates it from the preprocessed source
and the pipeline writes it into each parameter's default blob (see below). The same blobs are then
read back into `ParameterReflection.DefaultValue` (logical row-major; `null` where the blob is
zeros the author did not write) and returned as `CompiledShader.Parameters`, so the reflection
result equals the bytes written. On FNA the list is projected from the fx_2_0 parameters, with
the value from the same reader and a scalar or vector default falling back to the CTAB.

**Why pure-managed reflectors matter.** Removing the Windows-only `D3DReflect` dependency lets
DirectX `.mgfx` compiles run on Linux, macOS, and in the browser. Only the *source* of the
`ReflectedEffect` changes per host; the `.mgfx` bytes do not.

---

## Stage 5 — SPIRV-Cross (OpenGL only)

**What it is.** Khronos' SPIR-V → GLSL transpiler, driven via P/Invoke on desktop and via JS
interop in the browser (`src/ShadowDusk.GLSL/SpirvCrossGlslTranspiler.cs`). It turns the SPIR-V
from Stage 3a into GLSL.

**How it works.** ShadowDusk sets exactly these options:

| Option | Value | Why |
|---|---|---|
| `FlipVertexY` | **off** | The Y-flip is **not** done here, see the rewriter's `posFixup` below |
| `FixupClipspaceDepthConvention` | **on** | Emits the D3D→GL depth line; the rewriter uses it as an insertion anchor |
| `GlslVersion` | **140** | Stripped again by the rewriter; the value only needs to be modern enough to transpile |
| `GlslEs` / `VulkanSemantics` | off / off | Desktop GLSL, no Vulkan binding semantics |
| combined image samplers | **always built** | Required, a safe no-op on texture-free shaders but a crash if skipped on textured ones |

**Why `FlipVertexY` is off (a deliberate correction).** A statically baked `gl_Position.y =
-gl_Position.y;` only matches MonoGame's render-target case and renders normal backbuffer draws
upside-down. The real contract is `mgfxc`/MojoShader's runtime `posFixup` uniform (set per draw
to `+1` for the backbuffer, `-1` for a render target), which the rewriter injects in Stage 6.
Turning `FlipVertexY` on would double-flip every vertex-driven GL effect.

**Reserved-word renaming.** SPIRV-Cross has its own internal sanitizer: if a SPIR-V identifier
collides with a GLSL reserved word (for example a uniform named `noise`, which clashes with the
deprecated GLSL `noiseN` built-ins), it renames it (typically by prefixing `_`, e.g. `_noise`)
so the emitted GLSL is legal. ShadowDusk does not configure or extend that list. This rename is
correct and required, but it has a downstream consequence, see *Design notes* below.

---

## The SkSL emitter fork (OpenGL branch, before Stage 6)

**What it is.** `ShadowDusk.Compiler.Sksl.SkslConverter` (`src/ShadowDusk.Compiler/Sksl/`)
branches off the OpenGL branch after Stage 5 (SPIRV-Cross) has produced modern GLSL, but
*before* Stage 6's `MonoGameGlslRewriter` drags that GLSL back to the legacy MojoShader
dialect. It does not run inside `CompilationPipeline`: `Internal/ModernGlslSeam` re-runs the
OpenGL target's front half (same macro set, same DXC request, same SPIRV-Cross options) and
stops at that point, and the raylib emitter below shares it. Converting a pixel-only `.fx` to an
[SkSL runtime effect](https://skia.org/docs/user/sksl/) needs modern GLSL's shape (a `main`
returning a value, named samplers), not MojoShader's, so the emitter skips the rewriter and
the MGFX writer entirely — it produces SkSL **text**, not a `.mgfx`.

**How it works.** `SkslGlslMapper` rewrites the modern GLSL to SkSL's contract: an entry point
`half4 main(float2 coord)` returning the color (no `gl_FragColor`), `half`-leaning types,
combined-sampler children rewritten to `uniform shader` values sampled with `.eval(coord)`
rather than `texture()`, and cbuffer/`$Globals` members flattened to plain SkSL uniforms.
For-loop headers are rewritten so the increment clause holds only the loop index update, the one
form SkSL accepts (`ForLoopHeaders`, shared with GL rewrite Rule 20, issues #545 and #547); a header that cannot be rewritten exactly is
refused with `SD0616`.
SkSL runtime effects have **no vertex stage and no varyings at all**, so a shader that reads
a custom interpolant is refused by name (`SD0611`) rather than silently narrowed,
with an explicit opt-in (`TreatVaryingsAsUniforms`) if treating it as a per-draw constant is
acceptable. The vertex color `COLOR0`, which every sprite shader reads, converts by default to
the synthesized `float4` uniform `ShadowDusk_Color` that the consumer sets to the sprite's tint
(white when untinted). Sampling at a computed coordinate converts to `child.eval((uv) * ShadowDusk_Resolution)` with the child's pixel size in the synthesized `float2` uniform `ShadowDusk_Resolution`.

**Why.** SkiaSharp's `SKRuntimeEffect` is a thin, string-based P/Invoke binding
(`CreateShader(string sksl, out string errors)`) with no bytecode entry point and no reference
compiler of its own, so there is no `mgfxc`-equivalence claim to make here. The evidence model
is instead **rendered-image fidelity**: the SkSL emission's real-Skia render is compared
against the original HLSL's own math. The convertible set is fragment-only, coordinate-driven
effects with uniform inputs — post-process, tint, gradient, SDF work.

---

## The raylib emitter fork (OpenGL branch, before Stage 6)

**What it is.** `ShadowDusk.Compiler.Raylib.RaylibConverter` (`src/ShadowDusk.Compiler/Raylib/`)
takes the same `ModernGlslSeam` output as the SkSL emitter and produces a raylib
`glsl330` fragment shader for `Raylib.LoadShaderFromMemory(null, fs)`. It skips the rewriter and
the MGFX writer; the result is a `RaylibShader` (text plus binding contract), not a
`CompiledShader`.

**How it works.** `RaylibGlslMapper` renames SPIRV-Cross's interface onto raylib's fixed names:
`in_var_TEXCOORD0` (vec2) → `fragTexCoord`, `in_var_COLOR0` (vec4) → `fragColor`, the single
`vec4` output → `finalColor`, and the sampler the GL allocator puts on unit 0 → `texture0` (the
texture raylib's draw call binds, as SpriteBatch binds unit 0). Other samplers keep their HLSL
texture names. Uniform blocks, including DXC's `$Globals`, flatten to loose uniforms because
raylib binds through `glGetUniformLocation` by name. `#version 140` becomes `#version 330` (a
strict superset for fragment shaders), with the interface inserted after SPIRV-Cross's
`#extension` preamble. Refused by name (`SD0630`–`SD0636`): multi-pass, pass render states, a
vertex shader, interpolants raylib's built-in vertex shader does not write, Y-orientation-
dependent builtins (`gl_FragCoord`, `dFdy`; MonoGame and raylib flip render targets in opposite
directions), MRT, non-2D textures, matrix and struct uniforms, and names that would collide with
raylib's or that SPIRV-Cross renamed (`input` → `_input`).

**Why.** raylib has no reference compiler, so the evidence is rendered-image fidelity:
`validation/RaylibRoute` renders each conversion in real Raylib-cs and pixel-diffs it against the
same `.fx` built for OpenGL in real MonoGame DesktopGL. Only `glsl330` is emitted; `glsl100`
(web) waits for an ES render harness.

---

## Stage 6 — MonoGameGlslRewriter (OpenGL only)

**What it is.** A pure, dependency-free string transform
(`src/ShadowDusk.GLSL/MonoGameGlslRewriter.cs`) that converts SPIRV-Cross's *modern* GLSL into
the *legacy* MojoShader-era dialect MonoGame's GL runtime actually binds against. The full
contract is in `docs/glsl-uniform-naming.md`.

**Why it exists (the core reason).** MonoGame's OpenGL runtime looks resources up by **fixed
names**, not the author's HLSL names: free uniforms are one packed array `ps_uniforms_vec4[N]` /
`vs_uniforms_vec4[N]`, samplers are `ps_s{k}`, stage varyings are `vFrontColor` / `vTexCoord{n}`,
and the pixel output is `gl_FragColor`. SPIRV-Cross emits a modern `type_Globals` UBO,
`in_var_TEXCOORD0` varyings, and an opaque `_39` sampler. Loaded as-is, `glGetUniformLocation`
returns `-1` for everything, every parameter reads zero, and the shader **loads but renders
black**. The rewrite is what makes the output a faithful drop-in.

**How it works.** It strips the `#version` line (MojoShader GLSL is versionless 110-era), merges
the UBO block(s) into the packed register array (member uses become `ps_uniforms_vec4[i].<swizzle>`),
renames samplers to `ps_s{slot}` (one uniform per combined **(texture, sampler) pair**, `slot`
coming from fxc's own allocator rather than the pair's position in SPIRV-Cross's first-use list:
in **texture-declaration order**, a pair whose sampler declared an explicit register takes it, and
every other pair takes the lowest register neither already taken nor **reserved**. Legacy and modern
spellings differ here — at `ps_3_0` a texture and a sampler are one object in one register namespace,
so `sampler X : register(sN)` **is** the combined object and lands on `N`, whereas a modern
`SamplerState S : register(sN)` merely **reserves** `N`, which is why one texture plus
`SamplerState S : register(s0)` yields `ps_s1`. The `.mgfx`
sampler table is numbered from the same rule so the two cannot disagree), maps stage I/O to the
legacy varying names, routes the pixel
output to `gl_FragColor` (via a `#define ps_oC0 gl_FragColor` alias, MRT slots to `gl_FragData[n]`),
lowers `texture()` to dimension-specific legacy builtins (`texture2D`/`textureCube`/`texture3D`),
lowers `round`/`roundEven` to `floor((x)+0.5)` (valid in every GLSL profile), range-reduces every
non-literal `sin`/`cos`/`tan` argument into [-π, π] with a Cody-Waite split of 2π before the builtin sees it
(as `fxc` does before its `sincos`, which is also how it computes `tan`, so a weak driver's
large-argument reduction never runs; issue #215),
and on the vertex
stage injects the `posFixup` uniform plus its two fixup lines (the Y-flip and half-pixel offset),
remaps a legacy `: POSITION` output to `gl_Position`, and reconstructs `mat4` uniforms transposed
(to cancel SPIRV-Cross's `mul(v, M)` → `M * v` operand swap; a naive reconstruction renders
geometry inside-out). It is aggressively fail-loud: an unmodelled uniform member type, sampler
kind, vertex semantic, or a vertex-stage sampler fails with `SD0210` rather than emitting GLSL
that silently mis-renders.

Crucially, the packed array is indexed by **register position**, not by the member's emitted
name, so whatever name SPIRV-Cross chose for a uniform is irrelevant to the GLSL body itself.

---

## Stage 7 — the binary writers

**`.mgfx` (MonoGame/KNI)** — `src/ShadowDusk.Core/MgfxWriter.cs`. The body is serialized first so
the header can hash it. Layout: the 4-byte signature `MGFX`, a version byte, a profile byte
(OpenGL = 0, DirectX 11 = 1, DirectX 12 = 2, Vulkan = 80 — matching MonoGame 3.8.5's own `DirectX12ShaderProfile` / `VulkanShaderProfile`; never the `PlatformTarget` enum ordinal), and a 4-byte effect key (a managed MD5 over the body,
managed because the WASM runtime lacks MD5); then the body, **constant buffers → shaders → parameters
→ techniques/passes (with their render-state blocks)**; then the trailing `MGFX` footer the
runtime validates. The shader blob is **GLSL text for the GL profile and DXBC for the DX profile**.
Size guards fail loudly (`SD0020`–`SD0022`) rather than truncate into a corrupt file. The default
version is **v10**, the most backwards-compatible choice: a v10 `.mgfx` loads on MonoGame 3.8.1.263 (the measured floor),
every newer MonoGame, and KNI. (A `--mgfx-version 11` escape hatch adds the two per-shader
diagnostic strings MonoGame's v11 reader expects; it is opt-in and never required for correct
output.)

**`fx_2_0` `.fxb` (FNA)** — `src/ShadowDusk.Core/Fx2EffectWriter.cs`. A fundamentally different,
offset-addressed D3D9 container: an 8-byte header, a "data pool" of typedef/string/value blobs
addressed by offset, then a structured stream of parameter/technique/pass/object records. Because
MojoShader does no bounds-checking on those offsets, the writer runs an exhaustive validator that
enforces every invariant MojoShader relies on (ASCII-only names, square matrices only, textures
declared before the samplers that reference them, and every shader CTAB constant matching an
effect parameter name exactly). Full spec: `docs/fx2-binary-format.md`.

**KNIFX v11 / v12 (KNI)** — `src/ShadowDusk.Core/KnifxWriter.cs`. Version 11 is the default; `KnifxWriterOptions.Version = 12` (`CapabilityProfile.KniGL_4_03`, `--target-runtime kni-knifx-v12`) writes the same body under container version 12, which only KNI 4.3.x loads. An additive newer container (signature
`KNIF`) carrying the **same** MojoShader-dialect GLSL body as the MGFX path, wrapped in a
multi-backend directory with packed-integer encoding. The render-state blocks are byte-identical
to v10 (it reuses the MGFX writer's render-state routine). It is opt-in; the default product
output stays MGFX v10.

---

## Design notes

### Parameter binding: name today, location is the robust contract

A `.mgfx` must let the game set parameters by name (`effect.Parameters["Foo"].SetValue(...)`),
so the file records, for each register in a constant-buffer record, **which effect parameter it
holds**. On the GL path that correlation is currently made by **name**: the rewriter's per-uniform
layout (the names parsed out of the SPIRV-Cross GLSL) is matched against the reflected parameter
list (`IndexOfParam`, by `ParameterReflection.Name`).

This was the one place that depends on the emitted GLSL identifier, and it is the weak link. When
SPIRV-Cross renames a reserved-word uniform (Stage 5), the GLSL side says `_noise` while the
reflected parameter is still `noise`, so a pure name match fails. DirectX and FNA never go through
GLSL, so they are unaffected; and `mgfxc` never hits this because MojoShader packs constants by
D3D9 register index and never emits named uniforms at all.

The fix is to **fall back to binding by location** the moment the name match misses — never for
a shader that already resolves by name, so existing output is byte-identical. The data is
already in the reflection: a `ConstantBufferReflection` lists its members with their original
names, in declaration order (sorted by `StartOffset`, a stable sort), and the GL uniform layout
lists the GLSL members in the same declaration order. `CompilationPipeline.IndexOfParamByDeclarationOrder`
pairs the two lists POSITION by position and takes the original name at the renamed uniform's
position — recovering the parameter without ever trusting the SPIRV-Cross-emitted spelling. The
parameter stays exposed under its original name in the `.mgfx`, so
`effect.Parameters["noise"].SetValue(...)` binds.

It never matches by byte offset (issue #425): the earlier bridge compared the GL uniform's
`BaseRegister × 16` with the member's `StartOffset`, which holds only when no member is packed
mid-register. After `float g;` a renamed `float3 noise` sits at byte 4 in the DXIL reflection
(HLSL packing) and byte 16 in the SPIR-V one (std140), so the desktop mapped it onto the next
variable and the browser did not; position is the same on every reflection source.

The pairing has to be proven, not assumed: one reflected cbuffer (the reserved-word case is
always a free global in `$Globals`; with several cbuffers the rewriter's merge order is not
reconstructed), the same member count on both sides, and every position agreeing by name, either
exactly or, at a renamed position, with a GLSL spelling that is not itself a parameter and an
original name that appears nowhere else in the layout. SPIRV-Cross's rename rules (a reserved-word
prefix, collapsed underscore runs, collision suffixes) are deliberately not modelled. Anything else
falls through and keeps the loud `SD0012` rather than risk mis-mapping: correctness over coverage.

**The join also runs in the reverse direction (issue #187, synthesized backing).** The
layout→parameter join above can only bind uniforms the GLSL *declares* — but DXC's `-spirv`
backend can fold a uniform's only reads (e.g. the `(x * r) / r` identity) and drop its
then-unused cbuffer from the SPIR-V entirely, while the reflection source (the DXIL companion,
which like fxc does not fold) still reports the parameter. Left alone, that ships a parameter
with **no** cbuffer record: `SetValue` writes CPU-side data nothing ever uploads. The pipeline
therefore synthesizes backing for every reflected Scalar/Vector/Matrix parameter missing from a
stage's layout: a register slot appended after the live ones (a Matrix sized by **Columns** —
MonoGame/KNI upload matrices transposed, writing `ColumnCount` 16-byte rows), cbuffer
membership at that offset, and a covering `uniform vec4 {vs,ps}_uniforms_vec4[N];` declaration
resized or inserted past the emitted GLSL's full leading prologue (`#extension` lines and
balanced `#if…#endif` header blocks). The synthesized shape is exactly what the mgfxc golden
carries for the known member (`GradientToy.fx`/`iResolution`) and what real mgfxc's DirectX
profile ships for any declared-but-unused uniform; at runtime the GL driver either link-strips
the unread array (a silent, spec-sanctioned skip) or uploads data nothing reads. Guarded by
`GlPhantomParameterTests` (structural criterion + corpus-wide sweep); full record:
`plan/DONE/ISSUE-187-gl-phantom-parameter-compile-fidelity.md`.

### Determinism and cross-host byte-identity

Output is **deterministic**: the same source, the same compiler version, and the same target
produce **byte-identical** bytes on Windows, Linux, and macOS, pinned by `CrossHostByteIdentityTests`
for the GL, DX, and FNA outputs. Every stage above is referentially transparent in this sense, the
native compilers are pinned, the reflectors are byte-transparent (only the *source* of the
reflection changes per host, never the result), and the writers are fully managed. This is
ShadowDusk's own reproducibility guarantee. It is distinct from, and does not imply, byte-identity
to `mgfxc`, the bar against the reference compiler is behavioral and render equivalence, not equal
bytes.

---

## Notes and cross-references

- **DirectX 11 does not use DXC; DirectX 12 does.** DXC only emits SM6 DXIL, but MonoGame 3.8's
  DX11 runtime loads DXBC (SM ≤ 5), so the DX11 path routes HLSL → DXBC through vkd3d-shader
  (cross-platform default) with `d3dcompiler_47` as a Windows-only oracle; the DXBC bytes are
  also the reflection source. DirectX 12's `WindowsDX12` runtime (3.8.5+) loads DXIL directly, so
  that path is DXC straight through with no DXBC step at all.
- **In the browser.** The same pinned DXC and vkd3d-shader are compiled to WebAssembly and ship in
  `ShadowDusk.Wasm`, so every target compiles in-browser byte-identically to the desktop output;
  SPIRV-Cross runs as a JS-interop call there. The in-browser shader-fiddle is a *sample* of this
  reach, not the product.
- **The GLSL dialect contract** the rewriter enforces (uniform/sampler/varying naming, the
  `posFixup` and matrix conventions) is documented in full in `docs/glsl-uniform-naming.md`.
- **The FNA container format** is documented in `docs/fx2-binary-format.md`.
- **Slang input, the SkSL converter, and the raylib converter are additive, distinct axes,
  not `.mgfx` backends.** None has a reference-compiler-equivalence claim, so none sits on the
  five-tail fork above; see `docs/validation-matrix.md` §8.0, §8.0b, and §8.0c for their own
  evidence bars.
