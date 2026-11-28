using AlgoTrader.Shared.Enums;
using AlgoTrader.Shared.Logging;
using System.Data.Entity.Core.Common.CommandTrees.ExpressionBuilder;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows.Threading;

namespace AlgoTrader.Shared.ExchangeConnection
{
    public partial class ExchangeDataProcessorBinance : ExchangeDataProcessor
    {
        #region Binance data classes (JSON deserializes into these directly)

        internal class BinanceCaptureData
        {
            //there are 3 properties: eventTime; symbol; eventType (of which, 'kline' is only of interest - anything else, this will not be set but only kline is being sent anyway from the connector)
            //here we are adding an EventTimestamp to automatically convert the node format to a DateTime object
            [JsonPropertyName("s")]
            public string Symbol { get; set; } //symbol
            [JsonPropertyName("e")]
            public string EventType { get; set; } //event type  
            [JsonPropertyName("k")]
            public Kline Kline { get; set; } //contains startTime,     endTime,     symbol,     interval,     firstTradeId,     lastTradeId,   open,     close,     high,     low,     volume,     trades,     final,     quoteVolume,     volumeActive,     quoteVolumeActive,     ignored,

            public long E { get; set; } //event time
            public DateTime EventTime
            {
                get
                {
                    return TimeStampFromBinance(E);
                }
            }
        }

        internal class Kline
        {
            [JsonPropertyName("s")]
            public string Symbol { get; set; } //symbol
            [JsonPropertyName("i")]
            public string Interval { get; set; } //interval
            [JsonPropertyName("f")]
            public long FirstTradeId { get; set; } //first trade id
            [JsonPropertyName("c")]
            public double Close { get; set; } //close
            [JsonPropertyName("o")]
            public double Open { get; set; }//open
            [JsonPropertyName("h")]
            public double High { get; set; }//high
            [JsonPropertyName("l")]
            public double Low { get; set; }//low
            [JsonPropertyName("L")]
            public long LastTradeId { get; set; } //last trade id
            [JsonPropertyName("v")]
            public double Volume { get; set; }//volume
            [JsonPropertyName("n")]
            public int NumberOfTrades { get; set; }//number of trades
            [JsonPropertyName("x")]
            public bool IsFinal { get; set; }//is this the final update for this kline
            [JsonPropertyName("q")]
            public double QuoteVolume { get; set; }
            [JsonPropertyName("V")]
            public double VolumeActive { get; set; }
            [JsonPropertyName("Q")]
            public double QuoteVolumeActive { get; set; }

            //only interested in the time, close value and whether this is the end of the minute (Final)
            public long t { get; set; } //start time
            public DateTime StartTime
            {
                get
                {
                    return TimeStampFromBinance(t);
                }
            }

            public long T { get; set; } //end time
            public DateTime EndTime
            {
                get
                {
                    return TimeStampFromBinance(T);
                }
            }

        }

        #endregion

        #region Timestamp conversion
        const long TICKS_TO_1970 = 621355968000000000;
        public static DateTime TimeStampFromBinance(long ms)
        {
            //var dt = new DateTime(1970, 1, 1);
            //var ticks = dt.Ticks;
            //node returns dates in milliseconds since jan 1st 1970
            //DateTime uses ticks since an earlier date, and there are 10000 ticks per ms
            return new DateTime(ms * 10000 + TICKS_TO_1970);
        }

        public static long TimeStampToBinance(DateTime timeStamp)
        {
            return (timeStamp.Ticks - TICKS_TO_1970) / 10000;

        }
        #endregion

        #region Init
        public ExchangeDataProcessorBinance() : base(ExchangeId.BINANCE_SPOT)
        {
            symbolNamesToUpdate = [.. SymbolNames.GetSymbolNames()];
        }


        #endregion

        #region Connection
        
        BinanceWebSocket binanceWebSocket;
        internal override async Task OpenConnection()
        {
            try
            {
                await CloseConnection();

                binanceWebSocket = new();

                var connection =
                    await binanceWebSocket.OnKlineAsync(
                        "BTCUSDT",
                        "5m",
                       CaptureOutput);

                await base.OpenConnection();

            }
            catch (Exception ex)
            {
                LogConnection.WriteLine($"OpenConnection exception at {DateTime.UtcNow:G}: {ex}");
            }
        }


        internal async override Task CloseConnection()
        {
            if (binanceWebSocket != null)
            {
                await binanceWebSocket.DisposeAsync();
                binanceWebSocket = null;
            }
            await base.CloseConnection();
        }

        #endregion

        #region Receive data (Websocket for kline)
        List<DateTime> errors = [];

