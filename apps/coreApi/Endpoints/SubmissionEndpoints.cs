using System.Security.Claims;
using System.Diagnostics;
using System.Text.Json;
using coreApi.Data;
using coreApi.Models;
using coreApi.Services;
using Microsoft.EntityFrameworkCore;
using NATS.Client.Core;
using SWCP.Contracts;

namespace coreApi.Endpoints;

public static class SubmissionEndpoints
{
    public static RouteGroupBuilder MapSubmissionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/submissions").WithTags("Submissions").RequireAuthorization();
        group.MapPost("/", Create);
        group.MapPost("/hint", Hint);
        group.MapPost("/run", Run);
        group.MapPost("/{id:guid}/cancel", Cancel);
        group.MapGet("/{id:guid}", Get);
        group.MapGet("/{id:guid}/events", Events);
        group.MapGet("/", ListMine);
        return group;
    }

    private static async Task<IResult> Create(
        CreateSubmissionRequest request,
        ClaimsPrincipal principal,
        CoreDbContext database,
        NatsTaskPublisher publisher,
        ISubmissionRouter submissionRouter,
        SubmissionEvents events,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Unauthorized();
        }

        var requestTimer = Stopwatch.StartNew();
        var traceParent = Activity.Current?.Id ?? Messaging.CurrentOrNewTraceParent();
        var logger = loggerFactory.CreateLogger("coreApi.SubmissionEndpoints");

        if (request.SourceCode.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(request.SourceCode) > 1_000_000)
        {
            return Results.BadRequest(new { error = "Source code must be non-empty and at most 1 MB UTF-8." });
        }

        if (request.StandardInput is null ||
            System.Text.Encoding.UTF8.GetByteCount(request.StandardInput) > 64 * 1024)
        {
            return Results.BadRequest(new { error = "Standard input must be a string of at most 64 KB UTF-8." });
        }

        var backend = request.LlmBackend.Trim().ToLowerInvariant();
        if (backend is not ("azure" or "local"))
        {
            return Results.BadRequest(new { error = "LlmBackend must be 'azure' or 'local'." });
        }

        var action = request.Action.Trim().ToLowerInvariant();
        if (action is not ("submit" or "hint" or "run"))
        {
            return Results.BadRequest(new { error = "Action must be 'submit', 'hint', or 'run'." });
        }

        var assignment = await database.Assignments
            .SingleOrDefaultAsync(item => item.Id == request.AssignmentId, cancellationToken);
        if (assignment is null)
        {
            return Results.NotFound(new { error = "Assignment not found." });
        }

        if (action != "run")
        {
            try
            {
                backend = await submissionRouter.RouteAsync(
                    assignment.TaskFocus,
                    request.SourceCode,
                    cancellationToken);
            }
            catch (HttpRequestException exception)
            {
                logger.LogError(exception, "DeBERTa routing service is unavailable.");
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Automatic submission routing is unavailable.");
            }
            catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(exception, "DeBERTa routing request timed out.");
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Automatic submission routing timed out.");
            }
            catch (InvalidDataException exception)
            {
                logger.LogError(exception, "DeBERTa routing service returned an invalid response.");
                return Results.Problem(
                    statusCode: StatusCodes.Status502BadGateway,
                    title: "Automatic submission routing returned an invalid response.");
            }
        }

        var submission = new Submission
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            AssignmentId = assignment.Id,
            SourceCode = request.SourceCode,
            Action = action,
            LlmBackend = backend,
            StandardInput = request.StandardInput,
            Status = SubmissionStatus.PENDING,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        await using (var transaction = await database.Database.BeginTransactionAsync(cancellationToken))
        {
            var lockedUser = database.Database.IsRelational()
                ? await database.Users
                    .FromSqlInterpolated($"SELECT * FROM \"Users\" WHERE \"Id\" = {userId} FOR UPDATE")
                    .SingleOrDefaultAsync(cancellationToken)
                : await database.Users.SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);
            if (lockedUser is null)
            {
                return Results.Unauthorized();
            }

            var activeSubmission = await database.Submissions
                .Where(item => item.UserId == userId &&
                    item.Status != SubmissionStatus.COMPLETED && item.Status != SubmissionStatus.FAILED)
                .OrderByDescending(item => item.UpdatedAtUtc)
                .Select(item => new { item.Id, item.Status })
                .FirstOrDefaultAsync(cancellationToken);
            if (activeSubmission is not null)
            {
                return Results.Conflict(new
                {
                    error = "Wait for your current code action to finish before starting another.",
                    activeSubmissionId = activeSubmission.Id,
                    status = activeSubmission.Status
                });
            }

            database.Submissions.Add(submission);

            var state = await database.UserAssignmentStates.
                 SingleOrDefaultAsync( 
                x => x.UserId == userId && x.AssignmentId == assignment.Id,cancellationToken);

                if (state is null)
                {
                    state = new UserAssignmentState
                    {
                        UserId = userId,
                        AssignmentId = assignment.Id,
                        CurrentCode = request.SourceCode,
                        UpdatedAtUtc = DateTimeOffset.UtcNow
                    };

                    database.UserAssignmentStates.Add(state);
                }
                else
                {
                    state.CurrentCode = request.SourceCode;
                    state.UpdatedAtUtc = DateTimeOffset.UtcNow;
                }

            await database.SaveChangesAsync(cancellationToken);
            submission.Status = SubmissionStatus.SANDBOX_QUEUED;
            submission.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        var queueTimer = Stopwatch.StartNew();

        try
        {
            var testCases = action == "run"
                ? []
                : JsonSerializer.Deserialize<List<SandboxTestCase>>(assignment.TestCasesJson) ?? [];
            await publisher.PublishSandboxTaskAsync(new SandboxTask(
                submission.Id,
                assignment.Id,
                submission.SourceCode,
                ["-Wall", "-Wextra", "-O2", "-std=c11"],
                testCases,
                traceParent,
                assignment.HarnessSource,
                action == "run" ? submission.StandardInput : ""), cancellationToken);
            logger.LogInformation(
                "Pipeline stage completed {event_name} {stage} {submission_id} {trace_id} {duration_ms} {queue_publish_ms} {status} {backend} {attempt}",
                "pipeline.stage.completed", "submission_enqueue", submission.Id, TraceId(traceParent), requestTimer.ElapsedMilliseconds,
                queueTimer.ElapsedMilliseconds, "queued", backend, 0);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            try
            {
                submission.Status = SubmissionStatus.FAILED;
                submission.ErrorMessage = exception.Message;
                submission.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await database.SaveChangesAsync(cancellationToken);
            }
            catch (Exception dbEx)
            {
                logger.LogError(dbEx, "Failed to update submission {submission_id} status to FAILED after enqueue exception", submission.Id);
            }

            logger.LogError(exception,
                "Pipeline stage failed {event_name} {stage} {submission_id} {trace_id} {duration_ms} {status} {backend} {attempt} {error_type}",
                "pipeline.stage.failed", "submission_enqueue", submission.Id, TraceId(traceParent), requestTimer.ElapsedMilliseconds,
                "failed", backend, 0, exception.GetType().Name);
            throw;
        }

        return Results.Accepted($"/api/submissions/{submission.Id}", new SubmissionAcceptedResponse(submission.Id, submission.Status));
    }

    private static Task<IResult> Hint(
        CodeActionRequest request,
        ClaimsPrincipal principal,
        CoreDbContext database,
        NatsTaskPublisher publisher,
        ISubmissionRouter submissionRouter,
        SubmissionEvents events,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken) =>
        Create(new CreateSubmissionRequest(request.AssignmentId, request.SourceCode, request.LlmBackend, "hint"),
            principal, database, publisher, submissionRouter, events, loggerFactory, cancellationToken);

    private static Task<IResult> Run(
        CodeActionRequest request,
        ClaimsPrincipal principal,
        CoreDbContext database,
        NatsTaskPublisher publisher,
        ISubmissionRouter submissionRouter,
        SubmissionEvents events,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken) =>
        Create(new CreateSubmissionRequest(
                request.AssignmentId,
                request.SourceCode,
                request.LlmBackend,
                "run",
                request.StandardInput),
            principal, database, publisher, submissionRouter, events, loggerFactory, cancellationToken);

    private static async Task<IResult> Cancel(
        Guid id,
        ClaimsPrincipal principal,
        CoreDbContext database,
        SubmissionEvents events,
        CancellationToken cancellationToken)
    {
        var submission = await database.Submissions
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (submission is null)
        {
            return Results.NotFound();
        }

        var isTeacher = principal.IsInRole(UserRole.Teacher.ToString());
        if (!isTeacher && submission.UserId.ToString() != principal.FindFirstValue(ClaimTypes.NameIdentifier))
        {
            return Results.Forbid();
        }

        if (submission.Status is SubmissionStatus.COMPLETED or SubmissionStatus.FAILED)
        {
            return Results.Ok(ToResponse(submission));
        }

        submission.Status = SubmissionStatus.FAILED;
        submission.ErrorMessage = "Canceled by user.";
        submission.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await database.SaveChangesAsync(cancellationToken);
        await events.PublishAsync(submission, "failed", "Canceled by user.", 100, cancellationToken);

        return Results.Ok(ToResponse(submission));
    }

    private static async Task<IResult> Get(
        Guid id,
        ClaimsPrincipal principal,
        CoreDbContext database,
        CancellationToken cancellationToken)
    {
        var submission = await database.Submissions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (submission is null)
        {
            return Results.NotFound();
        }

        var isTeacher = principal.IsInRole(UserRole.Teacher.ToString());
        if (!isTeacher && submission.UserId.ToString() != principal.FindFirstValue(ClaimTypes.NameIdentifier))
        {
            return Results.Forbid();
        }

        return Results.Ok(ToResponse(submission));
    }

    private static async Task Events(
        Guid id,
        ClaimsPrincipal principal,
        CoreDbContext database,
        NatsConnection nats,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var submission = await database.Submissions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (submission is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var isTeacher = principal.IsInRole(UserRole.Teacher.ToString());
        if (!isTeacher && submission.UserId != userId)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.TryAdd("X-Accel-Buffering", "no");
        context.Response.Headers.Connection = "close";

        // Flush initial SSE connection header and comment immediately so clients & proxies know stream is open
        await context.Response.WriteAsync(": connected\n\n", cancellationToken);
        await context.Response.Body.FlushAsync(cancellationToken);

        // If the submission is already COMPLETED or FAILED, stream final result immediately and return
        if (submission.Status is SubmissionStatus.COMPLETED or SubmissionStatus.FAILED)
        {
            await SendSseEventAsync(context.Response, "completed", ToResponse(submission), cancellationToken);
            return;
        }

        // Keep-alive heartbeat task (every 15s)
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeatTask = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
                while (await timer.WaitForNextTickAsync(heartbeatCts.Token))
                {
                    await context.Response.WriteAsync(": ping\n\n", heartbeatCts.Token);
                    await context.Response.Body.FlushAsync(heartbeatCts.Token);
                }
            }
            catch (OperationCanceledException) { }
        }, heartbeatCts.Token);

        try
        {
            await foreach (var notification in nats.SubscribeAsync<SubmissionNotification>(
                Messaging.NotificationSubject(id),
                cancellationToken: cancellationToken))
            {
                var data = notification.Data;
                if (data is null) continue;

                if (data.EventType is "COMPLETED" or "FAILED" or "completed" or "failed" ||
                    data.Stage is "COMPLETED" or "FAILED")
                {
                    var completedSub = await database.Submissions.AsNoTracking()
                        .SingleOrDefaultAsync(item => item.Id == id, cancellationToken) ?? submission;
                    await SendSseEventAsync(context.Response, "completed", ToResponse(completedSub), cancellationToken);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client closed stream
        }
        finally
        {
            await heartbeatCts.CancelAsync();
            try { await heartbeatTask; } catch { }
        }
    }

    private static async Task SendSseEventAsync<T>(HttpResponse response, string eventType, T data, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await response.WriteAsync($"event: {eventType}\ndata: {json}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }

    private static async Task<IResult> ListMine(
        ClaimsPrincipal principal,
        CoreDbContext database,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Unauthorized();
        }

        var submissions = await database.Submissions.AsNoTracking()
            .Where(item => item.UserId == userId)
            .OrderByDescending(item => item.CreatedAtUtc)
            .Select(item => new SubmissionListResponse(
                item.Id, item.AssignmentId, item.Action, item.Status, item.TaskSolved, item.CreatedAtUtc))
            .ToListAsync(cancellationToken);
        return Results.Ok(submissions);
    }

    private static SubmissionResponse ToResponse(Submission item) => new(
        item.Id,
        item.AssignmentId,
        item.Action,
        item.LlmBackend,
        item.Status,
        item.RetryCount,
        item.GetSandboxOutput(),
        item.LlmFeedback,
        item.TaskSolved,
        item.ConfidenceScorePercent,
        item.DiagnosisConfidence,
        item.RootCauseCategory,
        item.ErrorMessage,
        item.CreatedAtUtc,
        item.UpdatedAtUtc);

    private static string? TraceId(string? traceParent) =>
        traceParent?.Split('-') is { Length: 4 } parts ? parts[1] : null;
}

public sealed record SubmissionListResponse(
    Guid SubmissionId,
    Guid AssignmentId,
    string Action,
    SubmissionStatus Status,
    bool? TaskSolved,
    DateTimeOffset CreatedAtUtc);