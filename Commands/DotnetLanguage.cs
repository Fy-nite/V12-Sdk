namespace V12.Sdk.Commands;

/// <summary>
/// A .NET language the SDK can scaffold and pack. Every entry ends up in MSBuild,
/// so <c>vcsdk pack</c> only needs the project extension: publishing is
/// language-agnostic. Compiled source is the only difference, and only C# can
/// additionally be compiled at load time by the renderer's Roslyn pipeline
/// (<c>--live-scripts</c>).
/// </summary>
sealed class DotnetLanguage
{
    private DotnetLanguage(
        string id,
        string displayName,
        string templateName,
        string projectExtension,
        string sourceExtension,
        bool supportsLiveScripts,
        params string[] aliases)
    {
        Id = id;
        DisplayName = displayName;
        TemplateName = templateName;
        ProjectExtension = projectExtension;
        SourceExtension = sourceExtension;
        SupportsLiveScripts = supportsLiveScripts;
        Aliases = aliases;
    }

    /// <summary>Short token used on the command line, e.g. <c>vb</c>.</summary>
    public string Id { get; }

    /// <summary>Human-facing name, e.g. <c>Visual Basic</c>.</summary>
    public string DisplayName { get; }

    /// <summary>Bundled template directory under <c>templates/</c>.</summary>
    public string TemplateName { get; }

    /// <summary>Project file extension, e.g. <c>.vbproj</c>.</summary>
    public string ProjectExtension { get; }

    /// <summary>Source file extension, e.g. <c>.vb</c>.</summary>
    public string SourceExtension { get; }

    /// <summary>
    /// True when the renderer's load-time Roslyn compiler can compile sources in
    /// this language. Only C# has a compiler shipped with the engine today.
    /// </summary>
    public bool SupportsLiveScripts { get; }

    private string[] Aliases { get; }

    public static readonly DotnetLanguage CSharp = new(
        "cs", "C#", "net", ".csproj", ".cs", supportsLiveScripts: true,
        "csharp", "c#");

    public static readonly DotnetLanguage VisualBasic = new(
        "vb", "Visual Basic", "net-vb", ".vbproj", ".vb", supportsLiveScripts: false,
        "vbnet", "vb.net", "visualbasic", "visual-basic", "visual basic");

    public static readonly DotnetLanguage FSharp = new(
        "fs", "F#", "net-fs", ".fsproj", ".fs", supportsLiveScripts: false,
        "fsharp", "f#");

    public static readonly DotnetLanguage GSharp = new(
        "gs", "G#", "net-gs", ".gsproj", ".gs", supportsLiveScripts: false,
        "gsharp", "g#");

    public static IReadOnlyList<DotnetLanguage> All { get; } =
        new[] { CSharp, VisualBasic, FSharp, GSharp };

    /// <summary>Comma-separated language ids for help and error text.</summary>
    public static string SupportedTokens => string.Join(", ", All.Select(language => language.Id));

    /// <summary>Comma-separated project extensions for help and error text.</summary>
    public static string ProjectExtensions =>
        string.Join(", ", All.Select(language => language.ProjectExtension));

    public static bool TryParse(string? token, out DotnetLanguage language)
    {
        language = CSharp;
        if (string.IsNullOrWhiteSpace(token)) return false;

        var wanted = token.Trim();
        foreach (var candidate in All)
        {
            if (candidate.Id.Equals(wanted, StringComparison.OrdinalIgnoreCase)
                || candidate.Aliases.Any(alias => alias.Equals(wanted, StringComparison.OrdinalIgnoreCase)))
            {
                language = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>The language a project file belongs to. Unknown files are treated as C#.</summary>
    public static DotnetLanguage FromProjectPath(string projectPath)
    {
        var extension = Path.GetExtension(projectPath);
        return All.FirstOrDefault(language =>
                   language.ProjectExtension.Equals(extension, StringComparison.OrdinalIgnoreCase))
               ?? CSharp;
    }

    /// <summary>True for a project file this SDK can publish and pack.</summary>
    public static bool IsProjectFile(string path)
        => All.Any(language =>
            language.ProjectExtension.Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));

    /// <summary>True for a compiled source file, whatever the language.</summary>
    public static bool IsSourceFile(string path)
        => All.Any(language =>
            language.SourceExtension.Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));

    /// <summary>Every project file in a directory, in language order.</summary>
    public static string[] FindProjectFiles(string directory)
        => All.SelectMany(language =>
                Directory.GetFiles(directory, "*" + language.ProjectExtension, SearchOption.TopDirectoryOnly))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
