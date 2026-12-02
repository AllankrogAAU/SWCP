using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using coreApi.Models;
using coreApi.Services;
using llmWorker.Services;
using Microsoft.Extensions.Configuration;
using SWCP.Contracts;

if (args.Length != 3)
{
    Console.Error.WriteLine(
        "Usage: RoutingReplay <input.jsonl> <output-directory> <local-llm-base-url>");
    return 2;
}

var inputPath = Path.GetFullPath(args[0]);
var outputDirectory = Path.GetFullPath(args[1]);
var localLlmBaseUrl = args[2].TrimEnd('/');
var records = File.ReadLines(inputPath)
    .Where(line => !string.IsNullOrWhiteSpace(line))
    .Select(line => JsonSerializer.Deserialize<ReplayInput>(line)
        ?? throw new InvalidDataException("A replay input row was empty."))
    .ToArray();

if (records.Length != 700 ||
    records.Select(record => record.RecordId).Distinct().Count() != 700 ||
    records.GroupBy(record => record.Category).Any(group => group.Count() != 50))
{
    throw new InvalidDataException(
        $"Expected exactly 700 unique records (50/category); found {records.Length}.");
}

Directory.CreateDirectory(outputDirectory);
var configuration = new ConfigurationBuilder()
    .AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["LocalLlm:ModelName"] = "qwen3-14b-awq",
        ["LocalLlm:EscalateDiagnosisConfidence"] = "uncertain,guessing",
        ["LocalLlm:EscalateRootCauseCategories"] = "pointer_memory",
        ["LocalLlm:EscalateErrorTypes"] = "wrong_output,runtime_error"
    })
    .Build();
var processor = new LlmTaskProcessor(configuration, new ReplayHttpClientFactory(localLlmBaseUrl));
var errorTypeResults = new List<ErrorTypeResult>(records.Length);

foreach (var record in records)
{
    var sandboxResult = DeserializeSandbox(record);
    var shouldEscalate = LocalLlmRouting.ShouldRouteToAzureByErrorType(
        configuration,
        sandboxResult,
        out var errorType);
    errorTypeResults.Add(new ErrorTypeResult(
        record,
        errorType,
        shouldEscalate,
        shouldEscalate ? $"error type '{errorType}' is configured for escalation" : ""));
}

WriteCsv(
    Path.Combine(outputDirectory, "error_type_qwen3-14b-awq.csv"),
    [
        "source_run_id", "model_name", "record_id", "category", "error_type",
        "escalate_to_azure", "reason"
    ],
    errorTypeResults.Select(result => new[]
    {
        "complete-2705314a6a",
        "qwen3-14b-awq",
        result.Record.RecordId.ToString(CultureInfo.InvariantCulture),
        result.Record.Category,
        result.ErrorType,
        result.ShouldEscalate.ToString().ToLowerInvariant(),
        result.Reason
    }));

using var semaphore = new SemaphoreSlim(10);
var selfEvaluationResults = new ConcurrentBag<SelfEvaluationResult>();
var completed = 0;
var tasks = records.Select(async record =>
{
    await semaphore.WaitAsync();
    try
    {
        var assignment = new Assignment
        {
            Title = record.AssignmentTitle,
            Description = record.AssignmentDescription,
            TaskFocus = record.TeacherFocus
        };
        var submission = new Submission
        {
            Id = Guid.Parse(record.SubmissionId),
            AssignmentId = Guid.Empty,
            SourceCode = record.SourceCode,
            Action = "submit",
            LlmBackend = "local",
            StandardInput = record.StandardInput
        };
        var prompt = SubmissionPromptBuilder.Build(
            assignment,
            submission,
            DeserializeSandbox(record));
        var completion = await processor.CompleteAsync(
            new LlmTask(
                submission.Id,
                "local",
                prompt.SystemPrompt,
                prompt.UserPrompt,
                prompt.Parameters,
                EvaluationMode: prompt.EvaluationMode,
                SandboxFailed: prompt.SandboxFailed),
            CancellationToken.None);
        var reasons = new List<string>();
        var diagnosisConfidence = completion.DiagnosisConfidence?.Trim().ToLowerInvariant();
        var rootCauseCategory = completion.RootCauseCategory?.Trim().ToLowerInvariant();
        if (diagnosisConfidence is "uncertain" or "guessing")
        {
            reasons.Add($"diagnosis confidence '{diagnosisConfidence}'");
        }
        if (rootCauseCategory == "pointer_memory")
        {
            reasons.Add($"root-cause category '{rootCauseCategory}'");
        }
        selfEvaluationResults.Add(new SelfEvaluationResult(
            record,
            completion.DiagnosisConfidence ?? "",
            completion.RootCauseCategory ?? "",
            reasons.Count > 0,
            string.Join("; ", reasons),
            ""));
    }
    catch (Exception exception)
    {
        selfEvaluationResults.Add(new SelfEvaluationResult(
            record,
            "",
            "",
            false,
            "",
            $"{exception.GetType().Name}: {exception.Message}"));
    }
    finally
    {
        semaphore.Release();
        var current = Interlocked.Increment(ref completed);
        if (current % 25 == 0 || current == records.Length)
        {
            Console.WriteLine($"Qwen replay inference: {current}/{records.Length}");
        }
    }
});

