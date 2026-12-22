using Newtonsoft.Json;
using ThunderPropagator.BuildingBlocks.Application.Helpers;
using ThunderPropagator.BuildingBlocks.Application.Objects;
using ThunderPropagator.Clients.DotNet.Infrastructure.Loggers;
using ThunderPropagator.Clients.DotNet.Models.Connections;
using ThunderPropagator.Clients.DotNet.Models.Enums;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace ThunderPropagator.Clients.DotNet.Infrastructure.Connections
{
    public delegate Task ThunderPropagatorMessageReceivedEventHandler(object sender, string message, CancellationToken cancellationToken = default);

    internal abstract class AbstractThunderPropagatorConnection<TConnectionConfiguration> : DisposableObject,
        IThunderPropagatorConnection,
        INotifyPropertyChanged
        where TConnectionConfiguration : AbstractThunderPropagatorConfiguration
    {
        private bool _gotConnectionInfo;
        private ThunderPropagatorConnectionState _connectionState = ThunderPropagatorConnectionState.Ready;
        private static readonly AsyncLocal<object?> _currentReceiveLoopOwner = new();
        private readonly object _receivingGate = new();
        private CancellationTokenSource? _receivingCancellationTokenSource;
        private Task? _receiveLoopTask;
        private readonly SemaphoreSlim _semaphoreSlim = new(1, 1);

        protected ILogger Logger { get; }
        protected TConnectionConfiguration ConnectionConfiguration { get; }

        public string ConnectionId => ConnectionInfo.ConnectionId;

        public ThunderPropagatorConnectionState ConnectionState
        {
            get => _connectionState;
            private set
            {
                if (SetField(ref _connectionState, value))
                    ConnectionStateChanged?.Invoke(this, _connectionState, EventArgs.Empty);
            }
        }

        public ThunderPropagatorConnectionResponse ConnectionInfo { get; private set; } = null!;

        public event PropertyChangedEventHandler? PropertyChanged;
        public event ThunderPropagatorConnectionStateChangedEventHandler? ConnectionStateChanged;
        public event ThunderPropagatorMessageReceivedEventHandler? MessageReceived;

        protected AbstractThunderPropagatorConnection(TConnectionConfiguration connectionConfiguration, ILoggerProvider loggerProvider)
        {
            ConnectionConfiguration = connectionConfiguration;
            Logger = loggerProvider.CreateLogger(GetType().GetTypeInfo().Name);
        }

        protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        protected virtual async Task OnMessageReceived(string message, CancellationToken cancellationToken = default)
        {
            if (message.StartsWith("PROBE"))
                return;

            if (!_gotConnectionInfo)
            {
                ConnectionInfo = message.FromNJson<ThunderPropagatorConnectionResponse>() ?? throw new JsonException();
                _gotConnectionInfo = true;
            }
            else if (MessageReceived is not null)
                await MessageReceived.Invoke(this, message, cancellationToken);
        }

        async Task IThunderPropagatorConnection.ConnectAsync(CancellationToken cancellationToken)
        {
            await _semaphoreSlim.WaitAsync(cancellationToken);

            try
            {
                if (ConnectionState is ThunderPropagatorConnectionState.Closed or ThunderPropagatorConnectionState.Ready or ThunderPropagatorConnectionState.HasError)
                {
                    ConnectionState = ThunderPropagatorConnectionState.Connecting;
                    ManualResetEventSlim manualResetEvent = new(false);

                    using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cancellationTokenSource.CancelAfter(TimeSpan.FromSeconds(20));
                    await InternalConnectAsync(cancellationTokenSource.Token);

                    Task receiveLoopTask = Task.Run(async () =>
                    {
                        _currentReceiveLoopOwner.Value = this;
                        try
                        {
                        while (ConnectionState is ThunderPropagatorConnectionState.Connecting or ThunderPropagatorConnectionState.Open or ThunderPropagatorConnectionState.HasError)
                        {
                            CancellationTokenSource receivingCancellationTokenSource;
                            lock (_receivingGate)
                            {
                                if (ConnectionState is ThunderPropagatorConnectionState.Closing or ThunderPropagatorConnectionState.Closed)
                                    break;

                                receivingCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                                receivingCancellationTokenSource.CancelAfter(TimeSpan.FromHours(24));
                                _receivingCancellationTokenSource = receivingCancellationTokenSource;
                            }

                            try
                            {
                                var message = await ReceiveAsync(receivingCancellationTokenSource.Token);

                                if (ConnectionState is ThunderPropagatorConnectionState.Connecting)
                                    ConnectionState = ThunderPropagatorConnectionState.Open;

                                StringBuilder stringBuilder = new(message.Trim());
                                stringBuilder.Replace("\0", string.Empty);

                                await OnMessageReceived(stringBuilder.ToString().Trim(), receivingCancellationTokenSource.Token);

                                manualResetEvent.Set();
                            }
                            catch (OperationCanceledException) when (ConnectionState is ThunderPropagatorConnectionState.Closing or ThunderPropagatorConnectionState.Closed || cancellationToken.IsCancellationRequested)
                            {
                                if (ConnectionState is not (ThunderPropagatorConnectionState.Closing or ThunderPropagatorConnectionState.Closed))
                                    ConnectionState = ThunderPropagatorConnectionState.HasError;
                                break;
                            }
                            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                            {
                                // The per-read timeout expired while the connection is still open.
                                // Retry with a fresh receive token instead of treating it as shutdown.
                            }
                            catch (Exception exception)
                            {
                                if (ConnectionState is ThunderPropagatorConnectionState.Closing or ThunderPropagatorConnectionState.Closed)
                                    break;

                                ConnectionState = ThunderPropagatorConnectionState.HasError;
                                Logger.Log(LogLevel.Error, exception, null);
                                try
                                {
                                    await Task.Delay(TimeSpan.FromSeconds(10), receivingCancellationTokenSource.Token).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    break;
                                }
                            }
                            finally
                            {
                                lock (_receivingGate)
                                {
                                    if (ReferenceEquals(_receivingCancellationTokenSource, receivingCancellationTokenSource))
                                        _receivingCancellationTokenSource = null;
                                }

                                receivingCancellationTokenSource.Dispose();
                            }
                        }
                        }
                        finally
                        {
                            // Unblock any pending ConnectAsync even when shutdown happened
                            // before the receive loop could read its first message.
                            manualResetEvent.Set();
                        }
                    }, CancellationToken.None);

                    lock (_receivingGate)
                        _receiveLoopTask = receiveLoopTask;

                    manualResetEvent.Wait();
                    manualResetEvent.Dispose();
                }
            }
            catch (Exception exception)
            {
                ConnectionState = ThunderPropagatorConnectionState.HasError;
                Logger.Log(LogLevel.Error, exception, null);
                throw;
            }
            finally
            {
                _semaphoreSlim.Release();
            }
        }

        private async Task StopReceivingAsync(CancellationToken cancellationToken = default)
        {
            CancellationTokenSource? receivingCancellationTokenSource;
            Task? receiveLoopTask;
            lock (_receivingGate)
            {
                receivingCancellationTokenSource = _receivingCancellationTokenSource;
                _receivingCancellationTokenSource = null;
                receiveLoopTask = _receiveLoopTask;
                _receiveLoopTask = null;
            }

            if (receivingCancellationTokenSource is not null)
            {
                try
                {
                    await receivingCancellationTokenSource.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // The receive loop already disposed this source.
                }
            }

            // A message callback runs on the receive loop task. Awaiting that task
            // from the callback's own Disconnect/Dispose path would deadlock, so
            // only signal cancellation and let the callback return; the loop then
            // disposes its cancellation source when it unwinds.
            bool isReceiveLoopThread = ReferenceEquals(_currentReceiveLoopOwner.Value, this);
            if (receiveLoopTask is not null && !isReceiveLoopThread)
            {
                try
                {
                    await receiveLoopTask.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
            }

            if (!isReceiveLoopThread)
                receivingCancellationTokenSource?.Dispose();
        }

        protected override void DisposeManagedResources()
        {
            if (ConnectionState is not ThunderPropagatorConnectionState.Closed)
                ConnectionState = ThunderPropagatorConnectionState.Closing;

            StopReceivingAsync().GetAwaiter().GetResult();
            ConnectionState = ThunderPropagatorConnectionState.Closed;
        }

        protected override async ValueTask DisposeManagedResourcesAsync()
        {
            if (ConnectionState is not ThunderPropagatorConnectionState.Closed)
                ConnectionState = ThunderPropagatorConnectionState.Closing;

            await StopReceivingAsync().ConfigureAwait(false);
            ConnectionState = ThunderPropagatorConnectionState.Closed;
        }

        protected abstract Task InternalConnectAsync(CancellationToken cancellationToken = default);

        async Task IThunderPropagatorConnection.DisconnectAsync(CancellationToken cancellationToken)
        {
            try
            {
                ConnectionState = ThunderPropagatorConnectionState.Closing;

                await StopReceivingAsync(cancellationToken).ConfigureAwait(false);

                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cancellationTokenSource.CancelAfter(TimeSpan.FromSeconds(20));
                await InternalDisconnectAsync(cancellationTokenSource.Token);

                ConnectionState = ThunderPropagatorConnectionState.Closed;
            }
            catch (Exception exception)
            {
                ConnectionState = ThunderPropagatorConnectionState.HasError;
                Logger.Log(LogLevel.Error, exception, null);
            }
        }

        protected abstract Task InternalDisconnectAsync(CancellationToken cancellationToken = default);

        protected abstract ValueTask<string> ReceiveAsync(CancellationToken cancellationToken = default);

        async Task IThunderPropagatorConnection.SendAsync(string message, CancellationToken cancellationToken)
        {
            if (ConnectionState is ThunderPropagatorConnectionState.Open)
            {
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cancellationTokenSource.CancelAfter(TimeSpan.FromSeconds(20));
                await InternalSendAsync(message, cancellationTokenSource.Token);
            }
        }

        protected abstract Task InternalSendAsync(string message, CancellationToken cancellationToken);
    }
}