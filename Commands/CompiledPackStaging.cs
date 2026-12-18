using System.Reflection;

namespace V12.Sdk.Commands;

/// <summary>
/// Stages a built-pak tree that ships compiled code only.
///
/// <c>vcsdk build</c> compiles Contract projects with <c>ccl build</c>, but
/// historically packed the <c>.ct</c> sources and let the host recompile them
/// at load time with its own embedded compiler. That made a built game depend
/// on the host's compiler version matching the SDK's — a stale renderer slot
/// silently broke every script gamepak ("External method … not found") even
/// though the bundle had just compiled fine.
///
/// A built pak now ships:
///   * the single <c>ccl</c> bundle (<c>main.orbt</c>) under <c>scripts/</c>,
///     which the pak loader registers as an <c>ObjektRTGamepak</c>
///     (<c>IV12Gamepak</c>) and loads with no compile step, and
///   * any C# component sources (<c>scripts/**/*.cs</c>) precompiled to a DLL
///     under <c>paks/</c>, which the loader registers exactly like a
///     hand-built gamepak DLL.
///
/// The staging tree is a copy of the game directory with sources removed, so
/// the project tree itself is never modified. Source-mode packing remains the
/// fallback when there is no bundle to ship (library projects, explicit
/// manifests, standalone SDK builds without the bindings assembly).
/// </summary>
static class CompiledPackStaging
{
    private static readonly string[] ExcludedSegments = { ".purr", "bin", "obj", ".git", ".vs" };

    /// <summary>
    /// Creates the staging tree, or returns null to pack <paramref name="gameDir"/>
    /// as-is. <paramref name="error"/> is set only for hard failures the user
    /// must fix (C# compile errors); a null staging with no error is the
    /// deliberate fallback path.
    /// </summary>
    public static string? TryCreateStaging(string gameDir, CtProject proj, string projectName, out string? error)
    {
        error = null;

        string? bundle = FindBundle(gameDir, proj);
        if (bundle == null)
        {
            ConOut.WriteLine("[V12.Sdk] No compiled .orbt bundle found next to the project — packing sources as-is.");
            return null;
        }

        var csFiles = EnumerateCSharpSources(gameDir);
        if (csFiles.Count > 0 && !HasBindings)
        {
            ConOut.WriteLine("[V12.Sdk] C# component sources found but this SDK build has no V12.Bindings to compile them with — packing sources as-is.");
            return null;
        }

        // Both shapes ship: exe bundles (static Main) and lib bundles whose
        // entry contract implements the IV12Gamepack lifecycle. A bundle
        // with neither has nothing for the pak loader to call, so it falls
        // back to packing sources rather than shipping a dead entry.
        if (!InspectBundle(bundle))
        {
            ConOut.WriteLine("[V12.Sdk] Bundle has no gamepak entry (no IV12Gamepack lifecycle type, no static Main) — packing sources as-is.");
            return null;
        }

        string staging = Path.Combine(Path.GetTempPath(), "v12pak-stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyTree(gameDir, staging);

            if (csFiles.Count > 0 && !CompileCSharpComponents(csFiles, projectName, staging, out error))
            {
                Cleanup(staging);
                return null;
            }

            DeleteScriptSources(staging);

            string scriptsDir = Path.Combine(staging, "scripts");
            Directory.CreateDirectory(scriptsDir);
            File.Copy(bundle, Path.Combine(scriptsDir, Path.GetFileName(bundle)));

            ConOut.WriteLine(
                $"[V12.Sdk] Built pak ships compiled code only: {Path.GetFileName(bundle)}" +
                (csFiles.Count > 0 ? " + C# components DLL" : ""));
            return staging;
        }
        catch (Exception ex)
        {
            error = $"Failed to stage the compiled pak: {ex.Message}";
            Cleanup(staging);
            return null;
        }
    }

    /// <summary>Best-effort removal of a staging tree created by <see cref="TryCreateStaging"/>.</summary>
    public static void Cleanup(string stagingDir)
    {
        try
        {
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
        }
        catch
        {
            // Temp staging: a leftover directory is untidy, not fatal.
        }
    }

#if V12_HAS_BINDINGS
    private static bool HasBindings => true;
#else
    private static bool HasBindings => false;
#endif

