using System.Collections.Concurrent;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using SWCP.Contracts;
using llmWorker.Services;

namespace llmWorker;

public sealed class Worker : BackgroundService
{
    private readonly ILogger<Worker> logger;
    private readonly NatsConnection nats;
    private readonly INatsJSContext jetStream;
    private readonly IConfiguration? configuration;
    private readonly LlmTaskMessageHandler messageHandler;

    public Worker(
        ILogger<Worker> logger,
        NatsConnection nats,
        INatsJSContext jetStream,
        LlmTaskProcessor processor,
        IConfiguration? configuration = null)
    {
        this.logger = logger;
        this.nats = nats;
        this.jetStream = jetStream;
        this.configuration = configuration;
        messageHandler = new LlmTaskMessageHandler(
            logger,
            processor.CompleteAsync,
            PublishWorkStartedAsync,
            PublishResultAsync,
            PublishDeadLetterAsync);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var localMaxConcurrent = Math.Max(1,
            configuration?.GetValue<int?>("LocalLlm:MaxConcurrent")
            ?? configuration?.GetValue<int?>("VLLM_MAX_NUM_SEQS")
            ?? 4);
        var localMaxAckPending = Math.Max(localMaxConcurrent,
            configuration?.GetValue<int?>("LocalLlm:MaxAckPending")
            ?? localMaxConcurrent);
        var localAckWait = TimeSpan.FromSeconds(Math.Max(30,
            configuration?.GetValue<int?>("LocalLlm:AckWaitSeconds") ?? 180));

        var azureMaxConcurrent = Math.Max(1,
            configuration?.GetValue<int?>("AzureAIFoundry:MaxConcurrent") ?? 16);
        var azureMaxAckPending = Math.Max(azureMaxConcurrent,
            configuration?.GetValue<int?>("AzureAIFoundry:MaxAckPending") ?? 50);
        var azureAckWait = TimeSpan.FromSeconds(Math.Max(30,
            configuration?.GetValue<int?>("AzureAIFoundry:AckWaitSeconds") ?? 60));

        await jetStream.CreateOrUpdateStreamAsync(
            new StreamConfig(Messaging.LlmTasksStream,
                [Messaging.LlmAzureTaskSubject, Messaging.LlmLocalTaskSubject])
            {
                Retention = StreamConfigRetention.Workqueue,
                DuplicateWindow = TimeSpan.FromMinutes(10)
            }, stoppingToken);
        await jetStream.CreateOrUpdateStreamAsync(
            new StreamConfig(Messaging.LlmResultsStream, [Messaging.LlmResultSubject])
            {
                Retention = StreamConfigRetention.Workqueue,
                DuplicateWindow = TimeSpan.FromMinutes(10)
            }, stoppingToken);
        await jetStream.CreateOrUpdateStreamAsync(
            new StreamConfig(Messaging.LlmTasksDlqStream, [Messaging.LlmTasksDlqSubject])
            {
                Retention = StreamConfigRetention.Limits,
                MaxAge = TimeSpan.FromDays(7)
            }, stoppingToken);

        var azureConsumer = await CreateConsumerAsync(
            Messaging.LlmAzureTaskConsumer,
            Messaging.LlmAzureTaskSubject,
            azureMaxAckPending,
            azureAckWait,
            stoppingToken);
        var localConsumer = await CreateConsumerAsync(
            Messaging.LlmLocalTaskConsumer,
            Messaging.LlmLocalTaskSubject,
            localMaxAckPending,
            localAckWait,
            stoppingToken);

        logger.LogInformation(
            "LLM worker consuming Azure (maxConcurrent={AzureMaxConcurrent}, maxAckPending={AzureMaxAckPending}) and local (maxConcurrent={LocalMaxConcurrent}, maxAckPending={LocalMaxAckPending}) JetStream task subjects",
            azureMaxConcurrent, azureMaxAckPending, localMaxConcurrent, localMaxAckPending);
        await Task.WhenAll(
            ConsumeAsync(azureConsumer, azureMaxConcurrent, stoppingToken),
            ConsumeAsync(localConsumer, localMaxConcurrent, stoppingToken));
    }

