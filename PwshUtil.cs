using System.Diagnostics;

namespace V12.Sdk;

static class PwshUtil
{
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
        var p = Process.Start(psi)!;
        Console.Write(p.StandardOutput.ReadToEnd());
        Console.Error.Write(p.StandardError.ReadToEnd());
        p.WaitForExit();
        return p.ExitCode;
    }
}
