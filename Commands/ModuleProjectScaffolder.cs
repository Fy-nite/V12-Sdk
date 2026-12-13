namespace V12.Sdk.Commands;

/// <summary>
/// Scaffolds a V12 module: a class library implementing <c>IV12Module</c> that
/// a host loads into the running game with <c>--modules</c> / <c>--module</c>.
/// The bundled template is a working example that adds a screen-space button
/// to the live <c>GameRoot</c> (see <c>IV12Module.Start</c>).
/// </summary>
static class ModuleProjectScaffolder
{
    public static int Create(string name, string outputDir)
    {
        if (Directory.Exists(outputDir))
        {
            ConOut.WriteError($"Error: directory '{outputDir}' already exists.");
            return 1;
        }

        var template = TemplateScaffolder.Find("module");
        if (!Directory.Exists(template))
        {
            ConOut.WriteError($"Error: module template not found at '{template}'.");
            return 1;
        }

        var identifier = TemplateScaffolder.ToIdentifier(name);
        var className = identifier.EndsWith("Module", StringComparison.OrdinalIgnoreCase)
            ? identifier
            : identifier + "Module";
        var version = Purr.ReadV12Version() ?? "1.0.0";
        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["{name}"] = name,
            ["{identifier}"] = identifier,
            ["{class-name}"] = className,
            ["{name-to-lower}"] = identifier.ToLowerInvariant(),
            ["{v12-version}"] = version,
        };

        TemplateScaffolder.Copy(template, outputDir, replacements);
        Purr.EnsureNuGetConfig(outputDir);

        TemplateScaffolder.WriteReadme(Path.Combine(outputDir, "README.md"), $$"""
        # {{name}}

        A V12 module built with the .NET SDK. A module is a class library the
        host loads into the **running** game (`--modules` / `--module`) with
        full process privileges - there is no sandbox. It receives the live
        `GameRoot` in `IV12Module.Start`, so it can register services, draw
        overlays, expose tools or patch behaviour.

        The bundled example adds a clickable screen-space button (top-left)
        to the persistent world and logs every click. Start there and replace
        the click handler.

        ## Quick Start

        1. `dotnet build -c Release`
        2. Copy `bin/Release/net10.0/{{identifier}}.Module.dll` into the
           game's `modules/` folder (next to its executable)
        3. Launch the game with `--modules`, or one file with
           `--module modules/{{identifier}}.Module.dll`. On NovaV2 the user
           args go after `--`: `NovaV2 --xr-mode off -- --modules`
        4. `--no-modules` disables module loading entirely.

        Modules are not unloadable and do not hot-reload: restart the game to
        pick up a new build.

        ## Layout

        - `{{identifier}}.Module.csproj` - class library referencing `Finite.V12`
          from the Purr feed (`~/.purr/packages`)
        - `{{className}}.cs` - the `IV12Module` example (screen button)
        - `Directory.Build.props` - imports the Purr SDK properties

        ## Engine

        This project references `Finite.V12` from the Purr feed
        (`~/.purr/packages`). The version and feed are defined in
        `~/.purr/sdk/V12.props`, written by `vcsdk sync`.

        Run `vcsdk sync` once if the package feed is missing.

        Notes on the example:

        - The button is `V12.Components.UI.ButtonComponent`. The legacy
          `V12.Components.ButtonComponent` is the raycast-interact button.
        - The canvas is added to `PersistentWorld`, which is captured every
          frame and survives scene switches; `SelectedWorld` may be null at
          `Start()` time.
        - The button only draws when the host provides a Paper UI source
          (NovaV2 / `V12.Runtime` do; a headless host does not render UI).
        """);

        if (!File.Exists(Purr.V12PropsPath) || !Purr.HasPackagesFeed)
        {
            ConOut.WriteError(
                "[V12.Sdk] Warning: V12 is not installed in Purr yet. " +
                "Run 'vcsdk sync' before building this project.");
        }

        ConOut.WriteLine($"Created V12 module '{name}' at '{outputDir}'");
        ConOut.WriteLine($"  {identifier}.Module.csproj - module class library (Finite.V12)");
        ConOut.WriteLine($"  {className}.cs - IV12Module example (screen-space button)");
        ConOut.WriteLine($"  Directory.Build.props - imports ~/.purr/sdk/V12.props");
        ConOut.WriteLine();
        ConOut.WriteLine("Next steps:");
        ConOut.WriteLine($"  cd \"{outputDir}\"");
        ConOut.WriteLine("  dotnet build -c Release");
        ConOut.WriteLine("  Copy bin/Release/net10.0/" + identifier + ".Module.dll into <game>/modules/,");
        ConOut.WriteLine("  then launch the game with --modules (NovaV2: -- --modules).");
        return 0;
    }
}
