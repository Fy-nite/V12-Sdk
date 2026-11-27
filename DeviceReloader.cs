using System.Diagnostics;

namespace V12.Sdk;

/// <summary>
/// Pushes a freshly packed <c>.v12pak</c> to an Android or Quest device running
/// a NovaV2 dev build and relaunches it, so a save on the desktop becomes a
/// running build on the headset without remembering the adb choreography.
///
/// The pak lands in a fixed inbox name (<c>dev.v12pak</c>) inside the app's
/// external files directory. The host looks there on launch, loads the archive,
/// and the old process is gone, which is what makes replacing a pak that ships
/// DLLs safe in the first place.
///
/// This is a development convenience: it is best effort, never fails a build,
/// and requires a debuggable/dev-signed build only because the app must be
/// installed, not because of <c>run-as</c>.
/// </summary>
sealed class DeviceReloader
{
    private const string InboxFolder = "v12inbox";
    private const string InboxPakName = "dev.v12pak";

    private readonly string _adb;
    private readonly string _serial;
    private readonly string _package;
    private readonly string _inboxDirectory;

    private DeviceReloader(string adb, string serial, string package, string inboxDirectory)
    {
        _adb = adb;
        _serial = serial;
        _package = package;
        _inboxDirectory = inboxDirectory;
    }

    /// <summary>
    /// Builds a reloader from <c>--reload</c> options, or returns null after
    /// printing why it cannot run. Never throws.
    /// </summary>
    public static DeviceReloader? Create(
        string? package,
        string? device,
        string? inbox,
        string? projectDirectory)
    {
        string adb = FindAdb();
        var probe = Run(adb, "version");
        if (probe.ExitCode != 0)
        {
            ConOut.WriteError(
                "[reload] adb not found. Install the Android platform tools, set " +
                "ANDROID_HOME/ANDROID_SDK_ROOT, or put adb on PATH.");
            return null;
        }

        string? resolvedPackage = package;
        if (string.IsNullOrWhiteSpace(resolvedPackage))
            resolvedPackage = Environment.GetEnvironmentVariable("V12_ANDROID_PACKAGE");
        if (string.IsNullOrWhiteSpace(resolvedPackage))
            resolvedPackage = ReadPackageFromPreset(projectDirectory);

        if (string.IsNullOrWhiteSpace(resolvedPackage) || resolvedPackage.Contains("$genname"))
        {
            ConOut.WriteError(
                "[reload] No Android package id. Pass --package <id>, set " +
                "V12_ANDROID_PACKAGE, or set package/unique_name in export_presets.cfg.");
            return null;
        }

        var connected = ListDevices(adb);
        string? serial = device;

        if (string.IsNullOrWhiteSpace(serial))
        {
            if (connected.Count == 0)
            {
                ConOut.WriteError("[reload] No adb device. Connect the headset and enable USB debugging.");
                return null;
            }
            if (connected.Count > 1)
            {
                ConOut.WriteError(
                    "[reload] More than one device connected ({0}). Pass --device <serial>.",
                    string.Join(", ", connected));
                return null;
            }
            serial = connected[0];
        }
        else if (!connected.Contains(serial))
        {
            ConOut.WriteError(
                "[reload] Device '{0}' is not connected. Connected: {1}.",
                serial, connected.Count == 0 ? "none" : string.Join(", ", connected));
            return null;
        }

        string directory = string.IsNullOrWhiteSpace(inbox)
            ? $"/storage/emulated/0/Android/data/{resolvedPackage}/files/{InboxFolder}"
            : inbox.TrimEnd('/');

        ConOut.WriteLine("[reload] Device {0}, package {1}", serial, resolvedPackage);
        return new DeviceReloader(adb, serial!, resolvedPackage, directory);
    }

