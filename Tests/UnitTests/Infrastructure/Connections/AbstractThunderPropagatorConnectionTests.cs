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

            public string? SecondMessage { get; set; }

            public bool ThrowOnSubsequentReceive { get; set; }

            public bool TimeoutOnSecondReceive { get; set; }

            public Func<string, CancellationToken, Task>? OnMessage { get; set; }

            protected override Task InternalConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            protected override Task InternalDisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            protected override Task InternalSendAsync(string message, CancellationToken cancellationToken) => Task.CompletedTask;

            protected override Task OnMessageReceived(string message, CancellationToken cancellationToken = default) =>
                OnMessage is null ? Task.CompletedTask : OnMessage(message, cancellationToken);

            protected override async ValueTask<string> ReceiveAsync(CancellationToken cancellationToken = default)
            {
                int call = Interlocked.Increment(ref _receiveCalls);
                if (call == 1)
                    return "welcome";

                if (TimeoutOnSecondReceive && call == 2)
                    throw new OperationCanceledException("receive timeout");

                if (ThrowOnSubsequentReceive)
                    throw new InvalidOperationException("receive failed");

                if ((call == 2 || (TimeoutOnSecondReceive && call == 3)) && SecondMessage is not null)
                    return SecondMessage;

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
        public async Task Disconnect_from_message_callback_does_not_wait_for_its_own_receive_loop()
        {
            RecordingLoggerProvider logs = new();
            TestConnection connection = new(logs)
            {
                SecondMessage = "hello"
            };
            IThunderPropagatorConnection api = connection;
            connection.OnMessage = async (_, _) => await api.DisconnectAsync();

            await api.ConnectAsync();
            for (int i = 0; i < 300 && api.ConnectionState != ThunderPropagatorConnectionState.Closed; i++)
                await Task.Delay(TimeSpan.FromMilliseconds(10));

            Assert.Equal(ThunderPropagatorConnectionState.Closed, api.ConnectionState);
        }

        [Fact]
        public async Task Receive_timeout_retries_with_a_fresh_receive_token()
        {
            RecordingLoggerProvider logs = new();
            TestConnection connection = new(logs)
            {
                TimeoutOnSecondReceive = true,
                SecondMessage = "hello"
            };
            IThunderPropagatorConnection api = connection;
            bool received = false;
            connection.OnMessage = (message, _) =>
            {
                if (message == "hello")
                    received = true;
                return Task.CompletedTask;
            };

            await api.ConnectAsync();
            for (int i = 0; i < 300 && !received; i++)
                await Task.Delay(TimeSpan.FromMilliseconds(10));

            Assert.True(received, "receive loop should retry after the per-read timeout");
            Assert.True(connection.ReceiveCalls >= 3);
            Assert.Empty(logs.Logger.Errors);

            await api.DisconnectAsync();
            Assert.Equal(ThunderPropagatorConnectionState.Closed, api.ConnectionState);
        }

        [Fact]
        public async Task Disconnect_interrupts_the_error_backoff_delay()
        {
            RecordingLoggerProvider logs = new();
            TestConnection connection = new(logs)
            {
                ThrowOnSubsequentReceive = true
            };
            IThunderPropagatorConnection api = connection;

            await api.ConnectAsync();
            for (int i = 0; i < 100 && connection.ReceiveCalls < 2; i++)
                await Task.Delay(TimeSpan.FromMilliseconds(10));

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            await api.DisconnectAsync();
            stopwatch.Stop();

            Assert.Equal(ThunderPropagatorConnectionState.Closed, api.ConnectionState);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), "disconnect should not wait for the 10 second retry delay");
        }

        [Fact]
        public async Task Dispose_from_open_state_handler_does_not_deadlock_connect()
        {
            RecordingLoggerProvider logs = new();
            TestConnection connection = new(logs);
            IThunderPropagatorConnection api = connection;
            bool disposed = false;
            connection.ConnectionStateChanged += (_, state, _) =>
            {
                if (state == ThunderPropagatorConnectionState.Open)
                {
                    disposed = true;
                    connection.Dispose();
                }
            };

            await api.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(disposed);
            Assert.Equal(ThunderPropagatorConnectionState.Closed, api.ConnectionState);
            Assert.Empty(logs.Logger.Errors);
        }

        [Fact]
        public async Task Dispose_from_connecting_state_handler_does_not_deadlock_connect()
        {
            RecordingLoggerProvider logs = new();
            TestConnection connection = new(logs);
            IThunderPropagatorConnection api = connection;
            bool disposed = false;
            connection.ConnectionStateChanged += (_, state, _) =>
            {
                if (state == ThunderPropagatorConnectionState.Connecting)
                {
                    disposed = true;
                    connection.Dispose();
                }
            };

            await api.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(disposed);
            Assert.Equal(ThunderPropagatorConnectionState.Closed, api.ConnectionState);
            Assert.Empty(logs.Logger.Errors);
        }

        [Fact]
        public async Task Cancelling_connect_token_after_open_moves_out_of_open()
        {
            RecordingLoggerProvider logs = new();
            TestConnection connection = new(logs);
            IThunderPropagatorConnection api = connection;
            using CancellationTokenSource connectToken = new();

            await api.ConnectAsync(connectToken.Token);
            for (int i = 0; i < 100 && connection.ReceiveCalls < 2; i++)
                await Task.Delay(TimeSpan.FromMilliseconds(10));
            Assert.Equal(ThunderPropagatorConnectionState.Open, api.ConnectionState);

            connectToken.Cancel();
            for (int i = 0; i < 100 && api.ConnectionState == ThunderPropagatorConnectionState.Open; i++)
                await Task.Delay(TimeSpan.FromMilliseconds(10));

            Assert.NotEqual(ThunderPropagatorConnectionState.Open, api.ConnectionState);
            await api.DisposeAsync();
            Assert.Equal(ThunderPropagatorConnectionState.Closed, api.ConnectionState);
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
