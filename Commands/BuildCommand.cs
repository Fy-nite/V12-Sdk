using System.Text.Json;

namespace V12.Sdk.Commands;

static class BuildCommand
{
    public static int Handle(string[] args)
    {
        // Parse options: --output/-o <val>, --compiler/-x <val>, --template/-t <val>, --help/-h
        var output = GetOpt(args, "--output", "-o");
        var compilerExe = GetOpt(args, "--compiler", "-x") ?? "ccl";
        var templatePath = GetOpt(args, "--template", "-t");  // NEW
        var manifestPath = GetOpt(args, "--manifest", "-m");
        var noRenderer = args.Contains("--no-renderer");
        var rendererId = noRenderer ? "none" : GetOpt(args, "--renderer", "-r");
        var linksMode = GetOpt(args, "--links") ?? "check";
        var strictLinks = args.Contains("--strict-links");

        long splitBytes = 0;
        string? splitText = GetOpt(args, "--split");
        if (!string.IsNullOrWhiteSpace(splitText))
        {
            try { splitBytes = PackCommand.ParseSize(splitText!, "--split"); }
            catch (ArgumentException ex)
            {
                ConOut.WriteError($"Error: {ex.Message}");
                return 1;
            }

            if (!noRenderer)
            {
                noRenderer = true;
                rendererId = "none";
                ConOut.WriteLine(
                    "[V12.Sdk] --split writes part files, so renderer deployment is skipped.");
            }
        }

        var runtimes = ArgParser.GetOptions(args, "--runtime")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (runtimes.Count == 0) runtimes.Add(Purr.HostRuntimeIdentifier);
        var multiRuntime = runtimes.Count > 1;

        if (!LinkStep.IsValidMode(linksMode))
        {
            ConOut.WriteError($"Error: --links must be one of off, check, fix (got '{linksMode}').");
            return 1;
        }

        // Positional arg: path (first non-option token)
        var path = ArgParser.GetPositional(args, 0) ?? ".";
        path = Path.GetFullPath(path);

        // If --template given, expand it first (creates a new project dir in cwd)
        if (!string.IsNullOrEmpty(templatePath))
        {
            ConOut.WriteLine($"[V12.Sdk] Expanding template from '{templatePath}'...");
            var resolvedTemplate = ResolveTemplate(templatePath);
            if (!Directory.Exists(resolvedTemplate))
            {
                ConOut.WriteError($"Error: template not found: '{templatePath}'");
                return 1;
            }
            var tExit = PwshUtil.RunProcess(compilerExe, $"new \"{Path.GetFileName(path)}\" --template \"{resolvedTemplate}\"", Environment.CurrentDirectory);
            if (tExit != 0) return 1;
            // After expansion, re-resolve path as the newly created dir
            path = Path.Combine(Environment.CurrentDirectory, Path.GetFileName(path));
        }

        if (!Directory.Exists(path))
        {
            ConOut.WriteError($"Error: directory '{path}' not found.");
            return 1;
        }

        // A .NET gameplay project is packaged as a precompiled gamepak, not a
        // Contract source tree. Delegate so `vcsdk build` keeps working.
        if (FindCtproj(path) == null && PackCommand.FindProject(path) != null)
        {
            ConOut.WriteLine("[V12.Sdk] .NET project detected - delegating to 'vcsdk pack'.");
            return PackCommand.Execute(args, path);
        }

        // Contract projects have a contract.ctproj and are compiled with ccl.
        // Pure .NET/content projects (e.g. a Godot game) have none: skip the
        // Contract compile step and pack their content directly.
        var ctProjPath = FindCtproj(path);
        string gameDir;
        string projectName;

        if (ctProjPath != null)
        {
            ConOut.WriteLine($"[V12.Sdk] Found project: {ctProjPath}");

            var proj = CtProject.Read(File.ReadAllText(ctProjPath));
            gameDir = Path.GetDirectoryName(ctProjPath)!;
            projectName = string.IsNullOrWhiteSpace(proj.Name) ? Path.GetFileName(path) : proj.Name;

            ConOut.WriteLine("[V12.Sdk] Compiling contracts...");
            var exitCode = PwshUtil.RunProcess(compilerExe, "build", gameDir);
            if (exitCode != 0)
            {
                ConOut.WriteError("Error: compilation failed.");
                return 1;
            }
        }
        else
        {
            gameDir = path;
            projectName = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            if (string.IsNullOrWhiteSpace(projectName)) projectName = "game";

            ConOut.WriteLine("[V12.Sdk] No contract.ctproj found — skipping ccl build (packing only).");
        }

        // Resolve --manifest relative to the current directory, not the game dir.
        string? resolvedManifest = null;
        if (!string.IsNullOrWhiteSpace(manifestPath))
        {
            resolvedManifest = Path.IsPathRooted(manifestPath)
                ? manifestPath
                : Path.GetFullPath(manifestPath);
            if (!File.Exists(resolvedManifest))
            {
                ConOut.WriteError($"Error: manifest '{resolvedManifest}' not found.");
                return 1;
            }
        }

        // Link pass: generate a ref schema from the built-in assemblies and
        // check/fix the authoring files before they are packed.
        if (!LinkStep.Run(gameDir, AppContext.BaseDirectory, resolvedManifest, linksMode, strictLinks))
            return 1;

        // Pack one v12pak per requested runtime. Single-RID builds keep the
        // historic output path; multi-RID builds append -<rid> to the name.
        foreach (var runtime in runtimes)
        {
            if (multiRuntime)
                ConOut.WriteLine($"[V12.Sdk] Runtime target: {runtime}");

            var outPak = multiRuntime ? $"{projectName}-{runtime}.v12pak" : $"{projectName}.v12pak";
            var outPath = PackCommand.ResolveOutputPath(path, output, projectName, runtime, multiRuntime);

            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);

            ConOut.WriteLine(resolvedManifest != null
                ? $"[V12.Sdk] Packing v12pak with manifest '{resolvedManifest}' → '{outPath}'"
                : $"[V12.Sdk] Packing v12pak → '{outPath}'");

            V12.Pak.V12PakBuildResult build;
            try
            {
                build = resolvedManifest != null
                    ? V12.Sdk.V12PakPackager.PackGame(gameDir, outPath, resolvedManifest, splitBytes)
                    : V12.Sdk.V12PakPackager.PackGame(gameDir, outPath, splitBytes);
            }
            catch (Exception ex)
            {
                ConOut.WriteError($"Error: {ex.Message}");
                return 1;
            }

            var outputParts = build.Files;
            long size = outputParts.Sum(part => new FileInfo(part).Length);
            string shape = build.IsSplit ? $" ({outputParts.Count} parts)" : "";
            ConOut.WriteLine($"[V12.Sdk] Built {outPak}{shape} ({FormatBytes(size)})");
            PackCommand.WriteDescriptor(outPath, outPak, false, build);

            if (!build.IsSplit)
                RendererDeployment.CopyToOutput(outPath, rendererId, runtime);
        }

