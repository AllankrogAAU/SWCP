using SWCP.Contracts;

namespace coreApi.Services;

/// <summary>
/// Deterministic classification of sandbox execution outcomes for routing.
/// </summary>
public static class SandboxErrorClassifier
{
    public static class ErrorTypes
    {
        public const string CompileError = "compile_error";
        public const string CompileTimeout = "compile_timeout";
        public const string RuntimeCrash = "runtime_crash";
        public const string RuntimeTimeout = "runtime_timeout";
        public const string RuntimeError = "runtime_error";
        public const string WrongOutput = "wrong_output";
        public const string NoError = "no_error";
    }

    public static string Classify(SandboxResult result)
    {
        var primaryClassification = result.ErrorClassification?
            .Split(';', 2, StringSplitOptions.TrimEntries)[0]
            .Trim()
            .ToLowerInvariant();

        if (!result.Compilation.Success)
        {
            return primaryClassification == ErrorTypes.CompileTimeout
                ? ErrorTypes.CompileTimeout
                : ErrorTypes.CompileError;
        }

        if (result.TestResults.Count == 0 || result.TestResults.All(test => test.Passed))
        {
            return ErrorTypes.NoError;
        }

        var failedTests = result.TestResults.Where(test => !test.Passed).ToArray();
        if (primaryClassification == "run_timeout" || failedTests.Any(test => test.ExitCode == 124))
        {
            return ErrorTypes.RuntimeTimeout;
        }

        if (failedTests.Any(test => test.ExitCode is > 128 or < 0))
        {
            return ErrorTypes.RuntimeCrash;
        }

        if (failedTests.Any(test => test.ExitCode is not null and not 0))
        {
            return ErrorTypes.RuntimeError;
        }

        return ErrorTypes.WrongOutput;
    }

    public static SandboxRouterData BuildRouterData(SandboxResult result, out string errorClassification)
    {
        errorClassification = Classify(result);
        var testResults = result.TestResults
            .Select(test => new TestResultData(
                test.Passed,
                Truncate(test.Stdout, 78),
                Truncate(test.Stderr, 25),
                test.ExitCode ?? 0))
            .ToArray();

        return new SandboxRouterData(
            new CompilationData(
                result.Compilation.Success,
                Truncate(result.Compilation.Stderr, 25),
                Truncate(result.Compilation.Stdout, 78)),
            testResults,
            errorClassification);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length > maxLength ? value[..maxLength] : value;
}
