using V12.Pak;

namespace V12.Sdk;

/// <summary>Packs a game directory into a .v12pak archive (tar.gz with manifest.json).</summary>
public static class V12PakPackager
{
    /// <summary>
    /// Pack a game directory into a .v12pak file. Uses the directory's own
    /// <c>manifest.json</c> when present, otherwise generates one by scanning
    /// the layout (worlds/, assets/, paks/, scripts/).
    /// </summary>
    /// <param name="splitBytes">
    /// Split the archive into numbered parts of at most this many bytes. Zero
    /// writes a single <paramref name="outputPath"/>.
    /// </param>
    public static V12PakBuildResult PackGame(string gameDir, string outputPath, long splitBytes = 0)
        => V12PakBuilder.Build(gameDir, outputPath, splitBytes);

    /// <summary>Pack a game directory using exactly the supplied manifest.</summary>
    public static V12PakBuildResult PackGame(
        string gameDir,
        string outputPath,
        V12PakManifest manifest,
        long splitBytes = 0)
        => V12PakBuilder.Build(gameDir, outputPath, manifest, splitBytes);

    /// <summary>Pack a game directory using the manifest at <paramref name="manifestPath"/>.</summary>
    public static V12PakBuildResult PackGame(
        string gameDir,
        string outputPath,
        string manifestPath,
        long splitBytes = 0)
        => V12PakBuilder.Build(gameDir, outputPath, manifestPath, splitBytes);
}
