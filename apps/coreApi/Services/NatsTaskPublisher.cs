using System.Diagnostics;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using SWCP.Contracts;

namespace coreApi.Services;

public class NatsTaskPublisher
{
    private readonly INatsJSContext? _jetStream;
    private readonly SemaphoreSlim _sandboxInitLock = new(1, 1);
    private bool _sandboxStreamsInitialized;
    private readonly SemaphoreSlim _routingInitLock = new(1, 1);
    private bool _routingStreamInitialized;
    private readonly SemaphoreSlim _llmInitLock = new(1, 1);
    private bool _llmStreamInitialized;

    public NatsTaskPublisher()
    {
    }

    public NatsTaskPublisher(INatsJSContext jetStream)
    {
        _jetStream = jetStream;
    }

    private async ValueTask EnsureSandboxStreamsAsync(CancellationToken cancellationToken)
    {
        if (_sandboxStreamsInitialized || _jetStream is null) return;
        await _sandboxInitLock.WaitAsync(cancellationToken);
        try
        {
            if (_sandboxStreamsInitialized) return;
            await _jetStream.CreateOrUpdateStreamAsync(
                new StreamConfig(Messaging.SandboxTasksStream, [Messaging.SandboxTaskSubject])
                {
                    Retention = StreamConfigRetention.Workqueue,
                    DuplicateWindow = TimeSpan.FromMinutes(10)
                }, cancellationToken);
            await _jetStream.CreateOrUpdateStreamAsync(
                new StreamConfig(Messaging.SandboxTasksDlqStream, [Messaging.SandboxTasksDlqSubject])
                {
                    Retention = StreamConfigRetention.Limits,
                    MaxAge = TimeSpan.FromDays(7)
                }, cancellationToken);
            _sandboxStreamsInitialized = true;
        }
        finally
        {
            _sandboxInitLock.Release();
        }
    }

    private async ValueTask EnsureLlmStreamAsync(CancellationToken cancellationToken)
    {
        if (_llmStreamInitialized || _jetStream is null) return;
        await _llmInitLock.WaitAsync(cancellationToken);
        try
        {
            if (_llmStreamInitialized) return;
            await _jetStream.CreateOrUpdateStreamAsync(
                new StreamConfig(Messaging.LlmTasksStream,
                    [Messaging.LlmAzureTaskSubject, Messaging.LlmLocalTaskSubject])
                {
                    Retention = StreamConfigRetention.Workqueue,
                    DuplicateWindow = TimeSpan.FromMinutes(10)
                }, cancellationToken);
            _llmStreamInitialized = true;
        }
        finally
        {
            _llmInitLock.Release();
        }
    }

    public virtual async Task PublishSandboxTaskAsync(
        SandboxTask task,
        CancellationToken cancellationToken,
        int attempt = 0)
    {
        if (_jetStream is null) return;
        await EnsureSandboxStreamsAsync(cancellationToken);

        var headers = new NatsHeaders
        {
            { "Nats-Msg-Id", Messaging.SandboxMessageId(task.SubmissionId, attempt) },
            { Messaging.TraceParentHeader, task.TraceParent ?? Messaging.CurrentOrNewTraceParent() }
        };
        await _jetStream.PublishAsync(
            Messaging.SandboxTaskSubject,
            task,
            headers: headers,
            cancellationToken: cancellationToken);
    }

    private async ValueTask EnsureRoutingStreamAsync(CancellationToken cancellationToken)
    {
        if (_routingStreamInitialized || _jetStream is null) return;
        await _routingInitLock.WaitAsync(cancellationToken);
        try
        {
            if (_routingStreamInitialized) return;
            await _jetStream.CreateOrUpdateStreamAsync(
                new StreamConfig(Messaging.RoutingTasksStream, [Messaging.RoutingTaskSubject])
                {
                    Retention = StreamConfigRetention.Workqueue,
                    DuplicateWindow = TimeSpan.FromMinutes(10)
                }, cancellationToken);
            _routingStreamInitialized = true;
        }
        finally
        {
            _routingInitLock.Release();
        }
    }

    public virtual async Task PublishRoutingTaskAsync(
        RoutingTask task,
        CancellationToken cancellationToken,
        int attempt = 0)
    {
        if (_jetStream is null) return;
        await EnsureRoutingStreamAsync(cancellationToken);

        var headers = new NatsHeaders
        {
            { "Nats-Msg-Id", Messaging.RoutingMessageId(task.SubmissionId, attempt) },
            { Messaging.TraceParentHeader, task.TraceParent ?? Messaging.CurrentOrNewTraceParent() }
        };
        await _jetStream.PublishAsync(
            Messaging.RoutingTaskSubject,
            task,
            headers: headers,
            cancellationToken: cancellationToken);
    }

    public virtual async Task PublishLlmTaskAsync(LlmTask task, CancellationToken cancellationToken)
    {
        if (_jetStream is null) return;
        await EnsureLlmStreamAsync(cancellationToken);

        var subject = task.Backend == "local"
            ? Messaging.LlmLocalTaskSubject
            : Messaging.LlmAzureTaskSubject;
        var headers = new NatsHeaders
        {
            { "Nats-Msg-Id", Messaging.LlmMessageId(task.SubmissionId, task.Backend) },
            { Messaging.TraceParentHeader, task.TraceParent ?? Messaging.CurrentOrNewTraceParent() }
        };
        await _jetStream.PublishAsync(subject, task, headers: headers, cancellationToken: cancellationToken);
    }
}
