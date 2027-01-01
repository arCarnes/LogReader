namespace LogReader.Mcp;

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LogReader.Core.Models;
using Microsoft.Extensions.AI;
using Json.Schema;
using ModelContextProtocol.Protocol;

internal sealed record McpIssue(string Code, string Scope, string Message, string Recovery,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ArgumentPath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

internal sealed record McpNotice(string Code, string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? FileIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int OmittedFileCount = 0);

internal sealed record McpContinuation(string Tool, string Cursor);
internal sealed record McpToolEnvelope(int SchemaVersion, string RequestId, string CatalogRevision, string Status,
    string NextAction, IReadOnlyList<McpNotice> Notices, IReadOnlyList<McpIssue> Issues,
    McpContinuation? Continuation, JsonNode? Data);

internal static class McpV2Response
{
    internal const int SchemaVersion = 6;
    internal static JsonSchema CompileSchema(JsonElement schema) => JsonSchema.FromText(schema.GetRawText());

    internal static CallToolResult Failure(params McpIssue[] issues)
        => Serialize(new(SchemaVersion, Guid.NewGuid().ToString("N"), "", "error", FailureAction(issues),
            [], issues, null, null));

    private static string FailureAction(IReadOnlyList<McpIssue> issues)
        => issues.Any(i => i.Scope == "argument") ? "correct_arguments"
            : issues.Any(i => i.Scope == "continuity") ? "report_gap"
            : issues.Any(i => i.Recovery == "rediscover") ? "rediscover" : "report_failure";

    internal static CallToolResult Project<T>(LogOperationEnvelope<T> response, bool statistics)
    {
        // Keep the proven sparse bucket/shared provenance projection; Core types never become the wire envelope.
        var compact = McpLogTools.SerializeResponse(response, statistics);
        var source = JsonNode.Parse(compact.StructuredContent!.Value.GetRawText())!.AsObject();
        var data = source["result"]?.DeepClone().AsObject();
        var next = data?["nextCursor"]?.GetValue<string>();
        var issues = new List<McpIssue>();
        var notices = new List<McpNotice>();
        var growingFiles = new List<string>();
        var disk = typeof(T) == typeof(LogSearchResult) || typeof(T) == typeof(LogCountResult);
        foreach (var error in response.Errors)
        {
            // A retained continuation is the normal way to finish bounded work after a slice deadline.
            if (error.Code == "deadline_exceeded" && next != null) continue;
            issues.Add(Issue(error, dataType: typeof(T)));
        }
        if (data?["errors"] is JsonArray treeErrors)
            foreach (var error in treeErrors)
                issues.Add(Issue(error!.Deserialize<ConfiguredLogRequestError>(McpV2Tools.JsonOptions)!));
        var wholeFailure = data == null || issues.Any(i => i.Scope is "argument" or "continuity") ||
            issues.Any(i => i.Scope == "request") && next == null;
        if (response.FileOutcomes is { } outcomes)
        {
            wholeFailure |= outcomes.WhollyUnevaluable;
            foreach (var error in outcomes.Issues)
            {
                if (disk && error.Code == "file_grew_during_scan" && error.TargetId is { } id)
                    growingFiles.Add(id);
                else
                    issues.Add(Issue(error, error.TargetId));
            }

            if (outcomes.OmittedIssueCount > 0)
                issues.Add(new("file_issues_truncated", "request",
                    $"{outcomes.OmittedIssueCount} additional file issues were omitted.", "report_failure"));
        }
        else
        {
            wholeFailure |= AddFileIssues(data, next, issues, growingFiles);
        }
        if (disk && !wholeFailure)
            for (var i = 0; i < issues.Count; i++)
                if (issues[i].Scope == "file" || issues[i].Code == "file_issues_truncated")
                    issues[i] = issues[i] with { Recovery = "report_results" };

        var status = wholeFailure ? "error" : issues.Count > 0 ? "partial" : "success";
        if (data != null)
        {
            if (disk)
            {
                var capped = response.TruncationReasons.Contains("query_hit_limit");
                if (capped)
                    notices.Add(new("query_hit_limit", "The search reached its sample cap. Results cover only the evaluated portion."));
                var omittedGrowth = response.FileOutcomes?.OmittedGrowthCount ?? 0;
                if (growingFiles.Count > 0 || omittedGrowth > 0 || data["incompleteReasons"] is JsonArray reasons &&
                    reasons.Any(r => r!.GetValue<string>() == "file_grew_during_scan"))
                    notices.Add(GrowthNotice(growingFiles, omittedGrowth));

                data["scope"] = "disk_snapshot";
                data["searchFinished"] = next == null;
                var quality = issues.Count > 0 || capped ? "limited"
                    : notices.Count > 0 ? "unverified" : next != null ? "in_progress" : "verified";
                data["evidenceQuality"] = quality;
                if (quality != "verified")
                    data.Remove("handoffCursor");

                // Intermediate counts replace earlier totals. Send the full breakdown only at the end.
                if (typeof(T) == typeof(LogCountResult) && next != null)
                {
                    data["progressOnly"] = true;
                    data.Remove("files");
                    data.Remove("provenanceTable");
                    data.Remove("bucketCounts");
                    data.Remove("bucketGrid");
                    data.Remove("fileRecordTotalCount");
                    data.Remove("returnedFileRecordCount");
                    data.Remove("isFileRecordTruncated");
                }
            }
            if (response.Result is LogRecentReadResult { IntegrityUnverified: true } recent)
                notices.Add(new("snapshot_integrity_unverified",
                    "The captured file contents could not be verified during this read.", recent.File.FileId));
            NormalizeData(data);
            data["isTruncated"] = response.IsTruncated;
            data["truncationReasons"] = JsonSerializer.SerializeToNode(response.TruncationReasons, McpV2Tools.JsonOptions);
            if (disk)
                data = CompactDiskData(data, statistics);
        }
        var continuationTool = typeof(T) == typeof(LogSearchResult) ? "continue_disk_search"
            : typeof(T) == typeof(LogCountResult) ? "continue_disk_count" : "poll_log_monitor";
        // A failed readiness check can still explain why the server is unavailable.
        var retainData = !wholeFailure || typeof(T) == typeof(McpLogServerStatus);
        McpContinuation? continuation = !wholeFailure && next != null ? new(continuationTool, next) : null;
        var action = wholeFailure ? FailureAction(issues) : continuation != null ? "continue" : "report_results";
        return Serialize(new(SchemaVersion, response.RequestId, response.CatalogRevision, status, action,
            notices, issues.Distinct().ToArray(), continuation, retainData ? data : null));
    }

    private static McpNotice GrowthNotice(List<string> files, int omitted)
    {
        var ids = files.Distinct(StringComparer.Ordinal).ToArray();
        return new("snapshot_integrity_unverified", "Growth left the original contents unverified.",
            FileId: ids.Length == 1 ? ids[0] : null, FileIds: ids.Length > 1 ? ids : null, OmittedFileCount: omitted);
    }

    private static JsonObject CompactDiskData(JsonObject data, bool statistics)
    {
        var matches = data["matchingLineCount"]!.GetValue<long>();
        var occurrences = data["matchOccurrenceCount"]!.GetValue<long>();
        var label = data["evidenceQuality"]!.GetValue<string>() switch
        {
            "verified" => "Complete",
            "in_progress" => "So far",
            "unverified" => "Unverified",
            _ => "Limited coverage"
        };
        var summary = FormattableString.Invariant($"{label} · {matches} matching {(matches == 1 ? "line" : "lines")}");
        if (occurrences != matches)
            summary += FormattableString.Invariant($", {occurrences} occurrences");

        if (!statistics)
        {
            if (data["timestampCoverage"]?["timestampEvaluationPerformed"]?.GetValue<bool>() == false)
                data.Remove("timestampCoverage");
            if (data["pageMatchingLineCount"]?.GetValue<long>() == matches &&
                data["pageMatchOccurrenceCount"]?.GetValue<long>() == occurrences)
            {
                data.Remove("pageMatchingLineCount");
                data.Remove("pageMatchOccurrenceCount");
            }
            if (data["bucketSize"]?.GetValue<string>() == "none")
            {
                data.Remove("bucketCounts");
                data.Remove("bucketSize");
                data.Remove("unbucketedMatchingLineCount");
                data.Remove("unbucketedMatchOccurrenceCount");
            }
            if (data["isFileRecordTruncated"]?.GetValue<bool>() == false)
            {
                data.Remove("isFileRecordTruncated");
                data.Remove("fileRecordTotalCount");
                data.Remove("returnedFileRecordCount");
            }
            if (data["pageOmittedZeroHitFileCount"]?.GetValue<int>() == 0)
                data.Remove("pageOmittedZeroHitFileCount");
            if (data["files"] is JsonArray files)
                foreach (var file in files.OfType<JsonObject>())
                {
                    if (file["isProvenanceTruncated"]?.GetValue<bool>() == false)
                        file.Remove("isProvenanceTruncated");
                    if (file["countExact"]?.GetValue<bool>() == data["countExact"]!.GetValue<bool>())
                        file.Remove("countExact");
                }
        }
        if (data["isTruncated"]?.GetValue<bool>() == false)
        {
            data.Remove("truncationReasons");
            data.Remove("isTruncated");
        }

        var ordered = new JsonObject { ["summary"] = summary };
        foreach (var name in new[] { "scope", "searchFinished", "evidenceQuality", "countExact", "matchingLineCount",
            "matchOccurrenceCount", "selectedFileCount", "matchedFileCount", "remainingFileCount", "failedFileCount",
            "skippedFileCount", "isTruncated", "truncationReasons", "progressOnly", "stopReason", "resolvedTimeRange",
            "firstMatchingTimestamp", "lastMatchingTimestamp", "samples" })
            if (data.Remove(name, out var value))
                ordered[name] = value;
        foreach (var (key, value) in data.ToArray())
        {
            data.Remove(key);
            ordered[key] = value;
        }
        return ordered;
    }

    private static bool AddFileIssues(JsonNode? data, string? next, List<McpIssue> issues, List<string> growingFiles)
    {
        var files = data?["files"] is JsonArray many ? many.OfType<JsonObject>().ToArray()
            : data?["file"] is JsonObject one ? [one] : Array.Empty<JsonObject>();
        foreach (var file in files)
        {
            if (file["error"] is JsonNode error)
                issues.Add(Issue(error.Deserialize<ConfiguredLogRequestError>(McpV2Tools.JsonOptions)!, file["fileId"]?.GetValue<string>()));
            else if (file["incompleteReasons"] is JsonArray reasons)
                foreach (var reason in reasons.Select(r => r!.GetValue<string>()))
                {
                    var fileId = file["fileId"]?.GetValue<string>();
                    if (reason == "file_grew_during_scan" && fileId != null)
                        growingFiles.Add(fileId);
                    else if (reason is "file_generation_unverified" or "timestamp_bucket_unassigned")
                        issues.Add(new(reason, "file", "The captured file evidence could not be fully verified.",
                            "report_results", FileId: fileId));
                }
        }
        var selected = data?["selectedFileCount"]?.GetValue<int>() ?? files.Length;
        return next == null && files.Length > 0 && files.Length >= selected && files.All(f => f["error"] != null);
    }

    private static McpIssue Issue(ConfiguredLogRequestError error, string? fileId = null, Type? dataType = null)
    {
        var continuity = error.Code.Contains("cursor", StringComparison.Ordinal) &&
            !error.Code.EndsWith("_required", StringComparison.Ordinal) || error.Code == "handoff_boundary_unavailable";
        var path = error.ArgumentPath ?? (error.Code switch
        {
            "query_required" or "query_too_long" => "/query",
            "invalid_exclude_query" => "/excludeQuery",
            "invalid_regex" => error.Message.Contains("excludeQuery", StringComparison.Ordinal) ? "/excludeQuery" : "/query",
            "targets_required" or "invalid_targets" or "target_limit_exceeded" => "/targets",
            "file_id_required" or "invalid_file_id" => "/fileId",
            "invalid_date_offset" => "/dateOffsetDays",
            "invalid_bucket_size" or "count_bucket_range_required" or "unsupported_time_bucket" or "count_bucket_limit_exceeded" => "/bucketSize",
            "invalid_relative_window" or "relative_window_limit_exceeded" => "/relativeWindow",
            "invalid_timeout" => "/timeoutMilliseconds",
            "invalid_line_count" => dataType == typeof(LogMonitorResult) ? "/maxLines" : "/count",
            "invalid_file_limit" => "/maxFiles",
            "invalid_hit_limit" => "/maxHitsPerFile",
            "invalid_total_hit_limit" => "/maxTotalHits",
            "invalid_query_hit_limit" => "/maxQueryHits",
            "invalid_excerpt_limit" => "/maxExcerptCharacters",
            "invalid_sample_count" => "/sampleCount",
            "invalid_sample_strategy" => "/sampleStrategy",
            "invalid_observation_period" => "/observeForMilliseconds",
            _ => (string?)null
        });
        var scope = fileId != null ? "file" : continuity ? "continuity" : path != null ? "argument" : "request";
        var recovery = scope == "argument" ? "correct_arguments" : continuity ? "report_gap"
            : error.Code is "unknown_target" or "target_kind_mismatch" ? "rediscover"
            : error.IsRetryable ? "retry_later" : "report_failure";
        return new(error.Code, scope, error.Message, recovery, path, fileId, error.Reason);
    }

    private static CallToolResult Serialize(McpToolEnvelope envelope)
    {
        var json = JsonSerializer.SerializeToElement(envelope, McpV2Tools.JsonOptions);
        return new() { IsError = envelope.Status == "error", StructuredContent = json,
            Content = [new TextContentBlock { Text = json.GetRawText() }] };
    }

    private static readonly HashSet<string> Removed = new(StringComparer.Ordinal)
    {
        "errors", "error", "nextCursor", "contractVersion", "resultMode", "bucketMode", "requestedStartLine",
        "isPageComplete", "isTraversalComplete", "incompleteReasons", "pageIncompleteReasons"
    };
    private static string Rename(string name) => name is "isCountExact" or "isQueryComplete" or "isComplete" ? "countExact" : name;

    private static void NormalizeData(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            foreach (var property in obj.ToArray())
            {
                if (Removed.Contains(property.Key)) { obj.Remove(property.Key); continue; }
                if (property.Value != null) NormalizeData(property.Value);
                var name = Rename(property.Key);
                if (name != property.Key) { obj.Remove(property.Key); obj[name] = property.Value; }
            }
        }
        else if (node is JsonArray array)
            foreach (var item in array) if (item != null) NormalizeData(item);
    }

    internal static JsonElement Schema<T>()
    {
        var options = McpLogTools.CreateSerializerOptions(true);
        var original = AIJsonUtilities.CreateJsonSchema(typeof(LogOperationEnvelope<T>), serializerOptions: options,
            inferenceOptions: new() { TransformSchemaNode = McpResponseJsonPolicy.TransformSchema });
        var shared = McpResponseProjector.ShareProvenanceSchema(original, options);
        var root = JsonNode.Parse(shared.GetRawText())!.AsObject();
        var data = root["properties"]!["result"]!.DeepClone();
        NormalizeSchema(data);
        data["description"] = typeof(T) == typeof(McpLogServerStatus)
            ? "Server readiness and diagnostics, including when the catalog check reports an error. Null when no readiness result is available."
            : "Operation data. Null on rejection or wholly unevaluable scope.";
        if (typeof(T) == typeof(LogSearchResult) || typeof(T) == typeof(LogCountResult))
        {
            var properties = data["properties"]!;
            properties["summary"] = new JsonObject { ["type"] = "string", ["description"] = "Cumulative observed results." };
            properties["scope"] = new JsonObject { ["const"] = "disk_snapshot" };
            if (typeof(T) == typeof(LogCountResult))
                properties["progressOnly"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["description"] = "Cumulative totals so far. File details, buckets and requested samples follow when the count ends."
                };
            properties["searchFinished"] = new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "True when the query has ended, including at the sample cap. Check countExact for numeric reliability."
            };
            properties["evidenceQuality"] = new JsonObject
            {
                ["enum"] = new JsonArray("verified", "unverified", "limited", "in_progress"),
                ["description"] = "Unverified means uncertain contents. Limited means incomplete coverage or file issues."
            };
            var required = (data["required"] ??= new JsonArray()).AsArray();
            foreach (var name in new[] { "summary", "scope", "searchFinished", "countExact", "evidenceQuality" })
                if (!required.Any(item => item!.GetValue<string>() == name))
                    required.Add(name);
        }
        data["properties"]!["isTruncated"] = new JsonObject { ["type"] = "boolean" };
        data["properties"]!["truncationReasons"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } };
        var schema = JsonNode.Parse("""
        {
          "type":"object","additionalProperties":false,
          "required":["schemaVersion","requestId","catalogRevision","status","nextAction","data","notices","issues","continuation"],
          "properties":{
            "schemaVersion":{"type":"integer"},
            "requestId":{"type":"string"},"catalogRevision":{"type":"string"},
            "status":{"type":"string","enum":["success","partial","error"],"description":"Partial means available evidence with file issues. Error means rejected or wholly unevaluable."},
            "nextAction":{"type":"string","enum":["continue","report_results","correct_arguments","report_gap","rediscover","report_failure"],
              "description":"Continue only with the returned tool and cursor. For report_results, answer with the observed evidence and disclose notices and issues."},
            "notices":{"type":"array","items":{"type":"object","additionalProperties":false,
              "required":["code","message"],"properties":{"code":{"type":"string","enum":["snapshot_integrity_unverified","query_hit_limit"]},
                "message":{"type":"string"},"fileId":{"type":"string"},"fileIds":{"type":"array","items":{"type":"string"}},
                "omittedFileCount":{"type":"integer","minimum":1}}}},
            "issues":{"type":"array","items":{"type":"object","additionalProperties":false,
              "required":["code","scope","message","recovery"],"properties":{
                "code":{"type":"string"},"scope":{"type":"string","enum":["argument","request","file","continuity"]},
                "message":{"type":"string"},"recovery":{"type":"string","enum":["correct_arguments","report_gap","rediscover","retry_later","report_failure","report_results"]},
                "argumentPath":{"type":"string","description":"JSON Pointer to the invalid argument."},"fileId":{"type":"string"},
                "reason":{"type":"string","enum":["session_limit_exceeded","memory_budget_exceeded","query_too_large"]}}}},
            "continuation":{"type":["object","null"],"additionalProperties":false,"required":["tool","cursor"],"properties":{
              "tool":{"type":"string","enum":["continue_disk_search","continue_disk_count","poll_log_monitor"]},"cursor":{"type":"string"}}}
          }
        }
        """)!.AsObject();
        schema["properties"]!["schemaVersion"]!["const"] = SchemaVersion;
        schema["properties"]!["data"] = data;
        if (data["properties"]!["provenanceTable"] != null)
            schema["$defs"] = root["$defs"]!.DeepClone();
        return JsonSerializer.SerializeToElement(schema, McpV2Tools.JsonOptions);
    }

    private static void NormalizeSchema(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            if (obj["properties"] is JsonObject properties)
            {
                foreach (var property in properties.ToArray())
                {
                    if (Removed.Contains(property.Key) || property.Key == "provenance") { properties.Remove(property.Key); continue; }
                    var name = Rename(property.Key);
                    if (name != property.Key)
                    {
                        properties.Remove(property.Key); properties[name] = property.Value;
                        property.Value!["description"] = property.Key == "isCountExact"
                            ? "File coverage. Omitted when identical to the overall flag."
                            : "True for full verified coverage.";
                    }
                    if (name == "timestampCoverage")
                        property.Value!["description"] = "Timestamp filtering coverage or requested diagnostics.";
                    if (name == "pageMatchingLineCount" || name == "pageMatchOccurrenceCount")
                        property.Value!["description"] = "This page only. Omitted when equal to cumulative totals.";
                    if (name == "stopReason")
                        property.Value!["description"] = "Why this response ended. Only continuation permits advancing the query.";
                    if (name == "handoffCursor")
                        property.Value!["description"] = "Opt-in boundary for start_log_monitor_from_snapshot, available after the scan finishes with verified file contents.";
                }
                if (properties.ContainsKey("provenanceRefs")) obj.Remove("oneOf");
                if (properties.ContainsKey("provenanceTable")) obj.Remove("allOf");
                if (properties.ContainsKey("bucketCounts"))
                {
                    properties.Remove("buckets"); obj.Remove("oneOf");
                    obj["if"] = new JsonObject
                    {
                        ["properties"] = new JsonObject
                        {
                            ["bucketSize"] = new JsonObject { ["enum"] = new JsonArray("minute", "hour", "day") },
                            ["searchFinished"] = new JsonObject { ["const"] = true }
                        },
                        ["required"] = new JsonArray("bucketSize", "searchFinished")
                    };
                }
            }
            if (obj["required"] is JsonArray required)
            {
                var names = required.Select(n => n!.GetValue<string>()).Where(n => !Removed.Contains(n) && n is not ("provenance" or "buckets")).Select(Rename).Distinct().ToArray();
                obj["required"] = new JsonArray(names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
            }
            if (obj["description"] is JsonValue description && description.TryGetValue<string>(out var text))
            {
                if (text.Contains("growth", StringComparison.OrdinalIgnoreCase) || text.Contains("file_grew", StringComparison.Ordinal) || text.Contains("countsOnly", StringComparison.Ordinal))
                    obj.Remove("description");
                else
                    obj["description"] = text.Replace("isComplete", "countExact", StringComparison.Ordinal).Replace("isQueryComplete", "countExact", StringComparison.Ordinal);
            }
            foreach (var property in obj.ToArray()) if (property.Value != null) NormalizeSchema(property.Value);
        }
        else if (node is JsonArray array)
            foreach (var item in array) if (item != null) NormalizeSchema(item);
    }
}
