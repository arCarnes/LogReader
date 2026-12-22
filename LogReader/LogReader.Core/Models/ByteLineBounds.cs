namespace LogReader.Core.Models;

/// <summary>Half-open content and terminator bounds measured from the beginning of the file.</summary>
internal readonly record struct ByteLineBounds(long Start, long ContentEnd, long NextStart)
{
    public bool IsTerminated => ContentEnd != NextStart;
}
