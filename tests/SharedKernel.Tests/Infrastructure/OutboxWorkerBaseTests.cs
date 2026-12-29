using System.Text.Json;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using TCGTrading.SharedKernel.Infrastructure.Outbox;

namespace TCGTrading.SharedKernel.Tests.Infrastructure;

public class OutboxWorkerBaseTests
{
    private sealed record TestEvent(string Name, int Quantity);

    private sealed class TestOutboxWorker(
        IOutboxRepository outboxRepository,
        IPublishEndpoint publishEndpoint,
        ILogger logger,
        TimeSpan? pollingInterval = null)
        : OutboxWorkerBase(outboxRepository, publishEndpoint, logger)
    {
        protected override TimeSpan PollingInterval => pollingInterval ?? TimeSpan.FromMilliseconds(10);

        protected override Type? ResolveEventType(string eventType) =>
            eventType == nameof(TestEvent) ? typeof(TestEvent) : null;

        public Task RunAsync(CancellationToken stoppingToken) => ExecuteAsync(stoppingToken);
    }

    private static int CountLogCalls(ILogger logger, LogLevel level) =>
        logger.ReceivedCalls().Count(call =>
            call.GetMethodInfo().Name == nameof(ILogger.Log) &&
            call.GetArguments()[0] is LogLevel logLevel &&
            logLevel == level);

    [Fact]
    public async Task ExecuteAsync_KnownEventType_DeserializesPublishesAndMarksProcessed()
    {
        var repository = Substitute.For<IOutboxRepository>();
        var publishEndpoint = Substitute.For<IPublishEndpoint>();
        var logger = Substitute.For<ILogger>();
        using var cts = new CancellationTokenSource();

        var expectedEvent = new TestEvent("Charizard", 2);
        var message = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = nameof(TestEvent),
            Payload = JsonSerializer.Serialize(expectedEvent),
            CreatedAt = DateTime.UtcNow
        };

        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pollCount = 0;

