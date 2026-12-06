using System.Security.Cryptography;
using coreApi.Data;
using coreApi.Models;
using coreApi.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SWCP.Contracts;

namespace SWCP.Tests.Component;

public class FakeNatsTaskPublisher : NatsTaskPublisher
{
    private readonly Lock _sync = new();
    public Exception? NextSandboxPublishException { get; set; }
    public List<SandboxTask> PublishedSandboxTasks { get; } = [];
    public List<RoutingTask> PublishedRoutingTasks { get; } = [];
    public List<LlmTask> PublishedLlmTasks { get; } = [];

    public override Task PublishSandboxTaskAsync(SandboxTask task, CancellationToken cancellationToken, int attempt = 0)
    {
        if (NextSandboxPublishException is { } exception)
        {
            NextSandboxPublishException = null;
            throw exception;
        }

        lock (_sync)
        {
            PublishedSandboxTasks.Add(task);
        }
        return Task.CompletedTask;
    }

    public override Task PublishRoutingTaskAsync(RoutingTask task, CancellationToken cancellationToken, int attempt = 0)
    {
        lock (_sync)
        {
            PublishedRoutingTasks.Add(task);
        }
        return Task.CompletedTask;
    }

    public override Task PublishLlmTaskAsync(LlmTask task, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            PublishedLlmTasks.Add(task);
        }
        return Task.CompletedTask;
    }
}

public sealed class FakeSubmissionEvents : SubmissionEvents
{
    private readonly Lock _sync = new();
    public List<SubmissionNotification> PublishedNotifications { get; } = [];
    public List<(SubmissionNotification Notification, string? TraceParent)> PublishedEvents { get; } = [];

    public override Task PublishAsync(
        Submission submission,
        string eventType,
        string message,
        int percentComplete,
        CancellationToken cancellationToken,
        string? traceParent = null)
    {
        lock (_sync)
        {
            var notification = new SubmissionNotification(
                submission.Id,
                eventType,
                submission.Status.ToString(),
                message,
                percentComplete,
                DateTimeOffset.UtcNow);
            PublishedNotifications.Add(notification);
            PublishedEvents.Add((notification, traceParent));
        }
        return Task.CompletedTask;
    }
}

public sealed class CoreApiTestFixture : WebApplicationFactory<coreApi.Program>
{
    private readonly string _tempKeyDir;
    private readonly string? _postgresConnectionString;
    public FakeNatsTaskPublisher TaskPublisher { get; } = new();
    public FakeSubmissionEvents SubmissionEvents { get; } = new();
    public string DatabaseName { get; } = $"TestDb_{Guid.NewGuid():N}";

    public CoreApiTestFixture() : this(null)
    {
    }

    private CoreApiTestFixture(string? postgresConnectionString)
    {
        _postgresConnectionString = postgresConnectionString;
        _tempKeyDir = Path.Combine(Path.GetTempPath(), $"swcp-coreapi-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempKeyDir);
        Directory.CreateDirectory(Path.Combine(_tempKeyDir, "public"));
    }

    public static CoreApiTestFixture CreatePostgres(string connectionString) =>
        new(connectionString);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["Jwt:KeyDirectory"] = _tempKeyDir,
                ["Jwt:PublicKeyDirectory"] = Path.Combine(_tempKeyDir, "public"),
                ["Jwt:Issuer"] = "SWCP.CoreApi",
                ["Jwt:Audience"] = "SWCP.Client",
                ["SeedDevelopmentUsers"] = "false",
                ["SeedSampleAssignments"] = "false"
            };
            config.AddInMemoryCollection(settings);
        });

        builder.ConfigureServices(services =>
        {
            if (_postgresConnectionString is not null)
            {
                services.AddDbContext<CoreDbContext>(options =>
                    options.UseNpgsql(_postgresConnectionString));
            }
            else
            {
                services.AddDbContext<CoreDbContext>(options =>
                {
                    options.UseInMemoryDatabase(DatabaseName);
                    options.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning));
                });
            }

            services.RemoveAll<NatsTaskPublisher>();
            services.AddSingleton<NatsTaskPublisher>(TaskPublisher);

            services.RemoveAll<SubmissionEvents>();
            services.AddSingleton<SubmissionEvents>(SubmissionEvents);

            // Remove NATS background consumers during in-process component tests
            var hostedServices = services
                .Where(s => s.ServiceType == typeof(IHostedService) &&
                            (s.ImplementationType == typeof(SandboxResultConsumer) ||
                             s.ImplementationType == typeof(RoutingResultConsumer) ||
                             s.ImplementationType == typeof(LlmResultConsumer) ||
                             s.ImplementationType == typeof(SubmissionProgressConsumer) ||
                             s.ImplementationType == typeof(SubmissionReconciler)))
                .ToList();

            foreach (var descriptor in hostedServices)
            {
                services.Remove(descriptor);
            }
        });
    }

    public async Task<User> SeedUserAsync(string username, string password, UserRole role)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>();

        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = username.ToLowerInvariant(),
            Role = role,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        user.PasswordHash = hasher.HashPassword(user, password);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    public async Task<Assignment> SeedAssignmentAsync(
        string title,
        string? taskFocus = null,
        IReadOnlyList<SandboxTestCase>? testCases = null,
        string? harnessSource = null)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();

        var assignment = new Assignment
        {
            Id = Guid.NewGuid(),
            Title = title,
            Description = "Test Assignment Description",
            TaskFocus = taskFocus ?? string.Empty,
            TestCasesJson = testCases is null ? "[]" : System.Text.Json.JsonSerializer.Serialize(testCases),
            HarnessSource = harnessSource,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        db.Assignments.Add(assignment);
        await db.SaveChangesAsync();
        return assignment;
    }

    public string GenerateJwt(User user)
    {
        using var scope = Services.CreateScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<JwtTokenService>();
        return tokenService.Create(user).Token;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (Directory.Exists(_tempKeyDir))
        {
            try { Directory.Delete(_tempKeyDir, true); } catch { }
        }
    }
}