    /// <summary>
    /// Locates the bundle <c>ccl build</c> produced: the <c>.orbt</c> in the
    /// project's output directory whose stem matches the ctproj <c>Main</c>
    /// file, or the only <c>.orbt</c> there when unambiguous.
    /// </summary>
    private static string? FindBundle(string gameDir, CtProject proj)
    {
        string outputRel = string.IsNullOrWhiteSpace(proj.Output) ? "bin" : proj.Output!;
        string outDir = Path.IsPathRooted(outputRel) ? outputRel : Path.Combine(gameDir, outputRel);
        if (!Directory.Exists(outDir)) return null;

        var bundles = Directory.GetFiles(outDir, "*.orbt")
            .Concat(Directory.GetFiles(outDir, "*.oil"))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (bundles.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(proj.Main))
        {
            string mainStem = Path.GetFileNameWithoutExtension(proj.Main!.Replace('\\', '/'));
            var match = bundles.FirstOrDefault(f =>
                string.Equals(Path.GetFileNameWithoutExtension(f), mainStem, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }

        return bundles.Count == 1 ? bundles[0] : null;
    }

    private static List<string> EnumerateCSharpSources(string gameDir)
    {
        string scriptsDir = Path.Combine(gameDir, "scripts");
        if (!Directory.Exists(scriptsDir)) return new List<string>();

        return Directory.EnumerateFiles(scriptsDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !HasExcludedSegment(Path.GetRelativePath(gameDir, f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool HasExcludedSegment(string relativePath)
    {
        foreach (string segment in relativePath.Replace('\\', '/').Split('/'))
        {
            if (ExcludedSegments.Any(s => string.Equals(s, segment, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static void CopyTree(string sourceDir, string stagingDir)
    {
        Directory.CreateDirectory(stagingDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourceDir, file);
            string[] segments = relative.Replace('\\', '/').Split('/');

            if (HasExcludedSegment(relative)) continue;
            // The editor's top-level build/ output holds previous paks/renderer
            // staging, never content (mirrors V12PakBuilder's pack exclusion).
            if (segments.Length > 1 && segments[0].Equals("build", StringComparison.OrdinalIgnoreCase)) continue;
            // Only dependency paks belong inside a pak; anything else is a
            // previous build artifact.
            if (file.EndsWith(".v12pak", StringComparison.OrdinalIgnoreCase) &&
                !segments[0].Equals("dependencies", StringComparison.OrdinalIgnoreCase))
                continue;

            string target = Path.Combine(stagingDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static void DeleteScriptSources(string stagingDir)
    {
        string scriptsDir = Path.Combine(stagingDir, "scripts");
        if (!Directory.Exists(scriptsDir)) return;

        foreach (string pattern in new[] { "*.ct", "*.cs" })
        {
            foreach (string file in Directory.EnumerateFiles(scriptsDir, pattern, SearchOption.AllDirectories))
                File.Delete(file);
        }
    }

    /// <summary>
    /// Reports which entry the shipped bundle will run (lifecycle
    /// Initialize/OnStart, or the first static Main in bundle order) and
    /// whether it has one at all. Surfacing this at build time beats a
    /// silent no-op at runtime when the entry contract was renamed.
    /// </summary>
    private static bool InspectBundle(string bundle)
    {
#if V12_HAS_BINDINGS
        try
        {
            var runtime = new Contract.Runtime.ContractRuntime();
            var module = runtime.LoadModuleFileAuto(bundle);
            runtime.Inner.LoadModule(module);

            var entry = V12.Bindings.GamepakEntryResolver.Resolve(runtime);
            if (entry == null) return false;

            ConOut.WriteLine($"[V12.Sdk] Bundle entry: {entry.Describe()}");

            if (!entry.IsLifecycle)
            {
                var mains = new List<string>();
                foreach (var type in module.Types)
                {
                    string typeName = module.Resolve(type.NameIndex);
                    if (type.Methods.Any(m => module.Resolve(m.NameIndex) == "Main"))
                        mains.Add(typeName);
                }

                if (mains.Count > 1)
                {
                    ConOut.WriteLine(
                        $"[V12.Sdk] WARNING: the bundle has {mains.Count} Main types ({string.Join(", ", mains.Distinct(StringComparer.OrdinalIgnoreCase))}); " +
                        $"only {entry.Describe()} runs. Keep a Main in one contract only, or merge the entrypoints.");
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            ConOut.WriteLine($"[V12.Sdk] Could not inspect the bundle entry ({ex.Message}); continuing.");
            return true;
        }
#else
        _ = bundle;
        return true;
#endif
    }

    /// <summary>
    /// Compiles the project's C# component sources into
    /// <c>paks/V12CSharp_&lt;project&gt;.dll</c> in the staging tree, using the
    /// same in-process Roslyn compile the host uses for source scripts — at
    /// build time, against the engine assemblies this SDK was built with.
    /// </summary>
    private static bool CompileCSharpComponents(List<string> csFiles, string projectName, string stagingDir, out string? error)
    {
        error = null;
#if V12_HAS_BINDINGS
        string assemblyName = "V12CSharp_" + Sanitize(projectName);
        string outDll = Path.Combine(stagingDir, "paks", assemblyName + ".dll");

        var references = new[]
        {
            typeof(V12.Core.GameRoot).Assembly,
            typeof(V12.Basic.Building.ElementBuilder).Assembly,
            typeof(V12.Bindings.V12Log).Assembly,
        };

        var result = V12.Bindings.CSharpScriptCompiler.CompileFiles(csFiles, assemblyName, outDll, references);
        if (!result.Success)
        {
            error = $"C# component compilation failed:\n{result.ErrorText}";
            return false;
        }

        ConOut.WriteLine($"[V12.Sdk] Compiled {csFiles.Count} C# component source(s) → paks/{assemblyName}.dll");
        return true;
#else
        _ = csFiles;
        _ = projectName;
        _ = stagingDir;
        return false;
#endif
    }

    private static string Sanitize(string name)
    {
        var chars = name.Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '_' ? c : '_').ToArray();
        string sanitized = new string(chars).Trim('.', '_');
        return sanitized.Length == 0 ? "Game" : sanitized;
    }
}
