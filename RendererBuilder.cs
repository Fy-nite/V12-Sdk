using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace V12.Sdk;

/// <summary>
/// Builds and installs the monorepo's renderer hosts into
/// <c>~/.purr/renderers/&lt;id&gt;/&lt;rid&gt;</c>. This is the native equivalent of
/// <c>tools/build-renderers.ps1</c> (Rockstar dotnet publish) and
/// <c>tools/install-novav2-renderer.ps1</c> (NovaV2 Godot export, package fill
/// and audit), run from <c>vcsdk sync --build-renderer</c> so a first sync or
/// an update on a new machine lands working renderer slots instead of only a
/// package feed. The scripts still exist for their extra knobs
/// (framework-dependent publishes, symbols, custom presets).
/// </summary>
static class RendererBuilder
{
    public enum RendererBuildKind
    {
        DotNetPublish,
        GodotExport,
    }

    public sealed class RendererDef
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        /// <summary>The <c>kind</c> written to renderer.json.</summary>
        public required string KindName { get; init; }
        public required RendererBuildKind BuildKind { get; init; }
        /// <summary>Project path relative to the monorepo root.</summary>
        public required string ProjectPath { get; init; }
        public string[] Aliases { get; init; } = Array.Empty<string>();
        public string GamePakMode { get; init; } = "sibling";
    }

    /// <summary>
    /// The renderers sync knows how to build: NovaV2 (the current Godot
    /// renderer, from <c>tools/install-novav2-renderer.ps1</c>), Rockstar
    /// (from <c>tools/build-renderers.ps1</c>), and the windowless dedicated
    /// host (<c>V12.Headless</c>). The discontinued MonoGame/Pulsar host stays
    /// buildable through that script only; sync does not offer it.
    /// </summary>
    public static readonly RendererDef[] KnownRenderers =
    {
        new()
        {
            Id = "novav2",
            Name = "V12 NovaV2 (Godot)",
            KindName = "godot",
            BuildKind = RendererBuildKind.GodotExport,
            ProjectPath = "NovaV2/NovaV2.Host/NovaV2.Host.csproj",
            Aliases = new[] { "nova" },
        },
        new()
        {
            Id = "rockstar",
            Name = "V12 Rockstar (R3D)",
            KindName = "rockstar",
            BuildKind = RendererBuildKind.DotNetPublish,
            ProjectPath = "Rockstar/Rockstar.csproj",
        },
        new()
        {
            Id = "headless",
            Name = "V12 Headless (dedicated server)",
            KindName = "headless",
            BuildKind = RendererBuildKind.DotNetPublish,
            ProjectPath = "V12.Headless/V12.Headless.csproj",
        },
    };

    public sealed class GodotPreset
    {
        public required string Name { get; init; }
        public required string Platform { get; init; }
        /// <summary>Godot <c>binary_format/architecture</c>, e.g. <c>x86_64</c>.</summary>
        public required string Architecture { get; init; }
        /// <summary>The RID this preset maps to, e.g. <c>win-x64</c>.</summary>
        public required string Rid { get; init; }
        /// <summary>Executable (or <c>.app</c> bundle) name to export as.</summary>
        public required string ExportName { get; init; }
        /// <summary>The <c>executable</c> value for renderer.json.</summary>
        public required string Executable { get; init; }
    }

    public sealed class RendererPlan
    {
        public required RendererDef Def { get; init; }
        public required string Rid { get; init; }
        /// <summary>Full path to the renderer project (csproj).</summary>
        public required string ProjectPath { get; init; }
        /// <summary><c>~/.purr/renderers/&lt;id&gt;/&lt;rid&gt;</c>.</summary>
        public required string DestDir { get; init; }
        /// <summary>Executable name inside the publish/export output.</summary>
        public required string ExecutableName { get; init; }
        public GodotPreset? Preset { get; init; }
    }

    // ── selection / RID handling ────────────────────────────────────────

    /// <summary>
    /// Resolves requested renderer ids (case-insensitive, comma-split by the
    /// caller). An empty request or <c>all</c> selects every known renderer.
    /// </summary>
    public static bool TrySelectRenderers(
        IReadOnlyList<string> requested,
        out List<RendererDef> selected,
        out string? error)
    {
        selected = new List<RendererDef>();
        error = null;

        if (requested.Count == 0
            || requested.Any(r => string.Equals(r.Trim(), "all", StringComparison.OrdinalIgnoreCase)))
        {
            selected.AddRange(KnownRenderers);
            return true;
        }

        foreach (var token in requested)
        {
            var key = token.Trim().ToLowerInvariant();
            if (key.Length == 0) continue;

            var def = KnownRenderers.FirstOrDefault(d =>
                string.Equals(d.Id, key, StringComparison.OrdinalIgnoreCase)
                || d.Aliases.Any(a => string.Equals(a, key, StringComparison.OrdinalIgnoreCase)));

            if (def == null)
            {
                var known = string.Join(", ", KnownRenderers.Select(d => d.Id));
                var aliases = string.Join(", ", KnownRenderers
                    .Where(d => d.Aliases.Length > 0)
                    .SelectMany(d => d.Aliases.Select(a => $"{a}={d.Id}")));
                error = $"Unknown renderer '{token}'. Known renderers: {known}"
                        + (aliases.Length > 0 ? $" (aliases: {aliases})" : "")
                        + ".";
                selected = new List<RendererDef>();
                return false;
            }

            if (!selected.Contains(def)) selected.Add(def);
        }

        return true;
    }

    /// <summary>
    /// Normalizes a RID for comparison and filesystem use: lowercases, maps
    /// the <c>mac-</c>/<c>macos-</c> prefix people type by habit to the .NET
    /// <c>osx-</c> prefix, and maps x86_64/aarch64 arch spellings to x64/arm64.
    /// Multi-segment RIDs (e.g. linux-musl-x64) keep their middle segments.
    /// </summary>
    public static string NormalizeRid(string rid)
    {
        var parts = rid.Trim().ToLowerInvariant()
            .Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return rid.Trim();

        if (parts[0] is "mac" or "macos") parts[0] = "osx";

        var last = parts.Length - 1;
        if (parts[last] == "x86_64") parts[last] = "x64";
        else if (parts[last] == "aarch64") parts[last] = "arm64";

        return string.Join('-', parts);
    }

    static string NormalizeArch(string architecture)
        => architecture.Trim().ToLowerInvariant() switch
        {
            "x86_64" => "x64",
            "arm64" => "arm64",
            var other => other,
        };

    // ── Godot discovery ─────────────────────────────────────────────────

    /// <summary>
    /// Finds the Godot executable: explicit <c>--godot</c> path first, then
    /// <c>$GODOT</c>, then <c>godot</c>/<c>godot_mono</c> on PATH. Sets
    /// <paramref name="error"/> when an explicit path was given but missing.
    /// </summary>
    public static string? FindGodot(string? explicitPath, out string? error)
    {
        error = null;

        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (File.Exists(explicitPath)) return Path.GetFullPath(explicitPath);
            error = $"--godot path does not exist: {explicitPath}";
            return null;
        }

        var env = Environment.GetEnvironmentVariable("GODOT");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return Path.GetFullPath(env);

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var names = new[] { "godot", "godot_mono", "Godot", "Godot_mono" };
        var extensions = OperatingSystem.IsWindows()
            ? new[] { ".exe", ".cmd", ".bat", "" }
            : new[] { "" };

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                foreach (var ext in extensions)
                {
                    var candidate = Path.Combine(dir.Trim('"'), name + ext);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }

        return null;
    }

    // ── Godot preset discovery ──────────────────────────────────────────

    /// <summary>
    /// Parses <c>export_presets.cfg</c> next to the Godot project and maps
    /// every desktop preset to the RID it can fill. Parsing (rather than a
    /// hardcoded table) means a preset added in the Godot editor - a macOS
    /// preset included - becomes buildable from sync with no SDK change.
    /// Android/Web presets have no RID and are skipped.
    /// </summary>
    public static List<GodotPreset> ParseGodotPresets(string godotProjectDir)
    {
        var presets = new List<GodotPreset>();
        var cfgPath = Path.Combine(godotProjectDir, "export_presets.cfg");
        if (!File.Exists(cfgPath)) return presets;

        string? name = null;
        string? platform = null;
        string? architecture = null;
        var inPreset = false;
        var inOptions = false;

        void Flush()
        {
            if (name != null && platform != null && architecture != null
                && TryMapGodotPreset(platform, architecture, out var rid, out var exportName, out var executable))
            {
                presets.Add(new GodotPreset
                {
                    Name = name,
                    Platform = platform,
                    Architecture = architecture,
                    Rid = rid,
                    ExportName = exportName,
                    Executable = executable,
                });
            }
            name = null;
            platform = null;
            architecture = null;
        }

        foreach (var rawLine in File.ReadAllLines(cfgPath))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('['))
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^\[preset\.\d+\]$"))
                {
                    Flush();
                    inPreset = true;
                    inOptions = false;
                }
                else if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^\[preset\.\d+\.options\]$"))
                {
                    inOptions = true;
                }
                else
                {
                    Flush();
                    inPreset = false;
                    inOptions = false;
                }
                continue;
            }

            if (!inPreset && !inOptions) continue;

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = Unquote(line[(eq + 1)..].Trim());

            if (inOptions)
            {
                if (key == "binary_format/architecture") architecture = value;
            }
            else if (key == "name") name = value;
            else if (key == "platform") platform = value;
        }
        Flush();

        return presets;
    }

    static string Unquote(string value)
        => value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? value[1..^1]
            : value;

    static bool TryMapGodotPreset(string platform, string architecture, out string rid, out string exportName, out string executable)
    {
        rid = "";
        exportName = "";
        executable = "";

        // Product name used by every existing NovaV2 slot and preset.
        const string product = "NovaV2";

        var prefix = platform switch
        {
            "Windows Desktop" => "win",
            "Linux" => "linux",
            "macOS" => "osx",
            _ => null,
        };
        if (prefix == null) return false;

        var arch = NormalizeArch(architecture);
        if (arch is not ("x64" or "arm64")) return false;

        rid = $"{prefix}-{arch}";
        if (prefix == "win")
        {
            exportName = product + ".exe";
        }
        else if (prefix == "linux")
        {
            // Godot's Linux naming: the architecture suffix, not the RID arch.
            exportName = product + "." + (arch == "x64" ? "x86_64" : "arm64");
        }
        else
        {
            exportName = product + ".app";
        }
        executable = prefix == "osx"
            ? $"{exportName}/Contents/MacOS/{product}"
            : exportName;
        return true;
    }

    // ── planning ────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves renderer defs x RIDs into build plans, validating project
    /// presence, Godot availability and NovaV2 preset coverage up front so a
    /// doomed request fails before the (slow) package pack starts.
    /// </summary>
    public static bool TryBuildPlans(
        string monorepoDir,
        IReadOnlyList<RendererDef> defs,
        IReadOnlyList<string> rids,
        string? godotExe,
        out List<RendererPlan> plans,
        out string? error)
    {
        plans = new List<RendererPlan>();
        error = null;

        foreach (var def in defs)
        {
            var projectPath = Path.GetFullPath(Path.Combine(monorepoDir, def.ProjectPath));
            if (!File.Exists(projectPath))
            {
                error = $"renderer '{def.Id}' project not found: {projectPath}. " +
                        "Run sync against a V12-Monorepo checkout (--monorepo <path>).";
                plans = new List<RendererPlan>();
                return false;
            }

            if (def.BuildKind == RendererBuildKind.GodotExport)
            {
                if (godotExe == null)
                {
                    error = $"renderer '{def.Id}' needs Godot to export, but no Godot executable was found. " +
                            "Pass --godot <exe>, set the GODOT environment variable, or put godot on PATH.";
                    plans = new List<RendererPlan>();
                    return false;
                }

                var projectDir = Path.GetDirectoryName(projectPath)!;
                var presets = ParseGodotPresets(projectDir);

                foreach (var rid in rids)
                {
                    var preset = presets.FirstOrDefault(p =>
                        string.Equals(p.Rid, rid, StringComparison.OrdinalIgnoreCase));
                    if (preset == null)
                    {
                        var available = presets.Count == 0
                            ? "(no desktop presets in export_presets.cfg)"
                            : string.Join(", ", presets.Select(p => $"{p.Rid} (preset \"{p.Name}\")"));
                        error = $"renderer '{def.Id}' has no export preset for RID '{rid}'. Available: {available}. " +
                                "Add the preset in the Godot editor (export_presets.cfg) or pick another RID.";
                        plans = new List<RendererPlan>();
                        return false;
                    }

                    plans.Add(new RendererPlan
                    {
                        Def = def,
                        Rid = rid,
                        ProjectPath = projectPath,
                        DestDir = Purr.RendererDir(def.Id, rid),
                        ExecutableName = preset.ExportName,
                        Preset = preset,
                    });
                }
            }
            else
            {
                var assemblyName = Path.GetFileNameWithoutExtension(projectPath);
                foreach (var rid in rids)
                {
                    plans.Add(new RendererPlan
                    {
                        Def = def,
                        Rid = rid,
                        ProjectPath = projectPath,
                        DestDir = Purr.RendererDir(def.Id, rid),
                        ExecutableName = rid.StartsWith("win-", StringComparison.OrdinalIgnoreCase)
                            ? assemblyName + ".exe"
                            : assemblyName,
                    });
                }
            }
        }

        return true;
    }

    public static void PrintPlans(IReadOnlyList<RendererPlan> plans, string? godotExe, string configuration)
    {
        ConOut.WriteLine($"[sync] Renderers to build ({plans.Count}):");
        foreach (var plan in plans)
        {
            var detail = plan.Preset != null
                ? $"preset \"{plan.Preset.Name}\""
                : plan.Def.ProjectPath;
            ConOut.WriteLine(
                $"  {plan.Def.Id} [{plan.Rid}] {detail} ({configuration}) -> {plan.DestDir}");
        }

        if (plans.Any(p => p.Preset != null))
        {
            ConOut.WriteLine($"[sync] Godot: {godotExe ?? "(not found)"}");
        }
    }

    // ── building ────────────────────────────────────────────────────────

    /// <summary>
    /// Builds every plan into its renderer slot. Returns the list of
    /// failures (empty on full success). With <paramref name="force"/> a
    /// failure does not stop the remaining builds, but the returned list
    /// still reports it so the caller can exit nonzero.
    /// </summary>
    public static List<string> BuildAll(
        IReadOnlyList<RendererPlan> plans,
        string version,
        string packagesDir,
        string configuration,
        string? godotExe,
        IReadOnlyList<string> msbuildProperties,
        bool verbose,
        bool force)
    {
        var failures = new List<string>();

        foreach (var plan in plans)
        {
            try
            {
                ConOut.WriteLine($"[sync] Building renderer {plan.Def.Id} [{plan.Rid}] ({plan.Def.KindName})...");
                if (plan.Def.BuildKind == RendererBuildKind.GodotExport)
                    BuildGodotRenderer(plan, version, packagesDir, configuration, godotExe, msbuildProperties);
                else
                    BuildDotNetRenderer(plan, version, configuration, verbose, msbuildProperties);

                ConOut.WriteLine($"[sync] Renderer ready: {plan.Def.Id} [{plan.Rid}] -> {plan.DestDir}");
            }
            catch (Exception ex)
            {
                var message = $"{plan.Def.Id} [{plan.Rid}]: {ex.Message}";
                failures.Add(message);
                ConOut.WriteError($"[sync] Renderer build failed: {message}");
                if (!force) break;
            }
        }

        return failures;
    }

    /// <summary>
    /// Native port of <c>tools/build-renderers.ps1</c> for one renderer/RID:
    /// single-file self-contained <c>dotnet publish</c> into a staging
    /// folder, pdb strip, replace the slot, write renderer.json.
    /// </summary>
    static void BuildDotNetRenderer(RendererPlan plan, string version, string configuration, bool verbose, IReadOnlyList<string> msbuildProperties)
    {
        var stagingRoot = Path.Combine(Path.GetTempPath(), "v12-renderers");
        var stage = Path.Combine(stagingRoot, $"{plan.Def.Id}-{plan.Rid}");
        if (Directory.Exists(stage)) Directory.Delete(stage, true);
        Directory.CreateDirectory(stage);

        try
        {
            // Minimal keeps restore/build progress visible while the SDK streams
            // the child output; quiet printed nothing until the publish ended.
            var verbosity = verbose ? "normal" : "minimal";
            var extraProps = msbuildProperties.Count == 0
                ? ""
                : string.Join(" ", msbuildProperties.Select(FormatMsBuildProperty)) + " ";
            var publishArgs =
                $"publish \"{plan.ProjectPath}\" -c {configuration} -r {plan.Rid} -o \"{stage}\" " +
                "--self-contained true " +
                $"-p:Version={version} " +
                "-p:PublishSingleFile=true " +
                "-p:IncludeNativeLibrariesForSelfExtract=true " +
                "-p:EnableCompressionInSingleFile=true " +
                "-p:PublishTrimmed=false " +
                "-p:DebugType=None " +
                "-p:DebugSymbols=false " +
                "-p:AllowedReferenceRelatedFileExtensions=none " +
                extraProps +
                $"-v {verbosity} --nologo";

            ConOut.WriteLine($"[sync]   dotnet publish {Path.GetFileName(plan.ProjectPath)} ({plan.Rid}, {configuration})...");
            var exit = PwshUtil.RunProcess("dotnet", publishArgs, Path.GetDirectoryName(plan.ProjectPath)!);
            if (exit != 0)
                throw new InvalidOperationException($"dotnet publish failed for {plan.ProjectPath} ({plan.Rid}, exit {exit})");
            ConOut.WriteLine($"[sync]   publish exit {exit}, staging {stage}");

            var builtExe = Path.Combine(stage, plan.ExecutableName);
            if (!File.Exists(builtExe))
                throw new InvalidOperationException($"expected executable not found: {builtExe}");

            foreach (var pdb in Directory.GetFiles(stage, "*.pdb", SearchOption.TopDirectoryOnly))
                File.Delete(pdb);

            if (Directory.Exists(plan.DestDir)) Directory.Delete(plan.DestDir, true);
            Directory.CreateDirectory(plan.DestDir);
            CopyDirectoryContents(stage, plan.DestDir);
            ConOut.WriteLine($"[sync]   copied distribution to {plan.DestDir}");
        }
        finally
        {
            try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
        }

        WriteRendererJson(plan, version, "dotnet-singlefile", singleFile: true);
    }

    /// <summary>
    /// Native port of <c>tools/install-novav2-renderer.ps1</c> for one RID:
    /// Godot headless export into the slot, <c>*.tmp</c> prune, renderer.json,
    /// then fill any Finite.V12.* assemblies the export lacks from the
    /// just-packed feed and verify they are all present.
    /// </summary>
    static void BuildGodotRenderer(RendererPlan plan, string version, string packagesDir, string configuration, string? godotExe, IReadOnlyList<string> msbuildProperties)
    {
        if (godotExe == null)
            throw new InvalidOperationException("no Godot executable found (pass --godot, set GODOT, or put godot on PATH)");
        var preset = plan.Preset
            ?? throw new InvalidOperationException($"renderer '{plan.Def.Id}' plan has no export preset");

        var projectDir = Path.GetDirectoryName(plan.ProjectPath)!;
        Directory.CreateDirectory(plan.DestDir);

        var exportPath = Path.Combine(plan.DestDir, preset.ExportName);
        var exportKind = string.Equals(configuration, "Debug", StringComparison.OrdinalIgnoreCase)
            ? "debug"
            : "release";
        var godotArgs =
            $"--headless --path \"{projectDir}\" --export-{exportKind} \"{preset.Name}\" \"{exportPath}\"";

        ConOut.WriteLine($"[sync] Godot export {plan.Def.Id} [{plan.Rid}] preset \"{preset.Name}\" ({configuration})...");
        ConOut.WriteLine($"[sync]   Godot: {godotExe}");
        ConOut.WriteLine($"[sync]   export path: {exportPath}");
        // Godot builds the C# project itself, so -p: properties cannot be
        // passed on its command line. MSBuild imports environment variables
        // as properties, and the root Directory.Build.props reads V12Tracy
        // from the environment, so hand the properties over that way.
        Dictionary<string, string>? godotEnv = null;
        foreach (var property in msbuildProperties)
        {
            var eq = property.IndexOf('=');
            if (eq <= 0) continue;
            godotEnv ??= new Dictionary<string, string>();
            godotEnv[property[..eq]] = property[(eq + 1)..];
        }
        var exit = PwshUtil.RunProcess(godotExe, godotArgs, projectDir, godotEnv);
        ConOut.WriteLine($"[sync]   Godot export exit {exit}");

        var produced = plan.ExecutableName.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            ? Directory.Exists(exportPath)
            : File.Exists(exportPath);
        if (!produced)
            throw new InvalidOperationException(
                $"Godot export did not produce the expected host: {exportPath} (exit {exit}). " +
                "Check the export templates for this platform are installed.");
        if (exit != 0)
        {
            // Godot can return nonzero for warnings after a complete export;
            // the produced host is the authority (mirrors the install script).
            ConOut.WriteError($"[sync] Warning: Godot export returned exit code {exit}, but {exportPath} exists; continuing.");
        }

        // Godot can leave a full-size .tmp beside the host when an export is
        // interrupted. It is not part of the distribution.
        foreach (var tmp in Directory.GetFiles(plan.DestDir, "*.tmp", SearchOption.TopDirectoryOnly))
        {
            try { File.Delete(tmp); } catch { }
        }

        WriteRendererJson(plan, version, "godot-export", singleFile: false);

        var (installed, skipped) = FillMissingPackageAssemblies(plan.DestDir, packagesDir, version);
        ConOut.WriteLine(
            $"[sync] {plan.Def.Id} [{plan.Rid}] package assemblies: installed {installed}, skipped {skipped} existing");
    }

    /// <summary>
    /// Formats a <c>Name=Value</c> MSBuild property as a <c>-p:</c> argument,
    /// quoting the value when it contains characters the process argument
    /// splitter would break on.
    /// </summary>
    public static string FormatMsBuildProperty(string property)
    {
        var eq = property.IndexOf('=');
        if (eq <= 0) return $"-p:{property}";

        var name = property[..eq];
        var value = property[(eq + 1)..];
        return value.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0
            ? $"-p:{name}=\"{value.Replace("\"", "\\\"")}\""
            : $"-p:{name}={value}";
    }

    // ── renderer.json ───────────────────────────────────────────────────

    /// <summary>
    /// Writes (or updates) renderer.json in the slot. Existing unknown
    /// fields are preserved, matching the install script's write-if-missing
    /// behaviour for hand-edited slots while keeping version/RID current.
    /// </summary>
    static void WriteRendererJson(RendererPlan plan, string version, string distribution, bool singleFile)
    {
        Directory.CreateDirectory(plan.DestDir);
        var path = Path.Combine(plan.DestDir, "renderer.json");

        JsonObject config;
        try
        {
            config = File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch
        {
            config = new JsonObject();
        }

        config["schemaVersion"] = JsonValue.Create(1);
        config["id"] = plan.Def.Id;
        config["name"] = plan.Def.Name;
        config["version"] = version;
        config["kind"] = plan.Def.KindName;
        config["distribution"] = distribution;
        config["singleFile"] = JsonValue.Create(singleFile);
        config["runtimeIdentifier"] = plan.Rid;
        config["selfContained"] = JsonValue.Create(true);
        config["executable"] = plan.Preset?.Executable ?? plan.ExecutableName;
        if (config["arguments"] == null) config["arguments"] = new JsonArray();
        config["sourceProject"] = plan.Def.ProjectPath;
        config["publishedAtUtc"] = DateTime.UtcNow.ToString("o");
        config["gamePakMode"] = plan.Def.GamePakMode;

        var json = config.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json, new UTF8Encoding(false));
        ConOut.WriteLine($"[sync]   renderer.json -> {path}");
    }

    // ── package fill (port of tools/install-v12-packages.ps1) ──────────

    static readonly string[] PreferredTfms = { "net10.0", "net9.0", "net8.0", "netstandard2.1", "netstandard2.0" };

    /// <summary>
    /// Copies every Finite.V12.* assembly from the freshly packed feed into
    /// each managed folder of the slot (the folders holding NovaV2.Host.dll /
    /// V12.dll), but only when missing, so a fresh export is never downgraded.
    /// Verifies afterwards that every package assembly is present in every
    /// managed folder. Returns (installed, skipped-existing) counts.
    /// </summary>
    static (int Installed, int Skipped) FillMissingPackageAssemblies(string destDir, string packagesDir, string version)
    {
        var managedDirs = FindManagedDirs(destDir);
        if (managedDirs.Count == 0)
            throw new InvalidOperationException(
                $"no managed host folder found under {destDir} (looked for NovaV2.Host.dll / V12.dll)");

        if (!Directory.Exists(packagesDir))
            throw new InvalidOperationException($"package feed not found: {packagesDir}. Run sync packing first.");

        var suffix = $".{version}.nupkg";
        var packages = Directory.GetFiles(packagesDir, "Finite.V12*.nupkg")
            .Where(f =>
            {
                var name = Path.GetFileName(f);
                return name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    && !name.StartsWith("Finite.V12.Sdk.", StringComparison.OrdinalIgnoreCase)
                    && !name.StartsWith("Finite.V12.MCP", StringComparison.OrdinalIgnoreCase)
                    && !name.StartsWith("Finite.V12.Editor.", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (packages.Length == 0)
            throw new InvalidOperationException($"no Finite.V12.* packages for version {version} in {packagesDir}");

        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installed = 0;
        var skipped = 0;

        foreach (var package in packages)
        {
            using var zip = ZipFile.OpenRead(package);
            var tfm = ChooseTfm(zip);
            if (tfm == null) continue;

            foreach (var entry in zip.Entries)
            {
                var fullName = entry.FullName.Replace('\\', '/');
                if (!fullName.StartsWith($"lib/{tfm}/", StringComparison.OrdinalIgnoreCase)) continue;
                if (!fullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;

                var fileName = Path.GetFileName(fullName);
                if (fileName.Length == 0) continue;
                expected.Add(fileName);

                foreach (var dir in managedDirs)
                {
                    var dest = Path.Combine(dir, fileName);
                    if (File.Exists(dest))
                    {
                        skipped++;
                        continue;
                    }

                    CopyZipEntry(entry, dest);
                    installed++;
                    CopySiblingPdb(zip, tfm, fullName[..^4] + ".pdb", dir);
                }
            }
        }

        var missing = new List<string>();
        foreach (var dir in managedDirs)
        {
            foreach (var name in expected)
            {
                if (!File.Exists(Path.Combine(dir, name)))
                    missing.Add($"{name} in {dir}");
            }
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "the exported host is missing V12 package assemblies after the fill: "
                + string.Join(", ", missing.Take(10))
                + (missing.Count > 10 ? $", and {missing.Count - 10} more" : "")
                + ". Re-run sync, or rebuild the host with tools/install-novav2-renderer.ps1.");
        }

        return (installed, skipped);
    }

    static List<string> FindManagedDirs(string destDir)
    {
        var dirs = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var marker in new[] { "NovaV2.Host.dll", "V12.dll" })
        {
            foreach (var file in Directory.EnumerateFiles(destDir, marker, SearchOption.AllDirectories))
            {
                var dir = Path.GetDirectoryName(file);
                if (dir != null) dirs.Add(dir);
            }
        }

        return dirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static string? ChooseTfm(ZipArchive zip)
    {
        var tfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var parts = entry.FullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 && string.Equals(parts[0], "lib", StringComparison.OrdinalIgnoreCase))
                tfms.Add(parts[1]);
        }

        foreach (var preferred in PreferredTfms)
        {
            if (tfms.Contains(preferred)) return preferred;
        }

        return tfms.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    }

    static void CopyZipEntry(ZipArchiveEntry entry, string dest)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        using var source = entry.Open();
        using var target = File.Create(dest);
        source.CopyTo(target);
    }

    static void CopySiblingPdb(ZipArchive zip, string tfm, string pdbPath, string destDir)
    {
        var entry = zip.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/'), pdbPath, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return;

        var dest = Path.Combine(destDir, Path.GetFileName(pdbPath));
        if (!File.Exists(dest)) CopyZipEntry(entry, dest);
    }

    static void CopyDirectoryContents(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var dir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, dir)));

        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }
}