await Task.WhenAll(tasks);
var orderedSelfEvaluationResults = selfEvaluationResults
    .OrderBy(result => result.Record.RecordId)
    .ToArray();
WriteCsv(
    Path.Combine(outputDirectory, "self_evaluation_qwen3-14b-awq.csv"),
    [
        "source_run_id", "model_name", "record_id", "category", "diagnosis_confidence",
        "root_cause_category", "escalate_to_azure", "reason", "inference_error"
    ],
    orderedSelfEvaluationResults.Select(result => new[]
    {
        "complete-2705314a6a",
        "qwen3-14b-awq",
        result.Record.RecordId.ToString(CultureInfo.InvariantCulture),
        result.Record.Category,
        result.DiagnosisConfidence,
        result.RootCauseCategory,
        result.ShouldEscalate.ToString().ToLowerInvariant(),
        result.Reason,
        result.Error
    }));

Console.WriteLine(
    $"error_type: {errorTypeResults.Count(result => result.ShouldEscalate)}/{records.Length} escalated");
Console.WriteLine(
    $"self_evaluation: {orderedSelfEvaluationResults.Count(result => result.ShouldEscalate)}/{records.Length} escalated; " +
    $"{orderedSelfEvaluationResults.Count(result => result.Error.Length > 0)} inference errors");
Console.WriteLine($"Results: {outputDirectory}");
return orderedSelfEvaluationResults.Any(result => result.Error.Length > 0) ? 1 : 0;

static SandboxResult DeserializeSandbox(ReplayInput record) =>
    JsonSerializer.Deserialize<SandboxResult>(record.SandboxOutput)
    ?? throw new InvalidDataException($"Missing sandbox result for record {record.RecordId}.");

static void WriteCsv(string path, IEnumerable<string> header, IEnumerable<string[]> rows)
{
    using var writer = new StreamWriter(path, false);
    writer.WriteLine(string.Join(",", header.Select(EscapeCsv)));
    foreach (var row in rows)
    {
        writer.WriteLine(string.Join(",", row.Select(EscapeCsv)));
    }
}

static string EscapeCsv(string value) =>
    $"\"{value.Replace("\"", "\"\"")}\"";

sealed record ReplayInput(
    [property: JsonPropertyName("recordId")] int RecordId,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("submissionId")] string SubmissionId,
    [property: JsonPropertyName("assignmentTitle")] string AssignmentTitle,
    [property: JsonPropertyName("assignmentDescription")] string AssignmentDescription,
    [property: JsonPropertyName("teacherFocus")] string TeacherFocus,
    [property: JsonPropertyName("sourceCode")] string SourceCode,
    [property: JsonPropertyName("standardInput")] string StandardInput,
    [property: JsonPropertyName("sandboxOutput")] string SandboxOutput);

sealed record ErrorTypeResult(
    ReplayInput Record,
    string ErrorType,
    bool ShouldEscalate,
    string Reason);

sealed record SelfEvaluationResult(
    ReplayInput Record,
    string DiagnosisConfidence,
    string RootCauseCategory,
    bool ShouldEscalate,
    string Reason,
    string Error);

sealed class ReplayHttpClientFactory(string baseUrl) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new()
    {
        BaseAddress = new Uri(baseUrl)
    };
}
