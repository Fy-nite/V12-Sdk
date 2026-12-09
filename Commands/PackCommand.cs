using System.Reflection;
using System.Xml.Linq;
using V12.Pak;

namespace V12.Sdk.Commands;

/// <summary>
/// Builds a .NET gameplay project with <c>dotnet publish</c> and packs the
/// resulting assembly into a <c>.v12pak</c> as a precompiled gamepak. This is
/// the dotnet counterpart to <see cref="BuildCommand"/> (which compiles
/// Contract sources with <c>ccl</c>).
/// </summary>
static class PackCommand
{
    public static int Handle(string[] args)
    {
        if (args.Length == 0 || args.Contains("-h") || args.Contains("--help"))
        {
            ShowHelp();
            return 0;
        }

        return Execute(args);
    }

    /// <summary>
    /// Runs the pack flow. <paramref name="pathOverride"/> lets callers that
    /// already resolved the project directory (e.g. <c>vcsdk build</c>) pass it
    /// without re-parsing the original argument list.
    /// </summary>
    internal static int Execute(
        string[] args,
        string? pathOverride = null,
        string? runtimeOverride = null,
        bool multiRuntime = false)
    {
        var output = GetOpt(args, "--output", "-o");
        var configuration = GetOpt(args, "--configuration") ?? "Release";
        var manifestPath = GetOpt(args, "--manifest", "-m");
        var rendererId = GetOpt(args, "--renderer", "-r");
        var copyTarget = GetOpt(args, "--copy-target", "-c");
        var noRenderer = args.Contains("--no-renderer");
        var liveScripts = args.Contains("--live-scripts");
        var noRestore = args.Contains("--no-restore");
        var strict = args.Contains("--strict");
        var linksMode = GetOpt(args, "--links") ?? "check";
        var strictLinks = args.Contains("--strict-links");

        long splitBytes = 0;
        string? splitText = GetOpt(args, "--split");
        if (!string.IsNullOrWhiteSpace(splitText))
        {
            try { splitBytes = ParseSize(splitText!, "--split"); }
            catch (ArgumentException ex)
            {
                ConOut.WriteError($"Error: {ex.Message}");
                return 1;
            }

            if (!noRenderer)
            {
                noRenderer = true;
                ConOut.WriteLine(
                    "[V12.Sdk] --split writes part files, so renderer deployment is skipped. " +
                    "Copy the parts and game.json yourself or use --copy-target.");
            }
        }

        if (!LinkStep.IsValidMode(linksMode))
        {
            ConOut.WriteError($"Error: --links must be one of off, check, fix (got '{linksMode}').");
            return 1;
        }

        // --runtime is repeatable/comma-separated. Run the whole publish+pack
        // flow once per RID, with per-RID output names so builds don't collide.
        if (runtimeOverride == null)
        {
            var requestedRuntimes = ArgParser.GetOptions(args, "--runtime")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // "any" is a portable publish: every RID's native libraries are kept
            // under bin/runtimes/<rid>/native and the loader picks the matching
            // one, so a single pak runs on Windows, Linux and macOS.
            if (requestedRuntimes.Any(IsUniversalRuntime))
            {
                if (requestedRuntimes.Count > 1)
                {
                    ConOut.WriteError(
                        "[V12.Sdk] --runtime any already carries every platform; ignoring the other RIDs.");
                }

                ConOut.WriteLine("[V12.Sdk] Runtime target: any (universal pak)");
                return Execute(args, pathOverride, "any", multiRuntime: false);
            }

            if (requestedRuntimes.Count > 1)
            {
                foreach (var rid in requestedRuntimes)
                {
                    ConOut.WriteLine($"[V12.Sdk] Runtime target: {rid}");
                    var exit = Execute(args, pathOverride, rid, multiRuntime: true);
                    if (exit != 0) return exit;
                }
                return 0;
            }
        }

        // Default to the host RID, not the RID stored in a renderer.json (that
        // is what made Windows renderers drive Linux/macOS builds).
        var requestedRuntime = runtimeOverride ?? GetOpt(args, "--runtime") ?? Purr.HostRuntimeIdentifier;
        bool universal = IsUniversalRuntime(requestedRuntime);

        // A universal pak is published without -r so NuGet materializes every
        // platform's runtimes/<rid>/native assets. The renderer is still a real
        // host binary, so it stays on the host RID.
        string publishRuntime = universal ? string.Empty : requestedRuntime;
        var runtime = universal ? Purr.HostRuntimeIdentifier : requestedRuntime;
        var renderer = noRenderer ? null : Purr.FindRenderer(rendererId, runtime);

        var path = pathOverride ?? ParsePositional(args) ?? ".";
        path = Path.GetFullPath(path);

        var projectPath = FindProject(path);
        if (projectPath == null)
        {
            ConOut.WriteError(
                $"Error: no .NET project file found in '{path}' " +
                $"({DotnetLanguage.ProjectExtensions}).\n" +
                "Usage: vcsdk pack <path-to-project-or-dir> [options]");
            return 1;
        }

        var language = DotnetLanguage.FromProjectPath(projectPath);
        if (liveScripts && !language.SupportsLiveScripts)
        {
            ConOut.WriteError(
                $"Error: --live-scripts is C# only (got a {language.DisplayName} project). " +
                "The renderer compiles load-time scripts with Roslyn C#, so this project " +
                "must ship a precompiled assembly: drop --live-scripts.");
            return 1;
        }

        var gameDir = Path.GetDirectoryName(projectPath)!;
        var assemblyName = ReadAssemblyName(projectPath);
        var projectName = string.IsNullOrWhiteSpace(assemblyName)
            ? Path.GetFileNameWithoutExtension(projectPath)
            : assemblyName;

        var outputType = ReadOutputType(projectPath);
        if (string.Equals(outputType, "Exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(outputType, "WinExe", StringComparison.OrdinalIgnoreCase))
        {
            ConOut.WriteError(
                "[V12.Sdk] Warning: this project builds an executable with its own entry point. " +
                "The generic renderer loads component DLLs from paks/ and never runs Program.Main; " +
                "convert the project to a class library (see `vcsdk new net --name <name>`).");
        }

        string? manifestSource = null;
        if (!string.IsNullOrWhiteSpace(manifestPath))
        {
            manifestSource = Path.IsPathRooted(manifestPath) ? manifestPath : Path.GetFullPath(manifestPath);
            if (!File.Exists(manifestSource))
            {
                ConOut.WriteError($"Error: manifest '{manifestSource}' not found.");
                return 1;
            }
        }
        else
        {
            manifestSource = FindFile(gameDir, "manifest.json");
        }

        V12PakManifest? sourceManifest = null;
        if (manifestSource != null)
        {
            sourceManifest = LoadManifest(manifestSource);
            if (sourceManifest == null) return 1;
        }

        var stageRoot = Path.Combine(gameDir, "obj", "vcsdk-pack");
        var stage = Path.Combine(stageRoot, "stage");
        var publish = Path.Combine(stageRoot, "publish");

        ConOut.WriteLine($"[V12.Sdk] Packing .NET project '{Path.GetFileName(projectPath)}'...");
        SafeDelete(stage);
        SafeDelete(publish);
        Directory.CreateDirectory(stageRoot);
        Directory.CreateDirectory(stage);

        if (liveScripts)
        {
            ConOut.WriteLine("[V12.Sdk] Live scripts: packing .cs sources (compiled by the renderer at load time).");
        }
        else
        {
            var runtimeLabel = universal
                ? " universal"
                : string.IsNullOrWhiteSpace(publishRuntime) ? "" : $" {publishRuntime}";
            ConOut.WriteLine($"[V12.Sdk] dotnet publish ({configuration}{runtimeLabel})...");
            var publishArgs =
                $"publish \"{projectPath}\" -c {configuration} -o \"{publish}\" --nologo --no-self-contained" +
                (string.IsNullOrWhiteSpace(publishRuntime) ? "" : $" -r {publishRuntime}") +
                (noRestore ? " --no-restore" : "");
            var exit = PwshUtil.RunProcess("dotnet", publishArgs, gameDir);
            if (exit != 0)
            {
                ConOut.WriteError("Error: dotnet publish failed.");
                return 1;
            }
        }

        // Fix links in the source before staging so the authored files stay
        // correct, then copy the fixed content into the pak stage.
        var linkAssemblyDir = liveScripts ? AppContext.BaseDirectory : publish;
        if (linksMode.Equals("fix", StringComparison.OrdinalIgnoreCase)
            && !LinkStep.Run(gameDir, linkAssemblyDir, manifestSource, "fix", strictLinks))
            return 1;

        CopyContent(gameDir, stage, liveScripts, sourceManifest);
        if (sourceManifest != null && manifestSource != null)
            File.Copy(manifestSource, Path.Combine(stage, "manifest.json"), true);

        if (!liveScripts)
        {
            if (!StageAssemblies(projectPath, publish, stage, projectName,
                    ReadPakExtensionNames(projectPath)))
                return 1;
            if (!CheckEngineVersion(publish, renderer, strict))
                return 1;
        }

        // Always validate exactly what will be packed, including a fix pass so
        // the staged copy is known-good before the archive is written.
        if (!LinkStep.Run(stage, linkAssemblyDir, manifestSource, "check", strictLinks))
            return 1;

        var outPak = multiRuntime ? $"{projectName}-{runtime}.v12pak" : $"{projectName}.v12pak";
        var outPath = ResolveOutputPath(gameDir, output, projectName, runtime, multiRuntime);

        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);

        ConOut.WriteLine($"[V12.Sdk] Packing v12pak → '{outPath}'");
        V12PakBuildResult build;
        try
        {
            if (sourceManifest != null)
            {
                if (liveScripts)
                {
                    sourceManifest.CSharpScripts.Clear();
                    AddCSharpScripts(stage, sourceManifest);
                }
                else
                {
                    sourceManifest.CSharpScripts.Clear();
                    AddPak(sourceManifest, projectName);
                }

                build = V12PakPackager.PackGame(stage, outPath, sourceManifest, splitBytes);
            }
            else
            {
                build = V12PakPackager.PackGame(stage, outPath, splitBytes);
            }
        }
        catch (IOException ex)
        {
            ConOut.WriteError(
                $"Error: could not write the pak - it may be open in a running renderer/game. " +
                $"Close it and retry.\n  {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            ConOut.WriteError($"Error: {ex.Message}");
            return 1;
        }

        var resolvedRenderer = noRenderer ? "none" : rendererId;
        var outputParts = build.Files;
        long size = outputParts.Sum(part => new FileInfo(part).Length);
        string shape = build.IsSplit ? $" ({outputParts.Count} parts)" : "";
        ConOut.WriteLine($"[V12.Sdk] Built {outPak}{shape} ({FormatBytes(size)})");

        // The descriptor names the pak, so the host does not have to infer the
        // game from what the executable is called.
        string? descriptorPath = WriteDescriptor(outPath, outPak, multiRuntime, build);

        if (!string.IsNullOrWhiteSpace(copyTarget))
        {
            Directory.CreateDirectory(copyTarget);

            if (outputParts.Count > 1)
            {
                foreach (string part in outputParts)
                    File.Copy(part, Path.Combine(copyTarget, Path.GetFileName(part)), true);
            }
            else
            {
                var destination = Path.Combine(copyTarget, outPak);
                File.Copy(outPath, destination, true);
                RendererDeployment.CopyToOutput(destination, resolvedRenderer, runtime);
            }

            if (descriptorPath != null)
                File.Copy(descriptorPath, Path.Combine(copyTarget, Path.GetFileName(descriptorPath)), true);

            ConOut.WriteLine($"[V12.Sdk] Copied to '{copyTarget}/'");
        }
        else if (outputParts.Count == 1)
        {
            RendererDeployment.CopyToOutput(outPath, resolvedRenderer, runtime);
        }

        return 0;
    }

    /// <summary>
    /// Writes <c>game.json</c> beside the pak so a host can select the build by
    /// data instead of by executable name. A multi-RID build writes one
    /// descriptor per pak (<c>&lt;stem&gt;.game.json</c>) because several paks in
    /// one folder cannot all be "the" game.
    /// </summary>
    internal static string? WriteDescriptor(
        string pakPath,
        string pakFileName,
        bool multiRuntime,
        V12PakBuildResult? build = null)
    {
        try
        {
            var files = build?.Files ?? V12PakParts.DiscoverParts(pakPath);
            var manifest = files.Count > 1
                ? V12PakReader.ReadManifestOnly(() => V12PakMultiStream.Open(files))
                : V12PakReader.ReadManifestOnly(pakPath);

            // Prefer the pak's declared entry world; fall back to the first
            // packed world when it names nothing usable.
            string? launchWorld = null;
            if (manifest is { Worlds.Count: > 0 })
            {
                var picked = string.IsNullOrWhiteSpace(manifest.EntryWorld)
                    ? null
                    : manifest.Worlds.FirstOrDefault(w => string.Equals(
                        w.Name, manifest.EntryWorld, StringComparison.OrdinalIgnoreCase));
                launchWorld = (picked ?? manifest.Worlds[0]).Name;
            }

            var descriptor = new V12GameDescriptor
            {
                Pak = pakFileName,
                Parts = files.Count > 1
                    ? files.Select(part => Path.GetFileName(part)!).ToList()
                    : null,
                PartInfo = build is { IsSplit: true } && build.PartInfo.Count > 0
                    ? new Dictionary<string, V12PakPartInfo>(build.PartInfo, StringComparer.OrdinalIgnoreCase)
                    : null,
                Engine = "v12",
                Xr = manifest?.Xr == true,
                World = launchWorld,
            };

            string fileName = multiRuntime
                ? Path.GetFileNameWithoutExtension(pakFileName) + ".game.json"
                : V12GameDescriptor.FileName;

            string path = Path.Combine(Path.GetDirectoryName(pakPath)!, fileName);
            V12GameDescriptor.Save(path, descriptor);
            ConOut.WriteLine($"[V12.Sdk] Descriptor: {fileName}");
            return path;
        }
        catch (Exception ex)
        {
            ConOut.WriteError($"[V12.Sdk] Warning: could not write the launch descriptor: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Resolves the output pak path. Single-RID builds keep the historic path;
    /// multi-RID builds append the RID to the pak name. An <c>--output</c> that
    /// names an existing directory (or ends in a separator) is treated as one,
    /// and for multi-RID builds a non-.v12pak name is a directory too.
    /// </summary>
    internal static string ResolveOutputPath(
        string gameDir,
        string? output,
        string projectName,
        string runtime,
        bool multiRuntime)
    {
        var name = multiRuntime ? $"{projectName}-{runtime}.v12pak" : $"{projectName}.v12pak";

        if (string.IsNullOrWhiteSpace(output))
            return Path.Join(gameDir, "bin", name);

        var resolved = Path.IsPathRooted(output) ? output : Path.Combine(gameDir, output);
        var looksLikeDirectory =
            Directory.Exists(resolved)
            || resolved.EndsWith(Path.DirectorySeparatorChar)
            || resolved.EndsWith(Path.AltDirectorySeparatorChar)
            // Multi-RID -o names a folder unless it explicitly names a .v12pak.
            || (multiRuntime && !resolved.EndsWith(".v12pak", StringComparison.OrdinalIgnoreCase));

        if (looksLikeDirectory)
            return Path.Combine(resolved, name);

        if (!multiRuntime)
            return resolved;

        var directory = Path.GetDirectoryName(resolved)!;
        var stem = Path.GetFileNameWithoutExtension(resolved);
        var extension = Path.GetExtension(resolved);
        return Path.Combine(directory, $"{stem}-{runtime}{extension}");
    }

    /// <summary>
    /// Finds the project file to pack: any supported .NET project (C#, Visual
    /// Basic, F# or G#) named by the path, or the single/first one in a directory.
    /// </summary>
    internal static string? FindProject(string path)
    {
        if (File.Exists(path))
            return DotnetLanguage.IsProjectFile(path) ? Path.GetFullPath(path) : null;

        if (!Directory.Exists(path)) return null;

        var projects = DotnetLanguage.FindProjectFiles(path);
        if (projects.Length == 0) return null;
        if (projects.Length == 1) return projects[0];

        var preferred = projects.FirstOrDefault(p =>
            string.Equals(Path.GetFileNameWithoutExtension(p), Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)), StringComparison.OrdinalIgnoreCase));
        if (preferred != null) return preferred;

        ConOut.WriteError(
            $"[V12.Sdk] Warning: multiple .NET project files in '{path}'; using '{Path.GetFileName(projects[0])}'.");
        return projects[0];
    }

    static bool StageAssemblies(
        string projectPath,
        string publish,
        string stage,
        string assemblyName,
        IReadOnlySet<string> pakExtensions)
    {
        var projectDll = Path.Combine(publish, assemblyName + ".dll");
        if (!File.Exists(projectDll))
        {
            var found = Directory.Exists(publish)
                ? string.Join(", ", Directory.GetFiles(publish, "*.dll").Select(Path.GetFileName))
                : "(publish directory missing)";
            ConOut.WriteError(
                $"Error: expected '{assemblyName}.dll' in the publish output but did not find it.\n" +
                $"  publish: {publish}\n  DLLs: {found}");
            return false;
        }

        var paksDir = Path.Combine(stage, "paks");
        var binDir = Path.Combine(stage, "bin");
        Directory.CreateDirectory(paksDir);
        Directory.CreateDirectory(binDir);

        File.Copy(projectDll, Path.Combine(paksDir, Path.GetFileName(projectDll)), true);
        CopyPdb(projectDll, paksDir);

        // First-party project references are gameplay code too: pack them in
        // paks/ so their components/gamepaks are registered. Third-party NuGet
        // dependencies go to bin/ (load only, no registration).
        var projectReferences = ReadProjectReferenceNames(projectPath);

        foreach (var dll in Directory.GetFiles(publish, "*.dll"))
        {
            var simpleName = Path.GetFileNameWithoutExtension(dll);
            if (string.Equals(simpleName, assemblyName, StringComparison.OrdinalIgnoreCase)) continue;

            // Only engine assemblies stay out. Packing V12*.dll would load a
            // second copy beside the renderer's own and break type identity for
            // IComponent/IV12Gamepack. Everything else the publish produced is a
            // real dependency of this game and ships with it: the pack is
            // framework-dependent (--no-self-contained), so the shared framework
            // is never in this output and no name-based filter is needed. A game
            // may depend on any NuGet package, including System.* and
            // Microsoft.* ones that the renderer does not carry.
            // Engine assemblies stay out of the pak because the renderer owns
            // them. A project can opt a first-party extension back in with
            // <V12PakExtension Include="V12.Editor" />: that assembly is not in
            // the renderer, so the pak must carry it. Staging it here keeps the
            // source of truth the global package store instead of a hand copy.
            bool pakExtension = pakExtensions.Contains(simpleName);
            if (IsEngineAssembly(simpleName) && !pakExtension) continue;

            var destination = projectReferences.Contains(simpleName) || pakExtension ? paksDir : binDir;
            File.Copy(dll, Path.Combine(destination, Path.GetFileName(dll)), true);
            CopyPdb(dll, destination);
        }

        // Native libraries. A RID-specific publish flattens them next to the
        // managed DLLs (assimp.dll, libassimp.so, libassimp.dylib); a portable
        // publish keeps them under runtimes/<rid>/native, which is copied below.
        // Both layouts are staged so the pak carries the right library for
        // whichever platform the renderer runs on.
        foreach (var library in Directory.GetFiles(publish))
        {
            if (!IsNativeLibrary(library)) continue;

            File.Copy(library, Path.Combine(binDir, Path.GetFileName(library)), true);
        }

        var runtimes = Path.Combine(publish, "runtimes");
        if (Directory.Exists(runtimes))
            CopyDirectory(runtimes, Path.Combine(binDir, "runtimes"), _ => true);

        return true;
    }

    /// <summary>
    /// True for native library files that the managed-assembly scan does not
    /// pick up: Unix shared objects (including versioned sonames) and macOS
    /// dylibs. Windows natives are <c>.dll</c> and are staged with the rest.
    /// </summary>
    static bool IsNativeLibrary(string path)
    {
        string name = Path.GetFileName(path);
        return name.EndsWith(".so", StringComparison.OrdinalIgnoreCase)
               || name.Contains(".so.", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase);
    }

    static void CopyContent(string gameDir, string stage, bool liveScripts, V12PakManifest? manifest)
    {
        foreach (var name in new[] { "worlds", "scenes", "assets", "dependencies", "paks" })
        {
            var source = FindDirectory(gameDir, name);
            if (source != null)
                CopyDirectory(source, Path.Combine(stage, name), _ => true);
        }

        var scripts = FindDirectory(gameDir, "scripts");
        var stagedScripts = Path.Combine(stage, "scripts");

        // A mod is an ordinary pak with a module.json at the archive root. Stage
        // it here so `vcsdk pack` builds mods and content paks with one command.
        string modManifest = Path.Combine(gameDir, "module.json");
        if (File.Exists(modManifest))
        {
            File.Copy(modManifest, Path.Combine(stage, "module.json"), true);
            ConOut.WriteLine("[V12.Sdk] Staged module.json (mod pak)");
        }

        if (liveScripts)
        {
            // Live mode compiles the whole project at load time, not just
            // scripts/: the gamepak entry point usually lives at the root.
            foreach (var file in Directory.EnumerateFiles(gameDir, "*.cs", SearchOption.AllDirectories))
            {
                if (IsBuildPath(gameDir, file)) continue;
                var target = Path.Combine(stagedScripts, Path.GetRelativePath(gameDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, true);
            }

            // Non-C# script payloads (.ct/.lua/...) keep their archive layout.
            if (scripts != null)
            {
                foreach (var file in Directory.EnumerateFiles(scripts, "*", SearchOption.AllDirectories))
                {
                    if (string.Equals(Path.GetExtension(file), ".cs", StringComparison.OrdinalIgnoreCase)) continue;
                    var target = Path.Combine(stage, Path.GetRelativePath(gameDir, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target, true);
                }
            }
        }
        else if (scripts != null)
        {
            // Compiled sources are already inside the published assembly. Only
            // non-compiled payloads (.ct/.lua/...) keep their archive layout.
            CopyDirectory(scripts, stagedScripts,
                file => !DotnetLanguage.IsSourceFile(file));
        }

        // A project manifest may point outside the canonical folders (for
        // example Scenes/Main.worldml). Stage everything it references so the
        // builder's validation passes and the archive matches the manifest.
        if (manifest != null)
            CopyManifestContent(gameDir, stage, manifest, liveScripts);
    }

    /// <summary>
    /// Copy every path a project manifest references into the stage, preserving
    /// its archive path. Runs in addition to the canonical-folder scan because
    /// projects often keep worlds under Scenes/ and assets elsewhere.
    /// </summary>
    static void CopyManifestContent(string gameDir, string stage, V12PakManifest manifest, bool liveScripts)
    {
        void CopyFile(string? relative)
        {
            if (string.IsNullOrWhiteSpace(relative)) return;
            var source = ResolvePath(gameDir, relative);
            if (source == null || !File.Exists(source)) return;

            var target = Path.Combine(stage, relative.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, true);
        }

        void CopyDir(string? relative)
        {
            if (string.IsNullOrWhiteSpace(relative)) return;
            var source = ResolvePath(gameDir, relative);
            if (source == null || !Directory.Exists(source)) return;

            var target = Path.Combine(stage, relative.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar));
            CopyDirectory(source, target, _ => true);
        }

        foreach (var world in manifest.Worlds)
        {
            CopyFile(world.Entry);
            CopyDir(world.TemplatesDir);
        }

        foreach (var asset in manifest.Assets.Values) CopyFile(asset);
        foreach (var pak in manifest.Paks) CopyFile(pak);
        foreach (var script in manifest.Scripts) CopyFile(script);
        if (liveScripts)
            foreach (var script in manifest.CSharpScripts) CopyFile(script);
        foreach (var dependency in manifest.Dependencies) CopyFile(dependency);
    }

    static V12PakManifest? LoadManifest(string manifestPath)
    {
        if (!File.Exists(manifestPath)) return null;

        try
        {
            return V12PakBuilder.LoadManifest(manifestPath);
        }
        catch (Exception ex)
        {
            ConOut.WriteError($"Error: could not read manifest '{manifestPath}': {ex.Message}");
            return null;
        }
    }

    static void AddPak(V12PakManifest manifest, string assemblyName)
    {
        var path = $"paks/{assemblyName}.dll";
        if (!manifest.Paks.Any(p => string.Equals(p.Replace('\\', '/'), path, StringComparison.OrdinalIgnoreCase)))
            manifest.Paks.Add(path);
    }

    static void AddCSharpScripts(string stage, V12PakManifest manifest)
    {
        var scriptsDir = Path.Combine(stage, "scripts");
        if (!Directory.Exists(scriptsDir)) return;

        foreach (var file in Directory.EnumerateFiles(scriptsDir, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(stage, file).Replace('\\', '/');
            if (!manifest.CSharpScripts.Any(s => string.Equals(s.Replace('\\', '/'), rel, StringComparison.OrdinalIgnoreCase)))
                manifest.CSharpScripts.Add(rel);
        }
    }

    static HashSet<string> ReadProjectReferenceNames(string projectPath)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var doc = XDocument.Load(projectPath);
            var dir = Path.GetDirectoryName(projectPath)!;
            foreach (var element in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                var include = (string?)element.Attribute("Include");
                if (string.IsNullOrWhiteSpace(include)) continue;

                var reference = Path.GetFullPath(Path.Combine(dir, include));
                var name = File.Exists(reference) ? ReadAssemblyName(reference) : null;
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
                else names.Add(Path.GetFileNameWithoutExtension(reference));
            }
        }
        catch
        {
            // Best effort: a malformed project file will fail dotnet publish anyway.
        }
        return names;
    }

    /// <summary>
    /// Assemblies the project explicitly wants inside the pak even though they
    /// match the engine prefix. Used for first-party extension packages such as
    /// <c>V12.Editor</c> that the renderer does not ship.
    /// </summary>
    static HashSet<string> ReadPakExtensionNames(string projectPath)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var doc = XDocument.Load(projectPath);
            foreach (var element in doc.Descendants().Where(e => e.Name.LocalName == "V12PakExtension"))
            {
                var include = (string?)element.Attribute("Include");
                if (string.IsNullOrWhiteSpace(include)) continue;

                // "V12.Editor" is an assembly name, not a file name with an
                // extension. Only strip a real .dll suffix and any path.
                string name = include.Trim().Replace('\\', '/');
                int slash = name.LastIndexOf('/');
                if (slash >= 0) name = name.Substring(slash + 1);
                if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    name = name.Substring(0, name.Length - 4);

                if (name.Length > 0)
                    names.Add(name);
            }
        }
        catch
        {
            // Best effort; a malformed project fails dotnet publish anyway.
        }
        return names;
    }

    static string? ReadOutputType(string projectPath)
    {
        try
        {
            var doc = XDocument.Load(projectPath);
            return doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "OutputType")?.Value?.Trim();
        }
        catch
        {
            return null;
        }
    }

