namespace Doment.Core.Seams;

public interface IMediaThreadScheduling
{
    SchedulingResult Raise();
}

public enum SchedulingResult
{
    Raised,
    NotPermitted,
}
