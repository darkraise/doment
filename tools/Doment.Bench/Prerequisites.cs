using System.ComponentModel;
using System.Diagnostics;

namespace Doment.Bench;

internal static class Prerequisites
{
    private const string DefaultTun = "/dev/net/tun";
    private static readonly string[] Commands = ["unshare", "nsenter", "setpriv", "ip"];
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(60);
    private static readonly string[] TimeNamespaceProbe = ["unshare", "--time", "--monotonic", "1", "true"];

    public const string TimeNamespaces = "time namespaces (unshare --time --monotonic)";
    public const string TimeNamespacesOption = "--time-namespaces";

    public static string TunPath =>
        Environment.GetEnvironmentVariable("DOMENT_BENCH_TUN") is { Length: > 0 } path ? path : DefaultTun;

    /// <summary>Returns null when every prerequisite holds, otherwise the message naming what failed.</summary>
    /// <param name="timeNamespaces">True when a node runs in a time namespace of its own.</param>
    public static string? Check(bool timeNamespaces)
    {
        foreach (string command in Commands)
        {
            if (!OnPath(command))
            {
                return $"{command} is not on PATH";
            }
        }

        List<string> line = Launch.LaunchLine(timeNamespaces ? ["inner", "--check", TimeNamespacesOption] : ["inner", "--check"]);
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

    /// <summary>The inner side of the time namespace check: runs inside the launch line's namespaces.</summary>
    public static int UnshareTime()
    {
        var info = new ProcessStartInfo(TimeNamespaceProbe[0])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        TimeNamespaceProbe.Skip(1).ToList().ForEach(info.ArgumentList.Add);
        string failure;
        try
        {
            using var probe =
                Process.Start(info) ?? throw new InvalidOperationException(TimeNamespaceProbe[0] + " did not start");
            var stdout = probe.StandardOutput.ReadToEndAsync();
            var stderr = probe.StandardError.ReadToEndAsync();
            if (!probe.WaitForExit(CheckTimeout))
            {
                probe.Kill(entireProcessTree: true);
                probe.WaitForExit();
                failure = $"did not exit within {CheckTimeout.TotalSeconds} s";
            }
            else if (probe.ExitCode == 0)
            {
                return 0;
            }
            else
            {
                string output = (stderr.GetAwaiter().GetResult() + stdout.GetAwaiter().GetResult()).Trim();
                failure = $"exited {probe.ExitCode}: {output}";
            }
        }
        catch (Win32Exception e)
        {
            failure = "could not start: " + e.Message;
        }
        Console.Error.WriteLine(
            $"doment-bench inner: {TimeNamespaces} unavailable: `{Launch.Quote(TimeNamespaceProbe)}` {failure}"
        );
        return 4;
    }

    private static bool OnPath(string command) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, command))
            .Any(path => File.Exists(path) && Native.access(path, Native.AccessExecute) == 0);
}