    private Task<INatsJSConsumer> CreateConsumerAsync(
        string name,
        string subject,
        long maxAckPending,
        TimeSpan ackWait,
        CancellationToken cancellationToken) =>
        jetStream.CreateOrUpdateConsumerAsync(
            Messaging.LlmTasksStream,
            new ConsumerConfig(name)
            {
                FilterSubject = subject,
                AckWait = ackWait,
                MaxAckPending = maxAckPending,
                MaxDeliver = LlmRetryPolicy.MaxDeliveries
            },
            cancellationToken).AsTask();

    private async Task ConsumeAsync(INatsJSConsumer consumer, int maxConcurrent, CancellationToken stoppingToken)
    {
        using var concurrencyLimiter = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        var inFlight = new ConcurrentDictionary<Task, byte>();
        var consumeOpts = new NatsJSConsumeOpts { MaxMsgs = maxConcurrent };

        try
        {
            await foreach (var message in consumer.ConsumeAsync<LlmTask>(opts: consumeOpts, cancellationToken: stoppingToken))
            {
                await concurrencyLimiter.WaitAsync(stoppingToken);
                var task = ProcessMessageWithPermitAsync(message, concurrencyLimiter, stoppingToken);
                inFlight.TryAdd(task, 0);
                _ = task.ContinueWith(
                    completed => inFlight.TryRemove(completed, out _),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        finally
        {
            if (!inFlight.IsEmpty)
            {
                await Task.WhenAll(inFlight.Keys);
            }
        }
    }

    private async Task ProcessMessageWithPermitAsync(
        INatsJSMsg<LlmTask> message,
        SemaphoreSlim concurrencyLimiter,
        CancellationToken stoppingToken)
    {
        try
        {
            await HandleMessageAsync(message, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            try
            {
                await message.NakAsync();
            }
            catch
            {
            }
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Unhandled error while processing LLM task message");
        }
        finally
        {
            concurrencyLimiter.Release();
        }
    }

    private async Task HandleMessageAsync(INatsJSMsg<LlmTask> message, CancellationToken stoppingToken)
    {
        try
        {
            message.EnsureSuccess();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Invalid LLM task payload; copying to DLQ");
            await jetStream.PublishAsync(Messaging.LlmTasksDlqSubject, message.Data,
                cancellationToken: stoppingToken);
            await message.AckAsync(cancellationToken: stoppingToken);
            return;
        }

        var task = message.Data;
        if (task is null)
        {
            await message.AckAsync(cancellationToken: stoppingToken);
            return;
        }

        var attempt = message.Metadata?.NumDelivered ?? 1UL;
        await messageHandler.HandleAsync(
            task,
            attempt,
            stoppingToken,
            cancellationToken => message.AckAsync(cancellationToken: cancellationToken).AsTask(),
            (delay, cancellationToken) => message.NakAsync(delay, cancellationToken).AsTask());
    }

    private Task PublishWorkStartedAsync(
        SubmissionWorkStarted workStarted,
        string? traceParent,
        CancellationToken cancellationToken)
    {
        var headers = new NatsHeaders();
        if (!string.IsNullOrWhiteSpace(traceParent))
        {
            headers.Add(Messaging.TraceParentHeader, traceParent);
        }

        return nats.PublishAsync(
            Messaging.WorkStartedSubject,
            workStarted,
            headers: headers,
            cancellationToken: cancellationToken).AsTask();
    }

    private async Task PublishDeadLetterAsync(LlmTask task, CancellationToken cancellationToken)
    {
        await jetStream.PublishAsync(
            Messaging.LlmTasksDlqSubject,
            task,
            cancellationToken: cancellationToken);
    }

    private Task PublishResultAsync(LlmResult result, string? traceParent, CancellationToken cancellationToken)
    {
        var headers = new NatsHeaders
        {
            { "Nats-Msg-Id", $"{result.SubmissionId:D}-llm-result" }
        };
        headers.Add(Messaging.TraceParentHeader, traceParent ?? Messaging.CurrentOrNewTraceParent());
        return jetStream.PublishAsync(
            Messaging.LlmResultSubject,
            result,
            headers: headers,
            cancellationToken: cancellationToken).AsTask();
    }
}
