using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EquityAvwapApp
{
    public partial class MainWindow : Window
    {
        private AppSettings _settings;
        private bool _webViewReady = false;
        private ScanResult _selectedScanResult = null;
        private StockInfoWindow _stockInfoWindow = null;
        private List<Candle> _selectedStockCandles = null;
        private bool _isResettingLookback = false;
        private bool _isLoaded = false;
        private string _currentTimeframe = "D";

        // Caching and live updates state
        private readonly Dictionary<string, List<Candle>> _scannedCandlesCache = new Dictionary<string, List<Candle>>(StringComparer.OrdinalIgnoreCase);
        private System.Windows.Threading.DispatcherTimer _liveUpdateTimer;
        private bool _isLiveUpdating = false;
        private System.Windows.Threading.DispatcherTimer _eodUpdateTimer;
        private DateTime _lastAutoEodUpdateDate = DateTime.MinValue;
        private bool _isAutoEodUpdating = false;
        private ObservableCollection<Trade> _tradesCollection = new ObservableCollection<Trade>();
        private readonly ObservableCollection<string> _availableAccounts = new ObservableCollection<string>();
        public ObservableCollection<string> AvailableAccounts { get { return _availableAccounts; } }
        private bool _isTradesUpdating = false;
        private bool _isSelectingTradeChart = false;
        private bool _isSyncingInputs = false;

        // Watchlist and scanning state
        private List<string> _currentWatchlistStocks = new List<string>();
        private List<ScanResult> _lastScannedAllResults = new List<ScanResult>();

        public MainWindow()
        {
            // Redirect standard output to our custom AppLogger
            Console.SetOut(new ConsoleWriter(msg => AppLogger.Log(msg)));

            InitializeComponent();
            _settings = SettingsManager.Load();

            this.Loaded += MainWindow_Loaded;
            this.Closing += (s, e) =>
            {
                try
                {
                    if (_webViewReady && WebChart != null && WebChart.CoreWebView2 != null)
                    {
                        WebChart.CoreWebView2.ExecuteScriptAsync("if (typeof saveCurrentChartState === 'function') saveCurrentChartState();");
                    }
                }
                catch { }
            };
            _isLoaded = true;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            await InitializeWebViewAsync();
            ApplySettingsAndTheme();

            // Initialize ScraperWebView on startup to warm up cookies
            try
            {
                await ScraperWebView.EnsureCoreWebView2Async(null);
                ScraperWebView.CoreWebView2.Navigate("https://www.nseindia.com");
                Console.WriteLine("[INFO] ScraperWebView initialized. Warming up session cookies...");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to initialize ScraperWebView: " + ex.Message);
            }

            try
            {
                // Ensure SQLite database has fallback indices pre-populated
                NseScraper.PrepopulateFallbackCache();

                // Load indices into dropdown
                var indices = DatabaseHelper.GetIndices();
                BindIndices(indices);
                if (indices.Count > 0)
                {
                    CbWatchlistIndex.SelectedIndex = 0;
                }

                // Start asynchronous background indices scraping refresh from NSE
                Task.Run(async () =>
                {
                    try
                    {
                        await NseScraper.ScrapeNseIndicesAsync(msg =>
                        {
                            Console.WriteLine("[NSE INDEX SCRAPER] " + msg);
                        });

                        await NseScraper.ScrapeNseEtfListAsync(msg =>
                        {
                            Console.WriteLine("[NSE ETF SCRAPER] " + msg);
                        });

                        await NseScraper.ScrapeNseEquityMasterAsync(msg =>
                        {
                            Console.WriteLine("[NSE EQUITY MASTER] " + msg);
                        });

                        await NseScraper.DownloadAndProcessNseBhavcopyAsync(msg =>
                        {
                            Console.WriteLine("[NSE BHAVCOPY] " + msg);
                        });

                        Dispatcher.Invoke(() =>
                        {
                            var freshIndices = DatabaseHelper.GetIndices();
                            var prevSelectedVal = CbWatchlistIndex.SelectedValue;
                            BindIndices(freshIndices);
                            if (prevSelectedVal != null)
                            {
                                CbWatchlistIndex.SelectedValue = prevSelectedVal;
                            }
                            else if (freshIndices.Count > 0)
                            {
                                CbWatchlistIndex.SelectedIndex = 0;
                            }
                            LoadMasterDirectory();

                            // Pre-sync any missing index constituents in background via warmed-up ScraperWebView
                            var _ = SyncRemainingIndicesViaWebViewAsync();
                        });
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[NSE INDEX SCRAPER ERROR] Background refresh failed: " + ex.Message);
                    }
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] SQLite/Scraper initialization error: " + ex.Message);
            }

            // Initialize and start live update timer
            _liveUpdateTimer = new System.Windows.Threading.DispatcherTimer();
            _liveUpdateTimer.Interval = TimeSpan.FromSeconds(5);
            _liveUpdateTimer.Tick += LiveUpdateTimer_Tick;
            _liveUpdateTimer.Start();

            // Initialize and start daily 15:50 IST EOD auto-update timer
            _eodUpdateTimer = new System.Windows.Threading.DispatcherTimer();
            _eodUpdateTimer.Interval = TimeSpan.FromMinutes(1);
            _eodUpdateTimer.Tick += EodUpdateTimer_Tick;
            _eodUpdateTimer.Start();

            // Initialize available trading accounts
            RefreshAvailableAccounts();

            // Load simulated trades log on startup
            RefreshTradesGrid();

            // Load Master Directory on startup
            LoadMasterDirectory();

            TbStatusLeft.Text = "Ready to scan.";
        }

        private void BindIndices(List<IndexInfo> indices)
        {
            if (indices == null) return;
            var combined = new List<IndexInfo>(indices);
            combined.AddRange(BuildMasterDerivedIndices());
            var viewSource = new System.Windows.Data.CollectionViewSource { Source = combined };
            viewSource.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription("Category"));
            CbWatchlistIndex.ItemsSource = viewSource.View;
        }

        private List<IndexInfo> BuildMasterDerivedIndices()
        {
            var derived = new List<IndexInfo>();
            try
            {
                var allMaster = DatabaseHelper.GetAllMasterSymbols("All", null);
                if (allMaster == null || allMaster.Count == 0) return derived;

                var stocks = allMaster
                    .Where(s => string.Equals(s.Segment, "Stock", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                // 1. Market Cap Wise: 5 equal-count quintiles
                var mcapStocks = stocks
                    .Where(s => s.MarketCap > 0)
                    .OrderBy(s => s.MarketCap)
                    .ToList();

                if (mcapStocks.Count >= 5)
                {
                    int total = mcapStocks.Count;
                    for (int q = 0; q < 5; q++)
                    {
                        int start = q * total / 5;
                        int end = (q + 1) * total / 5;
                        var slice = mcapStocks.Skip(start).Take(end - start).ToList();
                        if (slice.Count == 0) continue;

                        string minStr = MarketCapHelper.FormatMarketCap(slice.First().MarketCap);
                        string maxStr = MarketCapHelper.FormatMarketCap(slice.Last().MarketCap);
                        derived.Add(new IndexInfo
                        {
                            Id = -100 - q,
                            Symbol = string.Format("MCAP_Q{0}", q + 1),
                            Name = string.Format("Cap {0}: {1} - {2} ({3})", q + 1, minStr, maxStr, slice.Count),
                            Category = "MARKET CAP WISE"
                        });
                    }
                }

                // 2. IPO Watchlist: 2026 down to 2021
                for (int year = 2026; year >= 2021; year--)
                {
                    int targetYear = year;
                    int count = stocks.Count(s =>
                    {
                        DateTime dt;
                        return !string.IsNullOrWhiteSpace(s.ListingDate) &&
                               DateTime.TryParse(s.ListingDate, out dt) &&
                               dt.Year == targetYear;
                    });

                    derived.Add(new IndexInfo
                    {
                        Id = -200 - targetYear,
                        Symbol = string.Format("IPO_{0}", targetYear),
                        Name = string.Format("IPO {0} ({1})", targetYear, count),
                        Category = "IPO"
                    });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[WARNING] BuildMasterDerivedIndices failed: " + ex.Message);
            }
            return derived;
        }

        public void RefreshAvailableAccounts()
        {
            AvailableAccounts.Clear();
            var accounts = _settings != null ? _settings.GetAccountsList() : new List<string> { "Main" };
            if (accounts.Count == 0) accounts.Add("Main");
            foreach (var acc in accounts)
            {
                AvailableAccounts.Add(acc);
            }
            if (_tradesCollection != null)
            {
                foreach (var t in _tradesCollection)
                {
                    if (!string.IsNullOrWhiteSpace(t.Account) && !AvailableAccounts.Contains(t.Account))
                    {
                        AvailableAccounts.Add(t.Account);
                    }
                }
            }
            if (CbTradeAccount != null)
            {
                CbTradeAccount.ItemsSource = AvailableAccounts;
                if (CbTradeAccount.SelectedIndex < 0 && AvailableAccounts.Count > 0)
                {
                    CbTradeAccount.SelectedIndex = 0;
                }
            }
        }

        private async void CbWatchlistIndex_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded || CbWatchlistIndex == null) return;
            var selectedIndex = CbWatchlistIndex.SelectedItem as IndexInfo;
            if (selectedIndex == null) return;

            TbStatusLeft.Text = "Loading watchlist: " + selectedIndex.Name + "...";
            Console.WriteLine("[INFO] Watchlist selected: " + selectedIndex.Name);

            try
            {
                if (string.Equals(selectedIndex.Category, "MARKET CAP WISE", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(selectedIndex.Category, "IPO", StringComparison.OrdinalIgnoreCase))
                {
                    await LoadMasterDerivedWatchlistAsync(selectedIndex);
                    return;
                }

                if (string.Equals(selectedIndex.Category, "GLOBAL MACRO", StringComparison.OrdinalIgnoreCase) || selectedIndex.Id < 0)
                {
                    await LoadGlobalMacroWatchlistAsync(selectedIndex);
                    return;
                }

                // 1. Get from cache first
                var watchlist = await Task.Run(() => DatabaseHelper.GetConstituents(selectedIndex.Id));
                
                if (watchlist.Count == 0)
                {
                    // 2. Cache miss: scrape via WebView
                    TbStatusLeft.Text = "Scraping live constituents from NSE website...";
                    
                    bool scrapeSuccess = false;
                    try
                    {
                        watchlist = await ScrapeIndexConstituentsViaWebViewAsync(selectedIndex);
                        scrapeSuccess = true;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[WARNING] ScraperWebView failed: " + ex.Message + ". Will attempt CSV fallback.");
                    }

                    if (!scrapeSuccess)
                    {
                        TbStatusLeft.Text = "WebView scrape failed. Trying CSV fallback...";
                        
                        // CSV fallback
                        await NseScraper.ScrapeIndexConstituentsAsync(selectedIndex.Id, selectedIndex.CsvUrl, msg =>
                        {
                            Dispatcher.Invoke(() => TbStatusLeft.Text = msg);
                        });
                        watchlist = await Task.Run(() => DatabaseHelper.GetConstituents(selectedIndex.Id));
                    }
                }

                _currentWatchlistStocks = watchlist != null ? new List<string>(watchlist) : new List<string>();
                _lastScannedAllResults.Clear();

                Dispatcher.Invoke(() =>
                {
                    var initialList = _currentWatchlistStocks.Select(stock => new ScanResult
                    {
                        Stock = stock,
                        TradingSymbol = stock,
                        Status = "Pending",
                        RsStatus = "Pending",
                        PercentReturn = 0.0,
                        PerformanceRatio = null
                    }).ToList();

                    DgResults.ItemsSource = new ObservableCollection<ScanResult>(initialList);
                    TbStatusLeft.Text = string.Format("Watchlist loaded: {0} ({1} stocks). Ready to scan.", selectedIndex.Name, _currentWatchlistStocks.Count);
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to load constituents on selection change: " + ex.Message);
                TbStatusLeft.Text = "Failed to load constituents: " + ex.Message;
                MessageBox.Show("Failed to load index constituents:\n" + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task LoadMasterDerivedWatchlistAsync(IndexInfo selectedIndex)
        {
            var items = await Task.Run(() =>
            {
                var allMaster = DatabaseHelper.GetAllMasterSymbols("All", null) ?? new List<MasterSymbolItem>();
                var stocks = allMaster
                    .Where(s => string.Equals(s.Segment, "Stock", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (selectedIndex.Symbol != null && selectedIndex.Symbol.StartsWith("MCAP_Q"))
                {
                    int qIndex;
                    if (int.TryParse(selectedIndex.Symbol.Substring("MCAP_Q".Length), out qIndex) && qIndex >= 1 && qIndex <= 5)
                    {
                        var mcapStocks = stocks.Where(s => s.MarketCap > 0).OrderBy(s => s.MarketCap).ToList();
                        int total = mcapStocks.Count;
                        int start = (qIndex - 1) * total / 5;
                        int end = qIndex * total / 5;
                        return mcapStocks.Skip(start).Take(end - start).ToList();
                    }
                }
                else if (selectedIndex.Symbol != null && selectedIndex.Symbol.StartsWith("IPO_"))
                {
                    int year;
                    if (int.TryParse(selectedIndex.Symbol.Substring("IPO_".Length), out year))
                    {
                        return stocks
                            .Select(s =>
                            {
                                DateTime dt = DateTime.MinValue;
                                bool ok = !string.IsNullOrWhiteSpace(s.ListingDate) && DateTime.TryParse(s.ListingDate, out dt);
                                return new { Item = s, HasDate = ok, Date = ok ? dt : DateTime.MinValue };
                            })
                            .Where(x => x.HasDate && x.Date.Year == year)
                            .OrderByDescending(x => x.Date)
                            .Select(x => x.Item)
                            .ToList();
                    }
                }
                return new List<MasterSymbolItem>();
            });

            _currentWatchlistStocks = items.Select(m => m.Symbol).ToList();
            _lastScannedAllResults.Clear();

            var initialList = items.Select(m => new ScanResult
            {
                Stock = m.Symbol,
                TradingSymbol = m.Symbol,
                Status = string.IsNullOrWhiteSpace(m.ListingDate) ? m.Name : string.Format("{0} ({1})", m.Name, m.ListingDate),
                RsStatus = m.MarketCapFormatted,
                PercentReturn = 0.0,
                PerformanceRatio = null
            }).ToList();

            Dispatcher.Invoke(() =>
            {
                DgResults.ItemsSource = new ObservableCollection<ScanResult>(initialList);
                TbStatusLeft.Text = string.Format("Loaded {0}: {1:N0} stocks.", selectedIndex.Name, initialList.Count);
            });
        }

        private async Task LoadGlobalMacroWatchlistAsync(IndexInfo selectedIndex)
        {
            var macroList = await Task.Run(() => DatabaseHelper.GetGlobalMacroInstruments(null));
            _currentWatchlistStocks = macroList.Select(m => m.Symbol).ToList();
            _lastScannedAllResults.Clear();

            var initialList = macroList.Select(m => new ScanResult
            {
                Stock = m.Symbol,
                TradingSymbol = m.YahooTicker,
                Status = m.Name,
                RsStatus = m.Category,
                PercentReturn = 0.0,
                PerformanceRatio = null
            }).ToList();

            Dispatcher.Invoke(() =>
            {
                DgResults.ItemsSource = new ObservableCollection<ScanResult>(initialList);
                TbStatusLeft.Text = string.Format("Global Macro loaded: {0} ({1} instruments). Fetching latest quotes...", selectedIndex.Name, initialList.Count);
            });

            // Asynchronously fetch latest daily candles in background to display current price and 1-day % return
            Task.Run(async () =>
            {
                try
                {
                    long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                    long rangeStart = now - 14 * 86400; // 14 days back to ensure weekend/holiday coverage

                    var semaphore = new System.Threading.SemaphoreSlim(4, 4);
                    var tasks = macroList.Select(async m =>
                    {
                        await semaphore.WaitAsync();
                        try
                        {
                            var candles = await NseScraper.DownloadYahooFinanceHistoricalDataAsync(m.YahooTicker, rangeStart, now, "1d");
                            if (candles != null && candles.Count >= 1)
                            {
                                double ltp = candles[candles.Count - 1].Close;
                                double chgPct = 0.0;
                                if (candles.Count >= 2)
                                {
                                    double prev = candles[candles.Count - 2].Close;
                                    if (prev > 0) chgPct = (ltp - prev) / prev * 100.0;
                                }
                                return new { Symbol = m.Symbol, Price = ltp, ChangePct = chgPct, Success = true };
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine(string.Format("[WARNING] Failed macro quote for {0}: {1}", m.Symbol, ex.Message));
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                        return new { Symbol = m.Symbol, Price = 0.0, ChangePct = 0.0, Success = false };
                    }).ToList();

                    var results = await Task.WhenAll(tasks);

                    Dispatcher.Invoke(() =>
                    {
                        foreach (var res in results)
                        {
                            if (!res.Success) continue;
                            var item = initialList.FirstOrDefault(s => string.Equals(s.Stock, res.Symbol, StringComparison.OrdinalIgnoreCase));
                            if (item != null)
                            {
                                item.PercentReturn = res.ChangePct;
                                item.RsStatus = string.Format("LTP: {0:N2}", res.Price);
                            }
                        }
                        DgResults.Items.Refresh();
                        TbStatusLeft.Text = string.Format("Global Macro loaded: {0} ({1} instruments). Ready.", selectedIndex.Name, initialList.Count);
                    });
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Async macro quote update error: " + ex.Message);
                }
            });
        }

        private async void CbCategory_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded || CbCategory == null || _isSelectingTradeChart) return;
            var selectedItem = CbCategory.SelectedItem as ComboBoxItem;
            if (selectedItem == null) return;

            string category = selectedItem.Tag.ToString();
            bool isEtf = string.Equals(category, "ETF", StringComparison.OrdinalIgnoreCase);

            if (isEtf)
            {
                // Hide index dropdown
                if (TxtIndexWatchlistLabel != null) TxtIndexWatchlistLabel.Visibility = Visibility.Collapsed;
                if (CbWatchlistIndex != null) CbWatchlistIndex.Visibility = Visibility.Collapsed;

                // Load top liquid ETF per subcategory from local DB
                TbStatusLeft.Text = "Loading top liquid ETFs per subcategory...";
                try
                {
                    var etfList = await Task.Run(() => DatabaseHelper.GetTopEtfPerSubCategory());
                    _currentWatchlistStocks = etfList.Select(etf => etf.Symbol).ToList();
                    Dispatcher.Invoke(() =>
                    {
                        var list = etfList.Select(etf => new ScanResult
                        {
                            Stock = etf.Symbol,
                            TradingSymbol = etf.Symbol,
                            Status = string.IsNullOrWhiteSpace(etf.SubCategory) ? etf.Underlying : etf.SubCategory,
                            RsStatus = string.Format("Vol: {0:N0}", etf.Volume),
                            PercentReturn = 0.0,
                            PerformanceRatio = null
                        }).ToList();

                        DgResults.ItemsSource = new ObservableCollection<ScanResult>(list);
                        TbStatusLeft.Text = string.Format("Loaded {0} top ETFs (1 per subcategory). Ready.", list.Count);
                    });
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Failed to load ETFs: " + ex.Message);
                }
            }
            else
            {
                // Show index dropdown
                if (TxtIndexWatchlistLabel != null) TxtIndexWatchlistLabel.Visibility = Visibility.Visible;
                if (CbWatchlistIndex != null) CbWatchlistIndex.Visibility = Visibility.Visible;

                // Reload watchlist from selected index
                CbWatchlistIndex_SelectionChanged(this, null);
            }
        }

        private async Task<List<string>> ScrapeIndexConstituentsViaWebViewAsync(IndexInfo selectedIndex)
        {
            var tcs = new TaskCompletionSource<bool>();
            
            // Set up event handler for NavigationCompleted
            EventHandler<Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs> handler = null;
            handler = (s, ev) =>
            {
                ScraperWebView.CoreWebView2.NavigationCompleted -= handler;
                tcs.TrySetResult(ev.IsSuccess);
            };
            
            ScraperWebView.CoreWebView2.NavigationCompleted += handler;
            
            // Navigate to API url (NextApi marketWatchApi using index Symbol)
            string apiUrl = string.Format("https://www.nseindia.com/api/NextApi/apiClient/marketWatchApi?functionName=getIndicesData&symbol={0}", Uri.EscapeDataString(selectedIndex.Symbol));
            Console.WriteLine("[SCRAPER] Navigating ScraperWebView to: " + apiUrl);
            ScraperWebView.CoreWebView2.Navigate(apiUrl);
            
            // Wait for completion with timeout
            var delayTask = Task.Delay(15000);
            var completedTask = await Task.WhenAny(tcs.Task, delayTask);
            if (completedTask == delayTask)
            {
                ScraperWebView.CoreWebView2.NavigationCompleted -= handler;
                throw new TimeoutException("NSE API request timed out.");
            }

            bool success = await tcs.Task;
            if (!success)
            {
                throw new Exception("Web navigation to NSE API failed.");
            }
            
            // Get innerText containing the raw JSON
            string jsonEncoded = await ScraperWebView.CoreWebView2.ExecuteScriptAsync("document.body.innerText");
            
            // ExecuteScriptAsync returns a JSON-serialized string
            string jsonContent = JsonConvert.DeserializeObject<string>(jsonEncoded);
            
            if (string.IsNullOrWhiteSpace(jsonContent) || jsonContent.Contains("Resource not found") || jsonContent.Contains("Error 404"))
            {
                throw new Exception("NSE API returned 404 or empty response. IP might be blocked or index name is invalid.");
            }

            var symbols = NseScraper.ParseConstituentsJson(jsonContent);
            if (symbols.Count == 0)
            {
                throw new Exception("No stocks found in parsed JSON.");
            }

            // Save to SQLite
            DatabaseHelper.SaveConstituents(selectedIndex.Id, symbols);
            return symbols;
        }

        private bool _isSyncingIndicesViaWebView = false;

        private async Task<int> SyncRemainingIndicesViaWebViewAsync(Action<string> statusCallback = null)
        {
            if (_isSyncingIndicesViaWebView || ScraperWebView == null) return 0;
            _isSyncingIndicesViaWebView = true;
            int totalSynced = 0;

            try
            {
                await ScraperWebView.EnsureCoreWebView2Async(null);
                if (ScraperWebView.CoreWebView2 == null) return 0;

                // Ensure ScraperWebView is on nseindia.com so same-origin fetch() carries valid NSE session cookies
                string curUrl = ScraperWebView.CoreWebView2.Source ?? "";
                if (curUrl.IndexOf("nseindia.com", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    var navTcs = new TaskCompletionSource<bool>();
                    EventHandler<Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs> navHandler = null;
                    navHandler = (s, ev) =>
                    {
                        ScraperWebView.CoreWebView2.NavigationCompleted -= navHandler;
                        navTcs.TrySetResult(ev.IsSuccess);
                    };
                    ScraperWebView.CoreWebView2.NavigationCompleted += navHandler;
                    ScraperWebView.CoreWebView2.Navigate("https://www.nseindia.com");
                    await Task.WhenAny(navTcs.Task, Task.Delay(8000));
                }

                var missing = await Task.Run(() =>
                {
                    var indices = DatabaseHelper.GetIndices()
                        .Where(i => i.Id > 0 && !string.Equals(i.Category, "GLOBAL MACRO", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    var list = new List<IndexInfo>();
                    foreach (var idx in indices)
                    {
                        if (string.IsNullOrWhiteSpace(idx.Symbol)) continue;
                        var existing = DatabaseHelper.GetConstituents(idx.Id);
                        if (existing == null || existing.Count == 0)
                        {
                            list.Add(idx);
                        }
                    }
                    return list;
                });

                if (missing.Count == 0) return 0;

                const int batchSize = 5;
                for (int i = 0; i < missing.Count; i += batchSize)
                {
                    var batch = missing.Skip(i).Take(batchSize).ToList();
                    if (statusCallback != null)
                    {
                        statusCallback(string.Format("Syncing NSE index constituents ({0}/{1})...", Math.Min(i + batch.Count, missing.Count), missing.Count));
                    }

                    var symbolsPayload = JsonConvert.SerializeObject(batch.Select(b => b.Symbol).ToList());
                    string js = @"
                        (async function(syms) {
                            const out = {};
                            await Promise.all(syms.map(async (sym) => {
                                try {
                                    const url = 'https://www.nseindia.com/api/NextApi/apiClient/marketWatchApi?functionName=getIndicesData&symbol=' + encodeURIComponent(sym);
                                    const r = await fetch(url, { credentials: 'include' });
                                    if (r.ok) {
                                        out[sym] = await r.text();
                                    }
                                } catch(e) {}
                            }));
                            return JSON.stringify(out);
                        })(" + symbolsPayload + ");";

                    string rawResult = await ScraperWebView.CoreWebView2.ExecuteScriptAsync(js);
                    string jsonMapStr = JsonConvert.DeserializeObject<string>(rawResult);
                    if (string.IsNullOrWhiteSpace(jsonMapStr)) continue;

                    var map = JsonConvert.DeserializeObject<Dictionary<string, string>>(jsonMapStr);
                    if (map == null) continue;

                    await Task.Run(() =>
                    {
                        foreach (var idx in batch)
                        {
                            string body;
                            if (map.TryGetValue(idx.Symbol, out body) && !string.IsNullOrWhiteSpace(body))
                            {
                                var parsed = NseScraper.ParseConstituentsJson(body);
                                if (parsed != null && parsed.Count > 0)
                                {
                                    DatabaseHelper.SaveConstituents(idx.Id, parsed);
                                    totalSynced++;
                                }
                            }
                        }
                    });
                }

                Console.WriteLine(string.Format("[SCRAPER] SyncRemainingIndicesViaWebViewAsync synced {0}/{1} missing indices.", totalSynced, missing.Count));
            }
            catch (Exception ex)
            {
                Console.WriteLine("[WARNING] SyncRemainingIndicesViaWebViewAsync error: " + ex.Message);
            }
            finally
            {
                _isSyncingIndicesViaWebView = false;
            }

            return totalSynced;
        }

        private async Task InitializeWebViewAsync()
        {
            try
            {
                await WebChart.EnsureCoreWebView2Async(null);

                // Load persisted chart settings & chart layout state from SQLite
                try
                {
                    var allSettings = DatabaseHelper.GetAllChartSettings();
                    string chartState = DatabaseHelper.GetChartState();
                    string settingsJson = JsonConvert.SerializeObject(allSettings);
                    string stateJsonLiteral = string.IsNullOrEmpty(chartState) ? "null" : chartState;

                    string preloadScript = string.Format(
                        "window.__INITIAL_CHART_SETTINGS__ = {0};\nwindow.__INITIAL_CHART_STATE__ = {1};",
                        settingsJson,
                        stateJsonLiteral
                    );
                    await WebChart.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(preloadScript);
                    Console.WriteLine(string.Format("[INFO] Preloaded {0} chart settings and layout state (hasState={1}) from SQLite.", 
                        allSettings.Count, !string.IsNullOrEmpty(chartState)));
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[WARNING] Failed to preload chart state from SQLite: " + ex.Message);
                }

                WebChart.CoreWebView2.WebMessageReceived += (s, e) =>
                {
                    try
                    {
                        string raw = e.TryGetWebMessageAsString();
                        if (string.IsNullOrEmpty(raw))
                        {
                            raw = e.WebMessageAsJson;
                        }
                        if (string.IsNullOrEmpty(raw)) return;

                        if (raw.StartsWith("{") && raw.Contains("\"action\""))
                        {
                            var msg = JObject.Parse(raw);
                            string action = (string)msg["action"];
                            if (action == "chart_log")
                            {
                                string statusMsg = (string)msg["message"];
                                if (!string.IsNullOrEmpty(statusMsg))
                                {
                                    Console.WriteLine(string.Format("[CHART LOG] {0}", statusMsg));
                                }
                                return;
                            }
                            if (action == "chart_status")
                            {
                                string statusMsg = (string)msg["message"];
                                if (!string.IsNullOrEmpty(statusMsg))
                                {
                                    Console.WriteLine(string.Format("[CHART STATUS] {0}", statusMsg));
                                }
                                return;
                            }
                            if (action == "search_symbols")
                            {
                                string reqId = (string)msg["requestId"];
                                string query = (string)msg["query"] ?? "";
                                Task.Run(() =>
                                {
                                    try
                                    {
                                        var results = SearchSymbolsForTradingView(query);
                                        string json = JsonConvert.SerializeObject(results);
                                        Dispatcher.Invoke(new Action(() =>
                                        {
                                            if (WebChart != null && WebChart.CoreWebView2 != null)
                                            {
                                                string script = string.Format("window.receiveSymbolSearchResults && window.receiveSymbolSearchResults({0}, {1});",
                                                    JsonConvert.SerializeObject(reqId),
                                                    json);
                                                WebChart.CoreWebView2.ExecuteScriptAsync(script);
                                            }
                                        }));
                                    }
                                    catch (Exception ex)
                                    {
                                        Console.WriteLine("[ERROR] search_symbols failed: " + ex.ToString());
                                    }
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
                                        await HandleTradingViewCompareBarsAsync(reqId, symbol, resolution);
                                    }
                                    catch (Exception ex)
                                    {
                                        Console.WriteLine("[ERROR] get_compare_bars failed: " + ex.ToString());
                                        SendCompareBarsToTradingView(reqId, symbol, new List<Candle>());
                                    }
                                });
                                return;
                            }
                            if (action == "timeframe_changed" || action == "request_bars" || action == "symbol_changed")
                            {
                                string symbol = (string)msg["symbol"];
                                string interval = (string)msg["resolution"] ?? (string)msg["interval"];
                                Console.WriteLine(string.Format("[BRIDGE] Received {0}: symbol={1}, interval={2}", action, symbol, interval));
                                if (!string.IsNullOrEmpty(interval) || !string.IsNullOrEmpty(symbol))
                                {
                                    Dispatcher.Invoke(new Action(async () =>
                                    {
                                        try
                                        {
                                            await HandleTradingViewTimeframeChangedAsync(interval, symbol);
                                        }
                                        catch (Exception ex)
                                        {
                                            Console.WriteLine("[ERROR] HandleTradingViewTimeframeChangedAsync failed: " + ex.ToString());
                                        }
                                    }));
                                }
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
                                string symbol = (string)msg["symbol"];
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
                                    catch (Exception ex)
                                    {
                                        Console.WriteLine("[INFO] Parsed stock drawings error: " + ex.Message);
                                    }
                                }
                                return;
                            }
                        }

                        Console.WriteLine("[WEBVIEW] " + raw);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[WEBVIEW ERR] " + ex.Message);
                    }
                };

                WebChart.CoreWebView2.NavigationCompleted += async (s, e) =>
                {
                    Console.WriteLine(string.Format("[WEBVIEW NAV] IsSuccess={0}, HttpStatus={1}, WebErrorStatus={2}", e.IsSuccess, e.HttpStatusCode, e.WebErrorStatus));
                    _webViewReady = true;
                    ApplyThemeToWebView();

                    // Automatically load HDFCBANK chart at startup if no stock is selected yet
                    if (_selectedScanResult == null)
                    {
                        var startupStock = new ScanResult
                        {
                            Stock = "HDFCBANK",
                            TradingSymbol = "HDFCBANK",
                            Status = "Selected",
                            RsStatus = "Selected",
                            PercentReturn = 0.0,
                            PerformanceRatio = null
                        };
                        await LoadAndRenderChartAsync(startupStock);
                    }
                };

                try
                {
                    WebChart.CoreWebView2.SetVirtualHostNameToFolderMapping(
                        "equityapp.local",
                        AppDomain.CurrentDomain.BaseDirectory,
                        Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Allow);
                    Console.WriteLine("[INFO] Mapped equityapp.local to: " + AppDomain.CurrentDomain.BaseDirectory);
                    WebChart.CoreWebView2.Navigate("https://equityapp.local/scanner_chart.html");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[WARNING] Virtual host mapping failed: " + ex.Message + ", falling back to file:// URI.");
                    string htmlPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scanner_chart.html");
                    WebChart.CoreWebView2.Navigate(new Uri(htmlPath).ToString());
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("WebView2 initialization failed: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void ApplySettingsAndTheme()
        {
            _settings = SettingsManager.Load();
            ApplyThemeColors(_settings.Theme);
            ApplyThemeToWebView();

            _isResettingLookback = true;
            try
            {
                ChkShowSma.IsChecked = _settings.ShowSma;
                ChkShowAvwap.IsChecked = _settings.ShowAvwap;
                ChkShowRs.IsChecked = _settings.ShowRs;
                TxtRsSma.Text = _settings.RsSmaPeriod > 0 ? _settings.RsSmaPeriod.ToString() : "20";
            }
            finally
            {
                _isResettingLookback = false;
            }

            // Set lookback textbox
            TxtDays.Text = _settings.HistoryDays > 0 ? _settings.HistoryDays.ToString() : "30";
            DpStart.SelectedDate = DateTime.Today.AddDays(-_settings.HistoryDays);
            DpEnd.SelectedDate = DateTime.Today;

            // Redraw chart if a stock is selected
            if (_selectedScanResult != null)
            {
                await LoadAndRenderChartAsync(_selectedScanResult);
            }
        }

        private void ApplyThemeColors(string themeName)
        {
            bool isLight = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);

            var appBg = (Color)ColorConverter.ConvertFromString(isLight ? "#EEF0F4" : "#121212");
            var textFg = (Color)ColorConverter.ConvertFromString(isLight ? "#2C3444" : "#DDDDDD");
            var panelBg = (Color)ColorConverter.ConvertFromString(isLight ? "#F5F6FA" : "#1E1E1F");
            var controlBg = (Color)ColorConverter.ConvertFromString(isLight ? "#E3E6ED" : "#252526");
            var controlFg = (Color)ColorConverter.ConvertFromString(isLight ? "#1C2333" : "#FFFFFF");
            var border = (Color)ColorConverter.ConvertFromString(isLight ? "#CDD1DA" : "#2D2D30");
            var textLabelFg = (Color)ColorConverter.ConvertFromString(isLight ? "#5C6880" : "#CCCCCC");
            var headerBg = (Color)ColorConverter.ConvertFromString(isLight ? "#DFE3EC" : "#1A1A1C");
            var accentBg = (Color)ColorConverter.ConvertFromString(isLight ? "#1976D2" : "#007ACC");

            Application.Current.Resources["AppBg"] = new SolidColorBrush(appBg);
            Application.Current.Resources["TextFg"] = new SolidColorBrush(textFg);
            Application.Current.Resources["PanelBg"] = new SolidColorBrush(panelBg);
            Application.Current.Resources["ControlBg"] = new SolidColorBrush(controlBg);
            Application.Current.Resources["ControlFg"] = new SolidColorBrush(controlFg);
            Application.Current.Resources["Border"] = new SolidColorBrush(border);
            Application.Current.Resources["TextLabelFg"] = new SolidColorBrush(textLabelFg);
            Application.Current.Resources["HeaderBg"] = new SolidColorBrush(headerBg);
            Application.Current.Resources["AccentBg"] = new SolidColorBrush(accentBg);
        }

        private void ApplyThemeToWebView()
        {
            if (_webViewReady && WebChart != null && WebChart.CoreWebView2 != null)
            {
                try
                {
                    string script = string.Format("if(typeof setUnderlyingTheme === 'function') setUnderlyingTheme('{0}');", _settings.Theme);
                    WebChart.CoreWebView2.ExecuteScriptAsync(script);
                }
                catch { }
            }
        }



        private async void CbAnchorMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded) return;
            if (TxtDays == null || DpStart == null || LblTo == null || DpEnd == null) return;

            var selectedItem = CbAnchorMode.SelectedItem as ComboBoxItem;
            if (selectedItem != null)
            {
                string tag = selectedItem.Tag.ToString();
                if (tag == "days")
                {
                    TxtDays.Visibility = Visibility.Visible;
                    DpStart.Visibility = Visibility.Collapsed;
                    LblTo.Visibility = Visibility.Collapsed;
                    DpEnd.Visibility = Visibility.Collapsed;
                }
                else
                {
                    TxtDays.Visibility = Visibility.Collapsed;
                    DpStart.Visibility = Visibility.Visible;
                    LblTo.Visibility = Visibility.Visible;
                    DpEnd.Visibility = Visibility.Visible;
                }
            }

            if (!_isResettingLookback && _selectedScanResult != null)
            {
                if (_selectedStockCandles != null && _selectedStockCandles.Count > 0)
                {
                    await RenderChartAsync(_selectedScanResult, _selectedStockCandles, avwapsOnly: true);
                }
                else
                {
                    await LoadAndRenderChartAsync(_selectedScanResult);
                }
            }
        }

        private void CbStrategy_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded || _isResettingLookback || CbStrategy == null) return;

            var selectedItem = CbStrategy.SelectedItem as ComboBoxItem;
            if (selectedItem == null || selectedItem.Tag == null) return;

            string tag = selectedItem.Tag.ToString();
            if (tag == "CUSTOM_CLOUD_TOP")
            {
                if (CbDirection != null)
                {
                    foreach (ComboBoxItem item in CbDirection.Items)
                    {
                        if (item != null && string.Equals(item.Tag.ToString(), "near_top", StringComparison.OrdinalIgnoreCase))
                        {
                            CbDirection.SelectedItem = item;
                            break;
                        }
                    }
                }
                if (LblAnchor != null) LblAnchor.Content = "Anchor:";
                if (CbAnchorMode != null) CbAnchorMode.Visibility = Visibility.Visible;
                if (TxtDays != null) TxtDays.Visibility = Visibility.Visible;
                if (TbStatusLeft != null)
                {
                    TbStatusLeft.Text = "Strategy set to: ☁️ Custom AVWAP Cloud (Near Top Line). Enter lookback days (e.g. 30, 90, 180) and click Scan.";
                }
            }
            else if (tag == "BLUE_BAND_SQUEEZE")
            {
                if (CbDirection != null)
                {
                    foreach (ComboBoxItem item in CbDirection.Items)
                    {
                        if (item != null && string.Equals(item.Tag.ToString(), "all", StringComparison.OrdinalIgnoreCase))
                        {
                            CbDirection.SelectedItem = item;
                            break;
                        }
                    }
                }
                if (LblAnchor != null) LblAnchor.Content = "Anchor:";
                if (CbAnchorMode != null) CbAnchorMode.Visibility = Visibility.Visible;
                if (TxtDays != null) TxtDays.Visibility = Visibility.Visible;
                if (TbStatusLeft != null)
                {
                    TbStatusLeft.Text = "Strategy set to: 💎 Tight Blue AVWAP Band (<5%). Scans for tightly packed blue lines with price just crossing or <5% above.";
                }
            }

            if (_lastScannedAllResults != null && _lastScannedAllResults.Count > 0)
            {
                ApplyCurrentFiltersAndDisplay();
            }
        }

        private async void BtnScan_Click(object sender, RoutedEventArgs e)
        {
            BtnScan.IsEnabled = false;
            TbStatusLeft.Text = "Scanning watchlist stocks in parallel...";
            var stopwatch = Stopwatch.StartNew();

            // Extract settings and strategy values
            var strategyItem = CbStrategy != null ? CbStrategy.SelectedItem as ComboBoxItem : null;
            string selectedStrategy = (strategyItem != null && strategyItem.Tag != null) ? strategyItem.Tag.ToString() : "CUSTOM_CLOUD_TOP";
            bool isCustomCloudTop = string.Equals(selectedStrategy, "CUSTOM_CLOUD_TOP", StringComparison.OrdinalIgnoreCase);
            bool isBlueBandSqueeze = string.Equals(selectedStrategy, "BLUE_BAND_SQUEEZE", StringComparison.OrdinalIgnoreCase);

            string tf = _currentTimeframe;

            var anchorModeItem = CbAnchorMode != null ? CbAnchorMode.SelectedItem as ComboBoxItem : null;
            string anchorMode = anchorModeItem != null ? anchorModeItem.Tag.ToString() : "days";

            int numDays = 30;
            int.TryParse(TxtDays != null ? TxtDays.Text : "30", out numDays);

            DateTime? startDate = DpStart != null ? DpStart.SelectedDate : null;

            var directionItem = CbDirection != null ? CbDirection.SelectedItem as ComboBoxItem : null;
            string directionFilter = directionItem != null ? directionItem.Tag.ToString() : "near_top";

            var rsFilterItem = CbRsFilter != null ? CbRsFilter.SelectedItem as ComboBoxItem : null;
            string rsFilter = rsFilterItem != null ? rsFilterItem.Tag.ToString() : "all";

            bool outperformNifty = ChkOutperformNifty != null && ChkOutperformNifty.IsChecked == true;

            // Always use the full original watchlist stock list
            var watchlist = new List<string>(_currentWatchlistStocks);
            if (watchlist.Count == 0)
            {
                var selectedIndex = CbWatchlistIndex.SelectedItem as IndexInfo;
                if (selectedIndex != null)
                {
                    watchlist = DatabaseHelper.GetConstituents(selectedIndex.Id);
                    _currentWatchlistStocks = new List<string>(watchlist);
                }
            }

            if (watchlist.Count == 0)
            {
                MessageBox.Show("No stock symbols loaded in the list. Please select a watchlist from the dropdown first.", "Empty Watchlist", MessageBoxButton.OK, MessageBoxImage.Warning);
                BtnScan.IsEnabled = true;
                return;
            }

            DateTime toDate = (anchorMode == "days") ? DateTime.Today : (DpEnd != null && DpEnd.SelectedDate.HasValue ? DpEnd.SelectedDate.Value : DateTime.Today);
            DateTime fromDate = (anchorMode == "days") ? toDate.AddDays(-numDays) : (startDate ?? toDate.AddDays(-30));

            try
            {
                // Bulk download stock data if needed before scanning (only after EOD so incomplete intraday bars are not cached as EOD)
                if (tf == "D" || tf == "W" || tf == "M")
                {
                    DateTime latestCompletedEod = NseScraper.GetLatestCompletedEodDateIst();
                    var latestDates = DatabaseHelper.GetLatestDailyCandleDates(watchlist);
                    var missingStocks = new List<string>();
                    var outdatedStocks = new List<string>();
                    foreach (var s in watchlist)
                    {
                        DateTime dt;
                        if (!latestDates.TryGetValue(s, out dt))
                        {
                            missingStocks.Add(s);
                        }
                        else if (dt.Date < latestCompletedEod)
                        {
                            outdatedStocks.Add(s);
                        }
                    }

                    // Check if Nifty baseline needs fetch
                    DateTime niftyDt;
                    if (!latestDates.TryGetValue("^NSEI", out niftyDt) || niftyDt.Date < latestCompletedEod)
                    {
                        if (!latestDates.ContainsKey("^NSEI")) missingStocks.Add("^NSEI");
                        else outdatedStocks.Add("^NSEI");
                    }

                    if (missingStocks.Count > 0)
                    {
                        TbStatusLeft.Text = string.Format("Bulk downloading full history for {0} stocks...", missingStocks.Count);
                        await NseScraper.RunBulkDownloadAsync(missingStocks, "1d", "2y");
                    }

                    if (outdatedStocks.Count > 0)
                    {
                        TbStatusLeft.Text = string.Format("Bulk downloading latest data for {0} stocks...", outdatedStocks.Count);
                        await NseScraper.RunBulkDownloadAsync(outdatedStocks, "1d", "1mo");
                    }
                }

                double niftyReturn = 0;
                // 1. Calculate Nifty Return (always computed to support the Ratio column)
                TbStatusLeft.Text = "Fetching NIFTY baseline...";
                var aggregatedNifty = new List<Candle>();
                try
                {
                    aggregatedNifty = await GetCandlesWithCacheAsync("^NSEI", tf);
                    if (aggregatedNifty != null)
                    {
                        lock (_scannedCandlesCache)
                        {
                            string niftyKey = string.Format("^NSEI_{0}", tf);
                            _scannedCandlesCache[niftyKey] = aggregatedNifty;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[WARNING] Failed to fetch Nifty baseline: " + ex.Message);
                }
                if (aggregatedNifty != null)
                {
                    var filteredNifty = aggregatedNifty.Where(c => c.Date >= fromDate.Date && c.Date <= toDate.Date).ToList();
                    if (filteredNifty.Count >= 2)
                    {
                        niftyReturn = (filteredNifty.Last().Close / filteredNifty.First().Close - 1) * 100;
                    }
                }

                // 2. Parallel stock scanning - ALWAYS reset grid to all stocks in the full watchlist before scanning
                var initialList = watchlist.Select(stock => new ScanResult
                {
                    Stock = stock,
                    TradingSymbol = stock,
                    Status = "Pending",
                    RsStatus = "Pending",
                    PercentReturn = 0.0,
                    PerformanceRatio = null,
                    DistanceToCloud = 0.0,
                    DistanceToTopCloud = 0.0,
                    DistanceToBottomCloud = 0.0
                }).ToList();
                var liveCollection = new ObservableCollection<ScanResult>(initialList);
                DgResults.ItemsSource = liveCollection;

                int processed = 0;
                int total = watchlist.Count;

                int maxParallel = (tf == "D" || tf == "W" || tf == "M")
                    ? Math.Max(Environment.ProcessorCount * 2, 16)
                    : 10;
                var semaphore = new System.Threading.SemaphoreSlim(maxParallel);
                var tasks = watchlist.Select(async stock =>
                {
                    await semaphore.WaitAsync();
                    try
                    {
                        List<Candle> aggregated = null;
                        if (tf == "D" || tf == "W" || tf == "M")
                        {
                            var binCandles = await Task.Run(() => BinaryCandleCache.TryGetCandlesForSymbol(stock));
                            if (binCandles != null && binCandles.Count > 0)
                            {
                                aggregated = (tf == "D") ? binCandles : AggregateCandles(binCandles, tf);
                            }
                        }

                        if (aggregated == null || aggregated.Count == 0)
                        {
                            aggregated = await GetCandlesWithCacheAsync(stock, tf);
                        }
                        lock (_scannedCandlesCache)
                        {
                            string cacheKey = string.Format("{0}_{1}", stock, tf);
                            _scannedCandlesCache[cacheKey] = aggregated;
                        }
                        var candles = aggregated != null ? aggregated.Where(c => c.Date >= fromDate.Date && c.Date <= toDate.Date).ToList() : null;
                        
                        if (candles != null && candles.Count >= 2)
                        {
                            int N = candles.Count;
                            double latestClose = candles.Last().Close;
                            double rawReturn = (candles.Last().Close / candles.First().Close - 1) * 100.0;
                            double pctReturn = rawReturn;
                            double baseStock = 1 + rawReturn / 100.0;
                            double baseNifty = 1 + niftyReturn / 100.0;
                            double perfRatio = baseNifty > 0 ? (baseStock / baseNifty) : 1.0;

                            string status = "Inside Cloud";
                            double distanceToCloud = 0.0;
                            double distToTopCloud = 0.0;
                            double distToBottomCloud = 0.0;
                            bool isReversal = false;

                            {
                                // Custom AVWAP Cloud / Tight Blue Band Calculation
                                // Find anchor indices
                                var anchorIndices = new List<int>();
                                if (tf == "15m" || tf == "1h" || tf == "3h")
                                {
                                    DateTime? lastDate = null;
                                    for (int i = 0; i < N; i++)
                                    {
                                        var date = candles[i].Date.Date;
                                        if (lastDate == null || date != lastDate)
                                        {
                                            anchorIndices.Add(i);
                                            lastDate = date;
                                        }
                                    }
                                }
                                else
                                {
                                    for (int i = 0; i < N; i++) anchorIndices.Add(i);
                                }

                                // Calculate AVWAPs across anchors to form the cloud
                                double minAvwap = double.MaxValue;
                                double maxAvwap = double.MinValue;
                                double blueMin = double.MaxValue;
                                double blueMax = double.MinValue;
                                int totalAnchors = anchorIndices.Count;

                                for (int idxPos = 0; idxPos < totalAnchors; idxPos++)
                                {
                                    int startIdx = anchorIndices[idxPos];
                                    double sumPV = 0;
                                    double sumVol = 0;
                                    int limit = Math.Min(N, startIdx + 2000);
                                    for (int j = startIdx; j < limit; j++)
                                    {
                                        double price = (candles[j].High + candles[j].Low + candles[j].Close) / 3.0;
                                        double vol = candles[j].Volume;
                                        sumPV += price * vol;
                                        sumVol += vol;
                                    }

                                    double av = sumVol > 0 ? sumPV / sumVol : candles.Last().Close;
                                    if (av < minAvwap) minAvwap = av;
                                    if (av > maxAvwap) maxAvwap = av;

                                    bool isBluePart = (totalAnchors <= 1) || (((double)idxPos / totalAnchors) < 0.25);
                                    if (isBluePart)
                                    {
                                        if (av < blueMin) blueMin = av;
                                        if (av > blueMax) blueMax = av;
                                    }
                                }

                                if (isBlueBandSqueeze && blueMin < double.MaxValue && blueMax > double.MinValue && blueMin > 0)
                                {
                                    double blueSpreadPct = ((blueMax - blueMin) / blueMin) * 100.0;
                                    distToTopCloud = blueMax > 0 ? ((latestClose - blueMax) / blueMax) * 100.0 : 0.0;
                                    distToBottomCloud = ((blueMin - latestClose) / blueMin) * 100.0;
                                    distanceToCloud = Math.Abs(distToTopCloud);

                                    bool isTightBand = blueSpreadPct <= 1.8;
                                    bool justCrossed = false;
                                    int lookbackCross = Math.Min(5, N - 1);
                                    for (int k = 1; k <= lookbackCross; k++)
                                    {
                                        var bar = candles[N - 1 - k];
                                        if (bar.Close <= blueMax * 1.002 || bar.Low <= blueMax * 1.003)
                                        {
                                            justCrossed = true;
                                            break;
                                        }
                                    }

                                    if (isTightBand && distToTopCloud >= 0.0 && distToTopCloud <= 5.0)
                                    {
                                        status = justCrossed
                                            ? string.Format("🔵 Band Cross! (+{0:F1}%, W:{1:F1}%)", distToTopCloud, blueSpreadPct)
                                            : string.Format("🔵 Above Band (+{0:F1}%, W:{1:F1}%)", distToTopCloud, blueSpreadPct);
                                        isReversal = true;
                                    }
                                    else if (isTightBand && distToTopCloud >= -1.5 && distToTopCloud < 0.0)
                                    {
                                        status = string.Format("🔵 At Blue Band ({0:F1}%, W:{1:F1}%)", distToTopCloud, blueSpreadPct);
                                    }
                                    else if (isTightBand)
                                    {
                                        status = string.Format("Tight Band ({0:+0.0;-0.0;0.0}%, W:{1:F1}%)", distToTopCloud, blueSpreadPct);
                                    }
                                    else
                                    {
                                        status = string.Format("Wide Band ({0:+0.0;-0.0;0.0}%, W:{1:F1}%)", distToTopCloud, blueSpreadPct);
                                    }
                                }
                                else
                                {
                                    distToTopCloud = maxAvwap > 0 ? ((latestClose - maxAvwap) / maxAvwap) * 100.0 : 0.0;
                                    distToBottomCloud = minAvwap > 0 ? ((minAvwap - latestClose) / minAvwap) * 100.0 : 0.0;
                                    distanceToCloud = Math.Abs(distToTopCloud);

                                    bool isTopBreakout = latestClose >= maxAvwap && distToTopCloud <= 2.0;
                                    bool isNearTop = distToTopCloud >= -2.0 && distToTopCloud <= 2.5;
                                    bool isNearBottom = Math.Abs(distToBottomCloud) <= 2.0;

                                    // Check Reversal / Bounce off Cloud Top or Bottom
                                    int checkCount = Math.Min(3, N);
                                    bool touchedTop = false;
                                    for (int i = 0; i < checkCount; i++)
                                    {
                                        var candle = candles[N - 1 - i];
                                        if (candle.Low <= maxAvwap * 1.015 && candle.High >= maxAvwap * 0.985)
                                        {
                                            touchedTop = true;
                                            break;
                                        }
                                    }

                                    if (touchedTop && (candles[N - 1].Close > candles[N - 2].Close || candles[N - 1].Close > candles[N - 1].Open))
                                    {
                                        isReversal = true;
                                    }

                                    if (isTopBreakout)
                                    {
                                        status = string.Format("Top Breakout! (+{0:F1}%)", distToTopCloud);
                                    }
                                    else if (isNearTop)
                                    {
                                        status = string.Format("Near Top ({0}{1:F1}%)", distToTopCloud >= 0 ? "+" : "", distToTopCloud);
                                    }
                                    else if (latestClose > maxAvwap)
                                    {
                                        status = string.Format("Above Cloud (+{0:F1}%)", distToTopCloud);
                                    }
                                    else if (isNearBottom)
                                    {
                                        status = string.Format("Near Bottom ({0}{1:F1}%)", distToBottomCloud >= 0 ? "-" : "+", distToBottomCloud);
                                    }
                                    else if (latestClose < minAvwap)
                                    {
                                        status = string.Format("Below Cloud (-{0:F1}%)", distToBottomCloud);
                                    }
                                    else
                                    {
                                        status = "Inside Cloud";
                                    }
                                }
                            }

                            // Calculate Relative Strength (RS) Crossover status vs Nifty SMA
                            string rsStatus = "N/A";
                            if (aggregated != null && aggregatedNifty != null && aggregated.Count > 0 && aggregatedNifty.Count > 0)
                            {
                                var niftyMap = new Dictionary<long, double>();
                                foreach (var c in aggregatedNifty)
                                {
                                    niftyMap[c.Timestamp] = c.Close;
                                }

                                var rsPoints = new List<double>();
                                double baseRatio = -1;
                                
                                foreach (var c in aggregated)
                                {
                                    double niftyClose;
                                    if (niftyMap.TryGetValue(c.Timestamp, out niftyClose))
                                    {
                                        double ratio = c.Close / niftyClose;
                                        if (baseRatio < 0)
                                        {
                                            baseRatio = ratio;
                                        }
                                        double val = baseRatio > 0 ? (ratio / baseRatio) * 100 : 100;
                                        rsPoints.Add(val);
                                    }
                                }

                                int rsSmaPeriod = _settings.RsSmaPeriod > 0 ? _settings.RsSmaPeriod : 20;
                                int totalPoints = rsPoints.Count;
                                if (totalPoints >= rsSmaPeriod && totalPoints >= 2)
                                {
                                    double latestRS = rsPoints[totalPoints - 1];
                                    double prevRS = rsPoints[totalPoints - 2];

                                    double sumLatest = 0;
                                    for (int j = 0; j < rsSmaPeriod; j++)
                                    {
                                        sumLatest += rsPoints[totalPoints - 1 - j];
                                    }
                                    double latestRsSma = sumLatest / rsSmaPeriod;

                                    double sumPrev = 0;
                                    for (int j = 0; j < rsSmaPeriod; j++)
                                    {
                                        sumPrev += rsPoints[totalPoints - 2 - j];
                                    }
                                    double prevRsSma = sumPrev / rsSmaPeriod;

                                    if (prevRS <= prevRsSma && latestRS > latestRsSma)
                                    {
                                        rsStatus = "Crossed Above";
                                    }
                                    else if (prevRS >= prevRsSma && latestRS < latestRsSma)
                                    {
                                        rsStatus = "Crossed Below";
                                    }
                                    else if (latestRS > latestRsSma)
                                    {
                                        rsStatus = "Above";
                                    }
                                    else
                                    {
                                        rsStatus = "Below";
                                    }
                                }
                            }

                            // Find and update the existing ScanResult object live
                            var target = liveCollection.FirstOrDefault(x => x.Stock == stock);
                            if (target != null)
                            {
                                Dispatcher.Invoke(() =>
                                {
                                    target.Status = status;
                                    target.RsStatus = rsStatus;
                                    target.PercentReturn = Math.Round(pctReturn, 2);
                                    target.PerformanceRatio = Math.Round(perfRatio, 2);
                                    target.DistanceToCloud = Math.Round(distanceToCloud, 2);
                                    target.DistanceToTopCloud = Math.Round(distToTopCloud, 2);
                                    target.DistanceToBottomCloud = Math.Round(distToBottomCloud, 2);
                                    target.IsNearTopCloud = distToTopCloud >= -2.0 && distToTopCloud <= 2.5;
                                    target.IsReversal = isReversal;
                                });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(string.Format("[WARNING] Failed to scan {0}: {1}", stock, ex.Message));
                    }
                    finally
                    {
                        semaphore.Release();
                        int currentProcessed = System.Threading.Interlocked.Increment(ref processed);
                        Dispatcher.Invoke(() => TbStatusLeft.Text = string.Format("Scanning watchlist: {0}/{1} stocks completed...", currentProcessed, total));
                    }
                });

                await Task.WhenAll(tasks);

                // 3. Save all scanned results and apply filters
                _lastScannedAllResults = liveCollection.ToList();
                ApplyCurrentFiltersAndDisplay();

                stopwatch.Stop();
            }
            catch (Exception ex)
            {
                MessageBox.Show("An error occurred during scanning:\n" + ex.Message, "Scanning Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                TbStatusLeft.Text = "Scanning failed: " + ex.Message;
            }
            finally
            {
                BtnScan.IsEnabled = true;
            }
        }

        private async void BtnEvaluate_Click(object sender, RoutedEventArgs e)
        {
            var selectedResult = DgResults.SelectedItem as ScanResult;
            if (selectedResult == null)
            {
                MessageBox.Show("Please select a stock or ETF from the list first to evaluate.", "No Selection", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            BtnEvaluate.IsEnabled = false;
            string stock = selectedResult.Stock;
            TbStatusLeft.Text = string.Format("Evaluating {0}...", stock);
            string tf = _currentTimeframe;

            var anchorModeItem = CbAnchorMode.SelectedItem as ComboBoxItem;
            string anchorMode = anchorModeItem != null ? anchorModeItem.Tag.ToString() : "days";

            int numDays = 30;
            int.TryParse(TxtDays.Text, out numDays);

            DateTime? startDate = DpStart.SelectedDate;
            DateTime toDate = (anchorMode == "days") ? DateTime.Today : (DpEnd.SelectedDate ?? DateTime.Today);
            DateTime fromDate = (anchorMode == "days") ? toDate.AddDays(-numDays) : (startDate ?? toDate.AddDays(-30));

            try
            {
                double niftyReturn = 0;
                List<Candle> aggregatedNifty = null;
                string niftyKey = string.Format("^NSEI_{0}", tf);
                lock (_scannedCandlesCache)
                {
                    _scannedCandlesCache.TryGetValue(niftyKey, out aggregatedNifty);
                }
                if (aggregatedNifty == null)
                {
                    aggregatedNifty = await GetCandlesWithCacheAsync("^NSEI", tf);
                    if (aggregatedNifty != null)
                    {
                        lock (_scannedCandlesCache)
                        {
                            _scannedCandlesCache[niftyKey] = aggregatedNifty;
                        }
                    }
                }
                if (aggregatedNifty != null)
                {
                    var filteredNifty = aggregatedNifty.Where(c => c.Date >= fromDate.Date && c.Date <= toDate.Date).ToList();
                    if (filteredNifty.Count >= 2)
                    {
                        niftyReturn = (filteredNifty.Last().Close / filteredNifty.First().Close - 1) * 100;
                    }
                }

                var aggregated = await GetCandlesWithCacheAsync(stock, tf);
                lock (_scannedCandlesCache)
                {
                    string cacheKey = string.Format("{0}_{1}", stock, tf);
                    _scannedCandlesCache[cacheKey] = aggregated;
                }

                var candles = aggregated != null ? aggregated.Where(c => c.Date >= fromDate.Date && c.Date <= toDate.Date).ToList() : null;
                if (candles == null || candles.Count < 2)
                {
                    throw new Exception("Insufficient candle data for calculation.");
                }

                int N = candles.Count;
                var anchorIndices = new List<int>();
                if (tf == "15m" || tf == "1h" || tf == "3h")
                {
                    DateTime? lastDate = null;
                    for (int i = 0; i < N; i++)
                    {
                        var date = candles[i].Date.Date;
                        if (lastDate == null || date != lastDate)
                        {
                            anchorIndices.Add(i);
                            lastDate = date;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < N; i++) anchorIndices.Add(i);
                }

                double minAvwap = double.MaxValue;
                double maxAvwap = double.MinValue;
                foreach (int startIdx in anchorIndices)
                {
                    double sumPV = 0;
                    double sumVol = 0;
                    int limit = Math.Min(N, startIdx + 2000);
                    for (int j = startIdx; j < limit; j++)
                    {
                        double price = (candles[j].High + candles[j].Low + candles[j].Close) / 3.0;
                        double vol = candles[j].Volume;
                        sumPV += price * vol;
                        sumVol += vol;
                    }

                    double av = sumVol > 0 ? sumPV / sumVol : candles.Last().Close;
                    if (av < minAvwap) minAvwap = av;
                    if (av > maxAvwap) maxAvwap = av;
                }

                double latestClose = candles.Last().Close;
                string status = "Between";
                double distanceToCloud = 99999.0;
                bool isReversal = false;

                if (latestClose >= maxAvwap)
                {
                    status = "Above";
                    distanceToCloud = maxAvwap > 0 ? (latestClose - maxAvwap) / maxAvwap * 100.0 : 0.0;
                }
                else if (latestClose <= minAvwap)
                {
                    status = "Below";
                    distanceToCloud = minAvwap > 0 ? (minAvwap - latestClose) / minAvwap * 100.0 : 0.0;
                }
                else
                {
                    distanceToCloud = 0.0;
                }

                if (latestClose >= maxAvwap)
                {
                    bool touchedCloud = false;
                    int checkCount = Math.Min(3, N);
                    for (int i = 0; i < checkCount; i++)
                    {
                        var candle = candles[N - 1 - i];
                        if (candle.Low <= maxAvwap * 1.015)
                        {
                            touchedCloud = true;
                            break;
                        }
                    }
                    if (touchedCloud && (candles[N - 1].Close > candles[N - 2].Close || candles[N - 1].Close > candles[N - 1].Open))
                    {
                        isReversal = true;
                    }
                }
                else if (latestClose <= minAvwap)
                {
                    bool touchedCloud = false;
                    int checkCount = Math.Min(3, N);
                    for (int i = 0; i < checkCount; i++)
                    {
                        var candle = candles[N - 1 - i];
                        if (candle.High >= minAvwap * 0.985)
                        {
                            touchedCloud = true;
                            break;
                        }
                    }
                    if (touchedCloud && (candles[N - 1].Close < candles[N - 2].Close || candles[N - 1].Close < candles[N - 1].Open))
                    {
                        isReversal = true;
                    }
                }

                double pctReturn = (candles.Last().Close / candles.First().Close - 1) * 100;
                double baseStock = 1 + pctReturn / 100.0;
                double baseNifty = 1 + niftyReturn / 100.0;
                double perfRatio = baseNifty > 0 ? (baseStock / baseNifty) : 1.0;

                string rsStatus = "N/A";
                if (aggregated != null && aggregatedNifty != null && aggregated.Count > 0 && aggregatedNifty.Count > 0)
                {
                    var niftyMap = new Dictionary<long, double>();
                    foreach (var c in aggregatedNifty)
                    {
                        niftyMap[c.Timestamp] = c.Close;
                    }

                    var rsPoints = new List<double>();
                    double baseRatio = -1;
                    foreach (var c in aggregated)
                    {
                        double niftyClose;
                        if (niftyMap.TryGetValue(c.Timestamp, out niftyClose))
                        {
                            double ratio = c.Close / niftyClose;
                            if (baseRatio < 0) baseRatio = ratio;
                            double val = baseRatio > 0 ? (ratio / baseRatio) * 100 : 100;
                            rsPoints.Add(val);
                        }
                    }

                    int rsSmaPeriod = _settings.RsSmaPeriod > 0 ? _settings.RsSmaPeriod : 20;
                    int totalPoints = rsPoints.Count;
                    if (totalPoints >= rsSmaPeriod && totalPoints >= 2)
                    {
                        double latestRS = rsPoints[totalPoints - 1];
                        double prevRS = rsPoints[totalPoints - 2];

                        double sumLatest = 0;
                        for (int j = 0; j < rsSmaPeriod; j++) sumLatest += rsPoints[totalPoints - 1 - j];
                        double latestRsSma = sumLatest / rsSmaPeriod;

                        double sumPrev = 0;
                        for (int j = 0; j < rsSmaPeriod; j++) sumPrev += rsPoints[totalPoints - 2 - j];
                        double prevRsSma = sumPrev / rsSmaPeriod;

                        if (prevRS <= prevRsSma && latestRS > latestRsSma) rsStatus = "Crossed Above";
                        else if (prevRS >= prevRsSma && latestRS < latestRsSma) rsStatus = "Crossed Below";
                        else if (latestRS > latestRsSma) rsStatus = "Above";
                        else rsStatus = "Below";
                    }
                }

                selectedResult.Status = status;
                selectedResult.RsStatus = rsStatus;
                selectedResult.PercentReturn = Math.Round(pctReturn, 2);
                selectedResult.PerformanceRatio = Math.Round(perfRatio, 2);
                selectedResult.DistanceToCloud = Math.Round(distanceToCloud, 2);
                selectedResult.IsReversal = isReversal;

                if (_lastScannedAllResults != null)
                {
                    var cachedItem = _lastScannedAllResults.FirstOrDefault(x => x.Stock == stock);
                    if (cachedItem != null)
                    {
                        cachedItem.Status = status;
                        cachedItem.RsStatus = rsStatus;
                        cachedItem.PercentReturn = Math.Round(pctReturn, 2);
                        cachedItem.PerformanceRatio = Math.Round(perfRatio, 2);
                        cachedItem.DistanceToCloud = Math.Round(distanceToCloud, 2);
                        cachedItem.IsReversal = isReversal;
                    }
                }

                DgResults.Items.Refresh();

                if (DgResults.SelectedItem == selectedResult)
                {
                    await LoadAndRenderChartAsync(selectedResult);
                }

                TbStatusLeft.Text = string.Format("Successfully evaluated {0}!", stock);
            }
            catch (Exception ex)
            {
                TbStatusLeft.Text = string.Format("Failed to evaluate {0}: {1}", stock, ex.Message);
                MessageBox.Show(string.Format("Evaluation failed for {0}:\n{1}", stock, ex.Message), "Evaluation Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BtnEvaluate.IsEnabled = true;
            }
        }

        private void OnFilterOptionChanged(object sender, RoutedEventArgs e)
        {
            if (!_isLoaded) return;
            ApplyCurrentFiltersAndDisplay();
        }

        private void ApplyCurrentFiltersAndDisplay()
        {
            if (_lastScannedAllResults == null || _lastScannedAllResults.Count == 0) return;

            var strategyItem = CbStrategy != null ? CbStrategy.SelectedItem as ComboBoxItem : null;
            string selectedStrategy = (strategyItem != null && strategyItem.Tag != null) ? strategyItem.Tag.ToString() : "CUSTOM_CLOUD_TOP";

            var directionItem = CbDirection != null ? CbDirection.SelectedItem as ComboBoxItem : null;
            string directionFilter = directionItem != null ? directionItem.Tag.ToString() : "near_top";

            var rsFilterItem = CbRsFilter != null ? CbRsFilter.SelectedItem as ComboBoxItem : null;
            string rsFilter = rsFilterItem != null ? rsFilterItem.Tag.ToString() : "all";

            bool outperformNifty = ChkOutperformNifty != null && ChkOutperformNifty.IsChecked == true;
            bool reversalOnly = ChkReversalOnly != null && ChkReversalOnly.IsChecked == true;

            foreach (var r in _lastScannedAllResults)
            {
                bool matchFilter = true;
                if (outperformNifty && r.PerformanceRatio.HasValue && r.PerformanceRatio.Value <= 1.0)
                {
                    matchFilter = false;
                }

                // Strategy-specific pattern gate
                if (selectedStrategy == "BLUE_BAND_SQUEEZE")
                {
                    if (!r.Status.StartsWith("🔵"))
                    {
                        matchFilter = false;
                    }
                }

                // Direction / Cloud Filter
                if (directionFilter == "near_top")
                {
                    // Stocks near top cloud line (within -2.0% to +2.5%)
                    if (r.DistanceToTopCloud < -2.0 || r.DistanceToTopCloud > 2.5)
                    {
                        matchFilter = false;
                    }
                }
                else if (directionFilter == "top_breakout")
                {
                    // Stocks breaking out above top cloud line (0.0% to +2.5%)
                    if (r.DistanceToTopCloud < 0.0 || r.DistanceToTopCloud > 2.5)
                    {
                        matchFilter = false;
                    }
                }
                else if (directionFilter == "above")
                {
                    // All stocks trading above top cloud line
                    if (r.DistanceToTopCloud < 0.0)
                    {
                        matchFilter = false;
                    }
                }
                else if (directionFilter == "between")
                {
                    // Stocks inside the cloud (between top and bottom lines)
                    if (r.DistanceToTopCloud >= 0.0 || r.DistanceToBottomCloud >= 0.0)
                    {
                        matchFilter = false;
                    }
                }
                else if (directionFilter == "near_bottom")
                {
                    // Stocks near bottom cloud line (within 2%)
                    if (Math.Abs(r.DistanceToBottomCloud) > 2.0)
                    {
                        matchFilter = false;
                    }
                }
                else if (directionFilter == "below")
                {
                    // Stocks below bottom cloud line
                    if (r.DistanceToBottomCloud < 0.0)
                    {
                        matchFilter = false;
                    }
                }

                if (matchFilter && reversalOnly && !r.IsReversal)
                {
                    matchFilter = false;
                }

                if (matchFilter)
                {
                    // Apply RS Filter
                    if (rsFilter == "cross_above" && r.RsStatus != "Crossed Above")
                    {
                        matchFilter = false;
                    }
                    else if (rsFilter == "cross_below" && r.RsStatus != "Crossed Below")
                    {
                        matchFilter = false;
                    }
                    else if (rsFilter == "above" && r.RsStatus != "Above" && r.RsStatus != "Crossed Above")
                    {
                        matchFilter = false;
                    }
                    else if (rsFilter == "below" && r.RsStatus != "Below" && r.RsStatus != "Crossed Below")
                    {
                        matchFilter = false;
                    }
                }

                r.IsFilteredIn = matchFilter;
            }

            // Strictly filter matching stocks, and sort by relevance:
            // For Near Top Line, sort by absolute distance ascending (closest to top cloud line at top!)
            List<ScanResult> filteredResults;
            if (selectedStrategy == "BLUE_BAND_SQUEEZE")
            {
                filteredResults = _lastScannedAllResults
                    .Where(r => r.IsFilteredIn)
                    .OrderBy(r => r.DistanceToTopCloud < 0 ? 1 : 0)
                    .ThenBy(r => Math.Abs(r.DistanceToTopCloud))
                    .ToList();
            }
            else if (directionFilter == "near_top" || (selectedStrategy == "CUSTOM_CLOUD_TOP" && directionFilter != "all"))
            {
                filteredResults = _lastScannedAllResults
                    .Where(r => r.IsFilteredIn)
                    .OrderBy(r => Math.Abs(r.DistanceToTopCloud))
                    .ToList();
            }
            else if (directionFilter == "top_breakout")
            {
                filteredResults = _lastScannedAllResults
                    .Where(r => r.IsFilteredIn)
                    .OrderBy(r => r.DistanceToTopCloud)
                    .ToList();
            }
            else if (directionFilter == "below" || directionFilter == "near_bottom")
            {
                filteredResults = _lastScannedAllResults
                    .Where(r => r.IsFilteredIn)
                    .OrderBy(r => r.DistanceToBottomCloud)
                    .ToList();
            }
            else
            {
                filteredResults = _lastScannedAllResults
                    .Where(r => r.IsFilteredIn)
                    .OrderByDescending(r => r.PercentReturn)
                    .ToList();
            }

            DgResults.ItemsSource = new ObservableCollection<ScanResult>(filteredResults);
            if (directionFilter == "near_top")
            {
                TbStatusLeft.Text = string.Format("Found {0} stocks near Top AVWAP Cloud Line (total scanned: {1}). Closest at top.", filteredResults.Count, _lastScannedAllResults.Count);
            }
            else if (directionFilter == "top_breakout")
            {
                TbStatusLeft.Text = string.Format("Found {0} stocks breaking out above Top AVWAP Cloud Line (total scanned: {1}).", filteredResults.Count, _lastScannedAllResults.Count);
            }
            else
            {
                TbStatusLeft.Text = string.Format("Found {0} matching stocks (total scanned: {1}).", filteredResults.Count, _lastScannedAllResults.Count);
            }
        }

        private async void DgResults_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var selectedResult = DgResults.SelectedItem as ScanResult;
            if (selectedResult == null) return;

            await LoadAndRenderChartAsync(selectedResult);
        }

        private System.Threading.CancellationTokenSource _daysDebounceCts = null;

        private async void TxtDays_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isLoaded || _isResettingLookback) return;
            int numDays;
            if (int.TryParse(TxtDays.Text, out numDays) && numDays > 0)
            {
                _settings.HistoryDays = numDays;
                SettingsManager.Save(_settings);
            }
            else
            {
                return;
            }

            if (_daysDebounceCts != null)
            {
                _daysDebounceCts.Cancel();
                _daysDebounceCts.Dispose();
            }
            _daysDebounceCts = new System.Threading.CancellationTokenSource();
            var token = _daysDebounceCts.Token;

            try
            {
                await Task.Delay(200, token);
            }
            catch (TaskCanceledException)
            {
                return;
            }

            var selectedResult = DgResults.SelectedItem as ScanResult ?? _selectedScanResult;
            if (selectedResult == null) return;

            if (_selectedStockCandles != null && _selectedStockCandles.Count > 0 &&
                string.Equals(_selectedScanResult != null ? _selectedScanResult.Stock : "", selectedResult.Stock, StringComparison.OrdinalIgnoreCase))
            {
                await RenderChartAsync(selectedResult, _selectedStockCandles, avwapsOnly: true);
            }
            else
            {
                await LoadAndRenderChartAsync(selectedResult);
            }
        }

        private async void DpStart_SelectedDateChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded || _isResettingLookback) return;
            var selectedResult = DgResults.SelectedItem as ScanResult ?? _selectedScanResult;
            if (selectedResult == null) return;

            if (_selectedStockCandles != null && _selectedStockCandles.Count > 0 &&
                string.Equals(_selectedScanResult != null ? _selectedScanResult.Stock : "", selectedResult.Stock, StringComparison.OrdinalIgnoreCase))
            {
                await RenderChartAsync(selectedResult, _selectedStockCandles, avwapsOnly: true);
            }
            else
            {
                await LoadAndRenderChartAsync(selectedResult);
            }
        }

        private async void DpEnd_SelectedDateChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded || _isResettingLookback) return;
            var selectedResult = DgResults.SelectedItem as ScanResult ?? _selectedScanResult;
            if (selectedResult == null) return;

            if (_selectedStockCandles != null && _selectedStockCandles.Count > 0 &&
                string.Equals(_selectedScanResult != null ? _selectedScanResult.Stock : "", selectedResult.Stock, StringComparison.OrdinalIgnoreCase))
            {
                await RenderChartAsync(selectedResult, _selectedStockCandles, avwapsOnly: true);
            }
            else
            {
                await LoadAndRenderChartAsync(selectedResult);
            }
        }

        private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Up)
            {
                if (DgResults.SelectedIndex > 0)
                {
                    DgResults.SelectedIndex--;
                    DgResults.ScrollIntoView(DgResults.SelectedItem);
                    e.Handled = true;
                }
            }
            else if (e.Key == System.Windows.Input.Key.Down)
            {
                if (DgResults.SelectedIndex < DgResults.Items.Count - 1)
                {
                    DgResults.SelectedIndex++;
                    DgResults.ScrollIntoView(DgResults.SelectedItem);
                    e.Handled = true;
                }
            }
        }

        private async Task HandleTradingViewTimeframeChangedAsync(string interval, string symbol = null)
        {
            string targetTag = _currentTimeframe ?? "D";
            if (!string.IsNullOrEmpty(interval))
            {
                string upper = interval.Trim().ToUpper();
                if (upper == "15" || upper == "15M") targetTag = "15m";
                else if (upper == "60" || upper == "1H") targetTag = "1h";
                else if (upper == "180" || upper == "240" || upper == "3H" || upper == "4H") targetTag = "3h";
                else if (upper == "D" || upper == "1D") targetTag = "D";
                else if (upper == "W" || upper == "1W") targetTag = "W";
                else if (upper == "M" || upper == "1M") targetTag = "M";
            }

            _currentTimeframe = targetTag;
            Console.WriteLine(string.Format("[INFO] Timeframe/Symbol changed from TradingView: interval={0} -> tag={1}, symbol={2}", interval, targetTag, symbol));

            _isResettingLookback = true;
            try
            {
                if (TxtChartDays != null)
                {
                    if (targetTag == "15m") TxtChartDays.Text = "30";
                    else if (targetTag == "1h") TxtChartDays.Text = "90";
                    else if (targetTag == "3h") TxtChartDays.Text = "180";
                    else TxtChartDays.Text = "IPO";
                }
            }
            finally
            {
                _isResettingLookback = false;
            }

            // Determine stock to load
            string stockToLoad = symbol;
            if (!string.IsNullOrEmpty(stockToLoad))
            {
                if (stockToLoad.Contains(":"))
                {
                    stockToLoad = stockToLoad.Substring(stockToLoad.IndexOf(':') + 1).Trim();
                }
                stockToLoad = stockToLoad.Replace(".NS", "").Trim().ToUpperInvariant();
            }

            if (string.IsNullOrEmpty(stockToLoad))
            {
                if (_selectedScanResult != null)
                {
                    stockToLoad = _selectedScanResult.Stock;
                }
                else if (DgResults.SelectedItem is ScanResult)
                {
                    stockToLoad = ((ScanResult)DgResults.SelectedItem).Stock;
                }
                else
                {
                    stockToLoad = "HDFCBANK";
                }
            }

            ScanResult selectedResult = _selectedScanResult;
            if (selectedResult == null || !string.Equals(selectedResult.Stock, stockToLoad, StringComparison.OrdinalIgnoreCase))
            {
                selectedResult = new ScanResult
                {
                    Stock = stockToLoad,
                    TradingSymbol = stockToLoad,
                    Status = "Selected",
                    RsStatus = "Selected",
                    PercentReturn = 0.0,
                    PerformanceRatio = null
                };
                _selectedScanResult = selectedResult;
            SyncStockInfoWindow(selectedResult.Stock);
            }

            await LoadAndRenderChartAsync(selectedResult);
        }

        private List<object> SearchSymbolsForTradingView(string query)
        {
            var results = new List<object>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. If query is empty or whitespace, return popular default benchmarks and stocks
            if (string.IsNullOrWhiteSpace(query))
            {
                var defaults = new[]
                {
                    new { symbol = "NIFTY 50", full_name = "NSE:NIFTY 50", description = "NIFTY 50 Index", exchange = "NSE", ticker = "NIFTY 50", type = "index" },
                    new { symbol = "NIFTY BANK", full_name = "NSE:NIFTY BANK", description = "NIFTY Bank Index", exchange = "NSE", ticker = "NIFTY BANK", type = "index" },
                    new { symbol = "RELIANCE", full_name = "NSE:RELIANCE", description = "Reliance Industries Limited", exchange = "NSE", ticker = "RELIANCE", type = "stock" },
                    new { symbol = "HDFCBANK", full_name = "NSE:HDFCBANK", description = "HDFC Bank Limited", exchange = "NSE", ticker = "HDFCBANK", type = "stock" },
                    new { symbol = "TCS", full_name = "NSE:TCS", description = "Tata Consultancy Services Limited", exchange = "NSE", ticker = "TCS", type = "stock" },
                    new { symbol = "INFY", full_name = "NSE:INFY", description = "Infosys Limited", exchange = "NSE", ticker = "INFY", type = "stock" },
                    new { symbol = "ICICIBANK", full_name = "NSE:ICICIBANK", description = "ICICI Bank Limited", exchange = "NSE", ticker = "ICICIBANK", type = "stock" },
                    new { symbol = "GOLD", full_name = "GLOBAL:GOLD", description = "Gold Futures (GC=F)", exchange = "GLOBAL", ticker = "GOLD", type = "commodity" },
                    new { symbol = "BTCUSD", full_name = "GLOBAL:BTCUSD", description = "Bitcoin / USD (BTC-USD)", exchange = "GLOBAL", ticker = "BTCUSD", type = "crypto" },
                    new { symbol = "SILVER", full_name = "GLOBAL:SILVER", description = "Silver Futures (SI=F)", exchange = "GLOBAL", ticker = "SILVER", type = "commodity" },
                    new { symbol = "WTICRUDE", full_name = "GLOBAL:WTICRUDE", description = "WTI Crude Oil Futures (CL=F)", exchange = "GLOBAL", ticker = "WTICRUDE", type = "commodity" },
                    new { symbol = "SP500", full_name = "GLOBAL:SP500", description = "S&P 500 Index (^GSPC)", exchange = "GLOBAL", ticker = "SP500", type = "index" },
                    new { symbol = "NASDAQ", full_name = "GLOBAL:NASDAQ", description = "Nasdaq Composite Index (^IXIC)", exchange = "GLOBAL", ticker = "NASDAQ", type = "index" },
                    new { symbol = "USDINR", full_name = "GLOBAL:USDINR", description = "USD / INR Currency Pair", exchange = "GLOBAL", ticker = "USDINR", type = "forex" },
                    new { symbol = "INDIAVIX", full_name = "NSE:INDIAVIX", description = "India Volatility Index", exchange = "NSE", ticker = "INDIAVIX", type = "index" }
                };

                foreach (var item in defaults)
                {
                    seen.Add(item.symbol);
                    results.Add(item);
                }
                return results;
            }

            string clean = query.Trim();

            // 2. Search Global Macro instruments
            try
            {
                var macros = DatabaseHelper.GetGlobalMacroInstruments(null);
                if (macros != null)
                {
                    foreach (var m in macros)
                    {
                        if (m.Symbol.IndexOf(clean, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            (!string.IsNullOrEmpty(m.Name) && m.Name.IndexOf(clean, StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            if (seen.Add(m.Symbol))
                            {
                                results.Add(new
                                {
                                    symbol = m.Symbol,
                                    full_name = "GLOBAL:" + m.Symbol,
                                    description = string.IsNullOrWhiteSpace(m.Name) ? m.Symbol : m.Name,
                                    exchange = "GLOBAL",
                                    ticker = m.Symbol,
                                    type = string.IsNullOrWhiteSpace(m.Category) ? "index" : m.Category.ToLowerInvariant()
                                });
                            }
                        }
                    }
                }
            }
            catch { }

            // 3. Search NSE indices
            try
            {
                var indices = DatabaseHelper.GetIndices();
                if (indices != null)
                {
                    foreach (var idx in indices)
                    {
                        if (idx.Name.IndexOf(clean, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            string sym = idx.Name;
                            if (seen.Add(sym))
                            {
                                results.Add(new
                                {
                                    symbol = sym,
                                    full_name = "NSE:" + sym,
                                    description = idx.Name + " Index",
                                    exchange = "NSE",
                                    ticker = sym,
                                    type = "index"
                                });
                            }
                        }
                    }
                }
            }
            catch { }

            // 4. Search Equities Master via FTS and prefix matching (same engine as app's search box)
            try
            {
                var ftsResults = DatabaseHelper.SearchEquities(clean, 30);
                if (ftsResults != null)
                {
                    foreach (var eq in ftsResults)
                    {
                        if (seen.Add(eq.Symbol))
                        {
                            results.Add(new
                            {
                                symbol = eq.Symbol,
                                full_name = "NSE:" + eq.Symbol,
                                description = string.IsNullOrWhiteSpace(eq.CompanyName) ? eq.Symbol : eq.CompanyName,
                                exchange = "NSE",
                                ticker = eq.Symbol,
                                type = "stock"
                            });
                        }
                    }
                }
            }
            catch { }

            return results;
        }

        private async Task HandleTradingViewCompareBarsAsync(string reqId, string symbol, string resolution)
        {
            if (string.IsNullOrWhiteSpace(symbol))
            {
                SendCompareBarsToTradingView(reqId, "", new List<Candle>());
                return;
            }

            string clean = symbol.Trim();
            if (clean.Contains(":"))
            {
                clean = clean.Substring(clean.IndexOf(':') + 1).Trim();
            }
            clean = clean.Replace(".NS", "").Trim().ToUpperInvariant();

            string tf = "D";
            string normRes = resolution != null ? resolution.ToUpperInvariant() : "D";
            if (normRes == "15" || normRes == "15M") tf = "15m";
            else if (normRes == "60" || normRes == "1H") tf = "1h";
            else if (normRes == "180" || normRes == "240" || normRes == "3H" || normRes == "4H") tf = "3h";
            else if (normRes == "D" || normRes == "1D") tf = "D";
            else if (normRes == "W" || normRes == "1W") tf = "W";
            else if (normRes == "M" || normRes == "1M") tf = "M";

            List<Candle> candles = null;
            try
            {
                candles = await GetCandlesWithCacheAsync(clean, tf);
            }
            catch (Exception ex)
            {
                Console.WriteLine(string.Format("[WARNING] Failed to fetch compare candles for {0} ({1}): {2}", clean, tf, ex.Message));
            }

            SendCompareBarsToTradingView(reqId, clean, candles ?? new List<Candle>());
        }

        private void SendCompareBarsToTradingView(string reqId, string symbol, List<Candle> candles)
        {
            try
            {
                var bars = (candles ?? new List<Candle>())
                    .Where(c => c != null && c.Timestamp > 0)
                    .GroupBy(c => c.Timestamp)
                    .Select(g => g.Last())
                    .OrderBy(c => c.Timestamp)
                    .Select(c => new
                    {
                        time = c.Timestamp,
                        open = c.Open,
                        high = c.High,
                        low = c.Low,
                        close = c.Close,
                        volume = c.Volume
                    }).ToList();

                string json = JsonConvert.SerializeObject(bars);
                Dispatcher.Invoke(new Action(() =>
                {
                    if (WebChart != null && WebChart.CoreWebView2 != null)
                    {
                        string script = string.Format("window.receiveCompareBars && window.receiveCompareBars({0}, {1}, {2});",
                            JsonConvert.SerializeObject(reqId),
                            JsonConvert.SerializeObject(symbol),
                            json);
                        WebChart.CoreWebView2.ExecuteScriptAsync(script);
                    }
                }));
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] SendCompareBarsToTradingView failed: " + ex.Message);
            }
        }

        private async void TxtChartDays_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isLoaded || _isResettingLookback || TxtChartDays == null) return;

            var selectedResult = DgResults.SelectedItem as ScanResult;
            if (selectedResult == null) return;
            await LoadAndRenderChartAsync(selectedResult);
        }

        private async Task LoadAndRenderChartAsync(ScanResult selectedResult)
        {
            if (selectedResult == null) return;
            _selectedScanResult = selectedResult;
            SyncStockInfoWindow(selectedResult.Stock);
            TbStatusLeft.Text = string.Format("Loading chart for {0} ({1})...", selectedResult.Stock, _currentTimeframe);

            string tf = _currentTimeframe;

            try
            {
                List<Candle> candles = null;
                string cacheKey = string.Format("{0}_{1}", selectedResult.Stock, tf);

                lock (_scannedCandlesCache)
                {
                    _scannedCandlesCache.TryGetValue(cacheKey, out candles);
                }

                if (candles == null)
                {
                    // Try ultra-fast .bin cache first for D/W/M stocks before falling back to SQLite/Yahoo
                    if (tf == "D" || tf == "W" || tf == "M")
                    {
                        var binCandles = await Task.Run(() => BinaryCandleCache.TryGetCandlesForSymbol(selectedResult.Stock));
                        if (binCandles != null && binCandles.Count > 0)
                        {
                            candles = AggregateCandles(binCandles, tf);
                        }
                    }

                    if (candles == null || candles.Count == 0)
                    {
                        Console.WriteLine(string.Format("[INFO] Fetching candles for {0} ({1})...", selectedResult.Stock, tf));
                        candles = await GetCandlesWithCacheAsync(selectedResult.Stock, tf);
                    }

                    if (candles != null)
                    {
                        lock (_scannedCandlesCache)
                        {
                            _scannedCandlesCache[cacheKey] = candles;
                        }
                    }
                }

                if (candles == null || candles.Count == 0)
                {
                    TbStatusLeft.Text = "No candle data found for " + selectedResult.Stock;
                    Console.WriteLine(string.Format("[WARNING] No candle data found for {0} ({1})", selectedResult.Stock, tf));
                    return;
                }

                _selectedStockCandles = new List<Candle>(candles);

                // Auto-fill trade execution toolbar values
                if (TbTradeStock != null) TbTradeStock.Text = selectedResult.Stock;
                if (TxtTradePrice != null && _selectedStockCandles.Count > 0) TxtTradePrice.Text = _selectedStockCandles.Last().Close.ToString("F2");

                await RenderChartAsync(selectedResult, _selectedStockCandles);

                // Immediately fetch live candle updates from Yahoo Finance on stock click
                await RefreshActiveChartLiveAsync(selectedResult.Stock);
                if (_selectedStockCandles != null && _selectedStockCandles.Count > 0 && TxtTradePrice != null)
                {
                    TxtTradePrice.Text = _selectedStockCandles.Last().Close.ToString("F2");
                }
            }
            catch (Exception ex)
            {
                TbStatusLeft.Text = "Failed to load chart: " + ex.Message;
                Console.WriteLine(string.Format("[ERROR] Failed to load chart for {0} ({1}): {2}", selectedResult.Stock, tf, ex.ToString()));
            }
        }

        private async Task RefreshActiveChartLiveAsync(string expectedStock)
        {
            if (string.IsNullOrEmpty(expectedStock)) return;

            try
            {
                string tf = _currentTimeframe;
                string interval = (tf == "15m") ? "15m" : ((tf == "1h" || tf == "3h") ? "1h" : "1d");

                long p2 = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                int lookbackDays = (tf == "M") ? 35 : ((tf == "W") ? 10 : 5);
                long p1 = p2 - (lookbackDays * 24L * 3600L);

                string tickerToFetch = DatabaseHelper.GetMacroYahooTicker(expectedStock) ?? expectedStock;
                var rawUpdatedCandles = await NseScraper.DownloadYahooFinanceHistoricalDataAsync(tickerToFetch, p1, p2, interval);
                if (rawUpdatedCandles == null || rawUpdatedCandles.Count == 0) return;

                var updatedCandles = (tf == "3h" || tf == "W" || tf == "M")
                    ? AggregateCandles(rawUpdatedCandles, tf)
                    : rawUpdatedCandles;

                // Check if stock is still active
                if (_selectedScanResult == null || !string.Equals(_selectedScanResult.Stock, expectedStock, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                bool modified = false;
                lock (_scannedCandlesCache)
                {
                    string cacheKey = string.Format("{0}_{1}", expectedStock, tf);
                    List<Candle> currentList;
                    if (!_scannedCandlesCache.TryGetValue(cacheKey, out currentList))
                    {
                        currentList = _selectedStockCandles;
                    }

                    if (currentList != null && currentList.Count > 0)
                    {
                        modified = MergeLiveCandlesIntoSeries(currentList, updatedCandles, tf);

                        if (modified)
                        {
                            _scannedCandlesCache[cacheKey] = currentList;
                            _selectedStockCandles = new List<Candle>(currentList);
                        }
                    }
                }

                if (modified && _selectedStockCandles != null && _selectedStockCandles.Count > 0)
                {
                    var lastCandle = _selectedStockCandles.Last();

                    Dispatcher.Invoke(new Action(() =>
                    {
                        if (TxtTradePrice != null)
                        {
                            TxtTradePrice.Text = lastCandle.Close.ToString("F2");
                        }
                    }));

                    if (interval == "1d")
                    {
                        DateTime maxEod = NseScraper.GetLatestCompletedEodDateIst(expectedStock);
                        var candlesToSave = rawUpdatedCandles.Where(c => c.Date.Date <= maxEod).ToList();
                        if (candlesToSave.Count > 0)
                        {
                            Task.Run(() =>
                            {
                                try { DatabaseHelper.SaveDailyCandles(expectedStock, candlesToSave); } catch { }
                            });
                        }
                    }

                    double? sma20 = CalculateLastSMA(_selectedStockCandles, 20);
                    double? sma50 = CalculateLastSMA(_selectedStockCandles, 50);
                    double? sma100 = CalculateLastSMA(_selectedStockCandles, 100);
                    double? sma200 = CalculateLastSMA(_selectedStockCandles, 200);

                    var updatePayload = new
                    {
                        stock = expectedStock,
                        candle = new
                        {
                            time = lastCandle.Timestamp,
                            open = lastCandle.Open,
                            high = lastCandle.High,
                            low = lastCandle.Low,
                            close = lastCandle.Close,
                            volume = lastCandle.Volume
                        },
                        smas = new
                        {
                            sma20 = sma20,
                            sma50 = sma50,
                            sma100 = sma100,
                            sma200 = sma200
                        }
                    };

                    if (_webViewReady && WebChart != null && WebChart.CoreWebView2 != null)
                    {
                        string jsonStr = JsonConvert.SerializeObject(updatePayload);
                        await WebChart.CoreWebView2.ExecuteScriptAsync(string.Format("updateLastCandle({0});", jsonStr));
                        Console.WriteLine(string.Format("[LIVE] Active chart for {0} updated live on open at {1:HH:mm:ss} (LTP: {2}).", expectedStock, DateTime.Now, lastCandle.Close));
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(string.Format("[LIVE WARNING] Failed live chart update for {0}: {1}", expectedStock, ex.Message));
            }
        }

        private async Task RenderChartAsync(ScanResult selectedResult, List<Candle> candles, double? entryPrice = null, double? stopLoss = null, double? target = null, bool avwapsOnly = false)
        {
            if (candles == null || candles.Count == 0) return;

            // Read UI controls on the UI thread first
            string tf = _currentTimeframe;
            var anchorModeItem = CbAnchorMode.SelectedItem as ComboBoxItem;
            string anchorMode = anchorModeItem != null ? anchorModeItem.Tag.ToString() : "days";

            int numDays = 30;
            int.TryParse(TxtDays.Text, out numDays);

            DateTime? startDate = DpStart.SelectedDate;
            DateTime toDate = (anchorMode == "days") ? DateTime.Today : (DpEnd.SelectedDate ?? DateTime.Today);
            DateTime fromDate = (anchorMode == "days") ? toDate.AddDays(-numDays) : (startDate ?? toDate.AddDays(-30));

            int zoomDays = 0;
            if (TxtChartDays != null)
            {
                string chartDaysText = TxtChartDays.Text.Trim();
                if (!chartDaysText.Equals("IPO", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(chartDaysText, out zoomDays);
                }
            }

            bool showAvwap = _settings.ShowAvwap;
            bool showSma = _settings.ShowSma;
            bool showRs = _settings.ShowRs;
            int rsSmaPeriod = _settings.RsSmaPeriod;
            bool isDark = !string.Equals(_settings.Theme, "Light", StringComparison.OrdinalIgnoreCase);
            double opacity = _settings.AvwapOpacity;
            if (opacity < 0.05 || opacity > 1.0) opacity = 0.55;
            string stockName = selectedResult.Stock;
            var inputCandles = candles;

            // Build deduplicated candles, parallel AVWAPs (only if enabled), and serialize JSON off the UI thread
            var prep = await Task.Run(() =>
            {
                var dedupMap = new SortedDictionary<long, Candle>();
                for (int i = 0; i < inputCandles.Count; i++)
                {
                    var c = inputCandles[i];
                    if (c != null && c.Timestamp > 0)
                    {
                        dedupMap[c.Timestamp] = c;
                    }
                }
                if (dedupMap.Count == 0) return null;

                var sorted = dedupMap.Values.ToList();
                int N = sorted.Count;

                // Only calculate AVWAPs when ShowAvwap is enabled — using Parallel.For for speed
                object[] avwapsPayload = new object[0];
                bool hasVolume = false;
                if (showAvwap)
                {
                    DateTime fromD = fromDate.Date;
                    DateTime toD = toDate.Date;
                    var anchorIndices = new List<int>();
                    if (tf == "15m" || tf == "1h" || tf == "3h")
                    {
                        DateTime? lastDate = null;
                        for (int i = 0; i < N; i++)
                        {
                            var date = sorted[i].Date.Date;
                            if (date >= fromD && date <= toD)
                            {
                                if (lastDate == null || date != lastDate)
                                {
                                    anchorIndices.Add(i);
                                    lastDate = date;
                                }
                            }
                        }
                    }
                    else
                    {
                        for (int i = 0; i < N; i++)
                        {
                            var date = sorted[i].Date.Date;
                            if (date >= fromD && date <= toD)
                            {
                                anchorIndices.Add(i);
                            }
                        }
                    }

                    // Fast volume check
                    for (int i = 0; i < anchorIndices.Count; i++)
                    {
                        int idx = anchorIndices[i];
                        for (int j = idx; j < N && sorted[j].Date.Date <= toD; j++)
                        {
                            if (sorted[j].Volume > 0) { hasVolume = true; break; }
                        }
                        if (hasVolume) break;
                    }

                    if (hasVolume && anchorIndices.Count > 0)
                    {
                        int totalCount = anchorIndices.Count;
                        var results = new object[totalCount];
                        System.Threading.Tasks.Parallel.For(0, totalCount, i =>
                        {
                            int startIdx = anchorIndices[i];
                            int limit = Math.Min(N, startIdx + 2000);
                            var points = new List<object>(Math.Min(256, limit - startIdx));
                            double cumPV = 0;
                            double cumVol = 0;

                            for (int j = startIdx; j < limit; j++)
                            {
                                var cj = sorted[j];
                                if (cj.Date.Date > toD) break;

                                double price = (cj.High + cj.Low + cj.Close) / 3.0;
                                double vol = cj.Volume;
                                cumPV += price * vol;
                                cumVol += vol;

                                double av = cumVol > 0 ? cumPV / cumVol : cj.Close;
                                points.Add(new { time = cj.Timestamp, value = av });
                            }

                            if (points.Count > 0)
                            {
                                int part = 0;
                                if (totalCount > 1)
                                {
                                    double ratio = (double)i / totalCount;
                                    if (ratio < 0.25) part = 0;
                                    else if (ratio < 0.50) part = 1;
                                    else if (ratio < 0.75) part = 2;
                                    else part = 3;
                                }

                                string avwapColor;
                                if (isDark)
                                {
                                    switch (part)
                                    {
                                        case 0: avwapColor = string.Format(System.Globalization.CultureInfo.InvariantCulture, "rgba(0, 229, 255, {0:0.00})", opacity); break;
                                        case 1: avwapColor = string.Format(System.Globalization.CultureInfo.InvariantCulture, "rgba(244, 143, 177, {0:0.00})", opacity); break;
                                        case 2: avwapColor = string.Format(System.Globalization.CultureInfo.InvariantCulture, "rgba(255, 202, 40, {0:0.00})", opacity); break;
                                        default: avwapColor = string.Format(System.Globalization.CultureInfo.InvariantCulture, "rgba(240, 240, 240, {0:0.00})", opacity); break;
                                    }
                                }
                                else
                                {
                                    switch (part)
                                    {
                                        case 0: avwapColor = string.Format(System.Globalization.CultureInfo.InvariantCulture, "rgba(0, 121, 107, {0:0.00})", opacity); break;
                                        case 1: avwapColor = string.Format(System.Globalization.CultureInfo.InvariantCulture, "rgba(92, 107, 192, {0:0.00})", opacity); break;
                                        case 2: avwapColor = string.Format(System.Globalization.CultureInfo.InvariantCulture, "rgba(216, 67, 21, {0:0.00})", opacity); break;
                                        default: avwapColor = string.Format(System.Globalization.CultureInfo.InvariantCulture, "rgba(33, 33, 33, {0:0.00})", opacity); break;
                                    }
                                }

                                results[i] = new
                                {
                                    name = "AVWAP_" + startIdx,
                                    color = avwapColor,
                                    lineWidth = 1.0,
                                    points = points
                                };
                            }
                        });

                        avwapsPayload = results.Where(r => r != null).ToArray();
                    }
                }

                if (avwapsOnly)
                {
                    return new
                    {
                        Json = JsonConvert.SerializeObject(avwapsPayload),
                        CandleCount = N,
                        AvwapCount = avwapsPayload.Length,
                        ShowAvwapFlag = showAvwap && hasVolume
                    };
                }

                var candlesPayload = new object[N];
                for (int i = 0; i < N; i++)
                {
                    var c = sorted[i];
                    candlesPayload[i] = new
                    {
                        time = c.Timestamp,
                        open = c.Open,
                        high = c.High,
                        low = c.Low,
                        close = c.Close,
                        volume = c.Volume
                    };
                }

                var payload = new
                {
                    stock = stockName,
                    title = string.Format("{0} ({1})", stockName, tf),
                    candles = candlesPayload,
                    nifty = new object[0],
                    avwaps = avwapsPayload,
                    zoomDays = zoomDays,
                    showSma = showSma,
                    showAvwap = showAvwap && hasVolume,
                    showRs = showRs,
                    rsSmaPeriod = rsSmaPeriod,
                    entryPrice = entryPrice,
                    stopLoss = stopLoss,
                    target = target
                };

                return new
                {
                    Json = JsonConvert.SerializeObject(payload),
                    CandleCount = N,
                    AvwapCount = avwapsPayload.Length,
                    ShowAvwapFlag = showAvwap && hasVolume
                };
            });

            if (prep == null) return;

            // Send payload to WebView2
            if (_webViewReady && WebChart != null && WebChart.CoreWebView2 != null)
            {
                if (avwapsOnly)
                {
                    string showFlag = prep.ShowAvwapFlag ? "true" : "false";
                    await WebChart.CoreWebView2.ExecuteScriptAsync(string.Format("if(window.updateAvwapsOnly) window.updateAvwapsOnly({0}, {1});", prep.Json, showFlag));
                }
                else
                {
                    Console.WriteLine(string.Format("[INFO] Sending chart payload for {0} ({1} candles, {2} avwaps)", stockName, prep.CandleCount, prep.AvwapCount));
                    var scriptResult = await WebChart.CoreWebView2.ExecuteScriptAsync(string.Format("updateUnderlyingChart({0});", prep.Json));
                    if (!string.IsNullOrEmpty(scriptResult) && scriptResult != "null")
                    {
                        Console.WriteLine("[INFO] updateUnderlyingChart script return: " + scriptResult);
                    }
                }
            }

            TbStatusLeft.Text = string.Format("Loaded {0} candles and {1} AVWAP cloud lines.", stockName, prep.AvwapCount);
        }

        private void BtnDownloadTracker_Click(object sender, RoutedEventArgs e)
        {
            var trackerWin = new DownloadTrackerWindow();
            trackerWin.Owner = this;
            trackerWin.ShowDialog();
        }

        private void BtnDbManager_Click(object sender, RoutedEventArgs e)
        {
            bool isEtf = false;
            if (CbCategory != null && CbCategory.SelectedItem != null && 
                string.Equals(((ComboBoxItem)CbCategory.SelectedItem).Tag.ToString(), "ETF", StringComparison.OrdinalIgnoreCase))
            {
                isEtf = true;
            }

            if (isEtf)
            {
                var dbWin = new EtfDbManagerWindow();
                dbWin.Owner = this;
                dbWin.ShowDialog();
            }
            else
            {
                var dbWin = new DbManagerWindow();
                dbWin.Owner = this;
                dbWin.ShowDialog();
            }
        }

        private void BtnSettings_Click(object sender, RoutedEventArgs e)
        {
            OpenSettings();
        }

        private void OpenSettings()
        {
            var settingsWin = new SettingsWindow();
            settingsWin.Owner = this;
            if (settingsWin.ShowDialog() == true)
            {
                _settings = SettingsManager.Load();
                RefreshAvailableAccounts();
                ApplySettingsAndTheme();
            }
        }

        private void BtnLogs_Click(object sender, RoutedEventArgs e)
        {
            var logWin = new LogWindow();
            logWin.Owner = this;
            logWin.Show();
        }

        private static DateTime GetWeekStartMonday(DateTime date)
        {
            int diff = (7 + (date.DayOfWeek - DayOfWeek.Monday)) % 7;
            return date.AddDays(-1 * diff).Date;
        }

        private static bool MergeLiveCandlesIntoSeries(List<Candle> currentList, List<Candle> updatedCandles, string tf)
        {
            if (currentList == null || currentList.Count == 0 || updatedCandles == null || updatedCandles.Count == 0)
            {
                return false;
            }

            bool modified = false;
            foreach (var newCandle in updatedCandles)
            {
                int matchIdx = -1;
                if (tf == "15m" || tf == "1h" || tf == "3h")
                {
                    matchIdx = currentList.FindIndex(c => c.Timestamp == newCandle.Timestamp);
                }
                else if (tf == "W")
                {
                    DateTime targetWeek = GetWeekStartMonday(newCandle.Date);
                    matchIdx = currentList.FindIndex(c => GetWeekStartMonday(c.Date) == targetWeek);
                }
                else if (tf == "M")
                {
                    matchIdx = currentList.FindIndex(c => c.Date.Year == newCandle.Date.Year && c.Date.Month == newCandle.Date.Month);
                }
                else
                {
                    matchIdx = currentList.FindIndex(c => c.Date.Date == newCandle.Date.Date);
                }

                if (matchIdx >= 0)
                {
                    var existing = currentList[matchIdx];
                    Candle merged = newCandle;
                    if (tf == "W" || tf == "M")
                    {
                        // Preserve existing period Timestamp/Open if existing bar started earlier than the live window
                        bool existingStartsEarlier = existing.Date.Date < newCandle.Date.Date;
                        merged = new Candle
                        {
                            Date = existingStartsEarlier ? existing.Date : newCandle.Date,
                            Timestamp = existingStartsEarlier ? existing.Timestamp : newCandle.Timestamp,
                            Open = existingStartsEarlier ? existing.Open : newCandle.Open,
                            High = existingStartsEarlier ? Math.Max(existing.High, newCandle.High) : newCandle.High,
                            Low = existingStartsEarlier ? Math.Min(existing.Low, newCandle.Low) : newCandle.Low,
                            Close = newCandle.Close,
                            Volume = existingStartsEarlier ? Math.Max(existing.Volume, newCandle.Volume) : newCandle.Volume
                        };
                    }

                    if (existing.Open != merged.Open || existing.High != merged.High ||
                        existing.Low != merged.Low || existing.Close != merged.Close ||
                        existing.Volume != merged.Volume)
                    {
                        currentList[matchIdx] = merged;
                        modified = true;
                    }
                }
                else if (newCandle.Date > currentList.Last().Date)
                {
                    currentList.Add(newCandle);
                    modified = true;
                }
            }
            return modified;
        }

        public static List<Candle> AggregateCandles(List<Candle> dailyCandles, string tf)
        {
            if (tf == "D" || tf == "1h" || tf == "15m" || dailyCandles == null || dailyCandles.Count == 0)
            {
                return dailyCandles;
            }

            var aggregated = new List<Candle>();
            if (tf == "W")
            {
                var currentWeekCandles = new List<Candle>();
                DateTime? currentWeekStart = null;

                foreach (var c in dailyCandles)
                {
                    int diff = (7 + (c.Date.DayOfWeek - DayOfWeek.Monday)) % 7;
                    DateTime weekStart = c.Date.AddDays(-1 * diff).Date;

                    if (currentWeekStart == null || weekStart != currentWeekStart)
                    {
                        if (currentWeekCandles.Count > 0)
                        {
                            aggregated.Add(CreateAggregatedCandle(currentWeekCandles));
                            currentWeekCandles.Clear();
                        }
                        currentWeekStart = weekStart;
                    }
                    currentWeekCandles.Add(c);
                }
                if (currentWeekCandles.Count > 0)
                {
                    aggregated.Add(CreateAggregatedCandle(currentWeekCandles));
                }
            }
            else if (tf == "M")
            {
                var currentMonthCandles = new List<Candle>();
                int currentYear = -1;
                int currentMonth = -1;

                foreach (var c in dailyCandles)
                {
                    if (currentYear == -1 || c.Date.Year != currentYear || c.Date.Month != currentMonth)
                    {
                        if (currentMonthCandles.Count > 0)
                        {
                            aggregated.Add(CreateAggregatedCandle(currentMonthCandles));
                            currentMonthCandles.Clear();
                        }
                        currentYear = c.Date.Year;
                        currentMonth = c.Date.Month;
                    }
                    currentMonthCandles.Add(c);
                }
                if (currentMonthCandles.Count > 0)
                {
                    aggregated.Add(CreateAggregatedCandle(currentMonthCandles));
                }
            }
            else if (tf == "3h")
            {
                var groupsByDay = dailyCandles.GroupBy(c => c.Date.Date).OrderBy(g => g.Key);
                foreach (var dayGroup in groupsByDay)
                {
                    var dayCandles = dayGroup.ToList();
                    for (int i = 0; i < dayCandles.Count; i += 3)
                    {
                        var group = dayCandles.Skip(i).Take(3).ToList();
                        aggregated.Add(CreateAggregatedCandle(group));
                    }
                }
            }

            return aggregated;
        }

        private static Candle CreateAggregatedCandle(List<Candle> group)
        {
            double open = group.First().Open;
            double close = group.Last().Close;
            double high = double.MinValue;
            double low = double.MaxValue;
            long volume = 0;

            foreach (var c in group)
            {
                if (c.High > high) high = c.High;
                if (c.Low < low) low = c.Low;
                volume += c.Volume;
            }

            return new Candle
            {
                Date = group.First().Date,
                Timestamp = group.First().Timestamp,
                Open = open,
                High = high,
                Low = low,
                Close = close,
                Volume = volume
            };
        }

        private async void OnSettingToggleChanged(object sender, RoutedEventArgs e)
        {
            if (!_isLoaded || _isResettingLookback) return;

            _settings.ShowSma = ChkShowSma.IsChecked == true;
            _settings.ShowAvwap = ChkShowAvwap.IsChecked == true;
            _settings.ShowRs = ChkShowRs.IsChecked == true;

            SettingsManager.Save(_settings);

            if (_webViewReady && WebChart != null && WebChart.CoreWebView2 != null)
            {
                try
                {
                    string script = string.Format(
                        "if (typeof toggleSma === 'function') toggleSma({0}); " +
                        "if (typeof toggleAvwap === 'function') toggleAvwap({1}); " +
                        "if (typeof toggleRs === 'function') toggleRs({2});",
                        _settings.ShowSma.ToString().ToLower(),
                        _settings.ShowAvwap.ToString().ToLower(),
                        _settings.ShowRs.ToString().ToLower()
                    );
                    await WebChart.CoreWebView2.ExecuteScriptAsync(script);
                }
                catch { }
            }
        }

        private async void TxtRsSma_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isLoaded || _isResettingLookback || TxtRsSma == null) return;

            int period;
            if (int.TryParse(TxtRsSma.Text, out period) && period > 0)
            {
                _settings.RsSmaPeriod = period;
                SettingsManager.Save(_settings);

                // Instantly update the SMA period inside WebView2
                if (_webViewReady && WebChart != null && WebChart.CoreWebView2 != null)
                {
                    try
                    {
                        string script = string.Format("if (typeof updateRsSmaPeriod === 'function') updateRsSmaPeriod({0});", period);
                        await WebChart.CoreWebView2.ExecuteScriptAsync(script);
                    }
                    catch { }
                }
            }
        }

        private void LiveUpdateTimer_Tick(object sender, EventArgs e)
        {
            // 1. Update active chart if applicable
            if (_selectedScanResult != null && _selectedStockCandles != null && _webViewReady && !_isLiveUpdating)
            {
                UpdateActiveChartAsync();
            }

            // 2. Update trades LTP & PnL if applicable
            if (!_isTradesUpdating)
            {
                UpdateTradesPnLAsync();
            }
        }

        private async void UpdateActiveChartAsync()
        {
            _isLiveUpdating = true;
            try
            {
                var selectedResult = _selectedScanResult;
                if (selectedResult == null || _selectedStockCandles == null) return;

                string stock = selectedResult.Stock;
                string tf = _currentTimeframe;

                if (_selectedStockCandles.Count == 0) return;
                var latestCandle = _selectedStockCandles.Last();

                long p2 = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                long minLookback = (tf == "M") ? 35L * 86400L : ((tf == "W") ? 10L * 86400L : 2L * 86400L);
                long p1 = Math.Min(latestCandle.Timestamp - (2 * 24 * 3600), p2 - minLookback);
                string interval = (tf == "15m") ? "15m" : ((tf == "1h" || tf == "3h") ? "1h" : "1d");

                string tickerToFetch = DatabaseHelper.GetMacroYahooTicker(stock) ?? stock;
                var rawUpdatedCandles = await NseScraper.DownloadYahooFinanceHistoricalDataAsync(tickerToFetch, p1, p2, interval);
                if (rawUpdatedCandles == null || rawUpdatedCandles.Count == 0) return;

                var updatedCandles = (tf == "3h" || tf == "W" || tf == "M")
                    ? AggregateCandles(rawUpdatedCandles, tf)
                    : rawUpdatedCandles;

                bool modified = false;

                lock (_scannedCandlesCache)
                {
                    string cacheKey = string.Format("{0}_{1}", stock, tf);
                    List<Candle> currentList;
                    if (!_scannedCandlesCache.TryGetValue(cacheKey, out currentList))
                    {
                        currentList = _selectedStockCandles;
                    }

                    modified = MergeLiveCandlesIntoSeries(currentList, updatedCandles, tf);

                    if (modified)
                    {
                        _scannedCandlesCache[cacheKey] = currentList;
                        if (selectedResult == _selectedScanResult)
                        {
                            _selectedStockCandles = new List<Candle>(currentList);
                        }
                    }
                }

                if (modified)
                {
                    if (interval == "1d")
                    {
                        DateTime maxEod = NseScraper.GetLatestCompletedEodDateIst(stock);
                        var candlesToSave = rawUpdatedCandles.Where(c => c.Date.Date <= maxEod).ToList();
                        if (candlesToSave.Count > 0)
                        {
                            Task.Run(() =>
                            {
                                try { DatabaseHelper.SaveDailyCandles(stock, candlesToSave); } catch { }
                            });
                        }
                    }

                    if (selectedResult == _selectedScanResult)
                    {
                        var lastCandle = _selectedStockCandles.Last();

                        Dispatcher.Invoke(new Action(() =>
                        {
                            if (TxtTradePrice != null)
                            {
                                TxtTradePrice.Text = lastCandle.Close.ToString("F2");
                            }
                        }));

                        double? sma20 = CalculateLastSMA(_selectedStockCandles, 20);
                        double? sma50 = CalculateLastSMA(_selectedStockCandles, 50);
                        double? sma100 = CalculateLastSMA(_selectedStockCandles, 100);
                        double? sma200 = CalculateLastSMA(_selectedStockCandles, 200);

                        int N = _selectedStockCandles.Count;
                        var anchorIndices = new List<int>();
                        if (tf == "15m" || tf == "1h" || tf == "3h")
                        {
                            DateTime? lastDate = null;
                            for (int i = 0; i < N; i++)
                            {
                                var date = _selectedStockCandles[i].Date.Date;
                                if (lastDate == null || date != lastDate)
                                {
                                    anchorIndices.Add(i);
                                    lastDate = date;
                                }
                            }
                        }
                        else
                        {
                            for (int i = 0; i < N; i++) anchorIndices.Add(i);
                        }

                        var avwapsList = new List<object>();
                        foreach (int startIdx in anchorIndices)
                        {
                            double cumPV = 0;
                            double cumVol = 0;
                            int limit = Math.Min(N, startIdx + 2000);
                            for (int j = startIdx; j < limit; j++)
                            {
                                double price = (_selectedStockCandles[j].High + _selectedStockCandles[j].Low + _selectedStockCandles[j].Close) / 3.0;
                                double vol = _selectedStockCandles[j].Volume;
                                cumPV += price * vol;
                                cumVol += vol;
                            }
                            double av = cumVol > 0 ? cumPV / cumVol : _selectedStockCandles.Last().Close;
                            avwapsList.Add(new { name = "AVWAP_" + startIdx, value = av });
                        }

                        double? niftyClose = null;
                        string niftyKey = string.Format("^NSEI_{0}", tf);
                        List<Candle> niftyCandles = null;
                        lock (_scannedCandlesCache)
                        {
                            _scannedCandlesCache.TryGetValue(niftyKey, out niftyCandles);
                        }
                        if (niftyCandles != null)
                        {
                            var matchingNifty = niftyCandles.FirstOrDefault(c => c.Timestamp == lastCandle.Timestamp);
                            if (matchingNifty != null)
                            {
                                niftyClose = matchingNifty.Close;
                            }
                        }

                        var updatePayload = new
                        {
                            stock = stock,
                            candle = new
                            {
                                time = lastCandle.Timestamp,
                                open = lastCandle.Open,
                                high = lastCandle.High,
                                low = lastCandle.Low,
                                close = lastCandle.Close,
                                volume = lastCandle.Volume
                            },
                            niftyClose = niftyClose,
                            avwaps = avwapsList,
                            smas = new
                            {
                                sma20 = sma20,
                                sma50 = sma50,
                                sma100 = sma100,
                                sma200 = sma200
                            }
                        };

                        if (_webViewReady && WebChart != null && WebChart.CoreWebView2 != null)
                        {
                            string jsonStr = JsonConvert.SerializeObject(updatePayload);
                            await WebChart.CoreWebView2.ExecuteScriptAsync(string.Format("updateLastCandle({0});", jsonStr));
                            Console.WriteLine(string.Format("[LIVE] Active chart for {0} updated incrementally at {1:HH:mm:ss}.", stock, DateTime.Now));
                            Dispatcher.Invoke(() =>
                            {
                                if (TbStatusRight != null)
                                {
                                    TbStatusRight.Text = string.Format("🟢 Live: {0} @ ₹{1:N2} ({2:HH:mm:ss})", stock, lastCandle.Close, DateTime.Now);
                                    TbStatusRight.ToolTip = string.Format("Last live price update for {0} received at {1:HH:mm:ss}", stock, DateTime.Now);
                                }
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[WARNING] Live active chart update failed: " + ex.Message);
            }
            finally
            {
                _isLiveUpdating = false;
            }
        }

        private static double? CalculateLastSMA(List<Candle> candles, int period)
        {
            if (candles == null || candles.Count < period) return null;
            double sum = 0;
            for (int i = candles.Count - period; i < candles.Count; i++)
            {
                sum += candles[i].Close;
            }
            return sum / period;
        }

        private async void UpdateTradesPnLAsync()
        {
            _isTradesUpdating = true;
            try
            {
                if (_tradesCollection == null || _tradesCollection.Count == 0) return;

                var uniqueStocks = new List<string>();
                foreach (var t in _tradesCollection)
                {
                    if (!uniqueStocks.Contains(t.Stock))
                    {
                        uniqueStocks.Add(t.Stock);
                    }
                }

                if (uniqueStocks.Count == 0) return;

                var latestPrices = await NseScraper.GetLatestPricesAsync(uniqueStocks);
                if (latestPrices == null || latestPrices.Count == 0) return;

                Dispatcher.Invoke(() =>
                {
                    int updatedCount = 0;
                    bool playSlSound = false;
                    foreach (var trade in _tradesCollection)
                    {
                        double livePrice;
                        if (latestPrices.TryGetValue(trade.Stock, out livePrice) && livePrice > 0)
                        {
                            bool wasSLAround = trade.IsStopLossHit;
                            trade.CurrentPrice = livePrice;
                            trade.RecalculatePnLPublic();
                            trade.CheckStopLossAndTarget();
                            
                            if (trade.IsStopLossHit && !wasSLAround)
                            {
                                playSlSound = true;
                                Console.WriteLine(string.Format("[ALERT] Stop Loss hit for {0} (LTP: {1:F2}, SL: {2:F2})", trade.Stock, livePrice, trade.StopLoss.Value));
                            }
                            
                            updatedCount++;
                        }
                        else
                        {
                            if (string.Equals(trade.Status, "CLOSED", StringComparison.OrdinalIgnoreCase))
                            {
                                trade.IsStopLossHit = false;
                                trade.IsTargetHit = false;
                            }
                        }
                    }
                    
                    if (playSlSound)
                    {
                        System.Media.SystemSounds.Hand.Play();
                    }
                    
                    if (updatedCount > 0)
                    {
                        Console.WriteLine(string.Format("[LIVE] Trades LTP updated at {0:HH:mm:ss} for {1} active positions.", DateTime.Now, updatedCount));
                    }
                    UpdateTradesSummary();
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("[WARNING] Failed to update live trades PnLs: " + ex.Message);
            }
            finally
            {
                _isTradesUpdating = false;
            }
        }

        private async Task<List<Candle>> FetchMacroCandlesAsync(string ticker, string tf)
        {
            try
            {
                long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                long period1 = 0; // No restriction for D, W, M: download full history
                if (tf == "15m" || tf == "1h" || tf == "3h")
                {
                    int months = 6;
                    if (tf == "15m") months = _settings.FetchMonths15m > 0 ? _settings.FetchMonths15m : 1;
                    else if (tf == "1h") months = _settings.FetchMonths1h > 0 ? _settings.FetchMonths1h : 6;
                    else if (tf == "3h") months = _settings.FetchMonths3h > 0 ? _settings.FetchMonths3h : 6;
                    period1 = (long)(DateTime.UtcNow.AddMonths(-months) - new DateTime(1970, 1, 1)).TotalSeconds;
                }
                string interval = "1d";
                if (tf == "15m") interval = "15m";
                else if (tf == "1h" || tf == "3h") interval = "1h";

                var candles = await NseScraper.DownloadYahooFinanceHistoricalDataAsync(ticker, period1, now, interval);
                if (candles == null || candles.Count == 0) return new List<Candle>();

                if (tf == "3h") return AggregateCandles(candles, "3h");
                if (tf == "W") return AggregateCandles(candles, "W");
                if (tf == "M") return AggregateCandles(candles, "M");
                return candles;
            }
            catch (Exception ex)
            {
                Console.WriteLine(string.Format("[ERROR] FetchMacroCandlesAsync failed for {0} ({1}): {2}", ticker, tf, ex.Message));
                return new List<Candle>();
            }
        }

        private async Task<List<Candle>> GetCandlesWithCacheAsync(string symbol, string tf)
        {
            // Check if symbol is a Global Macro instrument
            string macroTicker = DatabaseHelper.GetMacroYahooTicker(symbol);
            if (!string.IsNullOrEmpty(macroTicker))
            {
                return await FetchMacroCandlesAsync(macroTicker, tf);
            }

            bool isEtf = false;
            if (CbCategory != null && CbCategory.SelectedItem != null && 
                string.Equals(((ComboBoxItem)CbCategory.SelectedItem).Tag.ToString(), "ETF", StringComparison.OrdinalIgnoreCase))
            {
                isEtf = true;
            }

            if (isEtf)
            {
                if (tf == "15m" || tf == "1h" || tf == "3h")
                {
                    int months = 6;
                    if (tf == "15m") months = _settings.FetchMonths15m > 0 ? _settings.FetchMonths15m : 1;
                    else if (tf == "1h") months = _settings.FetchMonths1h > 0 ? _settings.FetchMonths1h : 6;
                    else if (tf == "3h") months = _settings.FetchMonths3h > 0 ? _settings.FetchMonths3h : 6;

                    long period1 = (long)(DateTime.UtcNow.AddMonths(-months) - new DateTime(1970, 1, 1)).TotalSeconds;
                    long period2 = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                    string interval = (tf == "15m") ? "15m" : "1h";
                    return await NseScraper.DownloadYahooFinanceHistoricalDataAsync(symbol + ".NS", period1, period2, interval);
                }

                List<Candle> etfCandles = null;
                try
                {
                    etfCandles = await Task.Run(() => DatabaseHelper.GetDailyCandles(symbol));
                }
                catch { }

                if (etfCandles == null || etfCandles.Count == 0)
                {
                    try
                    {
                        etfCandles = await Task.Run(() => DatabaseHelper.GetEtfCandles(symbol));
                    }
                    catch { }
                }

                bool hasFullEtf = await Task.Run(() => DatabaseHelper.HasFullHistory(symbol));
                if (etfCandles == null || etfCandles.Count == 0 || !hasFullEtf)
                {
                    long period1 = 0; // No restriction for D, W, M: download full history
                    long period2 = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                    try
                    {
                        var fullEtfCandles = await NseScraper.DownloadYahooFinanceHistoricalDataAsync(symbol, period1, period2, "1d");
                        if (fullEtfCandles != null && fullEtfCandles.Count > 0)
                        {
                            if (etfCandles != null && etfCandles.Count > 0)
                            {
                                var merged = new Dictionary<string, Candle>();
                                foreach (var c in etfCandles) merged[c.Date.ToString("yyyy-MM-dd")] = c;
                                foreach (var c in fullEtfCandles) merged[c.Date.ToString("yyyy-MM-dd")] = c;
                                etfCandles = merged.Values.OrderBy(c => c.Date).ToList();
                            }
                            else
                            {
                                etfCandles = fullEtfCandles;
                            }

                            var candlesToSave = new List<Candle>(etfCandles);
                            Task.Run(() => {
                                try
                                {
                                    DatabaseHelper.SaveDailyCandles(symbol, candlesToSave);
                                    DatabaseHelper.MarkFullHistory(symbol);
                                }
                                catch {}
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[WARNING] Failed to download ETF data via Yahoo Finance: " + ex.Message);
                    }
                }
                else
                {
                    DateTime latestCachedDate = etfCandles.Last().Date;
                    if (latestCachedDate.Date < DateTime.Today)
                    {
                        long period1 = (long)(latestCachedDate.AddDays(-1) - new DateTime(1970, 1, 1)).TotalSeconds;
                        long period2 = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                        try
                        {
                            var newCandles = await NseScraper.DownloadYahooFinanceHistoricalDataAsync(symbol, period1, period2, "1d");
                            if (newCandles != null && newCandles.Count > 0)
                            {
                                var merged = new Dictionary<string, Candle>();
                                foreach (var c in etfCandles) merged[c.Date.ToString("yyyy-MM-dd")] = c;
                                foreach (var c in newCandles) merged[c.Date.ToString("yyyy-MM-dd")] = c;
                                etfCandles = merged.Values.OrderBy(c => c.Date).ToList();

                                var candlesToSave = new List<Candle>(newCandles);
                                Task.Run(() => {
                                    try { DatabaseHelper.SaveDailyCandles(symbol, candlesToSave); } catch {}
                                });
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine("[WARNING] Failed incremental ETF update: " + ex.Message);
                        }
                    }
                }

                return AggregateCandles(etfCandles ?? new List<Candle>(), tf);
            }

            // For intraday (15m, 1h, 3h), fetch directly from Yahoo Finance without SQLite cache
            if (tf == "15m" || tf == "1h" || tf == "3h")
            {
                int months = 6;
                if (tf == "15m") months = _settings.FetchMonths15m > 0 ? _settings.FetchMonths15m : 1;
                else if (tf == "1h") months = _settings.FetchMonths1h > 0 ? _settings.FetchMonths1h : 6;
                else if (tf == "3h") months = _settings.FetchMonths3h > 0 ? _settings.FetchMonths3h : 6;

                long period1 = (long)(DateTime.UtcNow.AddMonths(-months) - new DateTime(1970, 1, 1)).TotalSeconds;
                long period2 = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                string interval = (tf == "15m") ? "15m" : "1h";
                var intradayCandles = await NseScraper.DownloadYahooFinanceHistoricalDataAsync(symbol, period1, period2, interval);
                if (tf == "3h" && intradayCandles != null && intradayCandles.Count > 0)
                {
                    intradayCandles = AggregateCandles(intradayCandles, "3h");
                }
                return intradayCandles;
            }

            // For daily, weekly, monthly, use SQLite daily_candles cache
            List<Candle> dailyCandles = null;
            try
            {
                dailyCandles = await Task.Run(() => DatabaseHelper.GetDailyCandles(symbol));
            }
            catch (Exception ex)
            {
                Console.WriteLine(string.Format("[WARNING] Failed to load daily candles from cache for {0}: {1}", symbol, ex.Message));
            }

            bool hasFullDaily = await Task.Run(() => DatabaseHelper.HasFullHistory(symbol));
            if (dailyCandles == null || dailyCandles.Count == 0 || !hasFullDaily)
            {
                // Download full daily history with no restriction
                Console.WriteLine(string.Format("[FULL HISTORY] Downloading full daily history for {0}...", symbol));
                long period1 = 0;
                long period2 = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                
                var fullCandles = await NseScraper.DownloadYahooFinanceHistoricalDataAsync(symbol, period1, period2, "1d");
                if (fullCandles != null && fullCandles.Count > 0)
                {
                    if (dailyCandles != null && dailyCandles.Count > 0)
                    {
                        var merged = new Dictionary<string, Candle>();
                        foreach (var c in dailyCandles) merged[c.Date.ToString("yyyy-MM-dd")] = c;
                        foreach (var c in fullCandles) merged[c.Date.ToString("yyyy-MM-dd")] = c;
                        dailyCandles = merged.Values.OrderBy(c => c.Date).ToList();
                    }
                    else
                    {
                        dailyCandles = fullCandles;
                    }

                    // Save to SQLite cache in background and mark full history synced
                    var candlesToSave = new List<Candle>(dailyCandles);
                    Task.Run(() => {
                        try
                        {
                            DatabaseHelper.SaveDailyCandles(symbol, candlesToSave);
                            DatabaseHelper.MarkFullHistory(symbol);
                        }
                        catch {}
                    });
                }
            }
            else
            {
                // Cache hit: check if we should fetch incrementally (only for completed EOD dates)
                DateTime latestCachedDate = dailyCandles.Last().Date;
                DateTime latestCompletedEod = NseScraper.GetLatestCompletedEodDateIst();

                if (latestCachedDate.Date < latestCompletedEod)
                {
                    Console.WriteLine(string.Format("[CACHE HIT] Fetching incremental EOD updates for {0} since {1}...", symbol, latestCachedDate.ToString("yyyy-MM-dd")));
                    long period1 = (long)(latestCachedDate.AddDays(-1) - new DateTime(1970, 1, 1)).TotalSeconds;
                    long period2 = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;

                    try
                    {
                        var newCandles = await NseScraper.DownloadYahooFinanceHistoricalDataAsync(symbol, period1, period2, "1d");
                        if (newCandles != null && newCandles.Count > 0)
                        {
                            // Only persist completed EOD bars into SQLite cache
                            var eodCandles = newCandles.Where(c => c.Date.Date <= latestCompletedEod).ToList();
                            if (eodCandles.Count > 0)
                            {
                                var merged = new Dictionary<string, Candle>();
                                foreach (var c in dailyCandles)
                                {
                                    merged[c.Date.ToString("yyyy-MM-dd")] = c;
                                }
                                foreach (var c in eodCandles)
                                {
                                    merged[c.Date.ToString("yyyy-MM-dd")] = c;
                                }
                                dailyCandles = merged.Values.OrderBy(c => c.Date).ToList();

                                var candlesToSave = new List<Candle>(eodCandles);
                                Task.Run(() => {
                                    try { DatabaseHelper.SaveDailyCandles(symbol, candlesToSave); } catch {}
                                });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(string.Format("[WARNING] Failed to fetch incremental daily update for {0}: {1}. Using cached data.", symbol, ex.Message));
                    }
                }
            }

            // Aggregate daily candles for the requested timeframe (W or M)
            return AggregateCandles(dailyCandles, tf);
        }

        private void TxtStockSearch_GotFocus(object sender, RoutedEventArgs e)
        {
            if (TxtSearchWatermark != null)
            {
                TxtSearchWatermark.Visibility = string.IsNullOrEmpty(TxtStockSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void TxtStockSearch_LostFocus(object sender, RoutedEventArgs e)
        {
            if (TxtSearchWatermark != null)
            {
                TxtSearchWatermark.Visibility = string.IsNullOrEmpty(TxtStockSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void TxtStockSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isLoaded || TxtStockSearch == null) return;

            string query = TxtStockSearch.Text.Trim();
            if (TxtSearchWatermark != null)
            {
                TxtSearchWatermark.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;
            }

            if (CbCategory != null && CbCategory.SelectedItem != null && 
                string.Equals(((ComboBoxItem)CbCategory.SelectedItem).Tag.ToString(), "ETF", StringComparison.OrdinalIgnoreCase))
            {
                if (PopSearchResults != null) PopSearchResults.IsOpen = false;
                
                // Query database and update DgResults directly
                var filteredEtfs = DatabaseHelper.GetTopEtfPerSubCategory(query);
                _currentWatchlistStocks = filteredEtfs.Select(etf => etf.Symbol).ToList();
                var list = filteredEtfs.Select(etf => new ScanResult
                {
                    Stock = etf.Symbol,
                    TradingSymbol = etf.Symbol,
                    Status = string.IsNullOrWhiteSpace(etf.SubCategory) ? etf.Underlying : etf.SubCategory,
                    RsStatus = string.Format("Vol: {0:N0}", etf.Volume),
                    PercentReturn = 0.0,
                    PerformanceRatio = null
                }).ToList();

                DgResults.ItemsSource = new ObservableCollection<ScanResult>(list);
                return;
            }

            if (query.Length == 0)
            {
                if (PopSearchResults != null) PopSearchResults.IsOpen = false;
                return;
            }

            // Search full NSE Equity Master via FTS and prefix matching
            var ftsResults = DatabaseHelper.SearchEquities(query, 20);
            if (ftsResults != null && ftsResults.Count > 0 && PopSearchResults != null && LstSearchResults != null)
            {
                LstSearchResults.ItemsSource = ftsResults;
                PopSearchResults.IsOpen = true;
            }
            else
            {
                // Fallback to watchlist candidate matches if database search is empty
                List<string> candidates = new List<string>();
                if (_currentWatchlistStocks != null && _currentWatchlistStocks.Count > 0)
                {
                    candidates.AddRange(_currentWatchlistStocks);
                }

                lock (_scannedCandlesCache)
                {
                    foreach (var key in _scannedCandlesCache.Keys)
                    {
                        string symbol = key.Split('_')[0];
                        if (!candidates.Contains(symbol, StringComparer.OrdinalIgnoreCase))
                        {
                            candidates.Add(symbol);
                        }
                    }
                }

                var matches = candidates
                    .Where(s => s.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(s => s.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(s => s)
                    .Take(15)
                    .Select(s => new EquityMasterItem { Symbol = s, CompanyName = "Watchlist Stock" })
                    .ToList();

                if (matches.Count > 0 && PopSearchResults != null && LstSearchResults != null)
                {
                    LstSearchResults.ItemsSource = matches;
                    PopSearchResults.IsOpen = true;
                }
                else if (PopSearchResults != null)
                {
                    PopSearchResults.IsOpen = false;
                }
            }
        }

        private async void LstSearchResults_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LstSearchResults == null || LstSearchResults.SelectedItem == null) return;

            string selectedStock = null;
            string companyName = "NSE EQ";
            var masterItem = LstSearchResults.SelectedItem as EquityMasterItem;
            if (masterItem != null)
            {
                selectedStock = masterItem.Symbol;
                companyName = masterItem.CompanyName;
            }
            else
            {
                selectedStock = LstSearchResults.SelectedItem.ToString();
            }

            if (PopSearchResults != null) PopSearchResults.IsOpen = false;
            LstSearchResults.SelectedItem = null; // Reset selection

            if (string.IsNullOrEmpty(selectedStock)) return;

            // Check if stock is present in current DgResults grid
            var gridItems = DgResults.ItemsSource as IEnumerable<ScanResult>;
            ScanResult matchingResult = null;
            if (gridItems != null)
            {
                matchingResult = gridItems.FirstOrDefault(i => string.Equals(i.Stock, selectedStock, StringComparison.OrdinalIgnoreCase));
            }

            if (matchingResult == null)
            {
                matchingResult = new ScanResult
                {
                    Stock = selectedStock,
                    TradingSymbol = selectedStock,
                    Status = companyName,
                    RsStatus = "NSE EQ",
                    PercentReturn = 0.0,
                    PerformanceRatio = null
                };
            }

            // Select in DataGrid if present
            if (gridItems != null && matchingResult != null)
            {
                DgResults.SelectedItem = matchingResult;
            }

            // Load and render chart immediately
            await LoadAndRenderChartAsync(matchingResult);

            // Clear search bar text after plotting
            if (TxtStockSearch != null)
            {
                TxtStockSearch.Text = string.Empty;
                if (TxtSearchWatermark != null)
                {
                    TxtSearchWatermark.Visibility = Visibility.Visible;
                }
            }
        }

        private void BtnStockInfo_Click(object sender, RoutedEventArgs e)
        {
            var selectedResult = _selectedScanResult ?? DgResults.SelectedItem as ScanResult;
            if (selectedResult == null)
            {
                MessageBox.Show("Please select a stock first.", "No Stock Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (_stockInfoWindow == null || !_stockInfoWindow.IsLoaded)
            {
                _stockInfoWindow = new StockInfoWindow(selectedResult.Stock);
                _stockInfoWindow.Closed += (s, args) => _stockInfoWindow = null;
                _stockInfoWindow.Show();
            }
            else
            {
                _stockInfoWindow.LoadSymbol(selectedResult.Stock);
                if (_stockInfoWindow.WindowState == WindowState.Minimized)
                {
                    _stockInfoWindow.WindowState = WindowState.Normal;
                }
                _stockInfoWindow.Activate();
            }
        }

        private void SyncStockInfoWindow(string symbol)
        {
            if (_stockInfoWindow != null && _stockInfoWindow.IsVisible && !string.IsNullOrWhiteSpace(symbol))
            {
                _stockInfoWindow.LoadSymbol(symbol);
            }
        }

        private void RefreshTradesGrid()
        {
            try
            {
                var trades = DatabaseHelper.GetTrades();
                if (DgTrades != null)
                {
                    _tradesCollection.Clear();
                    var sortedTrades = trades
                        .OrderBy(t => string.Equals(t.Status, "CLOSED", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                        .ThenByDescending(t => t.Id)
                        .ToList();

                    foreach (var t in sortedTrades)
                    {
                        if (!string.IsNullOrWhiteSpace(t.Account) && !_availableAccounts.Contains(t.Account))
                        {
                            _availableAccounts.Add(t.Account);
                        }
                        t.CheckStopLossAndTarget();
                        _tradesCollection.Add(t);
                    }
                    DgTrades.ItemsSource = _tradesCollection;
                }
                UpdateTradesSummary();
                UpdateTradesPnLAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to refresh trades: " + ex.Message);
            }
        }

        private void UpdateTradesSummary()
        {
            try
            {
                double openPnL = 0.0;
                double closedGrossPnL = 0.0;
                double totalBrokerage = 0.0;
                double totalOtherCharges = 0.0;
                double marginUsed = 0.0;

                foreach (var trade in _tradesCollection)
                {
                    totalBrokerage += trade.Brokerage;
                    totalOtherCharges += trade.OtherCharges;

                    if (string.Equals(trade.Status, "CLOSED", StringComparison.OrdinalIgnoreCase))
                    {
                        closedGrossPnL += trade.PnL;
                    }
                    else // OPEN
                    {
                        openPnL += trade.PnL;
                        marginUsed += trade.Quantity * trade.Price;
                    }
                }

                double netRealizedPnL = closedGrossPnL - totalBrokerage - totalOtherCharges;

                TbSummaryMargin.Text = string.Format("₹{0:N2}", marginUsed);
                TbSummaryBrokerage.Text = string.Format("₹{0:N2}", totalBrokerage);
                TbSummaryOtherCharges.Text = string.Format("₹{0:N2}", totalOtherCharges);

                TbSummaryOpenPnL.Text = string.Format("₹{0:N2}", openPnL);
                TbSummaryOpenPnL.Foreground = openPnL >= 0 ? System.Windows.Media.Brushes.LightGreen : System.Windows.Media.Brushes.OrangeRed;

                TbSummaryClosedPnL.Text = string.Format("₹{0:N2}", closedGrossPnL);
                TbSummaryClosedPnL.Foreground = closedGrossPnL >= 0 ? System.Windows.Media.Brushes.LightGreen : System.Windows.Media.Brushes.OrangeRed;

                TbSummaryNetPnL.Text = string.Format("₹{0:N2}", netRealizedPnL);
                TbSummaryNetPnL.Foreground = netRealizedPnL >= 0 ? System.Windows.Media.Brushes.LightGreen : System.Windows.Media.Brushes.OrangeRed;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to update trades summary: " + ex.Message);
            }
        }

        private void TxtTradeQty_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isSyncingInputs) return;
            SyncAmountFromQty();
        }

        private void TxtTradePrice_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isSyncingInputs) return;
            SyncAmountFromQty();
        }

        private void TxtTradeAmount_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isSyncingInputs) return;
            SyncQtyFromAmount();
        }

        private void SyncAmountFromQty()
        {
            if (_isSyncingInputs) return;
            _isSyncingInputs = true;
            try
            {
                if (TxtTradePrice != null && TxtTradeQty != null && TxtTradeAmount != null)
                {
                    double price;
                    int qty;
                    if (double.TryParse(TxtTradePrice.Text, out price) && price > 0 &&
                        int.TryParse(TxtTradeQty.Text, out qty) && qty >= 0)
                    {
                        double amount = qty * price;
                        TxtTradeAmount.Text = amount.ToString("F2");
                    }
                }
            }
            catch {}
            finally
            {
                _isSyncingInputs = false;
            }
        }

        private void SyncQtyFromAmount()
        {
            if (_isSyncingInputs) return;
            _isSyncingInputs = true;
            try
            {
                if (TxtTradePrice != null && TxtTradeQty != null && TxtTradeAmount != null)
                {
                    double price;
                    double amount;
                    if (double.TryParse(TxtTradePrice.Text, out price) && price > 0 &&
                        double.TryParse(TxtTradeAmount.Text, out amount) && amount >= 0)
                    {
                        int qty = (int)Math.Round(amount / price);
                        if (qty < 1 && amount > 0) qty = 1;
                        TxtTradeQty.Text = qty.ToString();
                    }
                }
            }
            catch {}
            finally
            {
                _isSyncingInputs = false;
            }
        }

        private void BtnBuy_Click(object sender, RoutedEventArgs e)
        {
            ExecuteSimulatedTrade("BUY");
        }

        private void BtnSell_Click(object sender, RoutedEventArgs e)
        {
            ExecuteSimulatedTrade("SELL");
        }

        private void ExecuteSimulatedTrade(string tradeType)
        {
            var selectedResult = DgResults.SelectedItem as ScanResult ?? _selectedScanResult;
            if (selectedResult == null)
            {
                MessageBox.Show("Please select a stock first.", "No Stock Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            int qty;
            if (!int.TryParse(TxtTradeQty.Text, out qty) || qty <= 0)
            {
                MessageBox.Show("Please enter a valid positive quantity.", "Invalid Quantity", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            double price;
            if (!double.TryParse(TxtTradePrice.Text, out price) || price <= 0)
            {
                MessageBox.Show("Please enter a valid positive price.", "Invalid Price", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string confirmMsg = string.Format(
                "Are you sure you want to place a simulated {0} order?\n\nStock: {1}\nQuantity: {2}\nPrice: ₹{3:N2}\nTotal Value: ₹{4:N2}",
                tradeType, selectedResult.Stock, qty, price, qty * price
            );

            var confirmResult = MessageBox.Show(confirmMsg, "Confirm simulated order placement", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirmResult == MessageBoxResult.No)
            {
                return;
            }

            try
            {
                double brokerage = 20.0;
                double otherCharges = DatabaseHelper.CalculateOtherCharges(tradeType, qty, price, brokerage);

                string activeTf = _currentTimeframe;
                string selectedAccount = (CbTradeAccount != null && CbTradeAccount.SelectedItem != null)
                    ? CbTradeAccount.SelectedItem.ToString()
                    : "Main";

                DatabaseHelper.SaveTrade(selectedResult.Stock, tradeType, qty, price, isEntry: 1, parentTradeId: null, brokerage: brokerage, otherCharges: otherCharges, timestamp: null, tf: activeTf, account: selectedAccount);
                RefreshTradesGrid();
                
                TbStatusLeft.Text = string.Format("Simulated {0} trade for {1} shares of {2} @ ₹{3:F2} executed successfully. Entry Charges: ₹{4:F2}.", 
                    tradeType, qty, selectedResult.Stock, price, otherCharges);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to record trade: " + ex.Message, "Execution Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void DgTrades_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            var dep = e.OriginalSource as DependencyObject;
            while (dep != null && !(dep is DataGridCell))
            {
                dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
            }

            var cell = dep as DataGridCell;
            if (cell == null || cell.Column == null) return;

            string header = cell.Column.Header as string;
            if (!string.Equals(header, "Stock", StringComparison.OrdinalIgnoreCase)) return;

            var trade = cell.DataContext as Trade ?? DgTrades.SelectedItem as Trade;
            if (trade == null || string.IsNullOrWhiteSpace(trade.Stock)) return;

            var chartWin = new TradeChartWindow(trade, _settings, GetCandlesWithCacheAsync, SearchSymbolsForTradingView);
            chartWin.Owner = this;
            chartWin.Show();
        }

        private async void BtnViewTradeChart_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn == null) return;
            var trade = btn.DataContext as Trade;
            if (trade == null) return;

            // Switch to Chart tab automatically
            if (WorkspaceTabControl != null)
            {
                WorkspaceTabControl.SelectedIndex = 0;
            }

            // 1. Normalize and set timeframe dropdown
            string rawTf = trade.TF;
            string tf = "D";
            if (!string.IsNullOrEmpty(rawTf))
            {
                if (rawTf.Equals("Daily", StringComparison.OrdinalIgnoreCase) || rawTf.Equals("D", StringComparison.OrdinalIgnoreCase)) tf = "D";
                else if (rawTf.Equals("15 Minute", StringComparison.OrdinalIgnoreCase) || rawTf.Equals("15m", StringComparison.OrdinalIgnoreCase)) tf = "15m";
                else if (rawTf.Equals("1 Hour", StringComparison.OrdinalIgnoreCase) || rawTf.Equals("1h", StringComparison.OrdinalIgnoreCase)) tf = "1h";
                else if (rawTf.Equals("3 Hour", StringComparison.OrdinalIgnoreCase) || rawTf.Equals("3h", StringComparison.OrdinalIgnoreCase)) tf = "3h";
                else if (rawTf.Equals("Weekly", StringComparison.OrdinalIgnoreCase) || rawTf.Equals("W", StringComparison.OrdinalIgnoreCase)) tf = "W";
                else if (rawTf.Equals("Monthly", StringComparison.OrdinalIgnoreCase) || rawTf.Equals("M", StringComparison.OrdinalIgnoreCase)) tf = "M";
            }

            _isSelectingTradeChart = true;
            try
            {
                _currentTimeframe = tf;

                // 2. Set Category dropdown depending on whether it is an ETF
                bool isEtf = DatabaseHelper.IsEtfSymbol(trade.Stock);
                if (CbCategory != null)
                {
                    foreach (ComboBoxItem item in CbCategory.Items)
                    {
                        string categoryTag = item.Tag != null ? item.Tag.ToString() : null;
                        bool categoryIsEtf = string.Equals(categoryTag, "ETF", StringComparison.OrdinalIgnoreCase);
                        if (isEtf == categoryIsEtf)
                        {
                            CbCategory.SelectedItem = item;
                            break;
                        }
                    }
                }
            }
            finally
            {
                _isSelectingTradeChart = false;
            }

            // 3. Load and render the chart with Entry and Stop Loss levels
            try
            {
                var tempResult = new ScanResult
                {
                    Stock = trade.Stock
                };

                _selectedScanResult = tempResult;
                SyncStockInfoWindow(tempResult.Stock);
                TbStatusLeft.Text = string.Format("Loading trade chart for {0}...", trade.Stock);

                List<Candle> candles = await GetCandlesWithCacheAsync(trade.Stock, tf);
                if (candles == null || candles.Count == 0)
                {
                    TbStatusLeft.Text = "No candle data found for " + trade.Stock;
                    return;
                }

                _selectedStockCandles = new List<Candle>(candles);

                // Auto-fill trade execution toolbar values
                if (TbTradeStock != null) TbTradeStock.Text = trade.Stock;
                if (TxtTradePrice != null && _selectedStockCandles.Count > 0) TxtTradePrice.Text = _selectedStockCandles.Last().Close.ToString("F2");

                await RenderChartAsync(tempResult, _selectedStockCandles, trade.Price, trade.StopLoss, trade.Target);
            }
            catch (Exception ex)
            {
                TbStatusLeft.Text = "Failed to load trade chart: " + ex.Message;
            }
        }

        private void BtnExitTrade_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn == null) return;

            var trade = btn.DataContext as Trade;
            if (trade == null) return;

            if (trade.CurrentPrice <= 0)
            {
                MessageBox.Show("Cannot exit trade because current market price (LTP) is not available yet. Please wait a few seconds.", "LTP Not Available", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var result = MessageBox.Show(string.Format("Are you sure you want to exit simulated position for {0}?", trade.Stock), "Confirm Exit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes) return;

            double exitPrice = trade.CurrentPrice;
            string exitTimestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            double realizedPnL = 0.0;
            if (string.Equals(trade.Type, "BUY", StringComparison.OrdinalIgnoreCase))
            {
                realizedPnL = (exitPrice - trade.Price) * trade.Quantity;
            }
            else
            {
                realizedPnL = (trade.Price - exitPrice) * trade.Quantity;
            }

            double exitBrokerage = 20.0;
            string oppositeType = string.Equals(trade.Type, "BUY", StringComparison.OrdinalIgnoreCase) ? "SELL" : "BUY";
            double exitOtherCharges = DatabaseHelper.CalculateOtherCharges(oppositeType, trade.Quantity, exitPrice, exitBrokerage);

            // 1. Close trade in database
            DatabaseHelper.CloseTrade(trade.Id, exitPrice, exitTimestamp, realizedPnL, exitBrokerage, exitOtherCharges);

            // 2. Update trade model in UI from SQLite database source of truth
            var updatedTrades = DatabaseHelper.GetTrades();
            var dbTrade = updatedTrades.Find(t => t.Id == trade.Id);
            if (dbTrade != null)
            {
                trade.Status = dbTrade.Status;
                trade.ExitPrice = dbTrade.ExitPrice;
                trade.ExitTimestamp = dbTrade.ExitTimestamp;
                trade.RealizedPnL = dbTrade.RealizedPnL;
                trade.Brokerage = dbTrade.Brokerage;
                trade.OtherCharges = dbTrade.OtherCharges;
                trade.STT = dbTrade.STT;
                trade.GST = dbTrade.GST;
                trade.ExchangeFees = dbTrade.ExchangeFees;
                trade.SEBI = dbTrade.SEBI;
                trade.StampDuty = dbTrade.StampDuty;
            }

            // 3. Log a matching opposite trade entry for data analysis (setting isEntry = 0 so it doesn't show in positions list)
            DatabaseHelper.SaveTrade(trade.Stock, oppositeType, trade.Quantity, exitPrice, isEntry: 0, parentTradeId: trade.Id, brokerage: exitBrokerage, otherCharges: exitOtherCharges, timestamp: exitTimestamp, tf: trade.TF);

            // 4. Reload simulated trades log
            RefreshTradesGrid();

            TbStatusLeft.Text = string.Format("Simulated position for {0} exited @ ₹{1:F2}. Realized P&L: ₹{2:F2}. Exit Charges: ₹{3:F2}.", 
                trade.Stock, exitPrice, realizedPnL, exitOtherCharges);
        }

        private void BtnDeleteTrade_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn == null) return;

            var trade = btn.DataContext as Trade;
            if (trade == null) return;

            var result = MessageBox.Show(
                string.Format("Are you sure you want to delete this trade record?\n\nStock: {0}\nQuantity: {1}\nPrice: ₹{2:F2}\nStatus: {3}", 
                    trade.Stock, trade.Quantity, trade.Price, trade.Status),
                "Confirm Delete",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes) return;

            bool deleted = DatabaseHelper.DeleteTrade(trade.Id);
            if (deleted)
            {
                RefreshTradesGrid();
                TbStatusLeft.Text = string.Format("Trade record ID {0} ({1}) deleted successfully.", trade.Id, trade.Stock);
            }
            else
            {
                MessageBox.Show("Failed to delete trade record.", "Delete Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void DgTrades_RowEditEnding(object sender, DataGridRowEditEndingEventArgs e)
        {
            if (e.EditAction == DataGridEditAction.Commit)
            {
                var trade = e.Row.Item as Trade;
                if (trade != null)
                {
                    // Delay slightly to allow the bound values to commit from the grid cell to the Trade properties
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        // Commit to SQLite database
                        DatabaseHelper.UpdateTradeFields(trade.Id, trade.Price, trade.Quantity, trade.StopLoss, trade.Target, trade.Note, trade.Account);
                        
                        // Re-query the database row to reload calculated fields like brokerage, other charges and detailed taxes
                        var updatedTrades = DatabaseHelper.GetTrades();
                        var dbT = updatedTrades.Find(t => t.Id == trade.Id);
                        if (dbT != null)
                        {
                            trade.Brokerage = dbT.Brokerage;
                            trade.OtherCharges = dbT.OtherCharges;
                            trade.STT = dbT.STT;
                            trade.GST = dbT.GST;
                            trade.ExchangeFees = dbT.ExchangeFees;
                            trade.SEBI = dbT.SEBI;
                            trade.StampDuty = dbT.StampDuty;
                            trade.PnL = dbT.PnL;
                            trade.PnLPercent = dbT.PnLPercent;
                            trade.Target = dbT.Target;
                        }

                        // Recalculate local UI totals and update bottom summary cards
                        trade.RecalculatePnLPublic();
                        UpdateTradesSummary();

                        TbStatusLeft.Text = string.Format("Simulated position ID {0} updated. Quantity: {1}, Price: ₹{2:F2}, Stoploss: {3}, Target: {4}, Note: {5}.", 
                            trade.Id, trade.Quantity, trade.Price, 
                            trade.StopLoss.HasValue ? "₹" + trade.StopLoss.Value.ToString("F2") : "None", 
                            trade.Target.HasValue ? "₹" + trade.Target.Value.ToString("F2") : "None",
                            !string.IsNullOrEmpty(trade.Note) ? "\"" + trade.Note + "\"" : "None");
                    }), System.Windows.Threading.DispatcherPriority.Background);
                }
            }
        }

        private void CbTradeAccount_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var cb = sender as ComboBox;
            if (cb == null) return;
            var trade = cb.DataContext as Trade;
            if (trade == null || trade.Id <= 0) return;
            string selected = cb.SelectedItem as string;
            if (!string.IsNullOrEmpty(selected))
            {
                trade.Account = selected;
                DatabaseHelper.UpdateTradeAccount(trade.Id, selected);
            }
        }

        private void CbTradeAccount_LostFocus(object sender, RoutedEventArgs e)
        {
            var cb = sender as ComboBox;
            if (cb == null) return;
            var trade = cb.DataContext as Trade;
            if (trade == null || trade.Id <= 0) return;
            string text = cb.Text != null ? cb.Text.Trim() : "";
            if (!string.IsNullOrEmpty(text) && trade.Account != text)
            {
                trade.Account = text;
                DatabaseHelper.UpdateTradeAccount(trade.Id, text);
                if (!AvailableAccounts.Contains(text))
                {
                    AvailableAccounts.Add(text);
                }
            }
        }

        private void WorkspaceTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(e.Source is TabControl) || WorkspaceTabControl == null) return;

            if (WorkspaceTabControl.SelectedIndex == 1)
            {
                try
                {
                    if (_webViewReady && WebChart != null && WebChart.CoreWebView2 != null)
                    {
                        WebChart.CoreWebView2.ExecuteScriptAsync("if(typeof saveCurrentChartState === 'function') saveCurrentChartState();");
                    }
                }
                catch { }
                RefreshTradesGrid();
                UpdateTradesPnLAsync();
            }
        }

        #region Master Directory Tab

        private async void LoadMasterDirectory()
        {
            if (!_isLoaded || DgMasterDirectory == null) return;

            string capFilter = "All";
            if (CbDirCapCategory != null && CbDirCapCategory.SelectedItem != null)
            {
                var item = CbDirCapCategory.SelectedItem as ComboBoxItem;
                if (item != null && item.Tag != null) capFilter = item.Tag.ToString();
            }

            string search = TxtDirSearch != null ? TxtDirSearch.Text.Trim() : null;

            try
            {
                var symbols = await Task.Run(() => DatabaseHelper.GetAllMasterSymbols(capFilter, search));
                Dispatcher.Invoke(() =>
                {
                    DgMasterDirectory.ItemsSource = new ObservableCollection<MasterSymbolItem>(symbols);
                    if (TbDirCount != null)
                    {
                        TbDirCount.Text = string.Format("Showing {0:N0} symbols", symbols.Count);
                    }
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] LoadMasterDirectory failed: " + ex.Message);
            }
        }

        private void CbDirFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded) return;
            LoadMasterDirectory();
        }

        private void TxtDirSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isLoaded) return;
            LoadMasterDirectory();
        }

        private async void BtnDirRefreshMcap_Click(object sender, RoutedEventArgs e)
        {
            BtnDirRefreshMcap.IsEnabled = false;
            TbStatusLeft.Text = "Downloading and processing NSE Bhavcopy report (PRDDMMYY.zip)...";

            try
            {
                await Task.Run(() => NseScraper.DownloadAndProcessNseBhavcopyAsync(msg =>
                {
                    Dispatcher.Invoke(() => TbStatusLeft.Text = msg);
                }, force: true));

                LoadMasterDirectory();
                TbStatusLeft.Text = "Bhavcopy Market Cap, Price, and Volume update complete!";
            }
            catch (Exception ex)
            {
                TbStatusLeft.Text = "Bhavcopy update error: " + ex.Message;
            }
            finally
            {
                BtnDirRefreshMcap.IsEnabled = true;
            }
        }

        private void DgMasterDirectory_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
        {
            if (e.EditAction == DataGridEditAction.Commit)
            {
                var item = e.Row.Item as MasterSymbolItem;
                if (item != null)
                {
                    var tb = e.EditingElement as TextBox;
                    string newCat = tb != null ? tb.Text : item.UserCategory;
                    item.UserCategory = newCat;

                    Task.Run(() =>
                    {
                        DatabaseHelper.SaveUserCategory(item.Symbol, item.Segment, newCat);
                    });

                    TbStatusLeft.Text = string.Format("Saved user category '{0}' for {1}.", newCat, item.Symbol);
                }
            }
        }

        private async void DgMasterDirectory_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            var item = DgMasterDirectory.SelectedItem as MasterSymbolItem;
            if (item == null) return;

            // Ignore double-clicks on column headers
            DependencyObject dep = e.OriginalSource as DependencyObject;
            while (dep != null && !(dep is DataGridRow) && !(dep is System.Windows.Controls.Primitives.DataGridColumnHeader))
            {
                dep = VisualTreeHelper.GetParent(dep);
            }
            if (dep is System.Windows.Controls.Primitives.DataGridColumnHeader) return;

            // 1. Switch to Chart tab (Index 0)
            if (WorkspaceTabControl != null)
            {
                WorkspaceTabControl.SelectedIndex = 0;
            }

            // 2. Set Category dropdown accordingly
            bool isEtf = string.Equals(item.Segment, "ETF", StringComparison.OrdinalIgnoreCase);
            if (CbCategory != null)
            {
                foreach (ComboBoxItem cbItem in CbCategory.Items)
                {
                    string categoryTag = cbItem.Tag != null ? cbItem.Tag.ToString() : null;
                    bool categoryIsEtf = string.Equals(categoryTag, "ETF", StringComparison.OrdinalIgnoreCase);
                    if (isEtf == categoryIsEtf)
                    {
                        CbCategory.SelectedItem = cbItem;
                        break;
                    }
                }
            }

            // 3. Render chart
            var scanRes = new ScanResult
            {
                Stock = item.Symbol,
                TradingSymbol = item.Symbol,
                Status = item.SubCategory,
                PercentReturn = 0.0,
                RsStatus = isEtf ? string.Format("Vol: {0:N0}", item.Volume) : item.MarketCapFormatted
            };

            await LoadAndRenderChartAsync(scanRes);
        }

        #endregion

        #region Auto EOD Updater

        private async void EodUpdateTimer_Tick(object sender, EventArgs e)
        {
            if (_isAutoEodUpdating) return;

            DateTime istNow;
            try
            {
                var istZone = TimeZoneInfo.FindSystemTimeZoneById("India Standard Time");
                istNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, istZone);
            }
            catch
            {
                istNow = DateTime.UtcNow.AddHours(5).AddMinutes(30);
            }

            if (istNow.DayOfWeek == DayOfWeek.Saturday || istNow.DayOfWeek == DayOfWeek.Sunday) return;
            if (istNow.TimeOfDay < new TimeSpan(15, 50, 0)) return;
            if (_lastAutoEodUpdateDate == istNow.Date) return;

            _lastAutoEodUpdateDate = istNow.Date;
            _isAutoEodUpdating = true;

            try
            {
                DateTime expectedEod = NseScraper.GetLatestCompletedEodDateIst();
                var statuses = await Task.Run(() => DatabaseHelper.GetAllStockCandleStatuses(expectedEod));
                var missing = statuses.Where(x => x.Status == "Missing").Select(x => x.Symbol).ToList();
                var outdated = statuses.Where(x => x.Status == "Outdated").Select(x => x.Symbol).ToList();

                if (missing.Count == 0 && outdated.Count == 0) return;

                TbStatusLeft.Text = string.Format("Auto EOD (15:50 IST): Updating {0} missing, {1} outdated stocks...", missing.Count, outdated.Count);
                if (missing.Count > 0)
                {
                    await NseScraper.RunBulkDownloadAsync(missing, "1d", "2y");
                }
                if (outdated.Count > 0)
                {
                    await NseScraper.RunBulkDownloadAsync(outdated, "1d", "1mo");
                }

                await Task.Run(() => BinaryCandleCache.RebuildFromDatabase());
                TbStatusLeft.Text = string.Format("Auto EOD complete ({0:yyyy-MM-dd}): Updated {1} stocks.", expectedEod, missing.Count + outdated.Count);
            }
            catch (Exception ex)
            {
                Console.WriteLine("[AUTO EOD ERROR] " + ex.Message);
            }
            finally
            {
                _isAutoEodUpdating = false;
            }
        }

        #endregion
    }
}