        return 0;
    }

    // Return the value for a flag (--flag value or --flag=value) or null.
    static string? GetOpt(string[] args, params string[] names)
        => ArgParser.GetOption(args, names);

    static List<string> DiscoverWorlds(string gameDir)
    {
        var results = new List<string>();
        var worldsDir = Path.Join(gameDir, "worlds");
        if (!Directory.Exists(worldsDir)) return results;
        foreach (var d in Directory.GetDirectories(worldsDir))
        {
            var name = Path.GetFileName(d);
            if (File.Exists(Path.Join(d, "world.xml")) || File.Exists(Path.Join(d, "main.xml")))
                results.Add(name);
        }
        return results;
    }

    static string? FindCtproj(string dir)
    {
        while (true)
        {
            var p = Path.Join(dir, "contract.ctproj");
            if (File.Exists(p)) return p;
            var parent = Directory.GetParent(dir);
            if (parent == null || !parent.Exists) break;
            dir = parent.FullName;
        }
        return null;
    }

    static string FormatBytes(long bytes)
    {
        string[] u = { "B", "KB", "MB", "GB" };
        double b = bytes; int i = 0;
        while (b >= 1024 && i < u.Length - 1) { b /= 1024; i++; }
        return $"{b:F1}{u[i]}";
    }

    /// <summary>Resolves a template name or path to an actual directory.</summary>
    static string ResolveTemplate(string templatePath)
    {
        // Absolute path — use as-is
        if (Path.IsPathRooted(templatePath) && Directory.Exists(templatePath))
            return templatePath;

        // Relative path — check from cwd first
        var fromCwd = Path.Combine(Environment.CurrentDirectory, templatePath);
        if (Directory.Exists(fromCwd))
            return fromCwd;

        // Named template — try multiple locations
        // 1. Bundled templates (in the publish directory next to the DLL)
        var exeFile = typeof(BuildCommand).Assembly.Location;
        var exeDir = Path.GetDirectoryName(exeFile)!;
        var bundled = Path.Join(exeDir, "Templates", templatePath);
        if (Directory.Exists(bundled)) return bundled;

        // Also try as a direct subdirectory of Templates/
        bundled = Path.Join(exeDir, "Templates", templatePath);
        if (Directory.Exists(bundled)) return bundled;

        // 2. Local project templates (.purr/templates/<name>)
        var local = Path.Join(".purr", "templates", templatePath);
        if (Directory.Exists(local)) return local;

        // 3. Global cache (~/.purr/templates/<name>)
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var global = Path.Join(home, ".purr", "templates", templatePath);
        if (Directory.Exists(global)) return global;

        // Fall back to original path
        return templatePath;
    }
}

/// <summary>Minimal reader for contract.ctproj files.</summary>
sealed class CtProject
{
    public required string Name { get; init; }

    public static CtProject Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return new CtProject
        {
            Name = TryGetString(root, "Name") ?? "app",
        };
    }

    static string? TryGetString(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return null;
        return val.GetString();
    }
}
