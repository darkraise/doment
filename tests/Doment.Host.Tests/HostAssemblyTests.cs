using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Doment.Host.Tests;

[Collection(HostGroup.Name)]
public sealed class HostAssemblyTests
{
    [Fact]
    public void HostReachesCaptureOnlyThroughTheLink()
    {
        using FileStream stream = File.OpenRead(typeof(HostEndpoint).Assembly.Location);
        using var pe = new PEReader(stream);
        MetadataReader metadata = pe.GetMetadataReader();
        var references = metadata
            .TypeReferences.Select(metadata.GetTypeReference)
            .Select(t => (Namespace: metadata.GetString(t.Namespace), Name: metadata.GetString(t.Name)))
            .ToList();

        Assert.Contains(references, r => r is { Namespace: "Doment.Worker", Name: "IMediaLink" });
        Assert.DoesNotContain(references, r => r.Name is "IFrameCapture" or "InProcessWorkerLink" or "IVideoEncoder");
        Assert.DoesNotContain(
            references,
            r => r.Namespace == "Doment.Simulation" || r.Namespace.StartsWith("Doment.Simulation.", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void WorkerNeverReadsPixelsBack()
    {
        using FileStream stream = File.OpenRead(typeof(Doment.Worker.MediaWorker).Assembly.Location);
        using var pe = new PEReader(stream);
        MetadataReader metadata = pe.GetMetadataReader();
        var names = metadata.TypeReferences.Select(metadata.GetTypeReference).Select(t => metadata.GetString(t.Name)).ToList();

        Assert.Contains("IVideoEncoder", names);
        Assert.DoesNotContain("IPixelReadback", names);
    }
}
