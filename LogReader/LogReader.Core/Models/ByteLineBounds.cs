namespace LogReader.Core.Models;

/// <summary>Half-open content and terminator bounds measured from the beginning of the file.</summary>
internal readonly record struct ByteLineBounds(long Start, long ContentEnd, long NextStart)
{
    public bool IsTerminated => ContentEnd != NextStart;

    internal bool ContainsFragment(ByteWindowFragment fragment)
        => fragment.PreviousOffset >= Start && fragment.PreviousOffset < NextStart &&
            fragment.Start >= Start && fragment.End <= ContentEnd;

    internal bool PreservesContentExtent(ByteLineBounds captured)
        => Start == captured.Start && ContentEnd == captured.ContentEnd && NextStart >= captured.NextStart;
}
