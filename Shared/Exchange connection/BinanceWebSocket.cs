using AlgoTrader.Shared.Logging;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AlgoTrader.Shared.ExchangeConnection;

public class BinanceWebSocket : IAsyncDisposable
{
    private const int InvalidListenKey = -1125;

    private const string BaseUrl = "wss://stream.binance.com:9443/ws/";
    private const string CombinedBaseUrl = "wss://stream.binance.com:9443/stream?streams=";

    private readonly object _syncRoot = new();
    private readonly Dictionary<string, BinanceWebSocketConnection> _sockets = new();
    private readonly bool _beautify;
    private readonly Func<JsonNode, string, JsonNode>? _beautifier;
    private readonly CancellationTokenSource _disposeCancellation = new();

    private CancellationTokenSource? _userDataCancellation;
    private Task? _userDataKeepAliveTask;
    private int _userDataFailCount;

    public BinanceWebSocket(
        bool beautify = true,
        Func<JsonNode, string, JsonNode>? beautifier = null)
    {
        _beautify = beautify;
        _beautifier = beautifier;
    }

    public static string Depth(string symbol) =>
        $"{symbol.ToLowerInvariant()}@depth";

    public static string DepthLevel(string symbol, int level) =>
        $"{symbol.ToLowerInvariant()}@depth{level}";

    public static string Kline(string symbol, string interval) =>
        $"{symbol.ToLowerInvariant()}@kline_{interval}";

    public static string AggregateTrade(string symbol) =>
        $"{symbol.ToLowerInvariant()}@aggTrade";

    public static string Trade(string symbol) =>
        $"{symbol.ToLowerInvariant()}@trade";

    public static string Ticker(string symbol) =>
        $"{symbol.ToLowerInvariant()}@ticker";

    public static string AllTickers() =>
        "!ticker@arr";

    public Task<BinanceWebSocketConnection> OnDepthUpdateAsync(
        string symbol,
        Func<JsonNode, Task> eventHandler,
        CancellationToken cancellationToken = default) =>
        SetupWebSocketAsync(
            Depth(symbol),
            isCombined: false,
            eventHandler,
            cancellationToken);

    public Task<BinanceWebSocketConnection> OnDepthLevelUpdateAsync(
        string symbol,
        int level,
        Func<JsonNode, Task> eventHandler,
        CancellationToken cancellationToken = default) =>
        SetupWebSocketAsync(
            DepthLevel(symbol, level),
            isCombined: false,
            eventHandler,
            cancellationToken);

    public Task<BinanceWebSocketConnection> OnKlineAsync(
        string symbol,
        string interval,
        Func<JsonNode, Task> eventHandler,
        CancellationToken cancellationToken = default) =>
        SetupWebSocketAsync(
            Kline(symbol, interval),
            isCombined: false,
            eventHandler,
            cancellationToken);

    public Task<BinanceWebSocketConnection> OnAggregateTradeAsync(
        string symbol,
        Func<JsonNode, Task> eventHandler,
        CancellationToken cancellationToken = default) =>
        SetupWebSocketAsync(
            AggregateTrade(symbol),
            isCombined: false,
            eventHandler,
            cancellationToken);

    public Task<BinanceWebSocketConnection> OnTradeAsync(
        string symbol,
        Func<JsonNode, Task> eventHandler,
        CancellationToken cancellationToken = default) =>
        SetupWebSocketAsync(
            Trade(symbol),
            isCombined: false,
            eventHandler,
            cancellationToken);

    public Task<BinanceWebSocketConnection> OnTickerAsync(
        string symbol,
        Func<JsonNode, Task> eventHandler,
        CancellationToken cancellationToken = default) =>
        SetupWebSocketAsync(
            Ticker(symbol),
            isCombined: false,
            eventHandler,
            cancellationToken);

    public Task<BinanceWebSocketConnection> OnAllTickersAsync(
        Func<JsonNode, Task> eventHandler,
        CancellationToken cancellationToken = default) =>
        SetupWebSocketAsync(
            AllTickers(),
            isCombined: false,
            eventHandler,
            cancellationToken);