        repository.GetUnprocessedAsync(20, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref pollCount) == 1)
                    return Task.FromResult<IReadOnlyList<OutboxMessage>>([message]);

                return Task.FromResult<IReadOnlyList<OutboxMessage>>([]);
            });

        repository.MarkProcessedAsync(message.Id, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                processed.TrySetResult();
                cts.Cancel();
                return Task.CompletedTask;
            });

        var worker = new TestOutboxWorker(repository, publishEndpoint, logger);
        await worker.RunAsync(cts.Token);

        processed.Task.IsCompletedSuccessfully.Should().BeTrue();
        await publishEndpoint.Received(1).Publish(
            Arg.Is<object>(e => expectedEvent.Equals(e)),
            typeof(TestEvent),
            Arg.Any<CancellationToken>());
        await repository.Received(1).MarkProcessedAsync(message.Id, Arg.Any<CancellationToken>());
        CountLogCalls(logger, LogLevel.Error).Should().Be(0);
    }

    [Fact]
    public async Task ExecuteAsync_UnknownEventType_LogsWarningAndSkipsMessage()
    {
        var repository = Substitute.For<IOutboxRepository>();
        var publishEndpoint = Substitute.For<IPublishEndpoint>();
        var logger = Substitute.For<ILogger>();
        using var cts = new CancellationTokenSource();

        var message = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = "UnknownEventType",
            Payload = "{}",
            CreatedAt = DateTime.UtcNow
        };

        var pollCount = 0;
        repository.GetUnprocessedAsync(20, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref pollCount) == 1)
                    return Task.FromResult<IReadOnlyList<OutboxMessage>>([message]);

                cts.Cancel();
                return Task.FromResult<IReadOnlyList<OutboxMessage>>([]);
            });

        var worker = new TestOutboxWorker(repository, publishEndpoint, logger);
        await worker.RunAsync(cts.Token);

        CountLogCalls(logger, LogLevel.Warning).Should().Be(1);
        CountLogCalls(logger, LogLevel.Error).Should().Be(0);
        await publishEndpoint.DidNotReceiveWithAnyArgs().Publish(default!, (Type)default!, default);
        await repository.DidNotReceiveWithAnyArgs().MarkProcessedAsync(default, default);
    }

    [Fact]
    public async Task ExecuteAsync_TransientRepositoryFailure_LogsErrorAndProcessesNextPoll()
    {
        var repository = Substitute.For<IOutboxRepository>();
        var publishEndpoint = Substitute.For<IPublishEndpoint>();
        var logger = Substitute.For<ILogger>();
        using var cts = new CancellationTokenSource();

        var expectedEvent = new TestEvent("Blastoise", 1);
        var message = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = nameof(TestEvent),
            Payload = JsonSerializer.Serialize(expectedEvent),
            CreatedAt = DateTime.UtcNow
        };

        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pollCount = 0;

        repository.GetUnprocessedAsync(20, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var currentPoll = Interlocked.Increment(ref pollCount);
                if (currentPoll == 1)
                    return Task.FromException<IReadOnlyList<OutboxMessage>>(new InvalidOperationException("Transient DB error"));

                if (currentPoll == 2)
                    return Task.FromResult<IReadOnlyList<OutboxMessage>>([message]);

                return Task.FromResult<IReadOnlyList<OutboxMessage>>([]);
            });

        repository.MarkProcessedAsync(message.Id, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                processed.TrySetResult();
                cts.Cancel();
                return Task.CompletedTask;
            });

        var worker = new TestOutboxWorker(repository, publishEndpoint, logger);
        await worker.RunAsync(cts.Token);

        processed.Task.IsCompletedSuccessfully.Should().BeTrue();
        CountLogCalls(logger, LogLevel.Error).Should().Be(1);
        await publishEndpoint.Received(1).Publish(
            Arg.Is<object>(e => expectedEvent.Equals(e)),
            typeof(TestEvent),
            Arg.Any<CancellationToken>());
        await repository.Received(1).MarkProcessedAsync(message.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_PublishFailureOnFirstMessage_LogsErrorAndContinuesBatch()
    {
        var repository = Substitute.For<IOutboxRepository>();
        var publishEndpoint = Substitute.For<IPublishEndpoint>();
        var logger = Substitute.For<ILogger>();
        using var cts = new CancellationTokenSource();

        var firstEvent = new TestEvent("Venusaur", 1);
        var secondEvent = new TestEvent("Pikachu", 3);
        var firstMessage = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = nameof(TestEvent),
            Payload = JsonSerializer.Serialize(firstEvent),
            CreatedAt = DateTime.UtcNow
        };
        var secondMessage = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = nameof(TestEvent),
            Payload = JsonSerializer.Serialize(secondEvent),
            CreatedAt = DateTime.UtcNow
        };

        var secondProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pollCount = 0;

        repository.GetUnprocessedAsync(20, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref pollCount) == 1)
                    return Task.FromResult<IReadOnlyList<OutboxMessage>>([firstMessage, secondMessage]);

                return Task.FromResult<IReadOnlyList<OutboxMessage>>([]);
            });

        publishEndpoint.Publish(Arg.Any<object>(), typeof(TestEvent), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var evt = callInfo.ArgAt<object>(0);
                if (firstEvent.Equals(evt))
                    return Task.FromException(new InvalidOperationException("Broker unavailable"));

                return Task.CompletedTask;
            });

        repository.MarkProcessedAsync(secondMessage.Id, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                secondProcessed.TrySetResult();
                cts.Cancel();
                return Task.CompletedTask;
            });

        var worker = new TestOutboxWorker(repository, publishEndpoint, logger);
        await worker.RunAsync(cts.Token);

        secondProcessed.Task.IsCompletedSuccessfully.Should().BeTrue();
        CountLogCalls(logger, LogLevel.Error).Should().Be(1);
        await repository.DidNotReceive().MarkProcessedAsync(firstMessage.Id, Arg.Any<CancellationToken>());
        await repository.Received(1).MarkProcessedAsync(secondMessage.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_ShutdownCancellation_ExitsCleanlyWithoutLoggingError()
    {
        // Case 1: canceled while waiting in Task.Delay
        {
            var repository = Substitute.For<IOutboxRepository>();
            var publishEndpoint = Substitute.For<IPublishEndpoint>();
            var logger = Substitute.For<ILogger>();
            using var cts = new CancellationTokenSource();
            var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            repository.GetUnprocessedAsync(20, Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    polled.TrySetResult();
                    return Task.FromResult<IReadOnlyList<OutboxMessage>>([]);
                });

            var worker = new TestOutboxWorker(repository, publishEndpoint, logger, TimeSpan.FromMinutes(1));
            var runTask = worker.RunAsync(cts.Token);

            await polled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();

            var act = async () => await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            await act.Should().NotThrowAsync();
            CountLogCalls(logger, LogLevel.Error).Should().Be(0);
        }

        // Case 2: canceled during GetUnprocessedAsync
        {
            var repository = Substitute.For<IOutboxRepository>();
            var publishEndpoint = Substitute.For<IPublishEndpoint>();
            var logger = Substitute.For<ILogger>();
            using var cts = new CancellationTokenSource();

            repository.GetUnprocessedAsync(20, Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var ct = callInfo.ArgAt<CancellationToken>(1);
                    cts.Cancel();
                    return Task.FromException<IReadOnlyList<OutboxMessage>>(new OperationCanceledException(ct));
                });

            var worker = new TestOutboxWorker(repository, publishEndpoint, logger);
            var act = async () => await worker.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
            await act.Should().NotThrowAsync();
            CountLogCalls(logger, LogLevel.Error).Should().Be(0);
        }

        // Case 3: canceled during Publish
        {
            var repository = Substitute.For<IOutboxRepository>();
            var publishEndpoint = Substitute.For<IPublishEndpoint>();
            var logger = Substitute.For<ILogger>();
            using var cts = new CancellationTokenSource();

            var message = new OutboxMessage
            {
                Id = Guid.NewGuid(),
                EventType = nameof(TestEvent),
                Payload = JsonSerializer.Serialize(new TestEvent("Mewtwo", 1)),
                CreatedAt = DateTime.UtcNow
            };

            repository.GetUnprocessedAsync(20, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<OutboxMessage>>([message]));

            publishEndpoint.Publish(Arg.Any<object>(), typeof(TestEvent), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var ct = callInfo.ArgAt<CancellationToken>(2);
                    cts.Cancel();
                    return Task.FromException(new OperationCanceledException(ct));
                });

            var worker = new TestOutboxWorker(repository, publishEndpoint, logger);
            var act = async () => await worker.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
            await act.Should().NotThrowAsync();
            CountLogCalls(logger, LogLevel.Error).Should().Be(0);
            await repository.DidNotReceiveWithAnyArgs().MarkProcessedAsync(default, default);
        }
    }
}
