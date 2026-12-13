using System.Xml.Linq;

namespace V12.Sdk.Commands;

static class SyncCommand
{
    /// <summary>
    /// The modules that ship as NuGet packages today. Kept explicit so the
    /// package ids and pack order are stable, and so a standalone checkout
    /// silently skips anything that isn't present. New root-level
    /// <c>Finite.V12.*</c> modules are discovered automatically afterwards.
    /// </summary>
    private static readonly (string ProjectPath, string PackageId)[] KnownModules =
    {
        // Contract runtime chain. Finite.V12 declares a Contract.Runtime
        // dependency, so these must be in the feed for a plain PackageReference
        // restore to succeed.
        ("Contract/libs/ObjektRT.Core/ObjektRT.Core.csproj", "ObjektRT.Core"),
        ("Contract/libs/ObjektRT.Stdlib/ObjektRT.Stdlib.csproj", "ObjektRT.Stdlib"),
        ("Contract/libs/Objekt-RT/src/ObjectRT.Abstractions/ObjectRT.Abstractions.csproj", "ObjectRT.Abstractions"),
        ("Contract/libs/Objekt-RT/src/ObjectRT.VM/ObjectRT.VM.csproj", "ObjectRT.VM"),
        ("Contract/libs/Objekt-RT/src/ObjectRT.Runtime/ObjectRT.Runtime.csproj", "ObjectRT.Runtime"),
        ("Contract/Contract.Compiler.Abstractions/Contract.Compiler.Abstractions.csproj", "Contract.Compiler.Abstractions"),
        ("Contract/Contract.Compiler/Contract.Compiler.csproj", "Contract.Compiler"),
        ("Contract/Contract.Runtime/Contract.Runtime.csproj", "Contract.Runtime"),

        // Engine modules.
        ("V12-Engine/V12.csproj", "Finite.V12"),
        ("V12.Rendering/V12.Rendering.csproj", "Finite.V12.Rendering"),
        ("V12.Audio/V12.Audio.csproj", "Finite.V12.Audio"),
        ("V12.Audio.OwnAudio/V12.Audio.OwnAudio.csproj", "Finite.V12.Audio.OwnAudio"),
        ("V12.Physics/V12.Physics.csproj", "Finite.V12.Physics"),
        ("V12.Gravity/V12.Gravity.csproj", "Finite.V12.Gravity"),
        ("V12.Basic/V12.Basic.csproj", "Finite.V12.Basic"),
        ("V12.Vehicle/V12.Vehicle.csproj", "Finite.V12.Vehicle"),

        // Script bindings live inside the V12.Basic submodule but ship as their
        // own package: Finite.V12.Pak declares Finite.V12.Bindings, and NovaV2,
        // the samples and the architecture tests reference it directly. Packing
        // it from this path keeps V12.Basic's standalone layout (and its
        // V12.Bindings.Tests project) intact. The assembly and namespace stay
        // V12.Bindings; only the package id gets the Finite prefix.
        ("V12.Basic/libs/V12.Bindings/V12.Bindings.csproj", "Finite.V12.Bindings"),

        ("V12.Paper/V12.Paper.csproj", "Finite.V12.Paper"),
        ("V12.Runtime/V12.Runtime.csproj", "Finite.V12.Runtime"),
        ("V12.Editor/V12.Editor.csproj", "Finite.V12.Editor"),
        ("V12.Pak/V12.Pak.csproj", "Finite.V12.Pak"),
        ("V12.Host/V12.Host.csproj", "Finite.V12.Host"),
        ("V12.Skeletal/V12.Skeletal.csproj", "Finite.V12.Skeletal"),
        ("V12.Voxel/V12.Voxel.csproj", "Finite.V12.Voxel"),

        // Dependency-only metapackage. Its ProjectReferences become package
        // dependencies and it ships no assembly; pack it last so consumers can
        // resolve every dependency from the same feed pass.
        ("V12.All/V12.All.csproj", "Finite.V12.All"),
    };

