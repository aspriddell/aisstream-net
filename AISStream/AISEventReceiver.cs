// AISStream.NET - a high-performance aisstream.io client library for .NET
// Licensed under Apache-2.0 - see the license file for more information

using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace AISStream;

/// <summary>
/// Represents a client-side connection to an AIS streaming websocket (aisstream.io, openwaters.io, or a compatible endpoint) for receiving events.
/// </summary>
public partial class AISEventReceiver : IAsyncDisposable, IDisposable
{
    /// <summary>
    /// The default aisstream.io WebSocket endpoint (<c>wss://stream.aisstream.io/v0/stream</c>).
    /// </summary>
    [Obsolete("aisstream.io shut down on 31st Dec 2026, and the endpoint is no longer functional")]
    public static readonly Uri AISStreamWebsocketUrl = new("wss://stream.aisstream.io/v0/stream");

    /// <summary>
    /// The openwaters.io aisstream-compatible WebSocket endpoint (<c>wss://ais.openwaters.io/v0/stream</c>).
    /// </summary>
    public static readonly Uri OpenWatersWebsocketUrl = new("wss://ais.openwaters.io/v0/stream");

    private static readonly string DefaultUserAgent = $"AISStream.NET/{typeof(AISEventReceiver).Assembly.GetName().Version?.ToString(3) ?? "1.0"}";

    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _reconnectCts;
    private Task? _readLoopTask;

    private AISSubscriptionRequestOptions? _subscriptionRequest;

    private volatile bool _isDisconnecting;
    private volatile bool _isDisposed;

    private readonly string _apiKey;
    private readonly Uri _websocketUrl;
    private readonly string? _userAgent;
    private readonly ILogger? _logger;
    private readonly HttpMessageInvoker _invoker;
    private readonly Channel<AISEvent> _messagePipeline;

    private readonly SemaphoreSlim _connectLock = new(1, 1);

    /// <summary>
    /// Creates a new instance of the <see cref="AISEventReceiver"/> class configured for <see cref="AISStreamWebsocketUrl"/>.
    /// </summary>
    /// <param name="apiKey">The api key to use with connections to the service.</param>
    /// <param name="options">(optional) configuration for the <see cref="Channel"/> used to publish updates to</param>
    /// <param name="handler">(optional) custom <see cref="HttpMessageHandler"/> to use with the websocket</param>
    /// <param name="disposeHandler">(optional) if <see cref="handler"/> is set, whether to call <see cref="HttpMessageHandler.Dispose"/> when the current instance is disposed.</param>
    /// <param name="logger">(optional) logger to receive diagnostic messages</param>
    [Obsolete("aisstream.io shut down on 31st Dec 2026, consider switching to openwaters.io by passing AISEventReceiver.OpenWatersWebsocketUrl as the second parameter instead")]
    public AISEventReceiver(string apiKey, UnboundedChannelOptions? options = null, HttpMessageHandler? handler = null, bool disposeHandler = true, ILogger? logger = null)
        : this(apiKey, AISStreamWebsocketUrl, options, handler, disposeHandler, logger)
    {
    }

    /// <summary>
    /// Creates a new instance of the <see cref="AISEventReceiver"/> class.
    /// </summary>
    /// <param name="apiKey">The api key to use with connections to the service.</param>
    /// <param name="websocketUrl">The WebSocket endpoint URL to connect to (e.g. <see cref="AISStreamWebsocketUrl"/> or <see cref="OpenWatersWebsocketUrl"/>).</param>
    /// <param name="options">(optional) configuration for the <see cref="Channel"/> used to publish updates to</param>
    /// <param name="handler">(optional) custom <see cref="HttpMessageHandler"/> to use with the websocket</param>
    /// <param name="disposeHandler">(optional) if <see cref="handler"/> is set, whether to call <see cref="HttpMessageHandler.Dispose"/> when the current instance is disposed.</param>
    /// <param name="logger">(optional) logger to receive diagnostic messages</param>
    /// <param name="userAgent">(optional) custom <c>User-Agent</c> header to send on the websocket handshake. Defaults to an <c>AISStream.NET</c> identifier when connecting to an <c>openwaters.io</c> endpoint.</param>
    public AISEventReceiver(string apiKey, Uri websocketUrl, UnboundedChannelOptions? options = null, HttpMessageHandler? handler = null, bool disposeHandler = true, ILogger? logger = null, string? userAgent = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentNullException.ThrowIfNull(websocketUrl);

        _apiKey = apiKey;
        _websocketUrl = websocketUrl;
        _userAgent = string.IsNullOrWhiteSpace(userAgent) switch
        {
            false => userAgent,
            true when websocketUrl.Host.Equals("openwaters.io", StringComparison.OrdinalIgnoreCase) || websocketUrl.Host.EndsWith(".openwaters.io", StringComparison.OrdinalIgnoreCase) => DefaultUserAgent,
            true => null
        };
        _logger = logger;
        _invoker = handler != null ? new HttpMessageInvoker(handler, disposeHandler) : new HttpMessageInvoker(new SocketsHttpHandler());
        _messagePipeline = Channel.CreateUnbounded<AISEvent>(options ?? new UnboundedChannelOptions
        {
            SingleWriter = true
        });
    }

