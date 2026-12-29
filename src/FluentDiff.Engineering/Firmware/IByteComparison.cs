namespace FluentDiff.Engineering;

/// <summary>Offsets in raw mode, mapped addresses in firmware mode. Unmapped bytes return null.</summary>
public interface IByteComparison
{
    FirmwareImage Left { get; }
    FirmwareImage Right { get; }
    bool RawEqual { get; }
    int ChangedBytes { get; }
    int RangeCount { get; }
    uint FirstAddress { get; }
    uint LastAddress { get; }
    byte? ByteAt(uint address, bool right = false);
    FirmwareRange RangeAt(int index);
    IEnumerable<FirmwareRange> EnumerateRanges();
    /// <summary>First range at or after address, or RangeCount when there is none.</summary>
    int FindRange(uint address);
}
