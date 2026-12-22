namespace LogReader.Core.Tests.UncPerformance;

using System.IO;
using System.Text;
using LogReader.Core.Models;

/// <summary>Writes each known text and delimiter separately so the expected positions need no newline parser.</summary>
internal static class ByteFramingFixtures
{
    internal sealed record Row(long Start, long ContentEnd, long NextStart, string Text);
    internal sealed record Fixture(string Name, FileEncoding Encoding, byte[] Bytes, long Extent, Row[] Rows);

    internal static IEnumerable<Fixture> Create()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        foreach (var (kind, encoding) in new (FileEncoding, Encoding)[]
        {
            (FileEncoding.Utf8, new UTF8Encoding(false)),
            (FileEncoding.Utf8Bom, new UTF8Encoding(true)),
            (FileEncoding.Ansi, Encoding.GetEncoding(1252)),
            (FileEncoding.Utf16, new UnicodeEncoding(false, true)),
            (FileEncoding.Utf16Be, new UnicodeEncoding(true, true))
        })
        {
            var preamble = encoding.GetPreamble();
            var sample = kind == FileEncoding.Ansi ? "€ café" : "€ café 漢 🧭";
            yield return Write($"{kind}-empty", kind, encoding, [], []);
            if (preamble.Length > 0)
                yield return Write($"{kind}-bom-only", kind, encoding, preamble, []);
            yield return Write($"{kind}-mixed", kind, encoding, preamble,
                [("", "\r\n"), (sample, "\n"), ("", "\n"), ("same row", "\r"), ("same row", "\r\n"), (sample, "")]);
            yield return Write($"{kind}-trailing-cr", kind, encoding, [], [(sample, "\r"), ("", "\r")]);
            yield return Write($"{kind}-terminated", kind, encoding, [], [(sample, "\r\n"), ("", "\n")]);

            // Place CR immediately before the interactive builder's 64 KiB read boundary.
            var crBytes = encoding.GetByteCount("\r");
            var text = new string('x', (64 * 1024 - preamble.Length - crBytes) / encoding.GetByteCount("x"));
            yield return Write($"{kind}-split-crlf", kind, encoding, preamble, [(text, "\r\n"), (sample, "")]);
        }

        yield return Write("utf8-manual-with-bom", FileEncoding.Utf8, Encoding.UTF8,
            [0xEF, 0xBB, 0xBF], [("café", "\r\n"), ("", "\n")]);
        yield return Write("utf8bom-manual-without-bom", FileEncoding.Utf8Bom, Encoding.UTF8,
            [], [("café", "\n")]);
        yield return Write("ansi-utf8-preamble-is-text", FileEncoding.Ansi, Encoding.GetEncoding(1252),
            [], [("ï»¿first", "\n")]);
        foreach (var (kind, encoding) in new[]
        {
            (FileEncoding.Utf16, new UnicodeEncoding(false, true)),
            (FileEncoding.Utf16Be, new UnicodeEncoding(true, true))
        })
        {
            var partial = Write($"{kind}-odd-eof", kind, encoding, encoding.GetPreamble(), [("unfinished", "")]);
            yield return partial with { Bytes = [.. partial.Bytes, 0x7E] };
        }
        yield return Write("utf8-long-and-oversized", FileEncoding.Utf8, Encoding.UTF8, [],
            [(new string('a', 10_000), "\n"), (new string('b', 1024 * 1024 + 31), "\r\n"), ("last", "")]);
    }

    private static Fixture Write(string name, FileEncoding kind, Encoding encoding, byte[] preamble,
        (string Text, string Delimiter)[] lines)
    {
        using var bytes = new MemoryStream();
        bytes.Write(preamble);
        var rows = new List<Row>(lines.Length);
        foreach (var (text, delimiter) in lines)
        {
            var start = bytes.Position;
            bytes.Write(encoding.GetBytes(text));
            var contentEnd = bytes.Position;
            bytes.Write(encoding.GetBytes(delimiter));
            rows.Add(new(start, contentEnd, bytes.Position, text));
        }
        return new(name, kind, bytes.ToArray(), bytes.Length, rows.ToArray());
    }
}
