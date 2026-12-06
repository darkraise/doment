namespace Doment.Core.Seams;

public enum FrameKind : byte
{
    Delta,
    Key,
    Recovery,
}

public readonly record struct EncoderRequest(uint Number, int? TargetKbps, int? Skip, uint? RecoverFrom, bool KeyFrame);
