# ShadowDusk.BrowserTests — Phase 24 Browser Render Validation

A **headless-browser (Playwright) harness** that renders ShadowDusk `.mgfx` in
the **real KNI WebGL `Effect`** runtime (the `samples/ShaderFiddle.Web` Blazor-
WASM sample) and pixel-compares the canvas against a desktop **DesktopGL** render
of the *same bytes*. This is the first rung-(4) evidence in a real browser
graphics stack — see `plan/PHASE-24-browser-render-validation.md`.

It answers the **KNIFX-v11 question** (Phase 24 Task 1c): does our MGFX v10
load and render in KNI WebGL, or is a `KNIF`-v11 writer needed?

## What it does

1. **Reference (desktop):** `RefRenderer/` is a tiny DesktopGL console app that
   renders each precompiled OpenGL corpus `.mgfx`
   (`samples/ShaderFiddle.Web/wwwroot/shaders/OpenGL/*.mgfx`) over the cat, using
   the **exact** draw recipe the browser uses (`ShaderFiddleGame.Draw`: fixed
   square viewport, black clear, fit-centered cat, `BlendState.Opaque` +
   `SamplerState.LinearClamp`, SpriteBatch VS prime, effect in `Immediate`),
   with `WebShaderInputs`-equivalent params, in the **Reach** profile (KNI WebGL
   is Reach). Output → `references/{Name}.png`.
   - Comparing browser-render vs desktop-render of the **same bytes** isolates
     the WebGL-vs-DesktopGL question (Phase 24 risk #2) from the compiler.
2. **Browser (headless):** `run-harness.mjs` publishes & serves the sample,
   launches headless Chromium with deterministic software GL
   (`--use-gl=angle --use-angle=swiftshader`), and per shader:
   - selects it via the `[JSInvokable] TestLoadCorpus` mode-1 path and asserts
     KNI's `new Effect(gd, bytes)` **loads** (returns `null`) — parse risk #1;
   - captures the WebGL canvas pixels and pixel-compares vs the reference at the
     Phase 17 §6.1 tolerance — render risk #2.
   - Then mode-2 (`TestCompileAndApply`, the Slang sample path) on one shader,
     **labelled sample-only — not the faithful-path proof**.
3. Writes `captures/*.png`, `diffs/*_diff.png`, and **`RESULTS.md`** (the Task-1c
   verdict).

> **SD corpus = 12 shaders.** `Issue547LoopCarriedHeader` (loop-carried copies in the for-header,
> [#547](https://github.com/kaltinril/ShadowDusk/issues/547)) proves GL rewrite Rule 20 the same way.
> `sd-hidef` adds a 13th, `Issue547RaymarchBodyStep` (loop steps that read a body-local), which WebGL1 refuses by design. The `--corpus=sd` / `--corpus=sd-hidef`
> paths add an 11th shader, **`Issue107DoWhile`** (`tests/fixtures/shaders/examples/Issue107DoWhile.fx`),
> the issue [#107](https://github.com/kaltinril/ShadowDusk/issues/107) regression: SPIRV-Cross
> emits a one-shot `do{}while(false)` that WebGL1/GLSL ES 1.00 rejected at load. It is the
> render-proof that `MonoGameGlslRewriter` Rule 9's do-while→for lowering **loads + renders in
> real KNI WebGL** (Reach *and* HiDef, `maxDelta=0`). It rides the SD path only (no mgfxc golden
> exists for it); the golden corpus stays 10. (A KNIFX-container WebGL proof was also prototyped
> here and confirmed KNIFX does not yet load on KNI WebGL — a documented refinement, see the
> validation matrix §7; the seamless MGFX v10 default does load in KNI WebGL.)

### Canvas capture (the de-risk)

KNI's WebGL context does **not** request `preserveDrawingBuffer`, so a naive
screenshot is all-black. The sample's `wwwroot/index.html` adds a hook **gated
behind `?test=<size>`**: it wraps `HTMLCanvasElement.getContext` to force
`preserveDrawingBuffer:true`, pins the canvas to a fixed square, and exposes
`window.__sd_readback()` (a `gl.readPixels` + vertical flip + base64). With no
`?test` query the interactive app is untouched. `probe-readback.mjs` is a
standalone proof that a non-black render is captured.

## Run locally

```bash
cd tests/ShadowDusk.BrowserTests
npm ci                                   # or: npm install
npx playwright install chromium          # CI: --with-deps chromium

# 1. publish the sample + render desktop references (both into this dir):
node publish-sample.mjs

# 2. de-risk probe (optional): prove a non-black capture for one shader
node probe-readback.mjs Grayscale

# 3. the full harness (mode-1 x10 + mode-2):
node run-harness.mjs                     # writes RESULTS.md; exit 0 iff mode-1 passes
```

Requires: .NET SDK with the `net8.0` packs + `wasm-tools` workload (for the
Blazor-WASM publish), Node 18+, Playwright + Chromium.

## KNI HiDef / WebGL2 mode (Phase 33 / issue #7)

`--corpus=sd-hidef` loads ShadowDusk's own `.mgfx` in a KNI **HiDef** context
(WebGL2 / GLSL ES 3.00) instead of the default Reach (WebGL1 / GLSL ES 1.00). It
boots the sample with `?profile=hidef` (a permanent knob in `ShaderFiddleGame.cs`,
read in `Index.razor.cs`), which makes KNI request a WebGL2 context and
runtime-convert the legacy `.mgfx` GLSL to ES 3.00 at load.

This is the issue-#7 regression guard. KNI's converter only rewrites mgfxc's
`#define ps_oC0 gl_FragColor` form; ShadowDusk's *raw* `gl_FragColor` write
(current `MonoGameGlslRewriter`) is left undeclared in ES 3.00, so the shader
fails to compile.

```bash
cd tests/ShadowDusk.BrowserTests
npm install
npx playwright install chromium
node publish-sample-sd-hidef.mjs          # reuses .publish-sd/ + references-sd/ (add --skip-publish if present)
node run-harness.mjs --corpus=sd-hidef
```

- **Before** the `MonoGameGlslRewriter` `#define` fix → **RED**: the corpus fails
  to load (`'gl_FragColor' : undeclared identifier`), written to
  `RESULTS-SD-HIDEF-REPRO.md`. The harness exits 0 because reproducing the bug is
  the success condition for the RED baseline.
- **After** the fix → **GREEN**: all 10 load + render within tolerance vs their
  Reach render, written to `RESULTS-SD-HIDEF.md`.

> Note: two MRT-style corpus shaders (Sepia, Dissolve) fail under HiDef with
> `'gl_FragData' : undeclared identifier` — the same root cause for the
> `gl_FragData[N]` output path; both are addressed by the same `#define` fix
> (`#define ps_oC{N} gl_FragData[N]`).

## Phase 4.1 G2 — real-browser DirectX/FNA export byte-identity gate

A browser cannot render DXBC or D3D9 bytecode (no Direct3D in a browser), so the
honest G2 analogue for the DX/FNA **export** targets is byte-identity in a real
browser: `browser-vkd3d-gate.mjs` publishes the sample, boots it in headless
Chromium (the actual .NET-browser runtime), and compiles **every**
`DirectX_Vkd3d/*` and `FNA/*` entry of the committed cross-host byte-identity
manifest (`tests/fixtures/golden/byte-identity/manifest.json`) through the REAL
product path — `WasmShaderCompiler.CompileAsync` via the sample's test-only
`TestCompileExport` hook, with a real HTTP fetch of
`_content/ShadowDusk.Wasm/vkd3d/vkd3d-shader.{js,wasm}`. Each artifact's SHA-256
must equal the manifest hash; render-equivalence then closes by transitivity
(browser bytes == desktop bytes == the Phase 18 / Phase 39–40 rung-4
render-proven bytes). Verdict + per-fixture table: `RESULTS-VKD3D-BROWSER.md`.

```bash
./tools/restore.sh                        # vkd3d-shader.{js,wasm} (the pinned native-vkd3d-wasm-* tag)
cd tests/ShadowDusk.BrowserTests
npm install && npx playwright install chromium
node browser-vkd3d-gate.mjs               # publishes into .publish-vkd3d/; --skip-publish to reuse
```

**vkd3d compile options (issue #295).** `DirectX_Vkd3d/Sm3SemanticStructs.fx` is the manifest
entry whose bytes depend on the options the host hands vkd3d (SM1-3 semantics on struct
fields, mapped to `SV_Position` / `SV_Target` only by `MAP_SEMANTIC_NAMES`), and so is
`DirectX_Vkd3d/HalfGlobals.fx` (`half` globals, refused with `E5002` without
`ALLOW_HALF_GLOBALS`), so they are the end-to-end check that the browser host passes the same
list as the desktop. The node gate (`node-test-vkd3d-wasm.mjs`) checks the same at the shim: it
replays every compile with the options the desktop really passed, and requires those fixtures
to differ (or be refused) when replayed with none. The shim refuses to load a module that cannot take options (the pre-#295 build), so
both gates enforce that fixture like every other entry.

**Warnings (issue #335).** A successful compile can carry a compiler's non-fatal diagnostics,
which both hosts must surface as `CompiledShader.Warnings`. `ImplicitTruncationWarning.fx`
(vkd3d `W5300`) is the corpus entry with a non-empty list. The browser gate compares the
warnings the real `WasmShaderCompiler` returns (the test hooks print them after the artifact,
one `FxcFormattedMessage` per line) against the committed
`tests/fixtures/golden/byte-identity/warnings-manifest.json`, every entry, sync and async, and
fails when that manifest lists no warning for the fixture. The node gate checks the same at
the shim: `compile()` returns `{ code, messages }`, and the message text must equal what vkd3d
returned to the desktop on every compile (recorded by the probe), with a control that fails
when no corpus compile carries a non-empty text.

Skips loudly (exit 0, "NOT RUN, NOT A PASS", `::warning::` in CI) when the wasm
module is not restored; any compile failure, hash mismatch, missing published
module, or unobserved `vkd3d-shader.wasm` fetch is a hard FAIL. No GPU/xvfb
needed — pure compile, no rendering.

## CI (Phase 30 §16)

The harness is headless and self-contained. Phase 30 owns the CI wiring; a job is:

```bash
dotnet workload install wasm-tools
cd tests/ShadowDusk.BrowserTests
npm ci
npx playwright install --with-deps chromium
node publish-sample.mjs
node run-harness.mjs
```

Notes for CI:
- Use software GL (`--use-gl=angle --use-angle=swiftshader`, already set in the
  harness) so rendering is deterministic without a GPU.
- Allow generous timeouts: the Blazor-WASM publish + first page boot are slow,
  and AV on-access scanning of fresh native binaries can add minutes (see the
  CLAUDE.md Phase 21 note). The KNI game-boot wait is 120 s.
- **mode-2** needs the ~21 MB `wwwroot/slang/slang-wasm.wasm`, which is
  gitignored/restore-gated (`wwwroot/slang/RESTORE.md`). If absent, mode-2 is
  reported as BLOCKED — it is **out of Phase 24's Definition of Done** (the
  faithful in-browser-compile proof is Phase 23 M3, which reruns this harness).

## Files

| File | Purpose |
|---|---|
| `RefRenderer/` | DesktopGL console app → `references/*.png` (same bytes, same recipe, Reach profile). |
| `publish-sample.mjs` | Publishes the sample into `.publish/` and renders references. |
| `static-server.mjs` | Dependency-free static server for the published `wwwroot`. |
| `probe-readback.mjs` | Standalone de-risk: proves a non-black canvas capture. |
| `run-harness.mjs` | The harness (mode-1 ×10 + mode-2), writes `RESULTS.md`. |
| `image-compare.mjs` | JS mirror of `ShadowDusk.ImageTests/ImageComparer` (RGBA8 max-delta). |
| `references/`, `captures/`, `diffs/` | Reference PNGs, browser captures, magenta diffs. |
| `RESULTS.md` | Generated run results + the KNIFX-v11 verdict (Task 1c). |
| `node-test-vkd3d-wasm.mjs` + `Vkd3dCorpusProbe/` | Phase 4.1 node byte-identity gate (G1 analogue): WASM vkd3d == desktop vkd3d per stage compile, replayed with the compile options the desktop passed (issue #295). |
| `browser-vkd3d-gate.mjs` | Phase 4.1 **G2** gate: real-browser DX/FNA compile, SHA-256 == committed byte-identity manifest. |
| `RESULTS-VKD3D-BROWSER.md` | Generated G2 verdict + per-fixture hash table. |
