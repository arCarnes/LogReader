namespace LogReader.Core.Models;

/// <summary>One observed source extent. All positions are absolute and include any preamble.</summary>
internal readonly record struct ByteLogSnapshot(
    FileGenerationToken Generation, long Revision, FileEncoding Encoding, int PreambleLength,
    long RawLength, long DecodableEnd)
{
    internal bool HasSameSourceAs(ByteLogSnapshot other)
        => Generation == other.Generation && Encoding == other.Encoding && PreambleLength == other.PreambleLength;
}
