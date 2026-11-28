using System.Text.Json.Nodes;
using AlgoTrader.Shared;

await using BinanceWebSocket binanceWebSocket = new();

BinanceWebSocketConnection connection =
    await binanceWebSocket.OnTradeAsync(
        "BTCUSDT",
        HandleTradeAsync);

static Task HandleTradeAsync(JsonNode message)
{
    Console.WriteLine(message.ToJsonString());
    return Task.CompletedTask;
}