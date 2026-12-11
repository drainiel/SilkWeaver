# SilkWeaver

SilkWeaver is an ahead-of-time IL weaver that lets a BepInEx/Harmony mod for *Hollow Knight: Silksong* run natively on Apple Silicon (`arm64`) Macs.

It uses [Mono.Cecil](https://github.com/jbevain/cecil) to merge the mod into the game's `Assembly-CSharp.dll` and to weave its Harmony patches straight into the target methods at build time. Nothing is injected or patched while the game runs: no Rosetta 2, no Doorstop, and no runtime Harmony hooks that need `MAP_JIT` memory.

> **Scope.** This is a proof of concept written around one mod (Boss Rush 1.1.0). It is not a drop-in BepInEx replacement: the mod-specific names are constants in `Program.cs`, and the mod's decompiled source has to be adapted by hand before it compiles against the shims (step 3 below). No game files and no mod files are in this repository.

## Why

The usual Unity modding stack works at run time. Doorstop injects a loader into the game process, BepInEx loads plugin DLLs, and Harmony rewrites methods in memory by detouring JIT-compiled code. On arm64 macOS, executable memory is write-protected and JIT pages must be allocated with `MAP_JIT`, which is where runtime detouring tends to break. The common workaround is to run the whole game as x86_64 under Rosetta 2.

SilkWeaver moves all of that work to build time. Its output is an ordinary managed assembly that the game's own Mono runtime loads exactly like the original.

## How it works

`dotnet run --project SilkWeaver` performs these steps:

1. **Recompile the mod against shims.** `BossRushNative.csproj` compiles the ported mod source against the game's own `Managed/*.dll`. BepInEx and HarmonyLib are not referenced. Two source files stand in for them:
   - `Compat/BepInExShim.cs` provides `BaseUnityPlugin`, `BepInPlugin`, `ManualLogSource`, `ConfigFile` / `ConfigEntry<T>` and `Paths` on plain Unity APIs. Logging goes through `UnityEngine.Debug`, and config is an INI-style file under `Application.persistentDataPath`.
   - `Compat/HarmonyShim.cs` provides the `[HarmonyPatch]` attribute family as purely declarative markers, plus reflection-only `AccessTools`, `Traverse` and `FieldRef` helpers. Nothing in it patches anything at run time.
2. **Merge.** Every type, member, method body and embedded resource of the compiled mod is cloned into `Assembly-CSharp.dll`, with all references remapped, so the mod's code becomes part of the game assembly.
3. **Promote visibility.** Merged types and their static methods are made `public` so that woven call sites in game code can reach them. Private game fields requested through Harmony's `___field` convention are made `public` as well.
4. **Weave patches statically.** For each patch class the weaver resolves the target methods and rewrites their IL:
   - A *prefix* runs before the original first instruction. A `bool` prefix that returns `false` skips the original.
   - A *postfix* runs at every `ret`; returns are redirected into a shared postfix block.
   - A *finalizer* wraps the original body in `try` / `finally`.
   - Harmony's argument injection is supported: `__instance`, `__result`, `__state`, `___field`, `__args`, and parameters matched by name (including `ref`).
   - Each woven call is guarded by a *gate*, a static `bool` read at run time. This replaces Harmony's patch-and-unpatch on demand with a flag check.
   - Patches on `GameManager` and `UIManager` are wrapped in a `try` / `catch` that logs and continues, so a failing patch cannot break game startup.
   - Four attributes cover what used to need run-time reflection: `[HarmonyPatchAllDerived]` (patch a method on every subclass or implementer), `[PatchGate]`, `[Ungated]`, and `[StaticCallRedirect]` (a fixed-form call-site replacement that stands in for a transpiler).
5. **Verify.** A stack-depth verifier walks every woven and merged method body, across all branches and exception handlers, and fails the run on any imbalance.
6. **Write** `output/Assembly-CSharp.dll`.

Loading is static too. Instead of the BepInEx chainloader, `BossRush/Bootstrap.cs` supplies a prefix that is woven into `GameManager.Awake` and creates the plugin's `GameObject`. The weaver also reuses the `Exception` and `Debug.LogError` references from the `try` / `catch` in `Bootstrap.Init()` for its own exception isolation, so keep that block intact.

The last step is manual: copy the woven assembly into the game bundle and re-sign the bundle with `codesign`. Replacing a file inside a `.app` breaks the bundle's signature seal (`codesign --verify` reports "a sealed resource is missing or invalid"), and an ad-hoc signature makes it consistent again.

## Repository layout

```
SilkWeaver/
  Program.cs                     the weaver: merger, patch weaver, IL verifier
  SilkWeaver.csproj
  BossRushNative/
    BossRushNative.csproj        builds the ported mod against input/Managed
    src/Compat/BepInExShim.cs    BepInEx stand-in
    src/Compat/HarmonyShim.cs    Harmony stand-in and the weaver's own attributes
    src/BossRush/Bootstrap.cs    chainloader stand-in, woven into GameManager.Awake
```

These are created locally, are git-ignored and are never committed: `input/` (game assemblies and the mod DLL), `decompiled/`, `build/`, `output/`, and everything in `SilkWeaver/BossRushNative/src/` except `Compat/` and `BossRush/Bootstrap.cs`.

## Prerequisites

- An Apple Silicon Mac.
- .NET SDK 10 (arm64). `SilkWeaver.csproj` targets `net10.0`.
- `ilspycmd`: `dotnet tool install -g ilspycmd`.
- A legally obtained copy of Hollow Knight: Silksong for macOS.
- The mod DLL, which you supply yourself.
- `codesign`, which ships with macOS.

## Usage

Quit the game first, and back up your saves (`~/Library/Application Support/unity.Team-Cherry.Silksong/`). The paths below assume the default Steam library.

```sh
git clone https://github.com/drainiel/SilkWeaver.git
cd SilkWeaver

GAME="$HOME/Library/Application Support/Steam/steamapps/common/Hollow Knight Silksong/Hollow Knight Silksong.app"
MANAGED="$GAME/Contents/Resources/Data/Managed"
```

**1. Copy the game's managed assemblies.** They serve as compile references and as the weaver's input, and this copy is also your vanilla backup. Start from an unmodified game.

```sh
mkdir -p input
cp -R "$MANAGED" input/Managed
```

**2. Decompile the mod.**

```sh
cp /path/to/BossRush.dll input/BossRush.dll
ilspycmd -p -o decompiled/BossRush input/BossRush.dll
```

**3. Port the mod source.** Copy the decompiled `.cs` files and resource files into `SilkWeaver/BossRushNative/src/`, keeping their folders. The repository already provides `Compat/` and `BossRush/Bootstrap.cs` there, and the decompiled files go alongside them without replacing either. Then adapt the mod's files until the project compiles:

- Replace `using BepInEx…;` and `using HarmonyLib;` with `using BossRush.Compat;`.
- Remove the run-time Harmony calls (`new Harmony(...)`, `PatchAll`, `UnpatchSelf`) and back `BossRush.Isolation.MenuOn` and `BossRush.Isolation.RunOn` with plain `bool` fields. They are the default gates: `MenuOn` for patch classes in `BossRush.Menu` and `BossRush.Patches`, `RunOn` for everything else.
- Give every patch class an explicit target with `[HarmonyPatch(typeof(T), "Method")]`, which may be repeated. Use `[HarmonyPatchAllDerived]` where the original used `TargetMethods()`, and `[StaticCallRedirect]` in place of a transpiler.
- Add a public `Plugin.EnsureInitialized()` that runs the body of `Awake()` once. `Bootstrap.cs` calls it right after creating the plugin's `GameObject`; `Bootstrap.cs` itself needs no changes.
- Fix decompiler artifacts.

This step is manual and is most of the work.

**4. Build and weave**, from the repository root:

```sh
dotnet run --project SilkWeaver -c Release
```

This compiles the ported mod to `build/BossRush.dll`, merges and weaves it, verifies the result and writes `output/Assembly-CSharp.dll`. An unresolved patch target, an unsupported patch shape or an unbalanced method body fails the run.

**5. Install and re-sign.**

```sh
cp output/Assembly-CSharp.dll "$MANAGED/Assembly-CSharp.dll"
codesign --force --deep --sign - "$GAME"
```

Launch the game as usual; it does not need to be opened using Rosetta. The mod logs to Unity's `~/Library/Logs/Team Cherry/Hollow Knight Silksong/Player.log`.

## Restoring the vanilla game

Copy the original assembly back and re-sign:

```sh
cp input/Managed/Assembly-CSharp.dll "$MANAGED/Assembly-CSharp.dll"
codesign --force --deep --sign - "$GAME"
```

Alternatively, in Steam open the game's **Properties → Installed Files → Verify integrity of game files**, which downloads the original files again.

A game update replaces `Assembly-CSharp.dll`. Afterwards, refresh `input/Managed` from the updated game and weave again: a woven assembly only matches the game build it was made from.

## Limitations

- One mod, with hard-coded names. The paths, the `BossRush.*` namespaces and the expected resource list are constants in `Program.cs`; targeting another mod means editing them.
- Supported patch shapes are prefix, postfix, finalizer (on `void` methods without postfixes) and the single `[StaticCallRedirect]` form. General transpilers and reverse patches are not supported.
- Patches cannot be added or removed at run time. Gates only switch them on and off.
- Always weave from a vanilla `Assembly-CSharp.dll`, never from one that is already woven.

## Disclaimer

- This is an unofficial fan project. It is not affiliated with or endorsed by Team Cherry, BepInEx, Harmony, or the author of any mod.
- **No game files and no third-party mod files are included in or redistributed by this repository.** That means no game or Unity assemblies, no mod binaries, no decompiled mod source, and no mod assets or localization files. You supply your own legally obtained copies, and everything derived from them stays in git-ignored folders on your machine.
- The woven `Assembly-CSharp.dll` contains the game's code and the mod's code. Do not redistribute it.
- Decompile and adapt a mod only where its license or its author permits.
- Modifying game files is at your own risk.

## Acknowledgements

- [Mono.Cecil](https://github.com/jbevain/cecil) (MIT) does the IL reading and writing.
- `HarmonyShim.cs` mirrors a small part of the public API of [HarmonyLib](https://github.com/pardeike/Harmony) (MIT, © Andreas Pardeike), and `BepInExShim.cs` a small part of the plugin API of [BepInEx](https://github.com/BepInEx/BepInEx) (LGPL-2.1), so that mod source needs few changes.

## License

[MIT](LICENSE). The license covers only the original code in this repository.
