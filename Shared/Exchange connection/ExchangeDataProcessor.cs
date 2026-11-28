using AlgoTrader.Shared.Enums;
using AlgoTrader.Shared.Logging;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Threading;

namespace AlgoTrader.Shared.ExchangeConnection
{
    public abstract class ExchangeDataProcessor
    {
        const int CONNECTION_MONITOR_INTERVAL = 5; //seconds
        const int CONNECTION_RETRY_INTERVAL = 60; // wait time before killing connection and restarting, in seconds
                                                  //const int INITIAL_CONNECTION_WAIT_TIME = 20; //as above but before any data is sent - it seems that the first connection always fails so a second is needed anyway

        public struct FeedDataItem
        {
            internal DateTime timestamp;
            internal double price;
            internal string symbolName;
        }



        #region Fields
        protected Process process = null;
        protected readonly ExchangeId exchangeId;
        protected string projectDirectory = Directory.GetParent(Environment.CurrentDirectory).Parent.Parent.Parent.FullName;
        protected string connectorPath;
        protected DateTime lastCaptureTimestamp;
        protected int id;
        protected DateTime lastProcessTimestamp;
        protected DispatcherTimer timer;
        public bool IsConnected { get; set; } = false;
        public bool IsPaused { get; set; } = false;
        protected readonly object thisLock = new object();
        protected Dictionary<string, _SymbolDataItem> currentSymbols = new Dictionary<string, _SymbolDataItem>();
        int connectionWaitTime = 0;
        public static List<string> symbolNamesToUpdate = [];
        #endregion

        //protected abstract void CaptureOutput(object sender, DataReceivedEventArgs e);
        protected abstract Task CaptureOutput(JsonNode message);

        public ExchangeDataProcessor(ExchangeId exchangeId)
        {
            this.exchangeId = exchangeId;
            symbolNamesToUpdate.Clear();
            if (MainObj.READ_LIVE_DATA)
            {
                timer = new DispatcherTimer();
                lastProcessTimestamp = DateTime.UtcNow;

                //set up a timer to monitor the process
                //this is where the connection will be opened
                timer.Tick += new EventHandler((source, eventArgs) =>
                {
                    DateTime dt = DateTime.UtcNow;

                    //get time elapsed from last item returned to the trade engine for processing
                    double d1 = dt.Subtract(lastProcessTimestamp).TotalSeconds;

                    if (d1 > connectionWaitTime)
                    {
                        if (connectionWaitTime != 0) //INITIAL_CONNECTION_WAIT_TIME)
                        {
                            Debug.WriteLine(string.Format("{0:0.00} seconds dropout of captured data, {1:0.00} seconds of process dropout at:   {1}", d1, dt));
                            LogConnection.WriteLineTimestamp(string.Format("++++++++++++  >{0:0.00} seconds dropout of data, restarting process ++++++++++++", connectionWaitTime));
                        }
                        lastProcessTimestamp = DateTime.UtcNow;
                        connectionWaitTime = CONNECTION_RETRY_INTERVAL; //only allow one short initial connection wait
                        
                    }
                });

                lastItemsAdded = MainObj.lastItemsAdded;
            }
        }

        #region Countdown timer (UI)
        protected DispatcherTimer countdownTimer;
        DateTime lastCountdownTime;
        protected bool countDownStarted = false;
        public void InitCountdownTimer()
        {
            countdownTimer = new DispatcherTimer(new TimeSpan(0, 0, 1), DispatcherPriority.Normal, (Object sender, EventArgs e) =>
            {
                var countdownSeconds = DateTime.UtcNow.Subtract(lastCountdownTime).TotalSeconds;
                lastCountdownTime = DateTime.UtcNow;
                MainObj.SetCurrentSeconds(countdownSeconds); //not causing exception
            }, Dispatcher.CurrentDispatcher);
            countdownTimer.Stop();
            lastCountdownTime = DateTime.UtcNow;
        }
        #endregion

        #region Timer
        void StartTimers()
        {
            if (timer != null && !timer.IsEnabled)
            {
                timer.Interval = new TimeSpan(0, 0, CONNECTION_MONITOR_INTERVAL);
                timer.Start();
            }
        }

