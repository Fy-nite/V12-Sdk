using System.Diagnostics;

namespace V12.Sdk;

static class PwshUtil
{
    /// <summary>
    /// Runs a child process and forwards its stdout/stderr as it arrives.
    /// Builds and exports can take minutes, so buffering the whole output until
    /// exit made the SDK look hung. One lock keeps a line from one stream from
    /// splitting a line on the other.
    /// </summary>
    public static int RunProcess(string exe, string args, string cwd, IReadOnlyDictionary<string, string>? environment = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (environment != null)
        {
            foreach (var (key, value) in environment)
                psi.Environment[key] = value;
        }

        using var process = new Process { StartInfo = psi };
        var gate = new object();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (gate) Console.Out.WriteLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (gate) Console.Error.WriteLine(e.Data);
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        process.WaitForExit();

        // The async read handlers can still be draining when WaitForExit
        // returns; a second call waits for them to finish.
        process.WaitForExit();
        return process.ExitCode;
    }
}
