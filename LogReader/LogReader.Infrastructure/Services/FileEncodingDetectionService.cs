namespace LogReader.Infrastructure.Services;

using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;

public sealed class FileEncodingDetectionService : IEncodingDetectionService
{
    private const int MaxDetectionBytes = 4096;
    private const FileShare LogReadShare = FileShare.ReadWrite | FileShare.Delete;

    public FileEncoding DetectFileEncoding(string filePath, FileEncoding fallback = FileEncoding.Utf8)
    {
        var normalizedFallback = fallback == FileEncoding.Auto ? FileEncoding.Utf8 : fallback;
        if (string.IsNullOrWhiteSpace(filePath))
            return normalizedFallback;

        BaselineIoDiagnostics.Current?.Record("encodingAvailabilityProbe", filePath);
        if (!File.Exists(filePath) && !Directory.Exists(filePath))
            return normalizedFallback;

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, LogReadShare);
            var sample = ReadSample(stream);
            return EncodingHelper.DetectFileEncoding(sample.Bytes, normalizedFallback);
        }
        catch (Exception)
        {
            return normalizedFallback;
        }
    }

    public EncodingHelper.EncodingDecision ResolveEncodingDecision(string filePath, FileEncoding selectedEncoding)
    {
        if (selectedEncoding != FileEncoding.Auto)
            return EncodingHelper.ResolveManualEncodingDecision(selectedEncoding);

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return new EncodingHelper.EncodingDecision(
                FileEncoding.Auto,
                FileEncoding.Utf8,
                "Auto -> UTF-8 (fallback: file not found)");
        }

        BaselineIoDiagnostics.Current?.Record("encodingAvailabilityProbe", filePath);
        if (!File.Exists(filePath) && !Directory.Exists(filePath))
        {
            return new EncodingHelper.EncodingDecision(
                FileEncoding.Auto,
                FileEncoding.Utf8,
                "Auto -> UTF-8 (fallback: file not found)");
        }

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, LogReadShare);
            var sample = ReadSample(stream);
            return EncodingHelper.ResolveAutoEncodingDecision(
                sample.Bytes,
                sample.IsComplete,
                FileEncoding.Utf8);
        }
        catch (Exception)
        {
            return new EncodingHelper.EncodingDecision(
                FileEncoding.Auto,
                FileEncoding.Utf8,
                "Auto -> UTF-8 (fallback: read failure)");
        }
    }

    internal static async ValueTask<EncodingHelper.EncodingDecision> ResolveEncodingDecisionAsync(
        FileStream stream, CancellationToken ct)
    {
        try
        {
            var sample = new byte[(int)Math.Min(MaxDetectionBytes, stream.Length)];
            // Read the prefix without moving the scanner or prefetching beyond the sample.
            var totalRead = 0;
            while (totalRead < sample.Length)
            {
                var read = await RandomAccess.ReadAsync(stream.SafeFileHandle, sample.AsMemory(totalRead),
                    totalRead, ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                totalRead += read;
            }

            return EncodingHelper.ResolveAutoEncodingDecision(
                sample.AsSpan(0, totalRead), totalRead >= stream.Length, FileEncoding.Utf8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new EncodingHelper.EncodingDecision(
                FileEncoding.Auto, FileEncoding.Utf8, "Auto -> UTF-8 (fallback: read failure)");
        }
    }

    private static EncodingSample ReadSample(FileStream stream)
    {
        var diagnostics = BaselineIoDiagnostics.Current;
        var buffer = new byte[Math.Min(MaxDetectionBytes, (int)Math.Min(int.MaxValue, stream.Length))];
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
            diagnostics?.Read("encodingSample", stream.Name, totalRead, read);
            if (read == 0)
                break;

            totalRead += read;
        }

        if (totalRead != buffer.Length)
            Array.Resize(ref buffer, totalRead);

        return new EncodingSample(buffer, stream.Position >= stream.Length);
    }

    private readonly record struct EncodingSample(byte[] Bytes, bool IsComplete);
}