        public void StopTimers()
        {
            if (timer != null && timer.IsEnabled)
            {
                timer.Stop();
            }
        }

        #endregion

        #region Connection

        internal virtual Task OpenConnection()
        {
            //derived class must closes connection before opening a new one, and call base method last if successful.
            IsConnected = true;
            lastCaptureTimestamp = DateTime.UtcNow;
            LogConnection.WriteLine("Successfully opened connection");
            StartTimers();
            if (MainObj.isRefreshing)
            {
                //can get multiple process calls continuing after refresh started, so only set refreshing to false on certain messages
                //otherwise next call to MainObj.ItemUpdated() will set refreshing to true again and start another process

                MainObj.isRefreshing = false;
                LogConnection.WriteLineTimestamp("Connection refreshed.");

            }
            return Task.CompletedTask;
        }

        internal virtual Task CloseConnection()
        { 
            IsConnected = false;
            StopTimers();
            return Task.CompletedTask;
        }

        internal virtual async Task<bool> ToggleConnection()
        {
            if (IsConnected)
            {
                LogConnection.WriteLine("Toggled connection to OFF");
                await CloseConnection();
                MainObj.ConnectionPaused();
                return false;
            }
            else
            {
                LogConnection.WriteLine("Toggled connection to ON");
                await OpenConnection();
                return true;
            }
        }

        internal virtual void OpenConnectionSynchronous()
        {
            Task.Run(async () => await OpenConnection()).Wait();
        }
        #endregion

        #region Serialization

        /*
         * The tables are filled with 'Interrupted' elements where necessary, so we have to see how many should be added each time, but
         *  don't want to poll the entire db to get the last one all the time, so will save the last one each time in a list
         *  */

        //will combine the exchange and the symbol name into a single string, to identify symbol 
        Dictionary<string, _SymbolDataItem> lastItemsAdded;

        protected List<_SymbolDataItem> GetItemsToSave(_SymbolDataItem item, string symbolName)
        {
            //var itemsToAdd = GetMissedItems(item); //fill in any gaps

            var itemsToAdd = new List<_SymbolDataItem>();
            var id = MainObj.GetSymbolId(item, symbolName);

            //lastItemsAdded is pre-populated from the db
            bool hasPreviousItem = lastItemsAdded.TryGetValue(id, out _SymbolDataItem lastItemAdded);

            //get number of minutes missed and create that number of SymbolDataItems, with values copied from param
            //here there are rounding issues: the timestamp for the item will be 59.99999 seconds
            //despite this, it saves out rounded up and behaves here as if it is rounded up???
            //so to be safe, round it up anyway

            if (hasPreviousItem)
            {
                var numMins = Math.Ceiling(item.Timestamp.Subtract(lastItemAdded.Timestamp).TotalMinutes);
                while (numMins-- > 1)
                {
                    var newItem = lastItemAdded.Clone();
                    newItem.Interrupted = true;
                    lastItemAdded.Timestamp = lastItemAdded.Timestamp.AddMinutes(1);
                    newItem.Timestamp = lastItemAdded.Timestamp;
                    itemsToAdd.Add(newItem);
                }

                MainObj.AddItems(itemsToAdd, symbolName); //add as non-live items
                MainObj.AddSingleItemLive(item, symbolName); //add the live item
                itemsToAdd.Add(item); //return all items to add
            }
            //update last item added in dictionary
            lastItemsAdded[id] = item;
            return itemsToAdd;
        }

        #endregion

        protected _SymbolDataItem GetCurrentSymbolDataItem(string symbol)
        {
            if (!currentSymbols.ContainsKey(symbol))
            {
                currentSymbols.Add(symbol, new _SymbolDataItem
                {
                    High = double.MinValue,
                    Low = double.MaxValue,
                    Open = 0,
                    Close = 0,
                    //ExchangeId = exchangeId,
                    //SymbolName = symbol
                }
                );
            }
            return currentSymbols[symbol];
        }

    }
}
