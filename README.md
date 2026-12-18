# V12 SDK for Contract

A development toolkit for building and packaging [Contract](https://github.com/Fy-nite/Contract) games into `.v12pak` archives.

## Installation

### From source
```bash
git clone https://github.com/Fy-nite/V12-Sdk.git
cd V12-Sdk

# Build and install/replace the global `vcsdk` tool.
# The script clears the NuGet tool cache first so a reinstall at the same
# version does not keep running old code.
pwsh ./install.ps1
```

Or manually:

```bash
dotnet pack -c Release -o ./nupkg
dotnet tool uninstall --global V12.Sdk
rm -rf ~/.nuget/packages/v12.sdk/0.1.0   # Windows: %USERPROFILE%\.nuget\packages\v12.sdk\0.1.0
dotnet tool install --global --add-source ./nupkg --version 0.1.0 V12.Sdk
```

When updating an existing checkout, pull the **submodules** too
(`git submodule update --init --recursive`) before reinstalling; the SDK is a
submodule of the monorepo and a parent-repo pull alone does not move it.

### Requirements
- [.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- `ccl` (Contract CLI) installed and on PATH

### Colored output

Output is colored automatically when writing to a terminal. Colors are disabled
when output is redirected, when `NO_COLOR` is set, or when `TERM=dumb`. Use
`--color` to force them (for example when piping) or `--no-color` to disable them.

---

## Commands

### `new` — Scaffold a project

```bash
vcsdk new <contract|net|renderer|module> --name <name> [options]
```

| Kind | What it creates |
|---|---|
| `contract` | Contract (`.ct`) game project |
| `net` | .NET game pak (C#, Visual Basic, F# or G# components + WorldML) |
| `renderer` | Renderer library targeting `V12.Rendering.IRenderer` |
| `module` | Module class library (`IV12Module`) loaded into a running game; ships a screen-button example |

`--name` is required. The old `vcsdk new <name>` and `vcsdk new-dotnet <name>`
forms were replaced by this.

| Option | Alias | Description | Default |
|--------|-------|-------------|---------|
| `--name <name>` | `-n` | Project name (required) | — |
| `--output <dir>` | `-o` | Output directory | `./<name>/` |
| `--type <exe\|lib>` | — | Contract project type | `exe` |
| `--language <l>` | `-l` | `net` language: `cs`, `vb`, `fs`, `gs` | `cs` |
| `--backend <type>` | `-b` | Renderer backend: `none`, `monogame`, `godot` | `none` |
| `--id <id>` | — | `renderer.json` id | lowercased name |

**Examples:**

```bash
vcsdk new contract --name MyGame
vcsdk new net --name MyGame
vcsdk new net --name MyGame --language vb
vcsdk new renderer --name MyRenderer --backend monogame
vcsdk new module --name MyOverlay
```

#### .NET languages

`new net` scaffolds C#, Visual Basic, F# or G#. Pick one with `--language`
(aliases such as `csharp`, `vbnet`, `fsharp` and `gsharp` are accepted). Each
language has its own bundled template and its own project file:

| `--language` | Project | Source | Template |
|---|---|---|---|
| `cs` | `.csproj` | `.cs` | `templates/net` |
| `vb` | `.vbproj` | `.vb` | `templates/net-vb` |
| `fs` | `.fsproj` | `.fs` | `templates/net-fs` |
| `gs` | `.gsproj` | `.gs` | `templates/net-gs` |

Packing is language-agnostic: `vcsdk build` and `vcsdk pack` discover any of
those project files and publish through `dotnet publish`, so a VB, F# or G#
project produces the same `.v12pak` with a precompiled component assembly.
Two language-specific notes:

- **`--live-scripts` is C# only.** Live mode ships sources and the renderer
  compiles them at load time with Roslyn C#, so `pack` rejects the flag for the
  other languages. They always ship a compiled DLL.
- **G# is pre-1.0.** The generated `.gsproj` pins `Gsharp.NET.Sdk/0.5.767`,
  which carries the `gsc` compiler. `dotnet restore` pulls it from NuGet, so no
  extra install is needed; bump the pinned version when you update the
  toolchain.

#### Purr install model

`.NET` projects created by `new net`, `new renderer` and `new module` reference the engine from
`~/.purr`, not from a monorepo checkout:

```
~/.purr/
  packages/        Finite.V12.* and Contract.* nupkgs
  sdk/V12.props    V12Version + package feed, written by `vcsdk sync`
  renderers/<id>/<rid>/  installed renderer distribution + renderer.json
  templates/       user template overrides
  bin/             tools
```

The generated `Directory.Build.props` imports `~/.purr/sdk/V12.props` and fails
with `V12SDK003` when the feed is missing. Run `vcsdk sync` once to populate it.

`new net` uses:

```xml
<PackageReference Include="Finite.V12.Basic" Version="$(V12Version)" />
```

`Finite.V12.Basic` brings `Finite.V12`, Physics, Gravity, Audio, Rendering and
the Contract runtime. Add `Finite.V12.Paper`, `.Editor`, `.Pak`, `.Skeletal` or
`.Voxel` only when the code uses them.

For a project that wants every runtime module at once, use the dependency-only
metapackage:

```xml
<PackageReference Include="Finite.V12.All" Version="$(V12Version)" />
```

`Finite.V12.All` depends on `Finite.V12`, `.Basic`, `.Physics`, `.Gravity`,
`.Atmosphere`, `.Vehicle`, `.Rendering`, `.Audio`, `.Audio.OwnAudio`, `.Voice`,
`.Paper`, `.Runtime`, `.Editor`, `.Pak`, `.Skeletal`, `.Voxel`, `.Voxel.Physics`
and `.Bindings`, and ships no assembly of its own. (`Finite.V12.Pak` also
depends on `Finite.V12.Bindings`; referencing `All` pulls the bindings —
Roslyn included — in either way.)

`new renderer` uses `Finite.V12.Rendering` plus the backend SDK
(`MonoGame.Framework.DesktopGL` or `Godot.NET.Sdk`). Renderer libraries must not
reference `V12.Components.*`.

`new module` uses `Finite.V12` only (modules share the host's engine type
identity, so never ship a second engine DLL in `modules/`). It scaffolds a
working `IV12Module` example that adds a clickable screen-space button to the
live `GameRoot`: build with `dotnet build -c Release`, copy
`bin/Release/net10.0/<Name>.Module.dll` into a game's `modules/` folder, and
launch that game with `--modules` (NovaV2: `-- --modules`). See
[MODULES.md](../Docs/MODULES.md) in the monorepo for the module contract.

#### Working on the engine itself

Inside the monorepo, the root `Directory.Build.props` defines
`$(V12EngineProject)`, `$(V12BasicProject)` and the rest of the path table for
engine and sample builds. Generated projects do not use those properties; they
consume the Purr packages. The full key list and pak/manifest reference live in
`Docs/GAMEPAK_PROJECTS.md`.


---

### `build` — Compile contracts and pack a `.v12pak`

```bash
vcsdk build [path] [options]
```

Builds a Contract game project: finds `contract.ctproj`, runs `ccl build`, then packs everything into a `.v12pak`.

Built paks ship compiled code only: the single `ccl` bundle is staged as
`scripts/main.orbt` (loaded as an `ObjektRTGamepak`, no host-side recompile)
and any `scripts/**/*.cs` components are precompiled into
`paks/V12CSharp_<project>.dll`. Sources and `.purr` packages are not packed.
Passing `--manifest` packs exactly as authored instead.

When the directory contains a .NET project file (`.csproj`, `.vbproj`,
`.fsproj` or `.gsproj`) and no `contract.ctproj`, `vcsdk build` delegates to
`vcsdk pack` so .NET projects are published instead of shipping source files.

| Option | Alias | Description | Default |
|--------|-------|-------------|---------|
| `[path]` | — | Path to game project root | `.` (current dir) |
| `--output <path>` | `-o` | Output `.v12pak` path | `bin/<name>.v12pak` in project dir |
| `--manifest <path>` | `-m` | Use this manifest instead of auto-detecting (validated against the project dir) | *(none)* |
| `--compiler <exe>` | `-x` | Contract compiler executable | `ccl` |
| `--template <dir>` | `-t` | Expand a template before building | *(none)* |
| `--renderer <id>` | `-r` | Installed renderer host to copy beside the pak | `monogame` |
| `--no-renderer` | — | Do not copy a renderer host | *(false)* |
| `--runtime <rid>` | — | Target RID(s), comma-separated or repeated | host RID |

After packing, `vcsdk build` copies the installed renderer host for the target
RID next to the pak and renames it to match (`MyGame.v12pak` → `MyGame.exe` on
Windows, `MyGame` on Linux/macOS), so the host finds the pak automatically.

Pass `--runtime` more than once (or comma-separated) to build the same game for
several platforms. Multi-RID builds name each pak `<name>-<rid>.v12pak` and copy
the matching renderer build:

```bash
vcsdk build ./MyGame --runtime win-x64,linux-x64,osx-arm64
```

**Examples:**

```bash
# Build from current directory
vcsdk build

# Build with custom output location
vcsdk build ../MyGame -o ../games/MyGame.v12pak

# Use a custom compiler path
vcsdk build -x /opt/ccl/bin/contract

# Create + build from a template in one step
vcsdk build --template ./SpinWorldTemplate MyGame

# Pack a C#/Godot game with an explicit manifest
vcsdk build ./MyGodotGame -m ./MyGodotGame/build.manifest.json
```

---

### `pack` — Publish a .NET project and pack a precompiled gamepak

```bash
vcsdk pack [path] [options]
```

Runs `dotnet publish` for a .NET project (C#, Visual Basic, F# or G#), stages
the project assembly into `paks/`, dependency DLLs into `bin/`, and packs a
`.v12pak`. The renderer loads the assembly and registers every concrete
`IComponent` it contains, so no source is compiled at load time. An
`IV12Gamepack` entry point is optional; component classes are enough.

When a `manifest.json` is present, it is used and augmented with the built
assembly (and `scripts/*.cs` in live mode). Otherwise a manifest is generated
from the staged layout.

| Option | Alias | Description | Default |
|--------|-------|-------------|---------|
| `[path]` | — | Project file or project directory | `.` (current dir) |
| `--output <path>` | `-o` | Output `.v12pak` path | `bin/<name>.v12pak` in project dir |
| `--manifest <path>` | `-m` | Use this manifest instead of auto-detecting | *(none)* |
| `--configuration <c>` | — | dotnet build configuration | `Release` |
| `--renderer <id>` | `-r` | Installed renderer host to copy beside the pak | `monogame` |
| `--no-renderer` | — | Do not copy a renderer host | *(false)* |
| `--runtime <rid>` | — | Target RID(s), comma-separated or repeated | host RID |
| `--copy-target <dir>` | `-c` | Copy the built pak into this directory | *(none)* |
| `--live-scripts` | — | Pack `scripts/*.cs`; compile at load time (C# projects only) | *(false)* |
| `--no-restore` | — | Skip `dotnet restore` during publish | *(false)* |
| `--strict` | — | Fail when the project's V12 version differs from the renderer's | *(false)* |

The project assembly and first-party `ProjectReference` assemblies go into
`paks/`; third-party NuGet dependencies go into `bin/`. Engine assemblies
(`V12*.dll`) are never packed, so the renderer's copy stays authoritative.

**Examples:**

```bash
# Publish and pack from the current directory
vcsdk pack

# Pack to a custom output and enforce version parity
vcsdk pack ./MyGame -o ./dist/MyGame.v12pak --strict

# Keep the old hot-reload path (compile C# at load time)
vcsdk pack ./MyGame --live-scripts

# Build the pak and copy the matching renderer for several platforms
vcsdk pack ./MyGame --runtime win-x64,linux-x64,osx-arm64
```

### Cross-platform renderer builds

Renderer installs are per-RID:

```
~/.purr/renderers/
  monogame/
    win-x64/      renderer.json + Pulsar.GL.exe
    linux-x64/    renderer.json + Pulsar.GL
    osx-arm64/    renderer.json + Pulsar.GL
```

`vcsdk pack`/`vcsdk build` default to the host RID and only copy a renderer
build for that RID. Legacy flat installs (`renderers/<id>/renderer.json`) still
work. The supported way to install renderer slots is from `sync`, which packs
the feed and builds the hosts in one step:

```bash
vcsdk sync --build-renderer novav2 --rid win-x64,linux-x64,linux-arm64
vcsdk sync --build-renderer rockstar --rid win-x64,linux-x64,osx-arm64
vcsdk sync --build-renderer headless --rid win-x64,linux-x64
```

NovaV2 RIDs must have a matching preset in `NovaV2.Host/export_presets.cfg`
(today: `win-x64`, `linux-x64`, `linux-arm64`), so the macOS example above is
Rockstar-only. The standalone scripts below remain for their extra options.
To publish the dotnet renderers themselves for several platforms:

```bash
pwsh tools/build-renderers.ps1 -RuntimeIdentifier win-x64,linux-x64,osx-arm64
```

NovaV2 is a Godot export rather than a `dotnet publish` single-file host, so it
has its own installer:

```powershell
powershell -NoProfile -File tools/install-novav2-renderer.ps1
```

It exports `NovaV2.Host` into `~/.purr/renderers/novav2/<rid>/`, writes
`renderer.json` when missing, and verifies that `V12.Gravity.dll` and
`V12.Physics.dll` made it into the export. After that, `vcsdk build <game>
-r novav2` copies the whole distribution and renames the host to the game.

macOS `.app` bundles (Godot/Nova) are deployed as bundles, not flat binaries:

- the bundle is copied as `<Game>.app`
- the inner executable in `Contents/MacOS/` is renamed to the game
- `Info.plist` `CFBundleExecutable` is updated to match
- an external `Contents/Resources/<name>.pck` is renamed if present (embedded
  pcks are left alone)
- `<Game>.v12pak` is copied into `Contents/MacOS/` next to the executable

If `Info.plist` cannot be edited (for example a binary plist), the inner
executable name is preserved and the pak is named after it, so the host still
finds it. On macOS the SDK re-signs the modified bundle ad-hoc
(`codesign --sign -`) so it still launches locally; re-sign with your own
identity before distributing it.

---

### `serve` — Watch mode for rapid development

```bash
vcsdk serve [path] [options]
```

Watches `.ct` and `.xml` files, automatically recompiling and repacking when changes are detected. For .NET projects (any language) it watches sources, project files, and content and reruns `vcsdk pack` instead.

| Option | Alias | Description | Default |
|--------|-------|-------------|---------|
| `[path]` | — | Path to game project root | `.` (current dir) |
| `--output <path>` | `-o` | Output `.v12pak` path | Same as `build` |
| `--compiler <exe>` | `-x` | Contract compiler executable | `ccl` |
| `--interval <ms>` | `-i` | Watch poll interval | `500` |
| `--copy-target <dir>` | `-c` | Copy built pak to this directory | *(none)* |
| `--template <dir>` | `-t` | Expand a template on start | *(none)* |
| `--renderer <id>` | `-r` | Installed renderer host to copy beside the pak | `monogame` |
| `--no-renderer` | — | Do not copy a renderer host | *(false)* |
| `--runtime <rid>` | — | Target RID for the renderer host | host RID |

**Examples:**

```bash
# Watch current project, poll every second
vcsdk serve -i 1000

# Watch and copy built pak directly into launcher's games folder
vcsdk serve -c ../../Scramble-Launcher/games

# Start with template expansion, then watch
vcsdk serve --template ./templates/platformer MyPlatformer
```

Press **Ctrl+C** to stop.

---

### `sync` — Build and pack the V12 modules

```bash
vcsdk sync [options]
```

Clones or pulls the V12-Monorepo, runs `dotnet pack` for every V12 module into
the Purr feed (`~/.purr/packages`), then writes `~/.purr/sdk/V12.props` with the
engine version and feed. The feed includes the engine modules (`Finite.V12`,
`Finite.V12.Physics`, `Finite.V12.Gravity`, `Finite.V12.Rendering`,
`Finite.V12.Audio`, `Finite.V12.Audio.OwnAudio`, `Finite.V12.Basic`,
`Finite.V12.Paper`, `Finite.V12.Editor`, `Finite.V12.Pak`,
`Finite.V12.Skeletal`, `Finite.V12.Voxel`), the dependency-only
`Finite.V12.All` metapackage, `Finite.V12.Bindings`, and the Contract runtime chain
(`Contract.Runtime`, `Contract.Compiler`, `ObjectRT.*`, `ObjektRT.*`) that
`Finite.V12` depends on. Any additional root-level `Finite.V12.*` module is
picked up automatically.

Scaffolded projects import `~/.purr/sdk/V12.props`; that file is the single
source of truth for `V12Version` and the package feed.

| Option | Alias | Description | Default |
|--------|-------|-------------|---------|
| `--monorepo <url\|path>` | — | Monorepo URL or local checkout | nearest checkout, else `https://github.com/Fy-nite/V12.git` |
| `--ref <branch>` | — | Git ref to sync | `main` |
| `--version <ver>` | `-v` | Package version | `V12Version` from `Directory.Build.props` |
| `--output <path>` | `-o` | Packages output directory | `$PURR_HOME/packages` |
| `--dev` | `-d` | Add a unique `-dev.<timestamp>` suffix | *(false)* |
| `--list` | `--dry-run` | Print the resolved monorepo and discovered modules, then exit | *(false)* |
| `--fresh` | — | Delete the cached monorepo clone and re-clone it | *(false)* |
| `--force` | `-f` | Continue when a module fails to pack | *(false)* |
| `--no-build` | — | Pass `--no-build` to `dotnet pack` | *(false)* |
| `--verbose` | — | Verbose pack output | *(false)* |
| `--tracy` | — | Pack (and build renderers) with Tracy instrumentation: adds `-p:V12Tracy=true` to every dotnet pack/publish and to the Godot export environment; the root `Directory.Build.props` turns it into the `TRACY` define | *(false)* |
| `--property <name=value>` | — | Extra MSBuild property passed to every dotnet pack/publish (repeatable); also handed to Godot's C# build through the environment | *(none)* |
| `--build-renderer <id>` | `-r`, `--renderer` | Also build renderer(s) into `~/.purr/renderers/<id>/<rid>` after packing. Repeatable or comma-separated; bare (or `all`) builds every known renderer | *(none)* |
| `--rid <rid>` | `--runtime` | Renderer RID(s) to build, comma-separated or repeated. `mac-*`/`macos-*` are accepted for `osx-*` | host RID |
| `--configuration <c>` | — | Renderer build configuration: `Debug` or `Release` (dotnet publish configuration; Godot `export-debug`/`export-release`) | `Release` |
| `--godot <exe>` | — | Godot executable for the NovaV2 export | `$GODOT`, then `godot`/`godot_mono` on PATH |

**Examples:**

```bash
# Pack the current monorepo into the local Purr feed
vcsdk sync

# Pack a specific local checkout with a dev version
vcsdk sync --monorepo ../V12-Monorepo --dev

# Pack with Tracy instrumentation (zones/plots compiled in), and install
# the NovaV2 renderer for the RIDs that have a preset in
# NovaV2.Host/export_presets.cfg
vcsdk sync --tracy --build-renderer novav2 --rid win-x64,linux-x64,linux-arm64

# Pass an arbitrary MSBuild property through the same pipeline
vcsdk sync --property TreatWarningsAsErrors=false

# Pack and build every known renderer for the host RID
vcsdk sync --build-renderer

# Diagnose what sync will build without packing or building anything
vcsdk sync --build-renderer novav2 --rid win-x64 --list

# Force a clean re-clone when the cached monorepo is stale
vcsdk sync --fresh
```

#### Renderer builds from sync

Sync alone only packs the NuGet feed; `--build-renderer` additionally builds
the renderer hosts from the same synced monorepo source, stamped with the
same package version, and installs each into
`~/.purr/renderers/<id>/<rid>/` with a `renderer.json`, so
`vcsdk build -r <id>` works on a fresh machine (or after an update) without
remembering the separate install scripts. Known renderers: `novav2`
(alias `nova`), `rockstar` and `headless` (the windowless dedicated host).
The discontinued MonoGame/Pulsar host is not offered by sync;
`tools/build-renderers.ps1` can still publish it.

Validation happens before packing: unknown renderer ids, a missing Godot
executable, or a NovaV2 RID with no matching export preset fail immediately
listing what is available. NovaV2 presets are discovered from
`NovaV2/NovaV2.Host/export_presets.cfg` (platform + architecture), so adding
a macOS preset in the Godot editor makes `--rid osx-x64` buildable with no
SDK change; until then it errors listing the supported RIDs. After a
successful NovaV2 export, any `Finite.V12.*` assembly the export is missing
is filled in from the just-packed feed and verified present.

If a renderer fails to build, sync stops there; pass `--force` to keep
building the remaining renderers (sync still exits nonzero at the end if any
requested renderer failed). Packing, publishing and Godot exports stream their
child output live, with `(n/N)` module progress and per-renderer phase lines.
`--verbose` raises MSBuild verbosity from `minimal` to `normal`. The older scripts
(`tools/build-renderers.ps1`, `tools/install-novav2-renderer.ps1`) remain for
their extra options (framework-dependent publishes, kept symbols, custom
preset names).

---

### `install` — Install Contract packages (.coi)

```bash
vcsdk install <package> [options]
```

Installs a package from the Purr registry or a local file. Delegates to `ccl install`.

| Option | Alias | Description | Default |
|--------|-------|-------------|---------|
| `<package>` | — | Package name (from registry) or path to `.coi` file | — |
| `--compiler <exe>` | `-x` | Contract compiler executable | `ccl` |

**Examples:**

```bash
# Install from Purr registry
vcsdk install ObjektRT

# Install a local .coi package
vcsdk install ./my-custom-bindings.coi

# Install with a custom compiler
vcsdk install -x /custom/path/to/contract my-package
```

---

## Templates

Templates let you scaffold game projects with predefined structure: scripts, world layouts, assets, and pre-configured settings.

### Template Format

A template is any directory containing a `contract.ctproj`:

```
my-game-template/
├── contract.ctproj          ← metadata + placeholder values
│   {
│     "Name": "{{ProjectName}}",
│     "Type": "exe",
│     "Main": "scripts/Main.ct",
│     "Output": "bin"
│   }
├── scripts/
│   └── Main.ct              ← uses {{VariableName}} placeholders
├── worlds/
│   └── DefaultWorld/
│       ├── world.xml
│       └── templates/box.xml
└── assets/textures/logo.png
```

### Placeholder Variables

Files inside templates support these placeholders (replaced during expansion):

| Placeholder | Replaces With | Source |
|------------|---------------|--------|
| `{{ProjectName}}` | The game name passed to `new`/`build` | CLI argument |
| `{{ProjectType}}` | `"exe"` or `"lib"` | From template's `contract.ctproj` or CLI `--type` |
| `{{Namespace}}` | Namespace for generated code | From template's `contract.ctproj` or inferred from name |
| `{{Version}}` | Semver version string | From template's `contract.ctproj` or `"0.1.0"` |

### Discovery Locations

When using named templates (`--template spinworld`), vcsdk searches:

1. **Local**: `<project-root>/.purr/templates/<name>/`
2. **Global**: `~/.purr/templates/<name>/`

### Full Workflow

```bash
# 1. Create project from template
ccl new MyPlatformer --template ./platformer-template

# 2. Edit the generated code (placeholders already replaced)
edit MyPlatformer/scripts/Main.ct

# 3. Build and pack
vcsdk build MyPlatformer -o ../games/MyPlatformer.v12pak

# 4. Or watch-mode for dev iteration
vcsdk serve MyPlatformer -c ../Scramble-Launcher/games
```

---

## Project Structure

```
V12.Sdk/
├── Program.cs                  ← CLI entry point
├── PwshUtil.cs                 ← Process runner utility
├── Commands/
│   ├── BuildCommand.cs         ← vcsdk build (Contract)
│   ├── PackCommand.cs          ← vcsdk pack (.NET gamepak)
│   ├── ServeCommand.cs         ← vcsdk serve
│   ├── InstallCommand.cs       ← vcsdk install
│   ├── NewCommand.cs           ← vcsdk new <kind> --name
│   ├── DotnetLanguage.cs       ← cs/vb/fs/gs project + source descriptor
│   ├── NetProjectScaffolder.cs ← new net
│   ├── RendererProjectScaffolder.cs ← new renderer
│   ├── ModuleProjectScaffolder.cs ← new module
│   └── TemplateScaffolder.cs   ← template copy + placeholder replacement
├── templates/
│   ├── mygame/                 ← Contract named template
│   ├── net/                    ← .NET game pak (C#)
│   ├── net-vb/                 ← .NET game pak (Visual Basic)
│   ├── net-fs/                 ← .NET game pak (F#)
│   ├── net-gs/                 ← .NET game pak (G#)
│   ├── module/                 ← V12 module (IV12Module, screen-button example)
│   └── renderer/
│       ├── none/
│       ├── monogame/
│       └── godot/
├── V12.Sdk.csproj
└── bin/                        ← (not committed)
```

---

## Contributing

Contributions welcome! Please ensure:

1. Code builds cleanly: `dotnet build`
2. Changes follow existing style
3. New commands include help text

## License

MIT
