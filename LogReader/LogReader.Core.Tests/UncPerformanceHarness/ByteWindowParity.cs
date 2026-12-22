namespace LogReader.Core.Tests.UncPerformance;

using System.IO;
using System.Text.Json;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal static class ByteWindowParity
{
    internal static async Task RunAsync(string manifest, string label, string output, CancellationToken ct)
    {
        var input = await ByteBaselineMeasurements.ReadInputsAsync(manifest, label, output, ct);
        var expected = input.Expected ?? throw new IOException("The parity probe requires a generated matrix fixture.");
        if (input.File.Encoding != FileEncoding.Utf8 || expected.WitnessLines.Length < 5)
            throw new IOException("Use the UTF-8 near-5 GB matrix fixture with witnesses at 2 and 4 GiB.");

        var samples = new List<Sample>();
        await using var file = await ByteLogFile.OpenAsync(input.File.Path, input.File.Encoding, revision: 1, ct);
        foreach (var (anchor, witness) in new[]
        {
            (2L * 1024 * 1024 * 1024, expected.WitnessLines[2]),
            (4L * 1024 * 1024 * 1024, expected.WitnessLines[3])
        })
        {
            var text = LargeLogFixtures.GetDump(witness);
            var textBytes = System.Text.Encoding.UTF8.GetByteCount(text);
            var start = checked(anchor - (textBytes + 2) / 2);
            var bounds = new ByteLineBounds(start, checked(start + textBytes), checked(start + textBytes + 2));
            foreach (var request in new[]
            {
                new ByteWindowRequest(ByteWindowDirection.Forward, anchor, 1),
                new ByteWindowRequest(ByteWindowDirection.Backward, bounds.NextStart, 1)
            })
            {
                var window = await ByteWindowReader.ReadAsync(file, request, ct);
                if (window.Fragment != null || window.Rows is not [{ PhysicalLineNumber: null } row] || row.Bounds != bounds ||
                    !string.Equals(row.Text, text, StringComparison.Ordinal) || window.ManagedBytesRead > ByteWindowReader.MaximumWindowBytes)
                    throw new IOException("The byte window differs from the generated long-row witness or exceeds its budget.");
                samples.Add(new(request.Direction.ToString(), anchor, witness + 1L, row.Bounds, window.ManagedBytesRead));
            }
            var exact = await ByteLogContentReader.ReadExactLineAsync(file, bounds, text.Length, ct);
            if (!string.Equals(exact, text, StringComparison.Ordinal))
                throw new IOException("The exact-range reader changed the witness text.");
        }

        await input.VerifyAsync(ct);
        await using var stream = new FileStream(input.Report, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, new
        {
            schemaVersion = 1, recipe = "large-byte-window-parity-v1",
            storage = input.File.Path.StartsWith(@"\\", StringComparison.Ordinal) ? "unc" : "local", input.File.Bytes,
            input.File.Sha256, samples
        }, FixtureStore.Json, ct);
    }

    private sealed record Sample(string Direction, long Anchor, long WitnessOrdinal, ByteLineBounds Bounds, long BytesRead);
}