    public Task<BinanceWebSocketConnection> OnCombinedStreamAsync(
        IEnumerable<string> streams,
        Func<JsonNode, Task> eventHandler,
        CancellationToken cancellationToken = default)
    {
        string streamPath = string.Join("/", streams);

        return SetupWebSocketAsync(
            streamPath,
            isCombined: true,
            eventHandler,
            cancellationToken);
    }

    public async Task<BinanceWebSocketConnection> OnUserDataAsync(
        IUserDataStreamClient binanceRest,
        Func<JsonNode, Task> eventHandler,
        TimeSpan? keepAliveInterval = null,
        CancellationToken cancellationToken = default)
    {
        StopUserDataKeepAlive();

        UserDataStreamResponse response =
            await binanceRest.StartUserDataStreamAsync(cancellationToken);

        TimeSpan interval = keepAliveInterval ?? TimeSpan.FromMinutes(1);

        _userDataCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _disposeCancellation.Token,
            cancellationToken);

        _userDataFailCount = 0;
        _userDataKeepAliveTask = KeepUserDataStreamAliveAsync(
            binanceRest,
            response.ListenKey,
            interval,
            _userDataCancellation.Token);

        return await SetupWebSocketAsync(
            response.ListenKey,
            isCombined: false,
            eventHandler,
            cancellationToken);
    }

    private async Task<BinanceWebSocketConnection> SetupWebSocketAsync(
        string path,
        bool isCombined,
        Func<JsonNode, Task> eventHandler,
        CancellationToken cancellationToken)
    {
        BinanceWebSocketConnection? existingConnection;

        lock (_syncRoot)
        {
            _sockets.TryGetValue(path, out existingConnection);

            if (existingConnection is not null)
            {
                return existingConnection;
            }
        }

        string baseUrl = isCombined ? CombinedBaseUrl : BaseUrl;
        Uri uri = new($"{baseUrl}{path}");

        BinanceWebSocketConnection connection =
            new(uri, eventHandler, ProcessMessage, OnSocketError);

        await connection.ConnectAsync(cancellationToken);

        lock (_syncRoot)
        {
            if (_sockets.TryGetValue(path, out existingConnection))
            {
                _ = connection.DisposeAsync();
                return existingConnection;
            }

            _sockets[path] = connection;
        }

        return connection;
    }

    private JsonNode ProcessMessage(JsonNode message)
    {
        if (!_beautify || _beautifier is null)
        {
            return message;
        }

        if (message is JsonObject combinedMessage &&
            combinedMessage["stream"] is not null &&
            combinedMessage["data"] is JsonNode combinedData)
        {
            combinedMessage["data"] = BeautifyResponse(combinedData);
            return combinedMessage;
        }

        return BeautifyResponse(message);
    }

    private JsonNode BeautifyResponse(JsonNode data)
    {
        if (data is JsonArray array)
        {
            for (int index = 0; index < array.Count; index++)
            {
                if (array[index] is JsonObject eventObject)
                {
                    array[index] = BeautifyEvent(eventObject);
                }
            }

            return array;
        }

        if (data is JsonObject eventData)
        {
            return BeautifyEvent(eventData);
        }

        return data;
    }

    private JsonNode BeautifyEvent(JsonObject eventData)
    {
        string? eventType = eventData["e"]?.GetValue<string>();

        return eventType is null
            ? eventData
            : _beautifier!(eventData, $"{eventType}Event");
    }

    private async Task KeepUserDataStreamAliveAsync(
        IUserDataStreamClient binanceRest,
        string listenKey,
        TimeSpan interval,
        CancellationToken cancellationToken)
    {
        using PeriodicTimer timer = new(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    await binanceRest.KeepAliveUserDataStreamAsync(
                        listenKey,
                        cancellationToken);

                    _userDataFailCount = 0;
                }
                catch (BinanceApiException exception)
                    when (exception.Code == InvalidListenKey)
                {
                    OnSocketError(
                        new InvalidOperationException(
                            "The Binance user-data listen key expired.",
                            exception));

                    StopUserDataKeepAlive();
                    return;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _userDataFailCount++;

                    OnSocketError(
                        new InvalidOperationException(
                            $"Failed to keep the Binance user-data stream alive. " +
                            $"Failure count: {_userDataFailCount}.",
                            exception));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the user-data stream is stopped or disposed.
        }
    }

    private void StopUserDataKeepAlive()
    {
        _userDataCancellation?.Cancel();
        _userDataCancellation?.Dispose();
        _userDataCancellation = null;
        _userDataKeepAliveTask = null;
        _userDataFailCount = 0;
    }

    private static void OnSocketError(Exception exception)
    {
        LogConnection.WriteLine("Socket error: " + exception.ToString());
    }

    public async ValueTask DisposeAsync()
    {
        _disposeCancellation.Cancel();
        StopUserDataKeepAlive();

        BinanceWebSocketConnection[] connections;

        lock (_syncRoot)
        {
            connections = _sockets.Values.ToArray();
            _sockets.Clear();
        }

        foreach (BinanceWebSocketConnection connection in connections)
        {
            await connection.DisposeAsync();
        }

        _disposeCancellation.Dispose();
    }
}

