namespace Doment.Core.Seams;

public interface IFramePresenter : IDisposable
{
    PresenterCapabilities Capabilities { get; }

    CodecStatus Start(VideoFormat format, int refreshHz);

    void Submit(in DecodedFrame frame);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The seam's signature is fixed by the measurement harness spec; C# is its only consumer."
    )]
    PresentStatus WaitRefresh(TimeSpan timeout, CancellationToken stop, out RefreshEvent refresh);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716",
        Justification = "The seam's signature is fixed by the measurement harness spec; C# is its only consumer."
    )]
    void Stop();
}
