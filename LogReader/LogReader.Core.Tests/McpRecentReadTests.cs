namespace LogReader.Core.Tests;

using System.Text;
using Json.Schema;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;
using LogReader.Mcp;

public sealed partial class HeadlessLogQueryBackendTests
{
    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    public async Task RecentRead_ReturnsChronologicalRowsWithoutScanningThePrefix(string encoding)
    {
        var path = Path.Combine(_testDirectory, "recent.log");
        var text = new string('x', 2 * ByteWindowReader.MaximumWindowBytes) + "\nolder\r\nnewest\rfinal 😀";
        await File.WriteAllTextAsync(path, text, Encoding.GetEncoding(encoding));
        using var backend = CreateBackend(CreateSnapshot(("file", path)));
        await McpLogToolsTests.WithV2ClientAsync(backend, async client =>
        {
            var response = await client.CallToolAsync("read_recent_logs", new Dictionary<string, object?>
                { ["fileId"] = "file", ["count"] = 2 });
            var body = McpLogToolsTests.AssertV2(response, "success");
            var schema = McpLogTools.CreateToolCollection(backend)["read_recent_logs"].ProtocolTool.OutputSchema!.Value;
            Assert.True(McpV2Response.CompileSchema(schema).Evaluate(body).IsValid);
            var data = body.GetProperty("data");
            Assert.False(data.GetProperty("reachedStart").GetBoolean());
            Assert.False(data.TryGetProperty("totalLineCount", out _));
            Assert.InRange(data.GetProperty("windowBytesRead").GetInt64(), 1, ByteWindowReader.PageBytes);
            var lines = data.GetProperty("file").GetProperty("lines").EnumerateArray().ToArray();
            Assert.Equal(new[] { "newest", "final 😀" }, lines.Select(line => line.GetProperty("text").GetString()));
            Assert.All(lines, line => Assert.False(line.TryGetProperty("lineNumber", out _)));
            Assert.False(lines[0].GetProperty("isUnterminated").GetBoolean());
            Assert.True(lines[1].GetProperty("isUnterminated").GetBoolean());
            Assert.True(lines[0].GetProperty("byteOffset").GetInt64() > ByteWindowReader.MaximumWindowBytes);
        });
    }

    [Fact]
    public async Task RecentRead_WithholdsIncompleteCharactersAndReportsKnownOrdinals()
    {
        var path = Path.Combine(_testDirectory, "recent-partial.log");
        await File.WriteAllBytesAsync(path, [.. Encoding.UTF8.GetPreamble(), .. "first\r\nsecond"u8, 0xf0, 0x9f]);
        using var backend = CreateBackend(CreateSnapshot(("file", path)));
        var result = await backend.ReadRecentLogsAsync(new("file"));
        Assert.True(result.IsTruncated);
        Assert.Equal(2, result.Result!.IncompleteTrailingBytes);
        Assert.True(result.Result.ReachedStart);
        Assert.Equal(new long?[] { 1, 2 }, result.Result.File.Lines.Select(row => row.LineNumber));
        Assert.Equal("second", result.Result.File.Lines[^1].Text);
    }

    [Fact]
    public async Task RecentRead_ReportsAnOversizedRowSeparatelyFromCompleteLines()
    {
        var path = await CreateFileAsync("recent-fragment.log", new string('x', 2 * ByteWindowReader.MaximumWindowBytes) + "\nlast\n");
        using var backend = CreateBackend(CreateSnapshot(("file", path)));
        var result = await backend.ReadRecentLogsAsync(new("file", 2));
        Assert.True(result.IsTruncated);
        Assert.Contains("window_byte_limit", result.TruncationReasons);
        Assert.InRange(result.Result!.WindowBytesRead, 1, ByteWindowReader.MaximumWindowBytes);
        Assert.True(result.Result.Fragment!.ContinuesBefore);
        Assert.Equal("last", Assert.Single(result.Result.File.Lines).Text);
    }

    [Theory]
    [InlineData("append")]
    [InlineData("truncate")]
    [InlineData("replace")]
    public async Task RecentRead_QualifiesGrowthAndRejectsLostContinuity(string change)
    {
        var path = await CreateFileAsync("recent-change.log", "first\nlast\n");
        using var backend = CreateBackend(CreateSnapshot(("file", path)));
        using var io = new BaselineIoDiagnostics([path])
        {
            OnBytePayloadReadIssued = () =>
            {
                if (change == "append")
                    File.AppendAllText(path, "later\n");
                else if (change == "truncate")
                    File.WriteAllText(path, "");
                else
                {
                    File.Move(path, path + ".old");
                    File.WriteAllText(path, "replacement\n");
                }
                return ValueTask.CompletedTask;
            }
        };
        var result = await backend.ReadRecentLogsAsync(new("file"));
        if (change == "append")
        {
            var body = McpLogToolsTests.AssertV2(McpV2Response.Project(result, false), "success");
            Assert.True(result.Result!.IntegrityUnverified);
            Assert.Equal(new[] { "first", "last" }, result.Result.File.Lines.Select(line => line.Text));
            Assert.Equal("snapshot_integrity_unverified", Assert.Single(body.GetProperty("notices").EnumerateArray()).GetProperty("code").GetString());
        }
        else
        {
            Assert.Null(result.Result);
            Assert.Equal("log_read_failed", Assert.Single(result.Errors).Code);
        }
    }

    [Fact]
    public async Task RecentRead_ReportsClippedFragmentContinuation()
    {
        var path = await CreateFileAsync("recent-long-tail.log", new string('x', 2 * ByteWindowReader.MaximumWindowBytes));
        using var backend = CreateBackend(CreateSnapshot(("file", path)));
        var result = await backend.ReadRecentLogsAsync(new("file"));
        var fragment = Assert.IsType<LogRecentFragment>(result.Result!.Fragment);
        Assert.True(fragment.ContinuesBefore);
        Assert.True(fragment.ContinuesAfter);
        Assert.Equal(4096, fragment.Text.Length);
    }
}
