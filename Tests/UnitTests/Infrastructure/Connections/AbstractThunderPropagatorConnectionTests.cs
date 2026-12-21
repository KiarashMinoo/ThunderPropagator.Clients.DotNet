using ThunderPropagator.Clients.DotNet.Infrastructure.Connections;
using ThunderPropagator.Clients.DotNet.Infrastructure.Loggers;
using ThunderPropagator.Clients.DotNet.Models.Enums;
using Xunit;

namespace ThunderPropagator.UnitTests.Infrastructure.Connections
{
    public class AbstractThunderPropagatorConnectionTests
    {
        private sealed class TestConfiguration : AbstractThunderPropagatorConfiguration
        {
        }

        private sealed class RecordingLogger : ILogger
        {
            public List<Exception?> Errors { get; } = [];

            public void Log(LogLevel logLevel, Exception? exception, string? message, params object?[] args)
            {
                if (logLevel == LogLevel.Error)
                    lock (Errors)
                        Errors.Add(exception);
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;
        }

        private sealed class RecordingLoggerProvider : ILoggerProvider
        {
            public RecordingLogger Logger { get; } = new();

            public ILogger CreateLogger(string categoryName) => Logger;

            public void Dispose()
            {
            }
        }

        private sealed class TestConnection : AbstractThunderPropagatorConnection<TestConfiguration>
        {
            private int _receiveCalls;

            public TestConnection(ILoggerProvider loggerProvider)
                : base(new TestConfiguration(), loggerProvider)
            {
            }

            public int ReceiveCalls => Volatile.Read(ref _receiveCalls);

            protected override Task InternalConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            protected override Task InternalDisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            protected override Task InternalSendAsync(string message, CancellationToken cancellationToken) => Task.CompletedTask;

            protected override Task OnMessageReceived(string message, CancellationToken cancellationToken = default) => Task.CompletedTask;

            protected override async ValueTask<string> ReceiveAsync(CancellationToken cancellationToken = default)
            {
                if (Interlocked.Increment(ref _receiveCalls) == 1)
                    return "welcome";

                await Task.Delay(Timeout.Infinite, cancellationToken);
                return "";
            }
        }

        [Fact]
        public async Task Disconnect_does_not_log_error_or_touch_disposed_receive_token_source()
        {
            RecordingLoggerProvider logs = new();
            TestConnection connection = new(logs);
            IThunderPropagatorConnection api = connection;

            await api.ConnectAsync();
            for (int i = 0; i < 100 && connection.ReceiveCalls < 2; i++)
                await Task.Delay(TimeSpan.FromMilliseconds(10));
            Assert.True(connection.ReceiveCalls >= 2, "receive loop should be waiting for the next message");

            await api.DisconnectAsync();
            Assert.Equal(ThunderPropagatorConnectionState.Closed, api.ConnectionState);

            // Allow any continuation from the receive loop (including a spurious reconnect path) to run.
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            Assert.Equal(ThunderPropagatorConnectionState.Closed, api.ConnectionState);
            Assert.Empty(logs.Logger.Errors);

            // A second disconnect must be a no-op on an already-disconnected connection.
            int receiveCallsBefore = connection.ReceiveCalls;
            await api.DisconnectAsync();
            Assert.Equal(ThunderPropagatorConnectionState.Closed, api.ConnectionState);
            Assert.Equal(receiveCallsBefore, connection.ReceiveCalls);
            Assert.Empty(logs.Logger.Errors);
        }

        [Fact]
        public async Task DisposeAsync_cancels_the_receive_loop_before_disposing_its_token_source()
        {
            RecordingLoggerProvider logs = new();
            TestConnection connection = new(logs);
            IThunderPropagatorConnection api = connection;

            await api.ConnectAsync();
            for (int i = 0; i < 100 && connection.ReceiveCalls < 2; i++)
                await Task.Delay(TimeSpan.FromMilliseconds(10));
            Assert.True(connection.ReceiveCalls >= 2, "receive loop should be waiting for the next message");

            await api.DisposeAsync();

            int receiveCallsAfterDispose = connection.ReceiveCalls;
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            Assert.Equal(receiveCallsAfterDispose, connection.ReceiveCalls);
            Assert.Empty(logs.Logger.Errors);
        }
    }
}
