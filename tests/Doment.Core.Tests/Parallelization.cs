namespace Doment.Core.Tests;

// StateDirectoryTests and KeyFileStoreTests time lock retries, so they run alone, after the parallel tests.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimedGroup
{
    public const string Name = "Timed";
}