    /// <summary>Pushes <paramref name="pakPath"/> and relaunches the app. Returns false on failure.</summary>
    public bool Reload(string pakPath)
    {
        if (!File.Exists(pakPath))
        {
            ConOut.WriteError("[reload] Pak not found: {0}", pakPath);
            return false;
        }

        // A clear error beats monkey's "No activities found to run".
        var installed = Run(_adb, "-s", _serial, "shell", "pm", "path", _package);
        if (installed.ExitCode != 0 || string.IsNullOrWhiteSpace(installed.Output))
        {
            ConOut.WriteError(
                "[reload] '{0}' is not installed on {1}. Export and install the APK once, then " +
                "every --reload replaces only the pak.", _package, _serial);
            return false;
        }

        Run(_adb, "-s", _serial, "shell", "mkdir", "-p", _inboxDirectory);

        string remote = $"{_inboxDirectory}/{InboxPakName}";
        var push = Run(_adb, "-s", _serial, "push", pakPath, remote);
        if (push.ExitCode != 0)
        {
            ConOut.WriteError("[reload] adb push failed: {0}", LastLine(push.Error, push.Output));
            return false;
        }

        // Stop before start so the new process is the one that reads the new
        // pak. Without it the app may be resumed with the old archive loaded.
        Run(_adb, "-s", _serial, "shell", "am", "force-stop", _package);

        var launch = Run(
            _adb, "-s", _serial, "shell", "monkey",
            "-p", _package,
            "-c", "android.intent.category.LAUNCHER",
            "1");

        if (launch.ExitCode != 0)
        {
            ConOut.WriteError("[reload] Launch failed: {0}", LastLine(launch.Error, launch.Output));
            return false;
        }

        ConOut.WriteLine("[{0}] Reloaded {1} on {2}",
            DateTimeOffset.Now.ToString("HH:mm:ss"),
            Path.GetFileName(pakPath),
            _serial);
        return true;
    }

    // ── discovery ───────────────────────────────────────────────────────

    private static string FindAdb()
    {
        foreach (string variable in new[] { "ANDROID_SDK_ROOT", "ANDROID_HOME" })
        {
            string? root = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(root)) continue;

            string candidate = Path.Combine(
                root, "platform-tools", OperatingSystem.IsWindows() ? "adb.exe" : "adb");
            if (File.Exists(candidate)) return candidate;
        }

        return "adb";
    }

    private static List<string> ListDevices(string adb)
    {
        var devices = new List<string>();
        var result = Run(adb, "devices", "-l");
        if (result.ExitCode != 0) return devices;

        foreach (string line in result.Output.Split('\n'))
        {
            string[] parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            if (!string.Equals(parts[1], "device", StringComparison.OrdinalIgnoreCase)) continue;
            devices.Add(parts[0]);
        }

        return devices;
    }

    /// <summary>
    /// Reads <c>package/unique_name</c> from a Godot preset. Godot's generated
    /// <c>com.example.$genname</c> placeholder is rejected; the caller then has
    /// to pass <c>--package</c>.
    /// </summary>
    private static string? ReadPackageFromPreset(string? projectDirectory)
    {
        var candidates = new List<string>();
        foreach (string? directory in new[] { projectDirectory, Environment.CurrentDirectory })
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            candidates.Add(Path.Combine(directory, "export_presets.cfg"));
            candidates.Add(Path.Combine(directory, "NovaV2", "NovaV2.Host", "export_presets.cfg"));
        }

        foreach (string candidate in candidates)
        {
            if (!File.Exists(candidate)) continue;

            foreach (string line in File.ReadAllLines(candidate))
            {
                string trimmed = line.Trim();
                if (!trimmed.StartsWith("package/unique_name", StringComparison.OrdinalIgnoreCase))
                    continue;

                string? value = trimmed.Split('=', 2).ElementAtOrDefault(1)?.Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(value) && !value.Contains("$genname"))
                    return value;
            }
        }

        return null;
    }

    // ── process ─────────────────────────────────────────────────────────

    private readonly record struct ProcessResult(int ExitCode, string Output, string Error);

    private static ProcessResult Run(string exe, params string[] arguments)
    {
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = exe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            foreach (string argument in arguments)
                info.ArgumentList.Add(argument);

            using var process = Process.Start(info);
            if (process is null) return new ProcessResult(-1, "", "could not start " + exe);

            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return new ProcessResult(process.ExitCode, output, error);
        }
        catch (Exception ex)
        {
            return new ProcessResult(-1, "", ex.Message);
        }
    }

    private static string LastLine(params string[] texts)
    {
        foreach (string text in texts)
        {
            string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length > 0) return lines[^1].Trim();
        }
        return "unknown error";
    }
}
