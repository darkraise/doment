using System.Diagnostics;

namespace Doment.Bench;

internal static class Prerequisites
{
    private const string DefaultTun = "/dev/net/tun";
    private static readonly string[] Commands = ["unshare", "nsenter", "setpriv", "ip"];
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(60);

    public static string TunPath =>
        Environment.GetEnvironmentVariable("DOMENT_BENCH_TUN") is { Length: > 0 } path ? path : DefaultTun;

    /// <summary>Returns null when every prerequisite holds, otherwise the message naming what failed.</summary>
    public static string? Check()
    {
        foreach (string command in Commands)
        {
            if (!OnPath(command))
            {
                return $"{command} is not on PATH";
            }
        }

        List<string> line = Launch.LaunchLine(["inner", "--check"]);
        var info = new ProcessStartInfo(line[0])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        line.Skip(1).ToList().ForEach(info.ArgumentList.Add);
        using var check = Process.Start(info) ?? throw new InvalidOperationException(line[0] + " did not start");
        check.StandardInput.Close();
        var stdout = check.StandardOutput.ReadToEndAsync();
        var stderr = check.StandardError.ReadToEndAsync();
        if (!check.WaitForExit(CheckTimeout))
        {
            check.Kill(entireProcessTree: true);
            check.WaitForExit();
            return $"`{Launch.Quote(line)}` did not exit within {CheckTimeout.TotalSeconds} s";
        }
        string output = (stderr.GetAwaiter().GetResult() + stdout.GetAwaiter().GetResult()).Trim();
        return check.ExitCode == 0 ? null : $"`{Launch.Quote(line)}` exited {check.ExitCode}: {output}";
    }

    /// <summary>The inner side of the check: runs inside the launch line's namespaces.</summary>
    public static int OpenTun()
    {
        try
        {
            using var handle = File.OpenHandle(TunPath, FileMode.Open, FileAccess.ReadWrite);
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"doment-bench inner: cannot open {TunPath} read-write: {e.Message}");
            return 4;
        }
    }

    private static bool OnPath(string command) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, command))
            .Any(path => File.Exists(path) && Native.access(path, Native.AccessExecute) == 0);
}
