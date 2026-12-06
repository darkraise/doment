using Doment.Core;
#if DOMENT_SIMULATION
using Doment.Agent;

if (args is ["listen", ..])
{
    return ListenCommand.Run(args.AsSpan(1), Console.Error);
}

if (args is ["pair", ..])
{
    return PairCommand.Run(args.AsSpan(1), Console.Out, Console.Error, Console.In);
}

if (args is ["devices", ..])
{
    return DevicesCommand.Run(args.AsSpan(1), Console.Out, Console.Error);
}

if (args is ["--version"])
{
    return StandardOptions.Run("doment-agent", args, Console.Out, Console.Error);
}

if (args is ["--help"])
{
    Console.Out.Write(ListenCommand.Usage);
    return 0;
}

Console.Error.Write(ListenCommand.Usage);
return 2;
#else
return StandardOptions.Run("doment-agent", args, Console.Out, Console.Error);
#endif