    public static int Handle(string[] args)
    {
        if (args.Any(a => a is "-h" or "--help"))
        {
            ShowHelp();
            return 0;
        }

        var monorepoOpt = GetOpt(args, "--monorepo", "--url");
        var refOpt = GetOpt(args, "--ref", "--branch") ?? "main";
        var versionOpt = GetOpt(args, "--version", "-v");
        var outputOpt = GetOpt(args, "--output", "-o");
        var force = args.Contains("--force") || args.Contains("-f");
        var noBuild = args.Contains("--no-build");
        var verbose = args.Contains("--verbose");
        var dev = args.Contains("--dev") || args.Contains("-d");
        var listOnly = args.Contains("--list") || args.Contains("--dry-run");
        var fresh = args.Contains("--fresh");

        // Optional renderer builds, installed into ~/.purr/renderers/<id>/<rid>
        // after the pack phase. --build-renderer may be repeated or
        // comma-separated, and may be given bare (no value) to build every
        // known renderer. --rid/--runtime select the target arch/OS list.
        var rendererIds = ArgParser.GetOptions(args, "--build-renderer", "--renderer", "-r");
        var buildRenderers = rendererIds.Count > 0
            || args.Any(a => a is "--build-renderer" or "--renderer" or "-r"
                || a.StartsWith("--build-renderer=", StringComparison.OrdinalIgnoreCase)
                || a.StartsWith("--renderer=", StringComparison.OrdinalIgnoreCase));
        var rendererRids = ArgParser.GetOptions(args, "--rid", "--RID", "--runtime", "--runtime-identifier")
            .Select(RendererBuilder.NormalizeRid)
            .Where(r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (rendererRids.Count == 0) rendererRids.Add(Purr.HostRuntimeIdentifier);

        var rendererConfiguration = ArgParser.GetOption(args, "--configuration") ?? "Release";
        if (!string.Equals(rendererConfiguration, "Debug", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(rendererConfiguration, "Release", StringComparison.OrdinalIgnoreCase))
        {
            ConOut.WriteError($"[sync] Error: --configuration must be Debug or Release (got '{rendererConfiguration}').");
            return 1;
        }
        rendererConfiguration = string.Equals(rendererConfiguration, "Debug", StringComparison.OrdinalIgnoreCase)
            ? "Debug"
            : "Release";

        var godotOpt = ArgParser.GetOption(args, "--godot");

        // Extra MSBuild properties for every dotnet pack/publish this sync
        // runs. --tracy is the common case (-p:V12Tracy=true, which the root
        // Directory.Build.props turns into the TRACY define); --property
        // passes arbitrary Name=Value pairs through the same pipeline.
        // Renderer builds get the same properties: -p: on dotnet publish,
        // environment variables for Godot's own C# build.
        var tracy = args.Contains("--tracy");
        var msbuildProps = new List<string>();
        if (tracy) msbuildProps.Add("V12Tracy=true");
        foreach (var prop in ArgParser.GetOptions(args, "--property"))
        {
            var eq = prop.IndexOf('=');
            if (eq <= 0)
            {
                ConOut.WriteError($"[sync] Error: --property must be in Name=Value form (got '{prop}').");
                return 1;
            }

            // --tracy already set V12Tracy; an explicit duplicate would fight it.
            if (tracy && string.Equals(prop[..eq], "V12Tracy", StringComparison.OrdinalIgnoreCase)) continue;
            msbuildProps.Add(prop);
        }

        List<RendererBuilder.RendererDef>? selectedRenderers = null;
        if (buildRenderers)
        {
            if (!RendererBuilder.TrySelectRenderers(rendererIds, out selectedRenderers, out var selectError))
            {
                ConOut.WriteError($"[sync] Error: {selectError}");
                return 1;
            }

            // Fail fast on a bad explicit Godot path instead of after the pack.
            if (!string.IsNullOrWhiteSpace(godotOpt) && !File.Exists(godotOpt))
            {
                ConOut.WriteError($"[sync] Error: --godot path does not exist: {godotOpt}");
                return 1;
            }
        }

        // Resolve version
        var version = versionOpt ?? TryReadV12VersionFromMonorepo() ?? "1.0.0";

        Purr.EnsureHome();
        var packagesDir = !string.IsNullOrWhiteSpace(outputOpt)
            ? Path.GetFullPath(outputOpt)
            : Purr.PackagesDir;

        Directory.CreateDirectory(packagesDir);

        // Resolve monorepo source: --monorepo > env > local dev > remote default
        var envUrl = Environment.GetEnvironmentVariable("V12_MONOREPO_URL");
        var defaultUrl = "https://github.com/Fy-nite/V12.git";
        var monorepoUrl = monorepoOpt ?? envUrl ?? defaultUrl;

        // Prefer a local checkout when run from inside one, but never assume a
        // machine path. --monorepo and V12_MONOREPO_URL always win.
        if (monorepoUrl == defaultUrl)
        {
            var localMonorepo = Purr.FindMonorepo();
            if (localMonorepo != null)
            {
                ConOut.WriteLine($"[sync] Using local monorepo at {localMonorepo} (override with --monorepo <url>)");
                monorepoUrl = localMonorepo;
            }
        }

        string? monorepoDir = null;
        var isLocalPath = Directory.Exists(monorepoUrl) || File.Exists(monorepoUrl);

        if (isLocalPath)
        {
            // Local path — use directly, no clone
            monorepoDir = Path.GetFullPath(monorepoUrl);
            ConOut.WriteLine($"[sync] Using local monorepo: {monorepoDir}");
            if (!File.Exists(Path.Combine(monorepoDir, ".gitmodules")) && !Directory.Exists(Path.Combine(monorepoDir, "V12-Engine")))
                ConOut.WriteLine($"[sync] Warning: {monorepoDir} doesn't look like V12-Monorepo (missing .gitmodules/V12-Engine)");
        }
        else
        {
            // Remote URL — clone/pull to Purr src cache
            var srcDir = Path.Combine(Purr.Home, "src");
            Directory.CreateDirectory(srcDir);
            monorepoDir = Path.Combine(srcDir, "V12-Monorepo");

            if (fresh && Directory.Exists(monorepoDir))
            {
                ConOut.WriteLine($"[sync] Removing cached monorepo at {monorepoDir} (--fresh)");
                Directory.Delete(monorepoDir, true);
            }

            // If PURR_HOME cache already has it, pull; else clone
            if (Directory.Exists(Path.Combine(monorepoDir, ".git")))
            {
                ConOut.WriteLine($"[sync] Updating cached monorepo at {monorepoDir} (ref: {refOpt})...");

                var fetch = PwshUtil.RunProcess("git", "fetch origin --prune", monorepoDir);
                if (fetch != 0 && !force) return fetch;

                var checkout = PwshUtil.RunProcess("git", $"checkout {refOpt}", monorepoDir);
                if (checkout != 0)
                {
                    ConOut.WriteError(
                        $"[sync] Warning: cached monorepo could not check out '{refOpt}'. " +
                        "Use --fresh to re-clone it.");
                }

                var pull = PwshUtil.RunProcess("git", "pull --ff-only", monorepoDir);
                if (pull != 0)
                {
                    ConOut.WriteError(
                        "[sync] Warning: cached monorepo could not fast-forward; it may be stale. " +
                        "Use --fresh to re-clone it.");
                    if (!force) return pull;
                }

                var submodules = PwshUtil.RunProcess("git", "submodule update --init --recursive", monorepoDir);
                if (submodules != 0 && !force) return submodules;
            }
            else
            {
                ConOut.WriteLine($"[sync] Cloning {monorepoUrl} -> {monorepoDir}...");
                // Ensure parent doesn't have stale non-git dir
                if (Directory.Exists(monorepoDir)) Directory.Delete(monorepoDir, true);
                var cloneArgs = $"clone --recurse-submodules --depth 1 --branch {refOpt} \"{monorepoUrl}\" \"{monorepoDir}\"";
                var exit = PwshUtil.RunProcess("git", cloneArgs, srcDir);
                if (exit != 0)
                {
                    // Try without --branch (maybe ref is commit) or without recurse
                    ConOut.WriteLine($"[sync] Clone with --branch {refOpt} failed, trying without branch...");
                    exit = PwshUtil.RunProcess("git", $"clone --recurse-submodules \"{monorepoUrl}\" \"{monorepoDir}\"", srcDir);
                    if (exit != 0) return exit;
                    PwshUtil.RunProcess("git", $"checkout {refOpt}", monorepoDir);
                    PwshUtil.RunProcess("git", $"submodule update --init --recursive", monorepoDir);
                }
            }
        }

        ConOut.WriteLine($"[sync] Monorepo source: {monorepoDir}");

        // Also try to read version from monorepo's Directory.Build.props if not specified
        if (string.IsNullOrWhiteSpace(versionOpt))
        {
            var monorepoVersion = TryReadV12Version(monorepoDir!);
            if (!string.IsNullOrWhiteSpace(monorepoVersion)) version = monorepoVersion!;
        }

        // --dev stamps a unique prerelease version so NuGet never reuses a cached
        // extraction of an older build with the same version.
        if (dev) version = MakeDevVersion(version);

        var modules = DiscoverModules(monorepoDir!);
        if (modules.Count == 0)
        {
            ConOut.WriteError($"[sync] Error: no packable V12 modules found under '{monorepoDir}'.");
            return 1;
        }

        // Resolve the renderer plan before packing (and before --list exits)
        // so unknown ids/RIDs and a missing Godot fail fast with a clear
        // message instead of after the pack phase.
        List<RendererBuilder.RendererPlan>? rendererPlans = null;
        string? godotExe = null;
        if (buildRenderers)
        {
            godotExe = RendererBuilder.FindGodot(godotOpt, out var godotError);
            if (godotError != null)
            {
                ConOut.WriteError($"[sync] Error: {godotError}");
                return 1;
            }

            if (!RendererBuilder.TryBuildPlans(monorepoDir!, selectedRenderers!, rendererRids, godotExe,
                    out rendererPlans, out var planError))
            {
                ConOut.WriteError($"[sync] Error: {planError}");
                return 1;
            }
        }

        if (listOnly)
        {
            ConOut.WriteLine($"[sync] Discovered {modules.Count} module(s):");
            foreach (var module in modules)
                ConOut.WriteLine($"  {module.PackageId,-34} {module.ProjectPath}");
            if (msbuildProps.Count > 0)
                ConOut.WriteLine($"[sync] MSBuild properties: {string.Join(", ", msbuildProps)}");
            if (buildRenderers)
                RendererBuilder.PrintPlans(rendererPlans!, godotExe, rendererConfiguration);
            return 0;
        }

        // Renderer builds run after packing. Print the queue now so a long
        // pack phase does not look like the renderer work was dropped.
        if (buildRenderers && rendererPlans is { Count: > 0 })
        {
            RendererBuilder.PrintPlans(rendererPlans, godotExe, rendererConfiguration);
            ConOut.WriteLine("[sync] Renderer builds run after the pack phase.");
        }

        ConOut.WriteLine($"[sync] Packing {modules.Count} module(s) v{version} -> {packagesDir}");
        ConOut.WriteLine($"       {string.Join(", ", modules.Select(m => m.PackageId))}");
        if (msbuildProps.Count > 0)
            ConOut.WriteLine($"[sync] MSBuild properties: {string.Join(", ", msbuildProps)}");

        var verbosity = verbose ? "normal" : "minimal";
        var packed = 0;
        int moduleIndex = 0;
        foreach (var module in modules)
        {
            moduleIndex++;
            ConOut.WriteLine($"[sync] ({moduleIndex}/{modules.Count}) Packing {module.PackageId} ({Path.GetFileName(module.ProjectPath)})...");
            var args2 = $"pack \"{module.ProjectPath}\" -c Release -o \"{packagesDir}\" -p:Version={version} -p:GeneratePackageOnBuild=false -p:DebugSymbols=true -p:DebugType=portable --nologo -v {verbosity}";
            if (msbuildProps.Count > 0)
                args2 += " " + string.Join(" ", msbuildProps.Select(RendererBuilder.FormatMsBuildProperty));
            if (noBuild) args2 += " --no-build";
            var exit = PwshUtil.RunProcess("dotnet", args2, Path.GetDirectoryName(module.ProjectPath)!);
            if (exit != 0)
            {
                ConOut.WriteError($"[sync] dotnet pack failed for {module.ProjectPath} (exit {exit})");
                if (!force) return exit;
            }
            else packed++;
        }

        // Publish the install metadata every scaffolded project imports. This
        // is what makes ~/.purr the single source of truth for the engine
        // version and package feed.
        Purr.WriteV12Props(version, packagesDir);
        ConOut.WriteLine($"[sync] SDK props: {Purr.V12PropsPath}");

        // Drop the packed versions from the NuGet global cache so the next restore
        // extracts the fresh assemblies even when the version is unchanged.
        var nugetCache = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".nuget", "packages");
        var suffix = $".{version}.nupkg";
        foreach (var nupkg in Directory.GetFiles(packagesDir, $"*{suffix}"))
        {
            var fileName = Path.GetFileName(nupkg);
            if (!fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            var id = fileName.Substring(0, fileName.Length - suffix.Length).ToLowerInvariant();
            var cache = Path.Combine(nugetCache, id, version);
            try
            {
                if (Directory.Exists(cache))
                {
                    Directory.Delete(cache, true);
                    ConOut.WriteLine($"[sync] Cleared NuGet cache: {id}/{version}");
                }
            }
            catch { }
        }

        // Optional mirror for existing local feeds (set V12_LEGACY_FEED).
        var legacy = Environment.GetEnvironmentVariable("V12_LEGACY_FEED");
        if (!string.IsNullOrWhiteSpace(legacy)
            && Directory.Exists(legacy)
            && packagesDir != Path.GetFullPath(legacy))
        {
            foreach (var f in Directory.GetFiles(packagesDir, "Finite.V12*.nupkg"))
            {
                try { File.Copy(f, Path.Combine(legacy, Path.GetFileName(f)), true); } catch { }
            }
            ConOut.WriteLine($"[sync] Mirrored to {legacy}");
        }

        // Optional renderer phase: the hosts are built from the same synced
        // source and stamped with the same version, so the slots in
        // ~/.purr/renderers/<id>/<rid> match the feed just packed.
        List<string>? rendererFailures = null;
        if (buildRenderers)
        {
            ConOut.WriteLine();
            ConOut.WriteLine("[sync] Building renderer(s)...");
            rendererFailures = RendererBuilder.BuildAll(
                rendererPlans!, version, packagesDir, rendererConfiguration, godotExe, msbuildProps, verbose, force);
            if (rendererFailures.Count > 0)
            {
                ConOut.WriteError($"[sync] {rendererFailures.Count} renderer build(s) failed:");
                foreach (var failure in rendererFailures)
                    ConOut.WriteError($"  {failure}");
            }
            else
            {
                ConOut.WriteLine($"[sync] Built {rendererPlans!.Count} renderer(s) -> {Purr.RenderersDir}");
            }
        }

        ConOut.WriteLine($"\n[sync] Done. Packed {packed} package(s) v{version} -> {packagesDir}");
        ConOut.WriteLine($"[sync] Feed ready. Try: vcsdk build");
        if (Directory.GetFiles(packagesDir, "*.nupkg").Length == 0)
        {
            ConOut.WriteError($"[sync] Warning: no nupkgs in {packagesDir}");
            return 1;
        }
        foreach (var f in Directory.GetFiles(packagesDir, "*.nupkg").OrderByDescending(f => new FileInfo(f).LastWriteTime).Take(5))
            ConOut.WriteLine($"  {Path.GetFileName(f)}");

        // --force keeps a renderer failure from stopping the remaining
        // builds, but a requested renderer that did not build is still a
        // failed sync.
        return rendererFailures is { Count: > 0 } ? 1 : 0;
    }

    /// <summary>
    /// Builds the pack list from the known modules plus any additional
    /// root-level <c>Finite.V12.*</c> module with its own csproj. Discovery is
    /// deliberately shallow: samples, renderer hosts and nested libraries are
    /// not engine packages and must not be packed here.
    /// </summary>
    static List<(string ProjectPath, string PackageId)> DiscoverModules(string monorepoDir)
    {
        var root = Path.GetFullPath(monorepoDir);
        var modules = new List<(string ProjectPath, string PackageId)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string projectPath, string? packageId)
        {
            var fullPath = Path.GetFullPath(Path.Combine(root, projectPath));
            if (!File.Exists(fullPath) || !seen.Add(fullPath)) return;

            var id = string.IsNullOrWhiteSpace(packageId) ? ReadPackageId(fullPath) : packageId;
            if (string.IsNullOrWhiteSpace(id)) return;

            // The SDK tool has its own version and pack flow.
            if (id.Equals("Finite.V12.Sdk", StringComparison.OrdinalIgnoreCase)) return;

            modules.Add((fullPath, id!));
        }

        foreach (var (projectPath, packageId) in KnownModules)
        {
            if (!File.Exists(Path.Combine(root, projectPath)))
            {
                ConOut.WriteLine($"[sync] Skip missing {projectPath}");
                continue;
            }
            Add(projectPath, packageId);
        }

        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(directory);
            if (name.StartsWith('.')) continue;

            foreach (var project in Directory.EnumerateFiles(directory, "*.csproj", SearchOption.TopDirectoryOnly))
            {
                var id = ReadPackageId(project);
                if (id != null && id.StartsWith("Finite.V12", StringComparison.OrdinalIgnoreCase))
                    Add(project, id);
            }
        }

        return modules;
    }