        protected override Task CaptureOutput(JsonNode message)
        {

            if (!MainObj.initComplete)
            {
                lastProcessTimestamp = DateTime.UtcNow; //so no reconnection
                return Task.CompletedTask;
            }

            try
            {
                BinanceCaptureData captureData = null;

                try
                {
                    captureData = JsonSerializer.Deserialize<BinanceCaptureData>(message.ToJsonString(), new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = false,
                        NumberHandling = JsonNumberHandling.AllowReadingFromString
                    });
                }
                catch (Exception ex)
                {
                    LogConnection.WriteLine($"Binance capture data deserialization exception at {DateTime.UtcNow:G}: {ex}");
                    return Task.CompletedTask;
                }

                #region Error
                if (errors.Any())
                {
                    var prevMinute = DateTime.UtcNow.AddMinutes(-1);
                    errors.RemoveAll((DateTime dt) => { return dt < prevMinute; });
                }

                #endregion

                //From websocket
                #region Candle data

                if (captureData.Kline != null)
                {
                    //Process data here 

                    lastProcessTimestamp = DateTime.UtcNow;

                    lock (thisLock) //could use SemaphoreSlim class instead
                    {
                        //this is way more simple than Bitmex, where the data is streamed in blocks with repeated entries each time, so that needs a lot of sorting to get the latest data
                        //here, we just need to save data when Final == true, otherwise just pass the close value back to the app
                        try
                        {
                            var currentSymbolDataItem = GetCurrentSymbolDataItem(captureData.Symbol);

                            //need a new object or the db will hold a reference and that data will be changed next update
                            var item = new _SymbolDataItem()
                            {
                                Close = captureData.Kline.Close,
                                Open = captureData.Kline.Open,
                                High = captureData.Kline.High,
                                Low = captureData.Kline.Low,
                                Timestamp = captureData.Kline.EndTime,
                                //SymbolName = captureData.Symbol,
                                //ExchangeId = exchangeId
                            };

                            var isFinal = captureData.Kline.IsFinal;
                            currentSymbolDataItem.Update(captureData.Symbol, item, isFinal);
                            MainObj.ItemUpdated(currentSymbolDataItem, captureData.Symbol, isFinal);
                            if (!isFinal) 
                            {
                                if (!countDownStarted)
                                {
                                    //countdownSeconds = captureData.Kline.EndTimestamp.Second;
                                    countDownStarted = true;
                                    countdownTimer.Start();
                                }
                            }
                            else
                            {
                                #region Save items out to database
                                var itemsToSave = GetItemsToSave(item, captureData.Symbol);
                                if (itemsToSave.Count > 0)
                                {
                                    if (MainObj.WRITE_TO_DB)
                                    {
                                        //don't log this, if the interval is 5min, the final candle is sent at the end of the interval,
                                        // so you have 5 candles every save. So you will continually get log messages this way.
                                        //bool block = itemsToSave.Count > 1;
                                        //if (block)
                                        //{
                                        //    LogConnection.WriteLine($"Adding block of {itemsToSave.Count} data items for {captureData.Symbol}...");
                                        //}

                                        //db.Configuration.AutoDetectChangesEnabled = false; //speeds up entity framework but not used here

                                        //INSANELY SLOW USING EF


                                        //cannot mix EF with SQL, won't write out sometimes
                                        //also, no need to set identity to ON that just throws an error with SQL query

                                        //using (DataContext db = new DataContext())
                                        //{
                                        //db.Database.ExecuteSqlCommand("SET IDENTITY_INSERT[dbo].[SymbolDataItems] ON");

                                        //foreach (var p in itemsToSave)
                                        //{
                                        //    lastProcessTimestamp = DateTime.UtcNow; //stops reconnection during long saves, probably not an issue with this but EF methods just took hours
                                        //    p.ExecuteInsertCommand(db);
                                        //}

                                        //db.Database.ExecuteSqlCommand("SET IDENTITY_INSERT[dbo].[SymbolDataItems] OFF");
                                        var value = System.Configuration.ConfigurationManager.ConnectionStrings["DataContext"];
                                        using (SqlConnection conn = new SqlConnection(value.ToString()))
                                        {
                                            conn.Open();

                                            foreach (var p in itemsToSave)
                                            {
                                                lastProcessTimestamp = DateTime.UtcNow; //stops reconnection during long saves, probably not an issue with this but EF methods just took hours
                                                p.ExecuteInsertCommand(captureData.Symbol, conn);

                                            }
                                        }
                                    }
                                    //if interruption is v. short, may not do a block interpolate, so need to remove symbol from update list anyway
                                    if (symbolNamesToUpdate.Count > 0 && symbolNamesToUpdate.Contains(captureData.Symbol))
                                    {
                                        symbolNamesToUpdate.Remove(captureData.Symbol);

                                        if (symbolNamesToUpdate.Count > 0)
                                        {
                                            string s = string.Join(", ", symbolNamesToUpdate);
                                            LogConnection.WriteLine($"Symbols remaining to connect: {s}");
                                        }
                                        else
                                        {
                                            LogConnection.WriteLine("All symbols connected.");
                                        }
                                    }
                                }
                                #endregion
                            }

                            lastCaptureTimestamp = captureData.Kline.EndTime;
                        }
                        catch (Exception ex)
                        {
                            //can get a 400 error if timestamps get out of synch, so easiest thing is just to reconnect
                            LogConnection.WriteLine($"CaptureData.Kline exception at {DateTime.UtcNow:G}: {ex}");

                            const int MAX_ERRORS_PER_MINUTE = 3;
                            if (errors.Count >= MAX_ERRORS_PER_MINUTE - 1) //2 errors so this one will make 3 in the list
                            {
                                LogConnection.WriteLine($"{errors.Count + 1} errors in one minute, restarting connection...");
                                errors.Clear();
                                
                                OpenConnectionSynchronous();
                            }
                            else
                            {
                                errors.Add(DateTime.UtcNow);
                            }
                        }
                    }
                    return Task.CompletedTask;
                }
                #endregion

            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.ToString());
                LogConnection.WriteLineTimestamp($"Binance capture output exception at {DateTime.UtcNow:G}: " + ex.ToString());
            }
            return Task.CompletedTask;
        }
        #endregion

    }
}
