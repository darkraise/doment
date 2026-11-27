namespace Doment.Bench;

internal static class Program
{
    internal const string Usage =
        "usage: doment-bench run <scenario.json> --out <dir> [--seed <n>]\n"
        + "       doment-bench probe send|recv|echo|reflect ...\n"
        + "       doment-bench --help\n";

    private static int Main(string[] args)
    {
        Native.DefaultChildSignal();
        if (args.Length == 0)
        {
            return UsageError();
        }
        return args[0] switch
        {
            "--help" when args.Length == 1 => Help(),
            "run" => Launch.Run(args[1..]),
            "inner" => Launch.Inner(args[1..]),
            "probe" => Probe.Run(args.AsSpan(1)),
            _ => UsageError(),
        };
    }

    private static int Help()
    {
        Console.Out.Write(Usage);
        return 0;
    }

    internal static int UsageError()
    {
        Console.Error.Write(Usage);
        return 2;
    }
}
