namespace V12.Sdk.Commands;

/// <summary>
/// Scaffolds a renderer library that targets the backend-free
/// <c>V12.Rendering.IRenderer</c> contract. The library is meant to be copied
/// into an existing host (MonoGame, NovaV2, ...) or paired with a small loader
/// project next to it.
/// </summary>
static class RendererProjectScaffolder
{
    private static readonly HashSet<string> Backends = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "monogame", "godot",
    };

    public static int Create(string name, string outputDir, string backend, string? id, string? version)
    {
        backend = backend.ToLowerInvariant();
        if (!Backends.Contains(backend))
        {
            ConOut.WriteError(
                $"Error: unknown renderer backend '{backend}'. Expected one of: none, monogame, godot.");
            return 1;
        }

        if (Directory.Exists(outputDir))
        {
            ConOut.WriteError($"Error: directory '{outputDir}' already exists.");
            return 1;
        }

        var template = TemplateScaffolder.Find(Path.Combine("renderer", backend));
        if (!Directory.Exists(template))
        {
            ConOut.WriteError($"Error: renderer template '{backend}' not found at '{template}'.");
            return 1;
        }

        var identifier = TemplateScaffolder.ToIdentifier(name);
        var className = identifier.EndsWith("Renderer", StringComparison.OrdinalIgnoreCase)
            ? identifier
            : identifier + "Renderer";
        var rendererId = string.IsNullOrWhiteSpace(id)
            ? identifier.ToLowerInvariant()
            : id.Trim().ToLowerInvariant();
        var engineVersion = string.IsNullOrWhiteSpace(version)
            ? Purr.ReadV12Version() ?? "1.0.0"
            : version.Trim();
        var hostRid = Purr.HostRuntimeIdentifier;

        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["{name}"] = name,
            ["{identifier}"] = identifier,
            ["{class-name}"] = className,
            ["{name-to-lower}"] = identifier.ToLowerInvariant(),
            ["{id}"] = rendererId,
            ["{v12-version}"] = engineVersion,
            ["{backend}"] = backend,
            ["{rid}"] = hostRid,
            ["{host-exe-suffix}"] = OperatingSystem.IsWindows() ? ".exe" : "",
            ["{now}"] = DateTime.UtcNow.ToString("O"),
        };

        TemplateScaffolder.Copy(template, outputDir, replacements);
        Purr.EnsureNuGetConfig(outputDir);

        var rendererClass = className;
        var distribution = backend == "godot" ? "godot-export" : "dotnet-singlefile";
        var singleFile = backend == "godot" ? "false" : "true";

        TemplateScaffolder.WriteReadme(Path.Combine(outputDir, "README.md"), $$"""
        # {{name}}

        A V12 renderer library targeting the backend-free `V12.Rendering.IRenderer`
        contract (`Submit(RenderFrameLease)`). The backend is `{{backend}}`.

        ## Layout

        - `{{identifier}}.Renderer.csproj` - class library
        - `{{rendererClass}}.cs` - renderer skeleton
        - `renderer.json` - install metadata for `vcsdk pack -r {{rendererId}}`
        - `Directory.Build.props` - imports the Purr SDK properties

        ## Wiring it into a host

        This folder is the **renderer library**. It must reference
        `Finite.V12.Rendering` and its backend SDK only. It must not reference
        `Finite.V12` just to reach `GameRoot`, `World`, components or the service
        registry.

        Either copy this folder into an existing engine host (for example
        `V12.Monogame/` or `NovaV2/`) and add a `ProjectReference`, or create a
        separate host project next to it. The host project, not this library,
        owns `GameRoot` and composes the frame pipeline:

        ```csharp
        var host = new HostRuntime(root, new HostRuntimeOptions { /* UI/audio */ });
        var frameHost = new FrameHost(root, host, renderer, new FrameHostOptions
        {
            TextureLoader = path => MyTextureLoader.Load(path, assetSource),
            EnvironmentProvider = () => RenderEnvironmentCapture.Capture(root),
        });
        root.RenderPipeline = frameHost;

        while (running)
            root.V12Tick(deltaTime);
        ```

        `FrameHost` and `HostRuntime` live in `Finite.V12.Runtime` and are
        host-side. The renderer receives only `RenderFrameLease` data.

        If the backend needs to open assets, take an `IRenderAssetSource` from
        the host and call `Resolve`/`TryReadAllBytes`. Do not use
        `GameRoot.Instance`, `IAssetResolver` or the service registry from the
        renderer project.

        ## Install as a Purr renderer

        The generated `renderer.json` is set for `{{backend}}`
        (`distribution: {{distribution}}`, `singleFile: {{singleFile}}`) and the
        host RID (`{{hostRid}}`). Build the host, publish/export it, then copy
        the distribution to `~/.purr/renderers/{{rendererId}}/{{hostRid}}/` next
        to this `renderer.json`. Add builds for other platforms under their own
        `<rid>/` folders. `vcsdk pack -r {{rendererId}} --runtime {{hostRid}}`
        will then copy it beside a game pak.

        ## Contract rules

        - Read only `RenderFrameLease` data. Do not reference `V12.Components.*`.
        - Ids are the only cross-thread identity.
        - Do not walk the world tree from the renderer.
        - Validate resource handles and device epochs before touching a GPU resource.
        """);

        if (!File.Exists(Purr.V12PropsPath) || !Purr.HasPackagesFeed)
        {
            ConOut.WriteError(
                "[V12.Sdk] Warning: V12 is not installed in Purr yet. " +
                "Run 'vcsdk sync' before building this project.");
        }

        ConOut.WriteLine($"Created V12 renderer '{name}' at '{outputDir}'");
        ConOut.WriteLine($"  {identifier}.Renderer.csproj - renderer library ({backend})");
        ConOut.WriteLine($"  {rendererClass}.cs - IRenderer skeleton");
        ConOut.WriteLine($"  renderer.json - id '{rendererId}' ({hostRid})");
        ConOut.WriteLine();
        ConOut.WriteLine("Next steps:");
        ConOut.WriteLine($"  cd \"{outputDir}\"");
        ConOut.WriteLine("  dotnet build");
        ConOut.WriteLine("  # copy into an existing host, or add a host project next to it");
        return 0;
    }
}
