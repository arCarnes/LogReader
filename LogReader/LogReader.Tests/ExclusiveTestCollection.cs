namespace LogReader.Tests;

// These fixtures use single-instance state, the interactive desktop, or the shared
// WPF dispatcher outside a normal WpfTestHost invocation.
[CollectionDefinition(nameof(ExclusiveTestCollection), DisableParallelization = true)]
public sealed class ExclusiveTestCollection
{
}
