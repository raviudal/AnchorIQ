using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EquityAvwapApp
{
    public partial class TradeChartWindow : Window
    {
        private readonly Trade _trade;
        private readonly AppSettings _settings;
        private readonly Func<string, string, Task<List<Candle>>> _fetchCandlesFunc;
        private readonly Func<string, List<object>> _searchSymbolsFunc;
        private string _currentTf;
        private bool _webViewReady = false;

        public TradeChartWindow(
            Trade trade,
            AppSettings settings,
            Func<string, string, Task<List<Candle>>> fetchCandlesFunc,
            Func<string, List<object>> searchSymbolsFunc = null)
        {
            InitializeComponent();
            _trade = trade;
            _settings = settings ?? new AppSettings();
            _fetchCandlesFunc = fetchCandlesFunc;
            _searchSymbolsFunc = searchSymbolsFunc;
            _currentTf = NormalizeTimeframe(_trade != null ? _trade.TF : "D");

            PopulateHeader();
            Loaded += TradeChartWindow_Loaded;
            Closing += TradeChartWindow_Closing;
        }

        private static string NormalizeTimeframe(string rawTf)
        {
            if (string.IsNullOrWhiteSpace(rawTf)) return "D";
            string upper = rawTf.Trim().ToUpperInvariant();
            if (upper == "DAILY" || upper == "D" || upper == "1D") return "D";
            if (upper == "15 MINUTE" || upper == "15M" || upper == "15") return "15m";
            if (upper == "1 HOUR" || upper == "1H" || upper == "60") return "1h";
            if (upper == "3 HOUR" || upper == "3H" || upper == "180" || upper == "240" || upper == "4H") return "3h";
            if (upper == "WEEKLY" || upper == "W" || upper == "1W") return "W";
            if (upper == "MONTHLY" || upper == "M" || upper == "1M") return "M";
            return "D";
        }

        private static string ToTvResolution(string tf)
        {
            string norm = NormalizeTimeframe(tf);
            if (norm == "15m") return "15";
            if (norm == "1h") return "60";
            if (norm == "3h") return "180";
            if (norm == "W") return "W";
            if (norm == "M") return "M";
            return "D";
        }

        private string BuildInitialChartStateForTrade()
        {
            try
            {
                string rawState = DatabaseHelper.GetChartState();
                string stockDrawingsJson = _trade != null ? DatabaseHelper.GetStockDrawings(_trade.Stock) : null;
                if (string.IsNullOrEmpty(rawState) && string.IsNullOrEmpty(stockDrawingsJson))
                {
                    return null;
                }

                JObject stateObj = !string.IsNullOrEmpty(rawState) ? JObject.Parse(rawState) : null;
                if (stateObj == null) return rawState;

                string tvInterval = ToTvResolution(_currentTf);
                var charts = stateObj["charts"] as JArray;
                var firstChart = (charts != null && charts.Count > 0) ? charts[0] as JObject : null;
                var panes = firstChart != null ? firstChart["panes"] as JArray : null;
                if (panes != null && panes.Count > 0)
                {
                    var mainPane = panes[0] as JObject;
                    var sources = mainPane != null ? mainPane["sources"] as JArray : null;
                    if (sources != null)
                    {
                        foreach (var src in sources)
                        {
                            if (string.Equals((string)src["type"], "MainSeries", StringComparison.OrdinalIgnoreCase))
                            {
                                var srcState = src["state"] as JObject;
                                if (srcState != null && _trade != null)
                                {
                                    srcState["symbol"] = _trade.Stock;
                                    srcState["shortName"] = _trade.Stock;
                                    srcState["interval"] = tvInterval;
                                }
                            }
                        }

                        // Merge stock-specific drawings/annotations/text from SQLite stock_drawings
                        if (!string.IsNullOrEmpty(stockDrawingsJson))
                        {
                            var savedDrawings = JArray.Parse(stockDrawingsJson);
                            var existingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var src in sources)
                            {
                                string id = (string)src["id"];
                                if (!string.IsNullOrEmpty(id)) existingIds.Add(id);
                            }
                            foreach (var d in savedDrawings)
                            {
                                string id = (string)d["id"];
                                if (string.IsNullOrEmpty(id) || !existingIds.Contains(id))
                                {
                                    sources.Add(d);
                                }
                            }
                        }
                    }
                }
                return stateObj.ToString(Formatting.None);
            }
            catch (Exception ex)
            {
                Console.WriteLine("[WARNING] BuildInitialChartStateForTrade failed: " + ex.Message);
                return DatabaseHelper.GetChartState();
            }
        }

        private void PopulateHeader()
        {
            if (_trade == null) return;

            Title = string.Format("Trade Chart - {0} ({1})", _trade.Stock, _currentTf);
            TbHeaderStock.Text = _trade.Stock;
            TbTradeType.Text = string.IsNullOrEmpty(_trade.Type) ? "BUY" : _trade.Type.ToUpper();
            BdrTradeType.Background = string.Equals(_trade.Type, "SELL", StringComparison.OrdinalIgnoreCase)
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#C62828"))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1B5E20"));

            TbTradeTf.Text = _currentTf;
            TbTradeStatus.Text = string.IsNullOrEmpty(_trade.Status) ? "OPEN" : _trade.Status.ToUpper();
            TbTradeStatus.Foreground = string.Equals(_trade.Status, "CLOSED", StringComparison.OrdinalIgnoreCase)
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#78909C"))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFA726"));

            TbEntryPrice.Text = string.Format("₹{0:N2}", _trade.Price);
            TbStopLoss.Text = (_trade.StopLoss.HasValue && _trade.StopLoss.Value > 0)
                ? string.Format("₹{0:N2}", _trade.StopLoss.Value)
                : "None";
            TbTarget.Text = (_trade.Target.HasValue && _trade.Target.Value > 0)
                ? string.Format("₹{0:N2}", _trade.Target.Value)
                : "None";

            double ltp = _trade.CurrentPrice > 0 ? _trade.CurrentPrice : _trade.Price;
            TbLtp.Text = string.Format("₹{0:N2}", ltp);
            TbPnl.Text = string.Format("₹{0:N2} ({1:F2}%)", _trade.PnL, _trade.PnLPercent);
            TbPnl.Foreground = _trade.PnL >= 0
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#66BB6A"))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF5350"));
        }

        private async void TradeChartWindow_Loaded(object sender, RoutedEventArgs e)
        {
            await InitializeWebViewAsync();
        }

        private void TradeChartWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            try
            {
                if (_webViewReady && WebChart != null && WebChart.CoreWebView2 != null)
                {
                    WebChart.CoreWebView2.ExecuteScriptAsync("if(typeof saveCurrentChartState === 'function') saveCurrentChartState();");
                }
            }
            catch { }
        }

        private async Task InitializeWebViewAsync()
        {
            try
            {
                await WebChart.EnsureCoreWebView2Async(null);

                try
                {
                    var allSettings = DatabaseHelper.GetAllChartSettings();
                    string chartState = BuildInitialChartStateForTrade();
                    string settingsJson = JsonConvert.SerializeObject(allSettings);
                    string stateJsonLiteral = string.IsNullOrEmpty(chartState) ? "null" : chartState;

                    string preloadScript = string.Format(
                        "window.__INITIAL_CHART_SETTINGS__ = {0};\nwindow.__INITIAL_CHART_STATE__ = {1};",
                        settingsJson,
                        stateJsonLiteral
                    );
                    await WebChart.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(preloadScript);
                }
                catch { }

                WebChart.CoreWebView2.WebMessageReceived += (s, args) =>
                {
                    try
                    {
                        string raw = args.TryGetWebMessageAsString();
                        if (string.IsNullOrEmpty(raw)) raw = args.WebMessageAsJson;
                        if (string.IsNullOrEmpty(raw) || !raw.StartsWith("{") || !raw.Contains("\"action\"")) return;

                        var msg = JObject.Parse(raw);
                        string action = (string)msg["action"];

                        if (action == "timeframe_changed" || action == "request_bars" || action == "symbol_changed")
                        {
                            string interval = (string)msg["resolution"] ?? (string)msg["interval"] ?? (string)msg["tf"];
                            string symbol = (string)msg["symbol"];
                            Dispatcher.Invoke(async () =>
                            {
                                try
                                {
                                    if (!string.IsNullOrEmpty(interval))
                                    {
                                        _currentTf = NormalizeTimeframe(interval);
                                        TbTradeTf.Text = _currentTf;
                                        Title = string.Format("Trade Chart - {0} ({1})", _trade.Stock, _currentTf);
                                    }
                                    await LoadAndRenderTradeChartAsync(symbol);
                                }
                                catch (Exception ex)
                                {
                                    Console.WriteLine("[ERROR] Popup chart bars request failed: " + ex.Message);
                                }
                            });
                            return;
                        }

                        if (action == "save_setting")
                        {
                            string key = (string)msg["key"];
                            string val = (string)msg["value"];
                            if (!string.IsNullOrEmpty(key))
                            {
                                DatabaseHelper.SaveChartSetting(key, val);
                            }
                            return;
                        }

                        if (action == "remove_setting")
                        {
                            string key = (string)msg["key"];
                            if (!string.IsNullOrEmpty(key))
                            {
                                DatabaseHelper.RemoveChartSetting(key);
                            }
                            return;
                        }

                        if (action == "save_chart_state")
                        {
                            string stateStr = (string)msg["state"];
                            string symbol = (string)msg["symbol"] ?? (_trade != null ? _trade.Stock : null);
                            if (!string.IsNullOrEmpty(stateStr))
                            {
                                DatabaseHelper.SaveChartState(stateStr, symbol);
                                try
                                {
                                    var parsed = JObject.Parse(stateStr);
                                    var charts = parsed["charts"] as JArray;
                                    var firstChart = (charts != null && charts.Count > 0) ? charts[0] as JObject : null;
                                    var panes = firstChart != null ? firstChart["panes"] as JArray : null;
                                    if (panes != null)
                                    {
                                        var stockDrawings = new Dictionary<string, JArray>(StringComparer.OrdinalIgnoreCase);
                                        foreach (var pane in panes)
                                        {
                                            var sources = pane["sources"] as JArray;
                                            if (sources == null) continue;
                                            foreach (var src in sources)
                                            {
                                                string srcType = (string)src["type"];
                                                if (!string.IsNullOrEmpty(srcType) && srcType.StartsWith("LineTool"))
                                                {
                                                    var srcState = src["state"] as JObject;
                                                    string sym = srcState != null ? (string)srcState["symbol"] : null;
                                                    if (string.IsNullOrEmpty(sym)) sym = symbol ?? "GLOBAL";
                                                    if (!stockDrawings.ContainsKey(sym))
                                                    {
                                                        stockDrawings[sym] = new JArray();
                                                    }
                                                    stockDrawings[sym].Add(src);
                                                }
                                            }
                                        }
                                        foreach (var kvp in stockDrawings)
                                        {
                                            DatabaseHelper.SaveStockDrawings(kvp.Key, kvp.Value.ToString(Formatting.None));
                                        }
                                    }
                                }
                                catch { }
                            }
                            return;
                        }

                        if (action == "search_symbols" && _searchSymbolsFunc != null)
                        {
                            string reqId = (string)msg["requestId"];
                            string query = (string)msg["query"] ?? "";
                            Task.Run(() =>
                            {
                                try
                                {
                                    var results = _searchSymbolsFunc(query);
                                    string json = JsonConvert.SerializeObject(results);
                                    Dispatcher.Invoke(() =>
                                    {
                                        if (WebChart != null && WebChart.CoreWebView2 != null)
                                        {
                                            string script = string.Format("window.receiveSymbolSearchResults && window.receiveSymbolSearchResults({0}, {1});",
                                                JsonConvert.SerializeObject(reqId), json);
                                            WebChart.CoreWebView2.ExecuteScriptAsync(script);
                                        }
                                    });
                                }
                                catch { }
                            });
                            return;
                        }

                        if (action == "get_compare_bars")
                        {
                            string reqId = (string)msg["requestId"];
                            string symbol = (string)msg["symbol"];
                            string resolution = (string)msg["resolution"] ?? "D";
                            Task.Run(async () =>
                            {
                                try
                                {
                                    string clean = (symbol ?? "").Trim();
                                    if (clean.Contains(":")) clean = clean.Split(':')[1].Trim();
                                    string tf = NormalizeTimeframe(resolution);
                                    var compareCandles = _fetchCandlesFunc != null
                                        ? await _fetchCandlesFunc(clean, tf)
                                        : new List<Candle>();
                                    var bars = (compareCandles ?? new List<Candle>())
                                        .Where(c => c != null && c.Timestamp > 0)
                                        .GroupBy(c => c.Timestamp)
                                        .Select(g => g.Last())
                                        .OrderBy(c => c.Timestamp)
                                        .Select(c => new { time = c.Timestamp, open = c.Open, high = c.High, low = c.Low, close = c.Close, volume = c.Volume })
                                        .ToList();
                                    string json = JsonConvert.SerializeObject(bars);
                                    Dispatcher.Invoke(() =>
                                    {
                                        if (WebChart != null && WebChart.CoreWebView2 != null)
                                        {
                                            string script = string.Format("window.receiveCompareBars && window.receiveCompareBars({0}, {1}, {2});",
                                                JsonConvert.SerializeObject(reqId),
                                                JsonConvert.SerializeObject(clean),
                                                json);
                                            WebChart.CoreWebView2.ExecuteScriptAsync(script);
                                        }
                                    });
                                }
                                catch { }
                            });
                        }
                    }
                    catch { }
                };

                WebChart.CoreWebView2.NavigationCompleted += async (s, args) =>
                {
                    _webViewReady = true;
                    ApplyThemeToWebView();
                    await LoadAndRenderTradeChartAsync();
                };

                try
                {
                    WebChart.CoreWebView2.SetVirtualHostNameToFolderMapping(
                        "equityapp.local",
                        AppDomain.CurrentDomain.BaseDirectory,
                        Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Allow);
                    WebChart.CoreWebView2.Navigate("https://equityapp.local/scanner_chart.html");
                }
                catch
                {
                    string htmlPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scanner_chart.html");
                    WebChart.CoreWebView2.Navigate(new Uri(htmlPath).ToString());
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to initialize trade chart WebView: " + ex.Message, "Chart Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ApplyThemeToWebView()
        {
            if (!_webViewReady || WebChart == null || WebChart.CoreWebView2 == null) return;
            try
            {
                bool isDark = !string.Equals(_settings.Theme, "Light", StringComparison.OrdinalIgnoreCase);
                WebChart.CoreWebView2.ExecuteScriptAsync(string.Format("if(typeof applyTheme === 'function') applyTheme({0});", isDark ? "true" : "false"));
            }
            catch { }
        }

        private async Task LoadAndRenderTradeChartAsync(string requestedSymbol = null)
        {
            if (_trade == null || _fetchCandlesFunc == null || !_webViewReady) return;
            try
            {
                string targetSymbol = !string.IsNullOrWhiteSpace(requestedSymbol) ? requestedSymbol.Trim() : _trade.Stock;
                if (targetSymbol.Contains(":")) targetSymbol = targetSymbol.Split(':')[1].Trim();

                var rawCandles = await _fetchCandlesFunc(targetSymbol, _currentTf);
                if (rawCandles == null || rawCandles.Count == 0) return;

                var candles = rawCandles
                    .Where(c => c != null && c.Timestamp > 0)
                    .GroupBy(c => c.Timestamp)
                    .Select(g => g.Last())
                    .OrderBy(c => c.Timestamp)
                    .ToList();

                if (candles.Count == 0) return;

                var candlesPayload = candles.Select(c => new
                {
                    time = c.Timestamp,
                    open = c.Open,
                    high = c.High,
                    low = c.Low,
                    close = c.Close,
                    volume = c.Volume
                }).ToList();

                var niftyCandles = new List<Candle>();
                try
                {
                    niftyCandles = await _fetchCandlesFunc("^NSEI", _currentTf) ?? new List<Candle>();
                }
                catch { }

                var niftyPayload = niftyCandles.Select(c => (object)new
                {
                    time = c.Timestamp,
                    close = c.Close
                }).ToList();

                int zoomDays = 180;
                if (_currentTf == "15m") zoomDays = 30;
                else if (_currentTf == "1h") zoomDays = 90;
                else if (_currentTf == "3h") zoomDays = 180;

                bool isSameTradeStock = string.Equals(targetSymbol, _trade.Stock, StringComparison.OrdinalIgnoreCase);

                if (WebChart != null && WebChart.CoreWebView2 != null)
                {
                    var payload = new
                    {
                        stock = targetSymbol,
                        title = string.Format("{0} ({1})", targetSymbol, _currentTf),
                        candles = candlesPayload,
                        nifty = niftyPayload,
                        avwaps = new List<object>(),
                        zoomDays = zoomDays,
                        showSma = _settings.ShowSma,
                        showAvwap = false,
                        showRs = _settings.ShowRs,
                        rsSmaPeriod = _settings.RsSmaPeriod,
                        entryPrice = isSameTradeStock ? (double?)_trade.Price : null,
                        stopLoss = isSameTradeStock ? _trade.StopLoss : null,
                        target = isSameTradeStock ? _trade.Target : null
                    };

                    string jsonStr = JsonConvert.SerializeObject(payload);
                    await WebChart.CoreWebView2.ExecuteScriptAsync(string.Format("updateUnderlyingChart({0});", jsonStr));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] LoadAndRenderTradeChartAsync failed: " + ex.Message);
            }
        }
    }
}