    static string? ResolvePath(string root, string relative)
    {
        var current = root;
        foreach (var segment in relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;

            var candidate = Path.Combine(current, segment);
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                current = candidate;
                continue;
            }

            if (!Directory.Exists(current)) return null;
            var match = Directory.EnumerateFileSystemEntries(current)
                .FirstOrDefault(p => string.Equals(Path.GetFileName(p), segment, StringComparison.OrdinalIgnoreCase));
            if (match == null) return null;
            current = match;
        }

        return File.Exists(current) || Directory.Exists(current) ? current : null;
    }

    static string ReadAssemblyName(string projectPath)
    {
        try
        {
            var doc = XDocument.Load(projectPath);
            var value = doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "AssemblyName")?.Value;
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        catch
        {
            // Fall through to the file name.
        }
        return Path.GetFileNameWithoutExtension(projectPath);
    }

    static bool CheckEngineVersion(string publish, RendererConfig? renderer, bool strict)
    {
        if (renderer == null || string.IsNullOrWhiteSpace(renderer.Version)) return true;

        var engineDll = new[] { "V12.Basic.dll", "V12.dll" }
            .Select(name => Path.Combine(publish, name))
            .FirstOrDefault(File.Exists);
        if (engineDll == null) return true;

        string projectVersion;
        try { projectVersion = NormalizeVersion(AssemblyName.GetAssemblyName(engineDll).Version?.ToString()); }
        catch { return true; }

        var rendererVersion = NormalizeVersion(renderer.Version);
        if (string.Equals(projectVersion, rendererVersion, StringComparison.OrdinalIgnoreCase)) return true;

        var message =
            $"game project references V12 v{projectVersion} but renderer '{renderer.Id}' ships v{rendererVersion}. " +
            "A mismatch can break component type identity at load time.";
        if (strict)
        {
            ConOut.WriteError($"Error: {message}");
            return false;
        }
        ConOut.WriteError($"[V12.Sdk] Warning: {message}");
        return true;
    }

    static string NormalizeVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "";
        var core = version.Split('-', '+')[0];
        if (!Version.TryParse(core, out var parsed)) return core;

        if (parsed.Build >= 0) return $"{parsed.Major}.{parsed.Minor}.{parsed.Build}";
        if (parsed.Minor >= 0) return $"{parsed.Major}.{parsed.Minor}";
        return parsed.Major.ToString();
    }

    /// <summary>
    /// True for the portable/universal runtime tokens. Such a pak is published
    /// without a RID and keeps <c>runtimes/&lt;rid&gt;/native</c> for every platform,
    /// which <see cref="V12.Pak.V12PakLoader"/> resolves at load time.
    /// </summary>
    internal static bool IsUniversalRuntime(string? runtimeIdentifier)
        => !string.IsNullOrWhiteSpace(runtimeIdentifier)
           && (runtimeIdentifier.Equals("any", StringComparison.OrdinalIgnoreCase)
               || runtimeIdentifier.Equals("all", StringComparison.OrdinalIgnoreCase)
               || runtimeIdentifier.Equals("universal", StringComparison.OrdinalIgnoreCase)
               || runtimeIdentifier.Equals("portable", StringComparison.OrdinalIgnoreCase));

    static bool IsEngineAssembly(string simpleName)
        => string.Equals(simpleName, "V12", StringComparison.OrdinalIgnoreCase)
           || simpleName.StartsWith("V12.", StringComparison.OrdinalIgnoreCase);

    static void CopyPdb(string dll, string destinationDirectory)
    {
        var pdb = Path.ChangeExtension(dll, ".pdb");
        if (File.Exists(pdb))
            File.Copy(pdb, Path.Combine(destinationDirectory, Path.GetFileName(pdb)), true);
    }

    static void CopyDirectory(string source, string destination, Func<string, bool> include)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            if (!include(file)) continue;
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }

    static bool IsBuildPath(string root, string file)
    {
        var parts = Path.GetRelativePath(root, file)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(p => p.Equals("bin", StringComparison.OrdinalIgnoreCase)
                              || p.Equals("obj", StringComparison.OrdinalIgnoreCase)
                              || p.Equals(".git", StringComparison.OrdinalIgnoreCase)
                              || p.Equals(".v12", StringComparison.OrdinalIgnoreCase)
                              || p.Equals("node_modules", StringComparison.OrdinalIgnoreCase));
    }

    static string? FindDirectory(string root, string name)
    {
        var exact = Path.Combine(root, name);
        if (Directory.Exists(exact)) return exact;

        return Directory.EnumerateDirectories(root)
            .FirstOrDefault(d => string.Equals(Path.GetFileName(d), name, StringComparison.OrdinalIgnoreCase));
    }

    static string? FindFile(string root, string name)
    {
        var exact = Path.Combine(root, name);
        if (File.Exists(exact)) return exact;

        return Directory.EnumerateFiles(root)
            .FirstOrDefault(f => string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));
    }

    static void SafeDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        catch { /* best effort; publish/build will overwrite */ }
    }

    static string? GetOpt(string[] args, params string[] names)
        => ArgParser.GetOption(args, names);

    static string? ParsePositional(string[] args)
    {
        var valueOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--output", "-o", "--configuration", "--runtime", "--manifest", "-m",
            "--renderer", "-r", "--copy-target", "-c"
        };

        for (int i = 0; i < args.Length; i++)
        {
            if (valueOptions.Contains(args[i])) { i++; continue; }
            if (args[i].StartsWith("-")) continue;
            return args[i];
        }
        return null;
    }

    /// <summary>
    /// Parses a size like <c>512m</c>, <c>4gb</c> or a plain byte count. Binary
    /// suffixes (1024-based) keep part sizes predictable.
    /// </summary>
    internal static long ParseSize(string text, string optionName)
    {
        string value = text.Trim();
        if (value.Length == 0)
            throw new ArgumentException($"{optionName} needs a size, for example 512m or 4g.");

        long multiplier = 1;

        if (value.EndsWith("ib", StringComparison.OrdinalIgnoreCase)) value = value[..^2];
        else if (value.EndsWith("b", StringComparison.OrdinalIgnoreCase)) value = value[..^1];

        if (value.EndsWith("k", StringComparison.OrdinalIgnoreCase)) { multiplier = 1L << 10; value = value[..^1]; }
        else if (value.EndsWith("m", StringComparison.OrdinalIgnoreCase)) { multiplier = 1L << 20; value = value[..^1]; }
        else if (value.EndsWith("g", StringComparison.OrdinalIgnoreCase)) { multiplier = 1L << 30; value = value[..^1]; }
        else if (value.EndsWith("t", StringComparison.OrdinalIgnoreCase)) { multiplier = 1L << 40; value = value[..^1]; }

        if (!long.TryParse(value, out long number) || number <= 0)
        {
            throw new ArgumentException(
                $"Invalid {optionName} value '{text}'. Use bytes or a suffix like 512m or 4g.");
        }

        if (number > long.MaxValue / multiplier)
            throw new ArgumentException($"{optionName} value '{text}' is too large.");

        return number * multiplier;
    }

    static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double value = bytes;
        int index = 0;
        while (value >= 1024 && index < units.Length - 1) { value /= 1024; index++; }
        return $"{value:F1}{units[index]}";
    }

    static void ShowHelp()
    {
        ConOut.WriteLine("""
vcsdk pack [path] [options]

Builds a .NET gameplay project with `dotnet publish` and packs the resulting
assembly as a precompiled gamepak inside a .v12pak. The generic V12 renderer
loads it from paks/ (no runtime Roslyn compile).

A module.json in the project root makes the pak a mod: it is staged into the
archive and the pak loads from a mods/ folder with --mods. See Docs/MODULES.md.

Arguments:
  [path]                    Project file or project directory (default: .)

Options:
  -o, --output <path>       Output .v12pak path (default: bin/<name>.v12pak)
  -m, --manifest <path>     Use this manifest.json instead of auto-detecting
      --configuration <c>   dotnet build configuration (default: Release)
      --runtime <rid>       Runtime identifier(s) to build for. Repeatable and
                            comma-separated, e.g. win-x64,linux-x64. Default:
                            the host RID. Multi-RID builds name the pak
                            <name>-<rid>.v12pak and copy the matching renderer.
                            Use "any" for one universal pak that keeps every
                            platform's native libraries (resolved at load time).
  -r, --renderer <id>       Installed renderer host to copy (default: monogame)
      --no-renderer         Do not copy a renderer host beside the pak
      --split <size>        Write numbered parts instead of one pak, e.g. 512m or
                            4g. Parts are <name>.part001.v12pak and load as one
                            archive. Implies --no-renderer.
  -c, --copy-target <dir>   Copy the built pak (and renderer) into this directory
      --live-scripts        Pack scripts/*.cs and compile them at load time
                            (C# projects only; other languages publish a DLL)
      --no-restore          Skip dotnet restore during publish
      --links <mode>        Reference check: off, check, fix (default: check)
      --strict-links        Fail when any reference is unresolved or ambiguous
      --strict              Fail when the project's V12 version differs from the
                            installed renderer's
  -h, --help                Show help

Examples:
  vcsdk pack
  vcsdk pack ./MyGame -o ./dist/MyGame.v12pak
  vcsdk pack ./MyGame --live-scripts
  vcsdk pack ./MyGame -r monogame --strict
""");
    }
}
