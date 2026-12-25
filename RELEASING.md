# Releasing ShadowDusk

This is the human runbook for cutting a ShadowDusk release. The `/release` skill
(`.claude/skills/release/SKILL.md`) automates every step below; this document is the
ground truth it follows, and the fallback when you cut a release by hand.

A release publishes **all eleven** `ShadowDusk.*` NuGet packages plus the `ShadowDuskCLI` `dotnet tool`
to nuget.org, and attaches self-contained CLI binaries for each RID to a GitHub Release.

| Package | What it is |
|---|---|
| `ShadowDusk.Core` | Core types, contracts, MGFX writer, SPIR-V reflection |
| `ShadowDusk.HLSL` | FX9 pre-parser, DXC integration, vkd3d-shader / `d3dcompiler_47` DXBC backends |
| `ShadowDusk.GLSL` | SPIR-V → GLSL via SPIRV-Cross + MojoShader-dialect rewriter |
| `ShadowDusk.ShaderToy` | Standalone pure-managed ShaderToy/GLSL → `.fx` converter (optional; not in the `Compiler` graph) |
| `ShadowDusk.SkSL` | Standalone pure-managed SkSL → `.fx` converter and `ShaderConverter` frontend for `.sksl` input (optional; depends on `ShadowDusk.ShaderToy`, not in the `Compiler` graph; issue #506) |
| `ShadowDusk.Slang` | Optional real-slangc Slang front-end (Phase 66). Depends on `ShadowDusk.Compiler`; carries slangc for win-x64, linux-x64, osx-x64, osx-arm64 under `runtimes/<rid>/native/` (~53 MB nupkg), gated by `release.yml`. |
| `ShadowDusk.Compiler` | The consumer-facing product library (`EffectCompiler : IShaderCompiler`) |
| `ShadowDusk.Cli` | The `ShadowDuskCLI` `dotnet tool` |
| `ShadowDusk.Wasm` | The in-browser (Blazor WebAssembly / KNI web) compiler |
| `ShadowDusk.ContentPipeline` | The same importer/processor as a normal `lib/net8.0` library for MonoGame 3.8.5's Content Builder project (Phase 63). Declares a REAL `MonoGame.Framework.Content.Pipeline >= 3.8.2.1105` dependency plus `ShadowDusk.Compiler` (so the natives flow); packed in the main desktop loop with symbols. |
| `ShadowDusk.MgcbPlugin` | The MGCB content-processor plugin (Phase 29). **Tools-only** — everything lives under `tools/net8.0/any/`, there is no `lib/`, and it is packed in its own step **without** `-p:IncludeSymbols` (a package with no build output cannot produce a `.snupkg`; `NU5017`). |

---

## Prerequisites (one-time)

1. **A nuget.org Trusted Publishing policy (no API key).** `release.yml` pushes with a
   one-hour key that nuget.org issues in exchange for the run's GitHub OIDC token
   (`NuGet/login`), so there is no long-lived key to store, rotate, or let expire (nuget.org caps API keys at 30 days and expired every longer-lived key on 2026-11-01, which
   is how the `NUGET_API_KEY` secret this replaced failed the first 0.24.0 push with a 403). On nuget.org: your profile → **Trusted Publishing** → create a policy
   owned by `Kaltinril` with **Repository Owner** `kaltinril`, **Repository** `ShadowDusk`,
   **Workflow File** `release.yml` (file name only), **Environment** empty, scope **Push only
   new package versions** (glob `ShadowDusk.*`), unlist/relist off. That scope cannot create a
   package ID: the release that adds an 11th package needs the policy switched to "Push new
   packages and package versions" for that one run, or the new ID pushed once by hand first. The `user:` in
   `release.yml`'s `NuGet/login` step must be that owner's profile name. A policy on a
   private repo starts "temporarily active" for 7 days and becomes permanent at its first
   successful publish; this repo is public. A 403 at **NuGet Push** now means the policy is
   missing, inactive, or no longer matches the workflow file name.

2. **nuget.org owner rights on all eleven package IDs.** You must be an owner (or have push
   rights) of every ID — `ShadowDusk.Core`, `ShadowDusk.HLSL`, `ShadowDusk.GLSL`,
   `ShadowDusk.ShaderToy`, `ShadowDusk.SkSL`, `ShadowDusk.Slang`, `ShadowDusk.Compiler`, `ShadowDusk.Cli`,
   `ShadowDusk.Wasm`, `ShadowDusk.MgcbPlugin`, `ShadowDusk.ContentPipeline`. The
   **first** publish of each ID reserves the name to your account; confirm all eleven are
   reserved before relying on the automated push (an unreserved ID makes the `dotnet nuget
   push` for that package fail). `ShadowDusk.ShaderToy` is **new in 0.9.0**,
   `ShadowDusk.MgcbPlugin` is **new in the first release after Phase 29**, and
   `ShadowDusk.ContentPipeline` is **new in the first release after Phase 63** (issue #203), and
   `ShadowDusk.Slang` is **new in the first release after Phase 66**, and
   `ShadowDusk.SkSL` is **new in the first release after issue #506**, so
   their first publish reserves those IDs — the glob-scoped key in step 1 already covers them.

3. **A green `main`.** CI (`ci.yml`) runs the 3-OS build + test matrix on every push/PR.
   Releases cut from `main` only after CI is green. `release.yml` enforces it: its `verify-ci` job
   fails unless `ci.yml` and `validation-render.yml` have a successful run on the release commit (or,
   when a workflow's path filter skipped that commit, on the newest earlier commit that triggers it).
   There is no local build or test step in a release: PR CI already runs the full suite on three OSes.

4. **Local tooling the render gate needs — install this BEFORE reading a red gate as a
   divergence.** The gate script needs **PowerShell 7** (`pwsh`; `tools/restore.ps1` carries
   `#requires -Version 7.0`, and Windows PowerShell 5.1 aborts the run with a
   `ScriptRequiresUnmatchedPSVersion` error that looks nothing like a render failure) and
   **Python 3 with `pillow` + `numpy`** (four gates shell out to `validation/compare*.py`).

   ```powershell
   winget install Microsoft.PowerShell
   winget install Python.Python.3.12
   python -m pip install pillow numpy
   ```

   Without them the summary reports those gates as **`[FAIL] … exited with code 9009`**, which
   is "command not found", not a render divergence — a red that means nothing about the product.
   Check for `9009` before investigating any gate failure.

   Two more setup traps that look like product failures:
   - **`dotnet-mgcb … is not in the NuGet cache`** (MGCB plugin + the XNB gates): the drivers
     look under `NUGET_PACKAGES` when it is set, but `dotnet tool restore` reports success
     without copying a tool already present in `~/.nuget/packages`. Copy
     `~/.nuget/packages/dotnet-mgcb/<version>` into `$env:NUGET_PACKAGES/dotnet-mgcb/`.
   - **`tools/check-lock-files.sh` and the other `.sh` scripts need Git Bash.** From
     PowerShell, `bash` can resolve to WSL, which fails with "no installed distributions".

5. **A green Windows render gate — RUN IT FIRST (CI covers only part of it).** `validation-render.yml`
   runs some of the rung-4 render proofs ("renders like `mgfxc`/`fxc` in the real engine") on
   software rasterizers: the in-process OpenGL gates (real KNI SDL2.GL among them) and the GL corpus
   on Mesa llvmpipe; a `windows-latest` job pinned to **WARP** with `DxModernFeatures`,
   `KniWinFormsDX`, the DX11 corpus (on both DXBC backends) and the DX12 corpus (issues #204/#209),
   `SlangFullCorpus` gates 1 + 3, `VsDrivenDx` (the DX11 VS rig, Apos.Shapes gallery and
   texture/sampler-array rows), the ShaderToy DX route (`ShaderToyRouteDx`) (issue #254), and the
   DX initializer-default, non-square-matrix and KNI EffectTest drivers; and the Vulkan lane on Mesa
   lavapipe (`VsDrivenVulkan`, `CandidateVulkan`, `InitializerDefaultsVulkan`,
   `NonSquareMatrixVulkan`, `KniEffectTestVulkan`). Everything else still has no CI driver: the DX12
   VS-driven/Apos.Shapes gallery, FNA, the real-KNI-desktop-GL corpus (`KniDesktopGL`) and
   `KniVsDriven`, the MGCB plugin / XNB / Content Builder gates,
   the Slang DX12/Vulkan/FNA arms, and browser-ANGLE (CI's browser smoke renders on SwiftShader,
   blind to ANGLE-D3D11 behavior like the issue-#136 gradient poisoning). No GPU driver is ever
   exercised in CI. **`release.yml` checks only the CI-run part (`validation-render.yml`), not the
   GPU gate**, so this gate is the only thing between a GPU-only render regression and nuget.org. Run it on
   a Windows box with a **DX12-capable GPU** (the DirectX 12 gates are default-ON; Vulkan-capable
   too, unless `-SkipVulkan`) **before** bumping the version — it is the longest and most likely step
   to fail, so a divergence should stop the release before any version churn, commit, PR, or CI
   time is spent:

   ```powershell
   ./validation/run-windows-render-gates.ps1              # DX corpus (vkd3d + d3dcompiler arms) + DX-modern (VTF, legacy-register, half-globals, legacy texture-slot and legacy-lod arms) + DX Apos gallery + DX resource arrays (issues #339/#340: texture-array table + render, sampler-array SD0224 refusal) + DX ShaderToy route + DX12 corpus + DX12 managed-DXIL-signature (ManagedDxilDx12, #478) + DX12 VS-driven/Apos gallery + DX12 texture-array row (issue #324) + DX12 legacy-lod + KNI-DX (incl. legacy texture slots) + KNI-GL desktop + KNI-GL VS-driven + Skia vs KNI (SkSL, issue #369) + SkSL input vs GL (SkSLVsGl, Phase 71) + non-square matrix Set on WindowsDX and DesktopVK (issue #423) + GL vertex semantics + matrix interpolants (VertexSemanticsGl, VertexSemanticsKniGl) + GL Apos + GL Apos gallery + ANGLE-D3D11 derivative probe (issue #136) + MGCB plugin (real dotnet mgcb 3.8.4.1, 3.8.5 AND 3.8.6, decoy-PATH DXC guard) + XNB direct writer Content.Load on MonoGame WindowsDX, MonoGame DesktopGL and KNI 4.2.9001+4.3.9001 + MonoGame 3.8.5 Content Builder (ShadowDusk.ContentPipeline, real ContentBuilder + Content.Load<Effect>) + Slang corpus + Slang full corpus (ShadowDusk.Slang real-slangc route; DX11, DX12 and Vulkan real-Effect arms, issue #230) + Slang textured GL (issue #252) + the Vulkan block (CandidateVulkan, InitializerDefaultsVulkan, NonSquareMatrixVulkan, KniEffectTestVulkan, VsDrivenVulkan vs/apos/texarr/legacy-lod/regslots, SlangFullCorpusVulkan) + the six InitializerDefaults drivers (global initializer = default with no Set, every MGFX/KNIFX runtime) + the KNI EffectTest drivers (KNI's own EffectTest.cs on KNI 4.2.9001+4.3.9001 GL/DX and MonoGame GL/DX/DX12/Vulkan; gated + known-failing rows) + the newer-MonoGame block (every MonoGame gate again on 3.8.6 via -p:MonoGameVersion, plus the DesktopGL4 arm and the 3.8.6 Content Builder; -NewerMonoGameOnly runs just it), vs mgfxc/fxc
   ./validation/run-windows-render-gates.ps1 -IncludeFna  # also FNA fx_2_0 + its Slang arm + initializer defaults on D3D11 and OpenGL, for an FNA-affecting release (include it when in doubt)
   ```

   The **Vulkan gates are default-ON** since issue #145 — the PS corpus plus the VS-driven
   Apos.Shapes pixel diff against the `mgfxc 3.8.5` goldens. They need a Vulkan-capable GPU;
   `-SkipVulkan` opts out and is ONLY for a box without one (`-IncludeVulkan` is still accepted
   as a no-op). If the machine is not Windows or has no GPU, say so and stop: `dotnet test`
   alone is not a basis for releasing.

   **Keep the Windows session unlocked for the whole run.** Once the console locks, MonoGame
   WindowsDX finds no graphics adapter and every WindowsDX driver fails at device creation
   (`NoSuitableGraphicsDeviceException`), which looks like a gate failure but is the host
   (`project_facts.md`, measured 2026-12-17). Unlock and rerun those drivers before reading a result.

   The script prints each gate's time and the total. Measured 2026-11-14 on a 16-core box
   with an RTX 3080 and warm NuGet and build caches: 62 gates with `-IncludeFna` in 19 min.

   A non-zero exit means a render diverged from `mgfxc`/`fxc` — **do not release.** (The
   in-process OpenGL render gates DO run in CI via `validation-render.yml`, so they are covered
   by item 3; this item is the DX/DX12/FNA/KNI-DX/KNI-GL/Vulkan/ANGLE gap. See `CLAUDE.md` →
   "The pre-merge bar has TWO halves". The `/release` skill performs this as its
   step 2, before the version bump.)

---

## The version is centralized — bump ONE line

ShadowDusk's package version lives in **exactly one place**:

```xml
<!-- Directory.Build.props -->
<PropertyGroup>
  <Version>0.27.1</Version>
</PropertyGroup>
```

That single `<Version>` flows to every `ShadowDusk.*` project, so `dotnet pack` stamps all
eleven packages (and their inter-package dependency ranges) at the same version.

> **Do NOT edit the eleven `.csproj` files.** They no longer carry a per-project version.
> Editing one csproj and not the others is exactly the desync this centralization removes.
> (The `<PackageVersion Include=… />` *items* in `Directory.Packages.props` are unrelated —
> those pin third-party dependency versions under Central Package Management. Leave them
> alone.)

To bump for a release, run `tools/bump-version.sh <version>` (bash, repo root, clean tree on the
release branch). It sets that one line, rewrites the `ShadowDusk.*` ranges in every lock file,
moves `CHANGELOG.md` `[Unreleased]` into a dated `[<version>]` section with a fresh empty
`[Unreleased]` and the link references, updates the version examples in this file, and runs
`tools/check-lock-files.sh`. Then commit and merge to `main` via PR.

---

## Artifacts that must be refreshed before you cut

Three generated files/sets are committed to the repo and do **not** rebuild themselves in CI,
so a stale one ships silently. Check all three:

- **`docfx/images/pipeline-overview.svg`** — the published site embeds the **SVG**, not the
  `.puml`. If `docs/pipeline-overview.puml` changed since the SVG was last written, run
  `./tools/render-diagrams.ps1` (or `.sh`) and commit the result, or the site ships the old
  diagram. Quick check: `git log -1 --format=%cd docs/pipeline-overview.puml` vs the same for
  `docfx/images/pipeline-overview.svg`.
- **`plan/PHASE-41-appendix/structural-divergence-matrix.md`** — no longer needs a release-time
  refresh (issue #361): it carries no version stamp, and PR CI's full suite FAILS if
  it is stale rather than rewriting it. If that test fails, regenerate it as `project_rules.md`
  says, review the diff (a changed divergence cell is a real signal, not noise) and commit it.
- **Every `packages.lock.json`**, including versioned names such as
  `validation/KniXnbContentLoad/packages.4.3.9001.lock.json` (issues #258, #290). Each records the `ShadowDusk.*` project-reference
  ranges at the version current when it was last regenerated, and neither a normal restore nor
  CI's `--locked-mode` restore rewrites or rejects a stale one (0.19.0 and 0.20.0 both shipped
  with lock files still saying `[0.18.0, )`). `tools/bump-version.sh` rewrites them in place in the version-bump commit, fails if any
  `ShadowDusk.*` range is left at another version, and then runs `tools/check-lock-files.sh`, which
  locked-restores every tracked lock file (the `Lock files` CI job runs the same script, issue #291).
  It does not use `dotnet restore --force-evaluate`, which also drops project references whose
  source is not restored on your box (`validation/FnaValidation`'s `external/FNA`).

The `/release` skill's docs-audit step checks all three as a backstop, but the backstop catching
drift is a process failure.

**Doc drift is fixed before the release, never deferred** (owner directive, 2026-10-29: "Always
fix doc issues before the release."). The `/release` docs audit (step 7 of the skill) can run as a
separate read-only agent, but every finding it reports is fixed on the release branch, each claim
verified against the code or CI, before the release commit. If a fix
cannot land yet, the release stops and the owner decides.

---

## Triggering a release

`release.yml` is **dispatch-only by design** — publishing is always a deliberate,
human-run action. Pushing a `v<version>` tag triggers **nothing** (a tag is only a
marker; the workflow creates and pushes it itself on a successful release).

### Manual dispatch (the only trigger)

After the version-bump PR is merged to `main`: **Actions → Release → Run workflow**, and
enter the `version` input (e.g. `0.27.1`, no leading `v`). On dispatch the workflow also
creates and pushes the matching `v<version>` tag so the GitHub Release anchors to a tag.

### The `validate` guard (input ↔ version)

Before anything is packed or pushed, the `validate` job compares the dispatch `version`
input (stripping a leading `v`) against `Directory.Build.props` `<Version>`. **If they
disagree, the workflow fails fast and publishes nothing.** Dispatching `0.12.1` against a
`Directory.Build.props` that still says `0.7.0` is rejected — merge the version-bump PR
first (the `/release` skill does this for you).

---

## What the workflow does

1. **`validate`** — resolve + verify the version against `Directory.Build.props`.
2. **`verify-ci`** — fails unless `ci.yml` and `validation-render.yml` are green on the release
   commit (see Prerequisites item 3). Everything below needs it.
   **`pack-consume`, `win-arm64` and `android-emulator`** run in the same dispatch, called from
   `release.yml` with `workflow_call`; `nuget-push` needs all three, so there is nothing to
   dispatch by hand first.
3. **build + test** on the 3-OS matrix (Linux / macOS / Windows).
4. **publish** self-contained `ShadowDuskCLI` binaries per RID (`win-x64`, `linux-x64`, `osx-x64`,
   `osx-arm64`) and archive them.
5. **pack + push** all eleven `ShadowDusk.*` packages (`.nupkg` + `.snupkg` symbols) to
   nuget.org at the validated version, with `--skip-duplicate` (re-running a release no-ops
   on already-published versions). `ShadowDusk.Wasm` is packed in the WASM job (it needs the
   `wasm-tools` workload + restored `dxcompiler.wasm`); `ShadowDusk.MgcbPlugin` is packed in
   its own step of the desktop job, without symbols, and is gated on carrying every native
   under `tools/net8.0/any/` (an MGCB build through the plugin dies at the first P/Invoke
   otherwise) and on **not** carrying `MonoGame.Framework.Content.Pipeline.dll`;
   `ShadowDusk.ContentPipeline` is gated the opposite way, on shipping `lib/net8.0/` and on
   **declaring** its `MonoGame.Framework.Content.Pipeline` + `ShadowDusk.Compiler` dependencies.
6. **GitHub Release** — create the release for the `v<version>` tag with the four CLI
   archives + the `.nupkg`/`.snupkg` set attached.

---

## Verify after release

1. **nuget.org shows all eleven at the new version.** Check each of
   `ShadowDusk.{Core,HLSL,GLSL,ShaderToy,SkSL,Slang,Compiler,Cli,Wasm,MgcbPlugin,ContentPipeline}` is listed at `<version>`
   (indexing can take a few minutes after push).
2. **The `ShadowDuskCLI` tool installs and runs:**

   ```bash
   dotnet tool install -g ShadowDusk.Cli --version 0.27.1
   ShadowDuskCLI --help
   ```

   It should print usage and exit with the `mgfxc`-compatible exit code.
3. **The consumer (GL) self-contained path works on a clean machine:**

   ```bash
   dotnet add package ShadowDusk.Compiler --version 0.27.1
   ```

   then compile a `.fx` → GL `.mgfx` in memory. This restores `Core/HLSL/GLSL` (the DXC natives
   ride inside `ShadowDusk.HLSL`) plus the managed `Vortice.Dxc` wrapper and
   `Silk.NET.SPIRV.Cross.Native` transitively — no manual native install.
4. **The GitHub Release** exists for `v<version>` with the four self-contained CLI archives
   and the package set attached.

> **vkd3d-shader packing (DirectX `DxbcBackend.Vkd3d` + FNA fx_2_0 — Phase 39):**
> `ShadowDusk.HLSL.csproj` packs each **restored** `tools/vkd3d` binary into the NuGet as
> `runtimes/<rid>/native` (win-x64, linux-x64, osx-x64, osx-arm64). Packing is
> restore-state-dependent by design (csproj entries are `Exists(...)`-conditioned), but
> since Phase 37 C **`tools/restore.{ps1,sh}` provision all four RIDs automatically**: the
> pinned binaries are downloaded from the fixed GitHub Release tag `native-vkd3d-2.1` and
> SHA-256-verified against pins embedded in the scripts — a clean CI runner is pack-ready
> after restore. Provenance: linux/macOS binaries are built by the dispatchable
> `.github/workflows/build-vkd3d-natives.yml` from the pinned WineHQ 2.1 tarball (linux on
> ubuntu:20.04 = glibc 2.31 baseline; macOS at `MACOSX_DEPLOYMENT_TARGET=11.0`, per-arch);
> the win-x64 dll is the MSYS2 build the Phase 18/39/40 goldens were proven against
> (recipe in `tools/restore.ps1`). The LGPL-2.1 notice for the bundled binaries
> (`src/ShadowDusk.HLSL/THIRD-PARTY-NOTICES.txt`) packs into the nupkg root.
> Self-containment + Windows↔Linux byte-identity of the packed FNA path were proven
> 2026-06-09 (see `plan/DONE/PHASE-39-fna-fx2-output-target.md`).
>
> **Since Phase 40 this is ENFORCED, not advisory:** `release.yml`'s `pack-desktop` job
> fails red if the packed `ShadowDusk.HLSL` nupkg is missing any of the four vkd3d
> natives or the THIRD-PARTY-NOTICES file — mirroring the `pack-wasm` dxcompiler.wasm
> gate. A red release beats silently shipping the FNA target and `DxbcBackend.Vkd3d`
> broken for any consumer RID. If the gate trips, check that the `native-vkd3d-2.1`
> release assets are intact and the restore-step log shows four "hash OK" lines.

> **Windows DXC natives (Phase 70):** `tools/restore.{ps1,sh}` restore `dxcompiler.dll` and
> `dxil.dll` for win-x64 and win-arm64, SHA-256 pinned, from `native-dxc-1.9.2607`. They are our
> builds of the DXC v1.9.2607 tag (`dxc-build.yml`). Linux and macOS DXC come from
> `MonoGame.Tool.Dxc` by `PackageDownload`. A pack without the restored Windows files ships no
> Windows DXC, so `release.yml` and `ci.yml` gate on them. No binary from Microsoft's DXC release
> may be packed (`project_decisions.md`).

> **Android natives (Phase 50, issue #304):** `tools/restore.{ps1,sh}` also restore four Android
> `.so` files, SHA-256 pinned, all reproducible CI builds with 16 KB pages (Google Play's
> requirement for Android 15+ targets; the emulator lane fails on `XA0141`): DXC from
> `native-dxc-1.9.2607` (built by `dxc-android-build.yml` with
> `tools/build-dxc-android.sh` at the pinned DXC commit), SPIRV-Cross from
> `native-spirv-cross-android-d8e3e2b1` (built by `spirv-cross-android-build.yml` with
> `tools/build-spirv-cross-android.sh` at the desktop's SPIRV-Cross commit; a SPIRV-Cross bump on
> the desktop, i.e. a Silk.NET bump, must move that script's commit and re-host both files). The `android-arm64`
> DXC + SPIRV-Cross pack into `ShadowDusk.HLSL` / `ShadowDusk.GLSL` under
> `runtimes/android-arm64/native/` (gated by `release.yml` and `pack-consume.yml`); the
> `android-x64` pair is restored only for the emulator lane (`android-emulator.yml`) and is never
> packed. `release.yml` runs the `Android emulator` workflow itself and `nuget-push` needs it: it is the
> only run of the on-device compile and the Android identity checks. If any Android native is
> rebuilt, upload it as a NEW asset (never replace one), re-pin its SHA-256 in both restore
> scripts AND its GNU build id in `DxcNativeIdentity` / `SpvcLoader.AndroidBuildIdByRid`
> (`DxcPinnedNativeIdentityTests` and `SpvcLoaderAndroidIdentityTests` fail when they drift).

> **slangc packing (`ShadowDusk.Slang` — Phase 66, issues #226/#227):** `ShadowDusk.Slang.csproj`
> packs each **restored** `tools/slang/<rid>/` pair (the slangc executable + its slang-compiler
> library) for win-x64, linux-x64, osx-x64 and osx-arm64. `tools/restore.{ps1,sh}` download the
> official shader-slang v2026.14.1 release zips, verify each zip's SHA-256 before extracting, and
> verify each extracted file against its own pin. `release.yml`'s `pack-desktop` job hard-gates
> the restored files and then fails red if the packed nupkg is missing any of the eight natives
> or `THIRD-PARTY-NOTICES.txt` (exact entry names). The list lives in ONE script,
> `tools/verify-slang-nupkg.sh`, which `tools/verify-slang-packaging.sh` (pack-consume.yml) runs
> too; to check a locally packed nupkg, `bash tools/verify-slang-nupkg.sh <path/to/nupkg>` (exits
> 1 naming each missing entry). `release.yml` runs
> `Pack & Consume Smoke` itself and `nuget-push` needs it: its `tools/verify-slang-packaging.sh` step is the only proof that a cold consumer can
> install the package and run slangc on Linux, macOS and Windows, and its macOS
> `tools/verify-slang-osx-x64-rosetta.sh` step is the only run of the packaged **osx-x64** slangc
> (under Rosetta 2, output byte-identical to osx-arm64; issue #352). Host floors are upstream's:
> Linux Ubuntu 22.04+, macOS 26+ (issue #237).

> **win-arm64 (issue #286):** the core pipeline as a native arm64 process (byte identity with
> win-x64) and `ShadowDusk.Slang`'s `SD0620` there run only in the `win-arm64` workflow
> (`windows-11-arm`). `release.yml` runs it on the release commit and `nuget-push` needs it.
> No win-arm64 slangc is packed.

---

## If something goes wrong

- **`validate` fails** — the dispatch input version doesn't match `Directory.Build.props`.
  Bump the prop (via PR), then re-dispatch.
- **A package push fails on an unreserved ID** — reserve it by a manual first push, or fix
  ownership on nuget.org, then re-run the workflow (idempotent via `--skip-duplicate`).
- **Re-running a release** is safe: already-published versions are skipped
  (`--skip-duplicate`), so a partial failure can be retried by re-dispatching.