public class BinanceWebSocketConnection : IAsyncDisposable
{
    private readonly ClientWebSocket _client = new();
    private readonly Uri _uri;
    private readonly Func<JsonNode, Task> _eventHandler;
    private readonly Func<JsonNode, JsonNode> _messageProcessor;
    private readonly Action<Exception> _errorHandler;
    private readonly CancellationTokenSource _disposeCancellation = new();

    private Task? _receiveTask;

    internal BinanceWebSocketConnection(
        Uri uri,
        Func<JsonNode, Task> eventHandler,
        Func<JsonNode, JsonNode> messageProcessor,
        Action<Exception> errorHandler)
    {
        _uri = uri;
        _eventHandler = eventHandler;
        _messageProcessor = messageProcessor;
        _errorHandler = errorHandler;
    }

    internal async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await _client.ConnectAsync(_uri, cancellationToken);
        _receiveTask = ReceiveMessagesAsync(_disposeCancellation.Token);
    }

    private async Task ReceiveMessagesAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[16 * 1024];

        try
        {
            while (_client.State == WebSocketState.Open &&
                   !cancellationToken.IsCancellationRequested)
            {
                using MemoryStream messageStream = new();

                WebSocketReceiveResult result;

                do
                {
                    result = await _client.ReceiveAsync(
                        buffer,
                        cancellationToken);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    await messageStream.WriteAsync(
                        buffer.AsMemory(0, result.Count),
                        cancellationToken);
                }
                while (!result.EndOfMessage);

                string messageText = Encoding.UTF8.GetString(
                    messageStream.ToArray());

                JsonNode? message = JsonNode.Parse(messageText);

                if (message is null)
                {
                    continue;
                }

                JsonNode processedMessage = _messageProcessor(message);
                await _eventHandler(processedMessage);
            }
        }

        catch (OperationCanceledException)
        {
            // Expected when the connection is disposed.
        }
        catch (WebSocketException exception)
        {
            _errorHandler(exception);
        }
        catch (JsonException exception)
        {
            _errorHandler(exception);
        }
        catch (Exception exception)
        {
            _errorHandler(exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposeCancellation.Cancel();

        if (_client.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                //this was CloseAsync() originally but that just hangs...
                await _client.CloseOutputAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "Closing connection",
                    CancellationToken.None);
            }
            catch (WebSocketException)
            {
                // The connection may already have been closed by Binance.
            }
        }

        //this also hung on awaiting _receiveTask.
        //no doubt it would timeout eventually but that's no good here
        //if (_receiveTask is not null)
        //{
        //    try
        //    {
        //        await _receiveTask;
        //    }
        //    catch (OperationCanceledException)
        //    {
        //        // Expected during disposal.
        //    }
        //}

        _client.Dispose();
        _disposeCancellation.Dispose();
    }
}

public interface IUserDataStreamClient
{
    Task<UserDataStreamResponse> StartUserDataStreamAsync(
        CancellationToken cancellationToken = default);

    Task KeepAliveUserDataStreamAsync(
        string listenKey,
        CancellationToken cancellationToken = default);
}

public sealed record UserDataStreamResponse(string ListenKey);

public sealed class BinanceApiException : Exception
{
    public BinanceApiException(int code, string message)
        : base(message)
    {
        Code = code;
    }

    public int Code { get; }
}