    /// <summary>Reads &lt;PackageId&gt; (falling back to &lt;AssemblyName&gt;) from a project file.</summary>
    static string? ReadPackageId(string projectPath)
    {
        try
        {
            var doc = XDocument.Load(projectPath);
            var id = doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "PackageId")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(id)) return id;

            var assemblyName = doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "AssemblyName")?.Value?.Trim();
            return string.IsNullOrWhiteSpace(assemblyName)
                ? Path.GetFileNameWithoutExtension(projectPath)
                : assemblyName;
        }
        catch
        {
            return null;
        }
    }

    static string MakeDevVersion(string baseVersion)
    {
        // Strip any existing prerelease suffix so the result stays valid semver.
        var dash = baseVersion.IndexOf('-');
        var core = dash >= 0 ? baseVersion.Substring(0, dash) : baseVersion;
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff");
        return $"{core}-dev.{stamp}";
    }

    static string? TryReadV12VersionFromMonorepo()
    {
        var local = Purr.FindMonorepo();
        return local != null ? TryReadV12Version(local) : null;
    }

    static string? TryReadV12Version(string monorepoDir)
    {
        try
        {
            var props = Path.Combine(monorepoDir, "Directory.Build.props");
            if (!File.Exists(props)) return null;
            var text = File.ReadAllText(props);
            var m = System.Text.RegularExpressions.Regex.Match(text, @"<V12Version>([^<]+)</V12Version>");
            if (m.Success) return m.Groups[1].Value.Trim();
        }
        catch { }
        return null;
    }

    static string? GetOpt(string[] args, params string[] names)
    {
        for (int i = 0; i < args.Length; i++)
            if (names.Contains(args[i]) && i + 1 < args.Length && !args[i + 1].StartsWith("-"))
                return args[++i];
        return null;
    }

    static void ShowHelp()
    {
        ConOut.WriteLine("""
vcsdk sync [options]

Sync Purr packages from the V12-Monorepo into ~/.purr/packages, then write
~/.purr/sdk/V12.props (engine version + feed) for scaffolded projects.
Clones/pulls the monorepo and runs dotnet pack for every V12 module: the
Contract runtime chain (Contract.Runtime, Contract.Compiler, ObjectRT.*,
ObjektRT.*), Finite.V12, Finite.V12.Physics, Finite.V12.Gravity,
Finite.V12.Basic, Finite.V12.Bindings, Finite.V12.Pak, Finite.V12.Rendering,
Finite.V12.Audio, Finite.V12.Audio.OwnAudio, Finite.V12.Paper,
Finite.V12.Runtime, Finite.V12.Editor, Finite.V12.Skeletal, Finite.V12.Voxel, the
Finite.V12.All metapackage, plus any new root-level Finite.V12.* module.

Options:
  --monorepo <url|path>  Monorepo git URL or local path (default: https://github.com/Fy-nite/V12.git, or the nearest local checkout when run inside one)
  --ref <branch>         Git ref to sync (default: main)
  --version <ver>        Package version to pack (default: V12Version from Directory.Build.props, else 1.0.0)
  --dev, -d              Append a unique -dev.<timestamp> prerelease suffix
  -o, --output <path>    Output packages dir (default: ~/.purr/packages or $PURR_HOME/packages)
  --list, --dry-run      Show the resolved monorepo and discovered modules, then exit
  --fresh                Delete the cached monorepo clone and re-clone it
  --force                Continue on error, overwrite existing
  --no-build             Pass --no-build to dotnet pack
  --verbose              Verbose pack output
  -h, --help             Show help

Renderer builds (optional, after packing):

  --build-renderer <id>  Build renderer(s) into ~/.purr/renderers/<id>/<rid>
                         and write renderer.json. Repeatable or
                         comma-separated (novav2, rockstar, headless; alias
                         nova=novav2). Given bare, or as 'all', builds every
                         known renderer. Also accepted: -r, --renderer.
  --rid <rid>            Renderer RID(s) to build, comma-separated or
                         repeated (default: host RID). mac-*/macos-* are
                         accepted for osx-*. Also accepted: --runtime.
                         NovaV2 only builds RIDs that have a matching preset
                         in NovaV2.Host/export_presets.cfg.
  --configuration <c>    Renderer build configuration: Debug or Release
                         (default: Release). Applies to dotnet publish and
                         to the Godot export (export-debug/export-release).
  --godot <exe>          Godot executable for the NovaV2 export (default:
                         $GODOT, then godot/godot_mono on PATH).

Build properties (apply to every dotnet pack/publish sync runs, and to the
Godot C# build through the environment):

  --tracy                Pack and build renderers with Tracy instrumentation:
                         adds -p:V12Tracy=true everywhere (the root
                         Directory.Build.props turns it into the TRACY define).
  --property <name=value>  Extra MSBuild property, repeatable (e.g.
                         --property TreatWarningsAsErrors=false).

Examples:
  vcsdk sync --tracy --build-renderer novav2 --rid win-x64
  vcsdk sync --build-renderer novav2 --rid win-x64,linux-x64,linux-arm64
  vcsdk sync --build-renderer rockstar --rid win-x64,osx-x64
  vcsdk sync --build-renderer

Env:
  V12_MONOREPO_URL       Override default monorepo URL
  V12_LEGACY_FEED        Optional folder to mirror Finite.V12*.nupkg into
  PURR_HOME              Override ~/.purr location

Examples:
  vcsdk sync
  vcsdk sync --dev
  vcsdk sync --monorepo ..\V12-Monorepo --version 1.0.1
  vcsdk sync --ref main --verbose
  PURR_HOME=/path/to/purr vcsdk sync
""");
    }
}