    /// <summary>
    /// The WebSocket endpoint URL this receiver is configured to connect to.
    /// </summary>
    public Uri WebsocketUrl => _websocketUrl;

    /// <summary>
    /// A (thread-safe, concurrent) channel of <see cref="AISEvent"/> objects received.
    /// </summary>
    /// <remarks>
    /// The channel completes only when the receiver is disposed.
    /// Subscribe to <see cref="ConnectionStateChanged"/> to detect connection failures and manually reconnect/restart.
    /// </remarks>
    public ChannelReader<AISEvent> EventStream => _messagePipeline.Reader;

    /// <summary>
    /// Whether to include events that are not supported by the current version of this library.
    /// </summary>
    public bool IncludeUnsupportedEvents { get; set; }

    /// <summary>
    /// Current connection state of the receiver.
    /// </summary>
    public AISConnectionState ConnectionState
    {
        get;
        private set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            ConnectionStateChanged?.Invoke(value);
        }
    } = AISConnectionState.Disconnected;

    /// <summary>
    /// Raised when <see cref="ConnectionState"/> changes.
    /// </summary>
    public event Action<AISConnectionState>? ConnectionStateChanged;

    /// <summary>
    /// Maximum number of automatic reconnect attempts after an unexpected disconnect. Defaults to 5.
    /// </summary>
    public int MaxReconnectAttempts { get; set; } = 5;

    /// <summary>
    /// Base delay used for exponential backoff between reconnect attempts. Defaults to 1 second.
    /// </summary>
    public TimeSpan ReconnectBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    public Task ConnectAsync(AISSubscriptionRequestOptions options, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        _reconnectCts?.Cancel();
        return ConnectCoreAsync(options, isReconnect: false, cancellationToken);
    }

    private async Task ConnectCoreAsync(AISSubscriptionRequestOptions options, bool isReconnect, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var openedNewConnection = false;
            if (_webSocket?.State != WebSocketState.Open)
            {
                _isDisconnecting = false;

                if (!isReconnect)
                {
                    ConnectionState = AISConnectionState.Connecting;
                }

                _cts?.Dispose();
                _webSocket?.Dispose();

                _cts = new CancellationTokenSource();
                _webSocket = new ClientWebSocket();

                if (_userAgent != null)
                {
                    _webSocket.Options.SetRequestHeader("User-Agent", _userAgent);
                }

                _logger?.LogInformation("Performing websocket connection to {url}", _websocketUrl);
                await _webSocket.ConnectAsync(_websocketUrl, _invoker, cancellationToken).ConfigureAwait(false);
                openedNewConnection = true;
            }

            try
            {
                var req = options.CreateRequest(_apiKey);
                var serializedRequest = JsonSerializer.SerializeToUtf8Bytes(req, AISSerializerContext.Default.AISSubscriptionRequestBody);

                _logger?.LogDebug("Sending subscription request to {url}...", _websocketUrl);
                await _webSocket.SendAsync(serializedRequest, WebSocketMessageType.Binary, WebSocketMessageFlags.EndOfMessage, cancellationToken).ConfigureAwait(false);

                _subscriptionRequest = options;
                _logger?.LogInformation("Subscription request sent successfully.");

                ConnectionState = AISConnectionState.Connected;

                if (openedNewConnection)
                {
                    _logger?.LogDebug("Starting read loop...");
                    _readLoopTask = Task.Run(() => ReadLoopAsync(_cts!.Token));
                }
            }
            catch
            {
                if (openedNewConnection)
                {
                    _cts?.Dispose();
                    _cts = null;
                    _webSocket?.Dispose();
                    _webSocket = null;
                }

                if (!isReconnect)
                {
                    ConnectionState = AISConnectionState.Disconnected;
                }

                throw;
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        while (!_isDisconnecting && _webSocket?.State == WebSocketState.Open)
        {
            try
            {
                var result = await _webSocket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);

                // handle close request messages
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _logger?.LogDebug("Received close message from server, closing connection...");

                    await HandleDisconnectAsync().ConfigureAwait(false);
                    break;
                }

                // messages that fit in a single payload
                if (result.EndOfMessage)
                {
                    await ProcessMessageAsync(buffer.AsMemory(0, result.Count)).ConfigureAwait(false);
                    continue;
                }

                var writer = new ArrayBufferWriter<byte>(8192);
                writer.Write(buffer.AsSpan(0, result.Count));

                var closedDuringMessage = false;
                while (!result.EndOfMessage)
                {
                    result = await _webSocket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        _logger?.LogDebug("Received close message from server, closing connection...");
                        await HandleDisconnectAsync().ConfigureAwait(false);
                        closedDuringMessage = true;
                        break;
                    }

                    writer.Write(buffer.AsSpan(0, result.Count));
                }

                if (closedDuringMessage)
                {
                    break;
                }

                await ProcessMessageAsync(writer.WrittenMemory).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger?.LogDebug("Read loop cancelled, closing connection...");

                await HandleDisconnectAsync().ConfigureAwait(false);
                break;
            }
            catch (Exception e)
            {
                _logger?.LogWarning(e, "Exception in read loop ({message}), attempting to reconnect...", e.Message);

                await HandleDisconnectAsync().ConfigureAwait(false);
                break;
            }
        }

        if (!_isDisconnecting)
        {
            _logger?.LogDebug("Read loop ended unexpectedly, attempting to reconnect...");
            await TryReconnectAsync().ConfigureAwait(false);
        }
        else
        {
            _logger?.LogDebug("Read loop ended due to disconnect request.");
        }
    }

    private async Task TryReconnectAsync()
    {
        var request = _subscriptionRequest;
        if (request == null)
        {
            return;
        }

        _reconnectCts?.Dispose();
        _reconnectCts = new CancellationTokenSource();
        var token = _reconnectCts.Token;

        var maxAttempts = Math.Max(0, MaxReconnectAttempts);
        var attempt = 0;
        Exception? lastException = null;

        ConnectionState = AISConnectionState.Reconnecting;

        while (attempt < maxAttempts && !_isDisconnecting && !_isDisposed && !token.IsCancellationRequested)
        {
            try
            {
                _logger?.LogDebug("Attempting websocket reconnect (attempt {attempt})", attempt + 1);

                await ConnectCoreAsync(request, isReconnect: true, token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || _isDisconnecting || _isDisposed)
            {
                return;
            }
            catch (Exception e)
            {
                lastException = e;
                var delay = ReconnectBaseDelay * Math.Pow(2, attempt++);

                _logger?.LogDebug(e, "Reconnect attempt {attempt} failed, retrying in {delay}...", attempt, delay);

                try
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        if (!_isDisconnecting && !_isDisposed && !token.IsCancellationRequested)
        {
            ConnectionState = AISConnectionState.Faulted;
            // EventStream stays open, so that a later ConnectAsync can resume publishing to it
            _logger?.LogError(lastException, "Failed to reconnect to {url} after {maxAttempts} attempts.", _websocketUrl, maxAttempts);
        }
    }

    private async Task HandleDisconnectAsync()
    {
        if (_isDisconnecting || _webSocket == null)
        {
            return;
        }

        try
        {
            if (_webSocket.State == WebSocketState.CloseReceived)
            {
                _logger?.LogDebug("Acknowledging server websocket close...");
                await _webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None).ConfigureAwait(false);
            }
            else if (_webSocket.State == WebSocketState.Open)
            {
                _logger?.LogDebug("Sending websocket close message...");
                await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // ignored
        }
    }

    public async Task DisconnectAsync()
    {
        _isDisconnecting = true;
        _reconnectCts?.Cancel();
        _cts?.Cancel();

        if (_readLoopTask != null)
        {
            try
            {
                await _readLoopTask.ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }

            _readLoopTask = null;
        }

        if (_webSocket?.State == WebSocketState.Open)
        {
            _logger?.LogInformation("Disconnecting from {url}...", _websocketUrl);

            try
            {
                await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Disconnect", CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }

        _webSocket?.Dispose();
        _webSocket = null;

        ConnectionState = AISConnectionState.Disconnected;
    }

    private async ValueTask ProcessMessageAsync(ReadOnlyMemory<byte> data)
    {
        try
        {
            var message = JsonSerializer.Deserialize(data.Span, AISSerializerContext.Default.AISEvent);
            if (message != null && (message.IsSupported || IncludeUnsupportedEvents))
            {
                await _messagePipeline.Writer.WriteAsync(message, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            _logger?.LogError(e, "Failed to deserialize incoming message: {Message}", e.Message);
            _logger?.LogDebug("Message content: {Content}", Encoding.UTF8.GetString(data.Span));
        }
    }

    public void Dispose()
    {
        _isDisconnecting = true;
        _isDisposed = true;
        _reconnectCts?.Cancel();
        _cts?.Cancel();

        _webSocket?.Dispose();
        _reconnectCts?.Dispose();
        _cts?.Dispose();
        _invoker.Dispose();
        _connectLock.Dispose();
        _messagePipeline.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        _isDisconnecting = true;
        _isDisposed = true;
        _reconnectCts?.Cancel();
        _cts?.Cancel();

        if (_readLoopTask != null)
        {
            try
            {
                await _readLoopTask.ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }

            _readLoopTask = null;
        }

        if (_webSocket != null) await CastAndDispose(_webSocket).ConfigureAwait(false);
        if (_reconnectCts != null) await CastAndDispose(_reconnectCts).ConfigureAwait(false);
        if (_cts != null) await CastAndDispose(_cts).ConfigureAwait(false);

        await CastAndDispose(_invoker).ConfigureAwait(false);
        await CastAndDispose(_connectLock).ConfigureAwait(false);

        _messagePipeline.Writer.TryComplete();

        return;

        static async ValueTask CastAndDispose(IDisposable resource)
        {
            if (resource is IAsyncDisposable resourceAsyncDisposable)
                await resourceAsyncDisposable.DisposeAsync().ConfigureAwait(false);
            else
                resource.Dispose();
        }
    }
}
