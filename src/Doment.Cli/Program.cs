using Doment.Core;
#if DOMENT_SIMULATION
using Doment.Cli;

if (args is ["connect", ..])
{
    return ConnectCommand.Run(args.AsSpan(1), Console.Out, Console.Error);
}

if (args is ["pair", ..])
{
    return PairCommand.Run(args.AsSpan(1), Console.Out, Console.Error, Console.In);
}

if (args is ["hosts", ..])
{
    return HostsCommand.Run(args.AsSpan(1), Console.Out, Console.Error);
}

if (args is ["--version"])
{
    return StandardOptions.Run("doment", args, Console.Out, Console.Error);
}

if (args is ["--help"])
{
    Console.Out.Write(ConnectCommand.Usage);
    return 0;
}

Console.Error.Write(ConnectCommand.Usage);
return 2;
#else
return StandardOptions.Run("doment", args, Console.Out, Console.Error);
#endif
