using System.Text.Json;
using System.Text.Json.Serialization;

namespace Doment.Bench;

internal sealed record TraceRecord(
    long TimeUs,
    string Queue,
    string Node,
    string Id,
    string Flow,
    long? Seq,
    int Bytes,
    string Fate,
    long? DelayUs
);

internal interface ITraceSink
{
    void Packet(TraceRecord r);

    void Mapping(MappingRecord r);

    void Lateness(string queue, long latenessUs);
}

internal sealed class TraceWriter(Stream stream) : ITraceSink, IDisposable
{
    public void Packet(TraceRecord r) =>
        Line(
            JsonSerializer.SerializeToUtf8Bytes(
                new PacketLine(r.TimeUs, r.Queue, r.Node, r.Id, r.Flow, r.Seq, r.Bytes, r.Fate, r.DelayUs),
                TraceJsonContext.Default.PacketLine
            )
        );

    public void Mapping(MappingRecord r) =>
        Line(
            JsonSerializer.SerializeToUtf8Bytes(
                new MappingLine(r.TimeUs, r.Nat, r.Event, r.Inside.ToString(), r.Outside.ToString(), r.Destination),
                TraceJsonContext.Default.MappingLine
            )
        );

    public void Lateness(string queue, long latenessUs) { }

    public void Dispose() => stream.Flush();

    private void Line(byte[] json)
    {
        stream.Write(json);
        stream.WriteByte((byte)'\n');
    }
}

internal sealed class TeeSink(params ITraceSink[] sinks) : ITraceSink
{
    public void Packet(TraceRecord r)
    {
        foreach (var sink in sinks)
        {
            sink.Packet(r);
        }
    }

    public void Mapping(MappingRecord r)
    {
        foreach (var sink in sinks)
        {
            sink.Mapping(r);
        }
    }

    public void Lateness(string queue, long latenessUs)
    {
        foreach (var sink in sinks)
        {
            sink.Lateness(queue, latenessUs);
        }
    }
}

internal sealed record PacketLine(
    long T,
    string Queue,
    string Node,
    string Id,
    string Flow,
    long? Seq,
    int Bytes,
    string Fate,
    long? DelayUs
);

internal sealed record MappingLine(long T, string Nat, string Mapping, string Inside, string Outside, string Destination);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(PacketLine))]
[JsonSerializable(typeof(MappingLine))]
internal sealed partial class TraceJsonContext : JsonSerializerContext;
