using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace EquityAvwapApp
{
    public static class NseScraper
    {
        private static readonly Dictionary<string, string> StaticIndexUrlMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "NIFTY 50", "https://www.niftyindices.com/IndexConstituent/ind_nifty50list.csv" },
            { "NIFTY NEXT 50", "https://www.niftyindices.com/IndexConstituent/ind_niftynext50list.csv" },
            { "NIFTY 100", "https://www.niftyindices.com/IndexConstituent/ind_nifty100list.csv" },
            { "NIFTY 200", "https://www.niftyindices.com/IndexConstituent/ind_nifty200list.csv" },
            { "NIFTY 500", "https://www.niftyindices.com/IndexConstituent/ind_nifty500list.csv" },
            { "NIFTY BANK", "https://www.niftyindices.com/IndexConstituent/ind_niftybanklist.csv" },
            { "NIFTY AUTO", "https://www.niftyindices.com/IndexConstituent/ind_niftyautolist.csv" },
            { "NIFTY FMCG", "https://www.niftyindices.com/IndexConstituent/ind_niftyfmcglist.csv" },
            { "NIFTY IT", "https://www.niftyindices.com/IndexConstituent/ind_niftyitlist.csv" },
            { "NIFTY MEDIA", "https://www.niftyindices.com/IndexConstituent/ind_niftymedialist.csv" },
            { "NIFTY METAL", "https://www.niftyindices.com/IndexConstituent/ind_niftymetallist.csv" },
            { "NIFTY PHARMA", "https://www.niftyindices.com/IndexConstituent/ind_niftypharmalist.csv" },
            { "NIFTY PRIVATE BANK", "https://www.niftyindices.com/IndexConstituent/ind_niftyprivatebanklist.csv" },
            { "NIFTY PSU BANK", "https://www.niftyindices.com/IndexConstituent/ind_niftypsubanklist.csv" },
            { "NIFTY REALTY", "https://www.niftyindices.com/IndexConstituent/ind_niftyrealtylist.csv" },
            { "NIFTY INFRA", "https://www.niftyindices.com/IndexConstituent/ind_niftyinfralist.csv" },
            { "NIFTY ENERGY", "https://www.niftyindices.com/IndexConstituent/ind_niftyenergylist.csv" },
            { "NIFTY MNC", "https://www.niftyindices.com/IndexConstituent/ind_niftymnclist.csv" },
            { "NIFTY PSE", "https://www.niftyindices.com/IndexConstituent/ind_niftypselist.csv" }
        };

        private static readonly CookieContainer SharedCookieContainer = new CookieContainer();
        private static readonly HttpClient SharedHttpClient;
        private static readonly HttpClient YahooHttpClient;
        private static bool _isSharedSessionWarmedUp = false;
        private static readonly System.Threading.SemaphoreSlim SessionSemaphore = new System.Threading.SemaphoreSlim(1, 1);

        static NseScraper()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            ServicePointManager.DefaultConnectionLimit = 50;
            
            var handler = new HttpClientHandler
            {
                CookieContainer = SharedCookieContainer,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            
            SharedHttpClient = new HttpClient(handler);
            SharedHttpClient.Timeout = TimeSpan.FromSeconds(15);
            SharedHttpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
            SharedHttpClient.DefaultRequestHeaders.Add("Accept", "*/*");
            SharedHttpClient.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.9");
            SharedHttpClient.DefaultRequestHeaders.Add("Referer", "https://www.nseindia.com/");

            var yfHandler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            YahooHttpClient = new HttpClient(yfHandler);
            YahooHttpClient.Timeout = TimeSpan.FromSeconds(20);
            YahooHttpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
            YahooHttpClient.DefaultRequestHeaders.Add("Accept", "*/*");
        }

        private static async Task EnsureSessionWarmedUpAsync()
        {
            if (_isSharedSessionWarmedUp) return;

            await SessionSemaphore.WaitAsync();
            try
            {
                if (!_isSharedSessionWarmedUp)
                {
                    Console.WriteLine("[NSE] Warming up shared session cookies...");
                    using (var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    {
                        var warmUpResponse = await SharedHttpClient.GetAsync("https://www.nseindia.com", cts.Token);
                        warmUpResponse.EnsureSuccessStatusCode();
                    }
                    _isSharedSessionWarmedUp = true;
                    Console.WriteLine("[NSE] Shared session cookies initialized successfully.");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[WARNING] NSE session warmup skipped or timed out: " + ex.Message + ". Continuing in offline/cache mode.");
                _isSharedSessionWarmedUp = true;
            }
            finally
            {
                SessionSemaphore.Release();
            }
        }

        public static string GetCsvUrlForIndex(string indexName)
        {
            if (string.IsNullOrEmpty(indexName)) return "";
            
            string cleanName = indexName.Trim();
            string url;
            if (StaticIndexUrlMap.TryGetValue(cleanName, out url))
            {
                return url;
            }

            // Fallback dynamic generator: replace spaces with nothing and convert to lower
            string formatted = cleanName.Replace(" ", "").Replace("-", "").ToLower();
            return string.Format("https://www.niftyindices.com/IndexConstituent/ind_{0}list.csv", formatted);
        }

        public static void PrepopulateFallbackCache()
        {
            try
            {
                var existing = DatabaseHelper.GetIndices();
                if (existing.Count > 0)
                {
                    Console.WriteLine("[INFO] Database index cache already populated.");
                    return;
                }

                Console.WriteLine("[INFO] Pre-populating database with fallback indices and constituents...");

                // 1. NIFTY 50
                int idNifty50 = DatabaseHelper.SaveIndex("NIFTY 50", "NIFTY50", StaticIndexUrlMap["NIFTY 50"], "INDICES ELIGIBLE IN DERIVATIVES");
                var nifty50Stocks = new List<string>
                {
                    "ADANIENT", "ADANIPORTS", "APOLLOHOSP", "ASIANPAINT", "AXISBANK", "BAJAJ-AUTO", "BAJAJFINSV", "BAJFINANCE",
                    "BEL", "BHARTIARTL", "BPCL", "BRITANNIA", "CIPLA", "COALINDIA", "DIVISLAB", "DRREDDY", "EICHERMOT",
                    "GRASIM", "HCLTECH", "HDFCBANK", "HDFCLIFE", "HEROMOTOCO", "HINDALCO", "HINDUNILVR", "ICICIBANK",
                    "INDUSINDBK", "INFY", "ITC", "JSWSTEEL", "KOTAKBANK", "LT", "LTIM", "M&M", "MARUTI", "NESTLEIND",
                    "NTPC", "ONGC", "POWERGRID", "RELIANCE", "SBILIFE", "SBIN", "SUNPHARMA", "TATACONSUM", "TATAMOTORS",
                    "TATASTEEL", "TCS", "TECHM", "TITAN", "ULTRACEMCO", "WIPRO"
                };
                DatabaseHelper.SaveConstituents(idNifty50, nifty50Stocks);

                // 2. NIFTY BANK
                int idNiftyBank = DatabaseHelper.SaveIndex("NIFTY BANK", "BANKNIFTY", StaticIndexUrlMap["NIFTY BANK"], "INDICES ELIGIBLE IN DERIVATIVES");
                var bankStocks = new List<string>
                {
                    "AUBANK", "AXISBANK", "BANDHANBNK", "FEDERALBNK", "HDFCBANK", "ICICIBANK",
                    "IDFCFIRSTB", "INDUSINDBK", "KOTAKBANK", "PNB", "RBLBANK", "SBIN"
                };
                DatabaseHelper.SaveConstituents(idNiftyBank, bankStocks);

                // 3. NIFTY IT
                int idNiftyIt = DatabaseHelper.SaveIndex("NIFTY IT", "NIFTYIT", StaticIndexUrlMap["NIFTY IT"], "SECTORAL INDICES");
                var itStocks = new List<string>
                {
                    "COFORGE", "HCLTECH", "INFY", "LTIM", "LTTS", "MPHASIS", "PERSISTENT", "TCS", "TECHM", "WIPRO"
                };
                DatabaseHelper.SaveConstituents(idNiftyIt, itStocks);

                // 4. NIFTY AUTO
                int idNiftyAuto = DatabaseHelper.SaveIndex("NIFTY AUTO", "NIFTYAUTO", StaticIndexUrlMap["NIFTY AUTO"], "SECTORAL INDICES");
                var autoStocks = new List<string>
                {
                    "ASHOKLEY", "BAJAJ-AUTO", "BOSCHLTD", "EICHERMOT", "EXIDEIND", "HEROMOTOCO", "M&M",
                    "MARUTI", "MRF", "SAMVARDHANA", "SONACOMS", "SONATSOFTW", "TATAMOTORS", "TVSMOTOR", "TIINDIA"
                };
                DatabaseHelper.SaveConstituents(idNiftyAuto, autoStocks);

                // Set last updated metadata
                DatabaseHelper.SetCacheMetadata("last_fallback_populate", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                Console.WriteLine("[INFO] Fallback pre-population complete.");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to pre-populate database fallback: " + ex.Message);
            }
        }

        public static async Task ScrapeNseIndicesAsync(Action<string> statusCallback)
        {
            statusCallback("Scraping NSE indices...");
            Console.WriteLine("[INFO] Starting NSE indices scrape...");

            string apiUrl = "https://www.nseindia.com/api/allIndices";

            try
            {
                statusCallback("Contacting NSE homepage...");
                await EnsureSessionWarmedUpAsync();

                statusCallback("Downloading indices data...");
                var apiResponse = await SharedHttpClient.GetAsync(apiUrl);
                if (!apiResponse.IsSuccessStatusCode)
                {
                    throw new Exception("NSE API returned status code " + apiResponse.StatusCode);
                }

                string jsonStr = await apiResponse.Content.ReadAsStringAsync();
                var jsonObj = JObject.Parse(jsonStr);
                var dataArray = jsonObj["data"] as JArray;

                if (dataArray == null || dataArray.Count == 0)
                {
                    throw new Exception("NSE API returned empty data list.");
                }

                statusCallback(string.Format("Found {0} indices. Saving...", dataArray.Count));

                foreach (var item in dataArray)
                {
                    string indexName = item["index"] != null ? item["index"].ToString() : null;
                    string indexSymbol = item["indexSymbol"] != null ? item["indexSymbol"].ToString() : null;
                    string category = item["key"] != null ? item["key"].ToString() : null;

                    if (string.IsNullOrEmpty(indexName) || string.IsNullOrEmpty(indexSymbol)) continue;

                    string cleanName = indexName.Trim();
                    if (cleanName.Equals("INDIA VIX", StringComparison.OrdinalIgnoreCase)) continue;

                    string csvUrl = GetCsvUrlForIndex(cleanName);

                    DatabaseHelper.SaveIndex(cleanName, indexSymbol, csvUrl, category);
                }

                DatabaseHelper.SetCacheMetadata("last_nse_indices_scrape", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                DatabaseHelper.UpdateDownloadStatus("INDICES", "Nifty Indices & Constituents", apiUrl, "Up to date", dataArray.Count);
                statusCallback("NSE indices scrape successful!");
                Console.WriteLine("[INFO] Scraped and saved " + dataArray.Count + " indices from NSE API.");
            }
                catch (Exception ex)
                {
                    Console.WriteLine("[WARNING] Scrape NSE Indices failed: " + ex.Message + ". Fallback to pre-populated values.");
                    statusCallback("NSE Scrape failed. Using cached indices.");
                    
                    // Populate default offline ones if not already present
                    PrepopulateFallbackCache();
                }
        }

        public static async Task ScrapeIndexConstituentsAsync(int indexId, string csvUrl, Action<string> statusCallback)
        {
            if (string.IsNullOrEmpty(csvUrl)) return;

            statusCallback("Downloading constituents CSV...");
            Console.WriteLine("[INFO] Fetching index constituents from: " + csvUrl);

            using (var client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromSeconds(20);
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");

                try
                {
                    var response = await client.GetAsync(csvUrl);
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new Exception("CSV server returned HTTP " + response.StatusCode);
                    }

                    string csvContent = await response.Content.ReadAsStringAsync();
                    var symbols = ParseConstituentCsv(csvContent);

                    if (symbols.Count == 0)
                    {
                        throw new Exception("Parsed 0 constituents from CSV.");
                    }

                    DatabaseHelper.SaveConstituents(indexId, symbols);
                    statusCallback(string.Format("Updated {0} constituents.", symbols.Count));
                    Console.WriteLine(string.Format("[INFO] Successfully saved {0} constituents for index ID {1}", symbols.Count, indexId));
                }
                catch (Exception ex)
                {
                    Console.WriteLine(string.Format("[ERROR] Failed to fetch constituents from {0}: {1}", csvUrl, ex.Message));
                    statusCallback("Failed to download CSV: " + ex.Message);
                    throw; // Re-throw to inform UI
                }
            }
        }

        /// <summary>
        /// Downloads constituents in parallel for any NSE/Nifty index that currently has 0 constituents in SQLite.
        /// </summary>
        public static async Task<int> SyncMissingIndexConstituentsAsync(Action<string> statusCallback = null)
        {
            var indices = DatabaseHelper.GetIndices()
                .Where(i => i.Id > 0 && !string.Equals(i.Category, "GLOBAL MACRO", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var missing = new List<IndexInfo>();
            foreach (var idx in indices)
            {
                var existing = DatabaseHelper.GetConstituents(idx.Id);
                if (existing == null || existing.Count == 0)
                {
                    string url = !string.IsNullOrWhiteSpace(idx.CsvUrl) ? idx.CsvUrl : GetCsvUrlForIndex(idx.Name);
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        idx.CsvUrl = url;
                        missing.Add(idx);
                    }
                }
            }

            if (missing.Count == 0) return 0;

            int syncedCount = 0;
            int processed = 0;
            using (var sem = new System.Threading.SemaphoreSlim(6, 6))
            {
                var tasks = missing.Select(async idx =>
                {
                    await sem.WaitAsync();
                    try
                    {
                        await ScrapeIndexConstituentsAsync(idx.Id, idx.CsvUrl, _ => { });
                        System.Threading.Interlocked.Increment(ref syncedCount);
                    }
                    catch
                    {
                        // Ignore individual index CSV failures; WebView fallback can still handle them on click
                    }
                    finally
                    {
                        sem.Release();
                        int done = System.Threading.Interlocked.Increment(ref processed);
                        if (statusCallback != null)
                        {
                            statusCallback(string.Format("Syncing index constituents: {0}/{1}...", done, missing.Count));
                        }
                    }
                }).ToList();

                await Task.WhenAll(tasks);
            }

            return syncedCount;
        }

        private static List<string> ParseConstituentCsv(string csvContent)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(csvContent)) return list;

            string trimmed = csvContent.TrimStart();
            if (trimmed.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("<title>Error 404</title>") ||
                trimmed.Contains("Error 404"))
            {
                Console.WriteLine("[WARNING] Download returned HTML instead of CSV content. Skipping parse.");
                return list;
            }

            using (var reader = new StringReader(csvContent))
            {
                string headerLine = reader.ReadLine();
                if (headerLine == null) return list;

                string[] headers = headerLine.Split(',');
                int idxSymbol = -1;
                for (int i = 0; i < headers.Length; i++)
                {
                    string h = headers[i].Trim().ToLower();
                    if (h.Contains("symbol"))
                    {
                        idxSymbol = i;
                        break;
                    }
                }

                if (idxSymbol == -1)
                {
                    // Fallback to column index 2 (0-based)
                    idxSymbol = headers.Length > 2 ? 2 : 0;
                }

                string line;
                var symbolRegex = new Regex("^[A-Z0-9_\\-]+$");

                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    string[] parts = line.Split(',');
                    if (parts.Length <= idxSymbol) continue;

                    string symbol = parts[idxSymbol].Trim().Trim('"').Trim().ToUpper();
                    
                    // Skip headers or invalid rows
                    if (string.IsNullOrEmpty(symbol) || string.Equals(symbol, "SYMBOL", StringComparison.OrdinalIgnoreCase)) continue;

                    // Match valid NSE symbol formats
                    if (symbolRegex.IsMatch(symbol))
                    {
                        list.Add(symbol);
                    }
                }
            }
            return list;
        }

        public static List<string> ParseConstituentsJson(string jsonContent)
        {
            var list = new List<string>();
            try
            {
                var jsonObj = JObject.Parse(jsonContent);
                JArray dataArray = null;
                
                JToken dataToken = jsonObj["data"];
                if (dataToken != null)
                {
                    if (dataToken is JObject)
                    {
                        dataArray = dataToken["data"] as JArray;
                    }
                    else
                    {
                        dataArray = dataToken as JArray;
                    }
                }

                if (dataArray != null)
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in dataArray)
                    {
                        string symbol = item["symbol"] != null ? item["symbol"].ToString() : null;
                        if (!string.IsNullOrEmpty(symbol))
                        {
                            string sym = symbol.Trim().ToUpper();
                            // Skip index itself (usually contains spaces or is equal to the index symbol/name)
                            if (sym.Contains(" ") || sym.Contains("INDEX") || sym.EndsWith("NIFTY")) continue;
                            if (seen.Add(sym))
                            {
                                list.Add(sym);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Error parsing constituents JSON: " + ex.Message);
            }
            return list;
        }

        public static bool IsCryptoSymbol(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return false;
            string s = symbol.Trim().ToUpperInvariant();
            return s == "BTCUSD" || s == "BTC-USD" || s == "BITCOIN" || s.EndsWith("-USD");
        }

        /// <summary>
        /// Returns the latest completed NSE EOD trading date in IST (India Standard Time).
        /// On weekdays before 15:50 IST (market close 15:30 + 20m EOD settlement buffer),
        /// returns the previous trading weekday so incomplete intraday bars are not cached as EOD.
        /// For 24/7 crypto symbols (e.g. BTCUSD / BTC-USD), returns today's date including weekends.
        /// </summary>
        public static DateTime GetLatestCompletedEodDateIst(string symbol = null)
        {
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

            if (IsCryptoSymbol(symbol))
            {
                return istNow.Date;
            }

            DateTime candidate = istNow.Date;
            if (istNow.DayOfWeek == DayOfWeek.Saturday)
            {
                candidate = candidate.AddDays(-1);
            }
            else if (istNow.DayOfWeek == DayOfWeek.Sunday)
            {
                candidate = candidate.AddDays(-2);
            }
            else if (istNow.TimeOfDay < new TimeSpan(15, 50, 0))
            {
                candidate = candidate.AddDays(-1);
                if (candidate.DayOfWeek == DayOfWeek.Sunday) candidate = candidate.AddDays(-2);
                else if (candidate.DayOfWeek == DayOfWeek.Saturday) candidate = candidate.AddDays(-1);
            }
            return candidate;
        }

        public static DateTime AlignToTimeframe(DateTime dt, string interval)
        {
            if (interval == "1d" || interval == "1w" || interval == "1mo")
            {
                return dt.Date;
            }

            // For intraday (15m, 1h), align starting from 9:15 AM local time
            DateTime marketOpen = new DateTime(dt.Year, dt.Month, dt.Day, 9, 15, 0);
            if (dt < marketOpen)
            {
                return marketOpen;
            }

            int minutesSinceOpen = (int)(dt - marketOpen).TotalMinutes;
            int periodMinutes = 60; // default for 1h
            if (interval == "15m") periodMinutes = 15;
            else if (interval == "1h") periodMinutes = 60;

            int barIndex = minutesSinceOpen / periodMinutes;
            return marketOpen.AddMinutes(barIndex * periodMinutes);
        }

        public static async Task<List<Candle>> DownloadYahooFinanceHistoricalDataAsync(string symbol, long startTimestamp, long endTimestamp, string interval = "1d")
        {
            var list = new List<Candle>();
            
            // Format symbol with .NS suffix for Indian market on Yahoo Finance (exclude indices starting with ^ or tickers with = or - or global macro)
            string macro = DatabaseHelper.GetMacroYahooTicker(symbol);
            string yfSymbol = !string.IsNullOrEmpty(macro) ? macro : symbol.Trim().ToUpper();
            if (string.IsNullOrEmpty(macro) && !yfSymbol.EndsWith(".NS") && !yfSymbol.Contains(".") && !yfSymbol.StartsWith("^") && !yfSymbol.Contains("=") && !yfSymbol.Contains("-"))
            {
                yfSymbol += ".NS";
            }
            
            // URL encode symbol just in case (e.g. M&M -> M%26M)
            string url = string.Format("https://query1.finance.yahoo.com/v8/finance/chart/{0}?period1={1}&period2={2}&interval={3}",
                                        Uri.EscapeDataString(yfSymbol), startTimestamp, endTimestamp, interval);
            
            var response = await YahooHttpClient.GetAsync(url);
            if (!response.IsSuccessStatusCode)
            {
                throw new Exception(string.Format("Yahoo Finance API returned status code: {0} for URL: {1}", response.StatusCode, url));
            }
            
            string jsonStr = await response.Content.ReadAsStringAsync();
            var jsonObj = JObject.Parse(jsonStr);
            
            var error = jsonObj["chart"]["error"];
            if (error != null && error.Type != JTokenType.Null)
            {
                throw new Exception("Yahoo Finance API error: " + error["description"].ToString());
            }
            
            var resultObj = jsonObj["chart"]["result"];
            var result = resultObj != null ? resultObj[0] : null;
            if (result == null)
            {
                throw new Exception("No result array found in response.");
            }
            
            var timestamps = result["timestamp"] as JArray;
            
            JArray quoteList = null;
            var indicatorsObj = result["indicators"];
            if (indicatorsObj != null)
            {
                quoteList = indicatorsObj["quote"] as JArray;
            }
            var quote = quoteList != null ? quoteList[0] : null;

            if (timestamps == null || quote == null)
            {
                return list; // empty or no bars
            }
            
            var opens = quote["open"] as JArray;
            var highs = quote["high"] as JArray;
            var lows = quote["low"] as JArray;
            var closes = quote["close"] as JArray;
            var volumes = quote["volume"] as JArray;
            
            for (int i = 0; i < timestamps.Count; i++)
            {
                // Check for null values in array
                if (opens == null || opens[i] == null || opens[i].Type == JTokenType.Null ||
                    highs == null || highs[i] == null || highs[i].Type == JTokenType.Null ||
                    lows == null || lows[i] == null || lows[i].Type == JTokenType.Null ||
                    closes == null || closes[i] == null || closes[i].Type == JTokenType.Null)
                {
                    continue;
                }
                
                long unixTime = Convert.ToInt64(timestamps[i]);
                DateTime dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(unixTime).ToLocalTime();
                DateTime alignedDt = AlignToTimeframe(dt, interval);
                long alignedUnixTime;
                if (interval == "1d" || interval == "1w" || interval == "1mo")
                {
                    DateTime dtUtc = DateTime.SpecifyKind(dt.Date, DateTimeKind.Utc);
                    alignedUnixTime = (long)(dtUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                }
                else
                {
                    alignedUnixTime = (long)(alignedDt.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                }
                
                var existing = list.FirstOrDefault(c => c.Timestamp == alignedUnixTime);
                if (existing != null)
                {
                    existing.High = Math.Max(existing.High, Convert.ToDouble(highs[i]));
                    existing.Low = Math.Min(existing.Low, Convert.ToDouble(lows[i]));
                    existing.Close = Convert.ToDouble(closes[i]);
                    existing.Volume = ParseVolumeToken(volumes != null && volumes[i] != null ? volumes[i] : null, existing.Volume);
                }
                else
                {
                    list.Add(new Candle
                    {
                        Timestamp = alignedUnixTime,
                        Date = alignedDt,
                        Open = Convert.ToDouble(opens[i]),
                        High = Convert.ToDouble(highs[i]),
                        Low = Convert.ToDouble(lows[i]),
                        Close = Convert.ToDouble(closes[i]),
                        Volume = ParseVolumeToken(volumes != null && volumes[i] != null ? volumes[i] : null, 0L)
                    });
                }
            }
            
            return list;
        }

        private static long ParseVolumeToken(JToken token, long defaultValue = 0L)
        {
            if (token == null || token.Type == JTokenType.Null) return defaultValue;
            try
            {
                double d = Convert.ToDouble(token);
                if (double.IsNaN(d) || double.IsInfinity(d) || d < 0) return defaultValue;
                if (d > (double)long.MaxValue) return long.MaxValue;
                return (long)d;
            }
            catch
            {
                return defaultValue;
            }
        }

        public static async Task<bool> RunBulkDownloadAsync(List<string> symbols, string interval = "1d", string period = "2y")
        {
            if (symbols == null || symbols.Count == 0) return true;

            var uniqueSymbols = symbols
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (uniqueSymbols.Count == 0) return true;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            Console.WriteLine(string.Format("[BULK] Executing fast C# parallel download for {0} symbols (interval: {1}, period: {2})...", uniqueSymbols.Count, interval, period));
            try
            {
                DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                long p2 = (long)(DateTime.UtcNow - epoch).TotalSeconds;
                long p1 = 0;
                if (period != "max")
                {
                    int months = 24;
                    if (period == "1mo") months = 1;
                    else if (period == "3mo") months = 3;
                    else if (period == "6mo") months = 6;
                    else if (period == "1y") months = 12;
                    p1 = (long)(DateTime.UtcNow.AddMonths(-months) - epoch).TotalSeconds;
                }

                var stockCandlesMap = new Dictionary<string, List<Candle>>(StringComparer.OrdinalIgnoreCase);
                using (var semaphore = new System.Threading.SemaphoreSlim(16))
                {
                    var tasks = uniqueSymbols.Select(async sym =>
                    {
                        await semaphore.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            List<Candle> candles = null;
                            for (int attempt = 1; attempt <= 3; attempt++)
                            {
                                try
                                {
                                    candles = await DownloadYahooFinanceHistoricalDataAsync(sym, p1, p2, interval).ConfigureAwait(false);
                                    if (candles != null && candles.Count > 0) break;
                                }
                                catch (Exception ex)
                                {
                                    if (attempt == 3)
                                    {
                                        Console.WriteLine(string.Format("[BULK WARNING] Fetch failed for {0} after 3 attempts: {1}", sym, ex.Message));
                                    }
                                }
                                if (attempt < 3) await Task.Delay(300 * attempt).ConfigureAwait(false);
                            }

                            if (interval == "1d" && candles != null)
                            {
                                DateTime symMaxEod = GetLatestCompletedEodDateIst(sym);
                                candles = candles.Where(c => c.Date.Date <= symMaxEod).ToList();
                            }
                            if (candles != null && candles.Count > 0)
                            {
                                lock (stockCandlesMap)
                                {
                                    stockCandlesMap[sym] = candles;
                                }
                            }
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    });

                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }

                if (stockCandlesMap.Count > 0)
                {
                    if (interval == "1d" && period != "max")
                    {
                        await DetectAndFixCorporateActionsAsync(stockCandlesMap).ConfigureAwait(false);
                    }

                    await Task.Run(() => DatabaseHelper.SaveDailyCandlesBulk(stockCandlesMap)).ConfigureAwait(false);
                    sw.Stop();
                    Console.WriteLine(string.Format("[BULK SUCCESS] Saved {0}/{1} stocks to SQLite in {2} ms (C# parallel).", stockCandlesMap.Count, uniqueSymbols.Count, sw.ElapsedMilliseconds));
                    return true;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[BULK ERROR] C# parallel download failed: " + ex.Message);
            }

            return false;
        }

        /// <summary>
        /// Compares newly downloaded daily candles against cached SQLite candles on overlapping dates.
        /// If a historical close shifted by more than 15% (typical of a stock split or bonus adjustment),
        /// re-downloads the full adjusted history (period1=0) so the DB and .BIN cache stay accurate.
        /// </summary>
        public static async Task<int> DetectAndFixCorporateActionsAsync(Dictionary<string, List<Candle>> downloadedCandlesMap)
        {
            if (downloadedCandlesMap == null || downloadedCandlesMap.Count == 0) return 0;

            var flaggedSymbols = new List<string>();
            try
            {
                await Task.Run(() =>
                {
                    foreach (var kvp in downloadedCandlesMap)
                    {
                        string sym = kvp.Key;
                        var fresh = kvp.Value;
                        if (fresh == null || fresh.Count == 0) continue;

                        var cached = DatabaseHelper.GetDailyCandles(sym);
                        if (cached == null || cached.Count == 0) continue;

                        var cachedByDate = new Dictionary<DateTime, double>();
                        int startIdx = Math.Max(0, cached.Count - 40);
                        for (int i = startIdx; i < cached.Count; i++)
                        {
                            var c = cached[i];
                            if (c != null && c.Close > 0)
                            {
                                cachedByDate[c.Date.Date] = c.Close;
                            }
                        }

                        if (cachedByDate.Count == 0) continue;

                        for (int i = 0; i < fresh.Count; i++)
                        {
                            var f = fresh[i];
                            if (f == null || f.Close <= 0) continue;

                            double oldClose;
                            if (cachedByDate.TryGetValue(f.Date.Date, out oldClose) && oldClose > 0)
                            {
                                double pctDiff = Math.Abs(f.Close - oldClose) / oldClose;
                                if (pctDiff > 0.15)
                                {
                                    Console.WriteLine(string.Format(
                                        "[SPLIT/BONUS DETECTED] {0} on {1:yyyy-MM-dd}: cached={2:F2}, adjusted={3:F2} ({4:F1}% shift). Queuing full history re-download.",
                                        sym, f.Date, oldClose, f.Close, pctDiff * 100.0));
                                    flaggedSymbols.Add(sym);
                                    break;
                                }
                            }
                        }
                    }
                }).ConfigureAwait(false);

                if (flaggedSymbols.Count == 0) return 0;

                Console.WriteLine(string.Format("[SPLIT/BONUS] Re-downloading full adjusted daily history for {0} symbol(s)...", flaggedSymbols.Count));
                DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                long p2 = (long)(DateTime.UtcNow - epoch).TotalSeconds;
                int fixedCount = 0;

                using (var sem = new System.Threading.SemaphoreSlim(8))
                {
                    var tasks = flaggedSymbols.Select(async sym =>
                    {
                        await sem.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            var fullCandles = await DownloadYahooFinanceHistoricalDataAsync(sym, 0, p2, "1d").ConfigureAwait(false);
                            if (fullCandles != null && fullCandles.Count > 0)
                            {
                                DateTime symMaxEod = GetLatestCompletedEodDateIst(sym);
                                fullCandles = fullCandles.Where(c => c.Date.Date <= symMaxEod).ToList();
                                if (fullCandles.Count > 0)
                                {
                                    lock (downloadedCandlesMap)
                                    {
                                        downloadedCandlesMap[sym] = fullCandles;
                                    }
                                    System.Threading.Interlocked.Increment(ref fixedCount);
                                    Console.WriteLine(string.Format("[SPLIT/BONUS FIXED] {0}: fetched {1} full adjusted daily bars.", sym, fullCandles.Count));
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine(string.Format("[SPLIT/BONUS WARNING] Full re-download failed for {0}: {1}", sym, ex.Message));
                        }
                        finally
                        {
                            sem.Release();
                        }
                    });

                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }

                return fixedCount;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[SPLIT/BONUS ERROR] " + ex.Message);
                return 0;
            }
        }

        public static async Task<string> GetYahooStockQuoteSummaryAsync(string symbol)
        {
            string yfSymbol = symbol.Trim().ToUpper();
            if (!yfSymbol.EndsWith(".NS") && !yfSymbol.Contains(".") && !yfSymbol.StartsWith("^") && !yfSymbol.Contains("=") && !yfSymbol.Contains("-"))
            {
                yfSymbol += ".NS";
            }

            var cookieContainer = new CookieContainer();
            var handler = new HttpClientHandler { CookieContainer = cookieContainer };

            using (var client = new HttpClient(handler))
            {
                client.Timeout = TimeSpan.FromSeconds(20);
                string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
                client.DefaultRequestHeaders.Add("User-Agent", userAgent);

                // Step 1: Request fc.yahoo.com to set cookie
                try
                {
                    await client.GetAsync("https://fc.yahoo.com");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[WARNING] fc.yahoo.com request failed: " + ex.Message);
                }

                // Step 2: Request getcrumb to fetch crumb
                string crumb = "";
                try
                {
                    var crumbResponse = await client.GetAsync("https://query1.finance.yahoo.com/v1/test/getcrumb");
                    if (crumbResponse.IsSuccessStatusCode)
                    {
                        crumb = await crumbResponse.Content.ReadAsStringAsync();
                        crumb = crumb.Trim();
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[WARNING] getcrumb request failed: " + ex.Message);
                }

                // Step 3: Request quoteSummary
                string url = string.Format("https://query1.finance.yahoo.com/v10/finance/quoteSummary/{0}?modules=assetProfile,financialData,summaryDetail,incomeStatementHistory,incomeStatementHistoryQuarterly,earnings",
                                            Uri.EscapeDataString(yfSymbol));
                if (!string.IsNullOrEmpty(crumb))
                {
                    url += "&crumb=" + Uri.EscapeDataString(crumb);
                }

                var response = await client.GetAsync(url);
                if (!response.IsSuccessStatusCode)
                {
                    throw new Exception("Yahoo Finance quoteSummary returned status code: " + response.StatusCode);
                }
                return await response.Content.ReadAsStringAsync();
            }
        }

        public static async Task<Dictionary<string, double>> GetLatestPricesAsync(List<string> symbols)
        {
            var prices = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (symbols == null || symbols.Count == 0) return prices;

            var tasks = new List<Task<KeyValuePair<string, double>>>();
            foreach (var s in symbols)
            {
                if (string.IsNullOrWhiteSpace(s)) continue;
                string originalSym = s.Trim();
                string macro = DatabaseHelper.GetMacroYahooTicker(originalSym);
                string yfSymbol = !string.IsNullOrEmpty(macro) ? macro : originalSym.ToUpperInvariant();
                if (string.IsNullOrEmpty(macro) && !yfSymbol.EndsWith(".NS") && !yfSymbol.Contains(".") && !yfSymbol.StartsWith("^") && !yfSymbol.Contains("=") && !yfSymbol.Contains("-"))
                {
                    yfSymbol += ".NS";
                }

                tasks.Add(Task.Run<KeyValuePair<string, double>>(async () =>
                {
                    double price = 0.0;
                    try
                    {
                        string url = string.Format("https://query1.finance.yahoo.com/v8/finance/chart/{0}?interval=1d&range=1d", Uri.EscapeDataString(yfSymbol));
                        var response = await YahooHttpClient.GetAsync(url);
                        if (response.IsSuccessStatusCode)
                        {
                            string jsonStr = await response.Content.ReadAsStringAsync();
                            var jsonObj = JObject.Parse(jsonStr);
                            var chartObj = jsonObj["chart"] as JObject;
                            var resultObj = chartObj != null ? chartObj["result"] as JArray : null;
                            if (resultObj != null && resultObj.Count > 0)
                            {
                                var firstResult = resultObj[0] as JObject;
                                var meta = firstResult != null ? firstResult["meta"] : null;
                                if (meta != null)
                                {
                                    if (meta["regularMarketPrice"] != null && meta["regularMarketPrice"].Type != JTokenType.Null)
                                    {
                                        price = Convert.ToDouble(meta["regularMarketPrice"]);
                                    }
                                    else if (meta["chartPreviousClose"] != null && meta["chartPreviousClose"].Type != JTokenType.Null)
                                    {
                                        price = Convert.ToDouble(meta["chartPreviousClose"]);
                                    }
                                }

                                if (price <= 0 && firstResult != null)
                                {
                                    var indicatorsObj = firstResult["indicators"] as JObject;
                                    var indicators = indicatorsObj != null ? indicatorsObj["quote"] as JArray : null;
                                    var quote = (indicators != null && indicators.Count > 0) ? indicators[0] as JObject : null;
                                    var closes = quote != null ? quote["close"] as JArray : null;
                                    if (closes != null && closes.Count > 0)
                                    {
                                        for (int i = closes.Count - 1; i >= 0; i--)
                                        {
                                            if (closes[i] != null && closes[i].Type != JTokenType.Null)
                                            {
                                                price = Convert.ToDouble(closes[i]);
                                                break;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(string.Format("[WARNING] Failed to fetch latest price for {0} ({1}): {2}", originalSym, yfSymbol, ex.Message));
                    }

                    // Fallback to historical download if lightweight query didn't return a price
                    if (price <= 0)
                    {
                        try
                        {
                            long period2 = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                            long period1 = period2 - 3600 * 24 * 7;
                            var candles = await DownloadYahooFinanceHistoricalDataAsync(yfSymbol, period1, period2, "1d");
                            if (candles != null && candles.Count > 0)
                            {
                                price = candles[candles.Count - 1].Close;
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine(string.Format("[WARNING] Fallback fetch failed for {0}: {1}", originalSym, ex.Message));
                        }
                    }

                    return new KeyValuePair<string, double>(originalSym, price);
                }));
            }

            try
            {
                var results = await Task.WhenAll(tasks);
                foreach (var kvp in results)
                {
                    if (kvp.Value > 0)
                    {
                        prices[kvp.Key] = kvp.Value;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to compile parallel live price tasks: " + ex.Message);
            }

            return prices;
        }

        private static string GetAppBaseDirectory()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            try
            {
                string asmLoc = System.Reflection.Assembly.GetExecutingAssembly().Location;
                if (!string.IsNullOrEmpty(asmLoc))
                {
                    string dir = Path.GetDirectoryName(asmLoc);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        baseDir = dir;
                    }
                }
            }
            catch { }
            return baseDir;
        }

        public static async Task ScrapeNseEtfListAsync(Action<string> statusCallback)
        {
            if (statusCallback == null) statusCallback = (s) => {};
            statusCallback("Scraping NSE ETF list from nseindia.in...");
            Console.WriteLine("[INFO] Starting NSE ETF list scrape from nseindia.in...");

            string etfApiUrl = "https://nseindia.in/api/NextApi/apiClient/marketWatchApi?functionName=getETFData&parent=all&child=";
            List<Etf> etfs = new List<Etf>();

            using (var client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromSeconds(25);
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Add("Accept", "application/json, text/plain, */*");
                client.DefaultRequestHeaders.Add("Referer", "https://nseindia.in/market-data/exchange-traded-funds-etf");

                try
                {
                    var response = await client.GetAsync(etfApiUrl);
                    if (response.IsSuccessStatusCode)
                    {
                        string jsonStr = await response.Content.ReadAsStringAsync();
                        etfs = ParseEtfJsonFromNseIn(jsonStr);

                        // Save downloaded ETF data as CSV locally for convenience & offline fallback
                        try
                        {
                            string localCsvPath = Path.Combine(GetAppBaseDirectory(), "nse_etf_data.csv");
                            SaveEtfsToCsv(etfs, localCsvPath);
                            Console.WriteLine("[INFO] Saved ETF data CSV to: " + localCsvPath);
                        }
                        catch (Exception exCsv)
                        {
                            Console.WriteLine("[WARNING] Failed to save local ETF CSV: " + exCsv.Message);
                        }
                    }
                    else
                    {
                        Console.WriteLine("[WARNING] nseindia.in API returned HTTP " + response.StatusCode);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[WARNING] Failed to fetch ETF list from nseindia.in: " + ex.Message);
                }
            }

            // Fallback to local CSV if API failed or returned 0
            if (etfs.Count == 0)
            {
                string localCsvPath = Path.Combine(GetAppBaseDirectory(), "nse_etf_data.csv");
                if (File.Exists(localCsvPath))
                {
                    try
                    {
                        string csvText = File.ReadAllText(localCsvPath);
                        etfs = ParseEtfCsv(csvText);
                        Console.WriteLine(string.Format("[INFO] Loaded {0} ETFs from local CSV: {1}", etfs.Count, localCsvPath));
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[ERROR] Failed to load local ETF CSV: " + ex.Message);
                    }
                }
            }

            if (etfs.Count == 0)
            {
                statusCallback("Failed to download or parse ETF list.");
                return;
            }

            // Verify Yahoo Finance accessibility for top candidate of each subcategory
            statusCallback(string.Format("Verifying Yahoo Finance accessibility for {0} ETFs...", etfs.Count));
            await VerifyYahooFinanceAccessibilityAsync(etfs, statusCallback);

            DatabaseHelper.SaveEtfs(etfs);
            DatabaseHelper.UpdateDownloadStatus("ETF_LIST", "NSE ETF Master & Data", etfApiUrl, "Up to date", etfs.Count);
            statusCallback(string.Format("Updated {0} ETFs in database from nseindia.in.", etfs.Count));
            Console.WriteLine(string.Format("[INFO] Successfully saved {0} ETFs to database.", etfs.Count));
        }

        public static async Task ScrapeNseEquityMasterAsync(Action<string> statusCallback = null, bool force = false)
        {
            if (statusCallback == null) statusCallback = msg => { };

            // Check if already updated today
            if (!force)
            {
                var prevStatus = DatabaseHelper.GetDownloadStatus("EQUITY_L");
                if (prevStatus != null && !string.IsNullOrEmpty(prevStatus.LastDownloadTime))
                {
                    DateTime lastTime;
                    if (DateTime.TryParse(prevStatus.LastDownloadTime, out lastTime))
                    {
                        if (lastTime.Date == DateTime.Today.Date && prevStatus.RecordCount > 0)
                        {
                            statusCallback(string.Format("NSE Equity Master is already up-to-date today ({0} stocks).", prevStatus.RecordCount));
                            Console.WriteLine(string.Format("[INFO] NSE Equity Master already updated today ({0:yyyy-MM-dd}). Skipping download.", lastTime));
                            return;
                        }
                    }
                }
            }

            statusCallback("Downloading NSE Equity Master (EQUITY_L.csv)...");
            Console.WriteLine("[INFO] Starting NSE Equity Master download...");

            string primaryUrl = "https://nsearchives.nseindia.com/content/equities/EQUITY_L.csv";
            string fallbackUrl = "https://archives.nseindia.com/content/equities/EQUITY_L.csv";
            string csvContent = null;
            string usedUrl = primaryUrl;

            using (var client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromSeconds(25);
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Add("Accept", "*/*");

                try
                {
                    var response = await client.GetAsync(primaryUrl);
                    if (response.IsSuccessStatusCode)
                    {
                        csvContent = await response.Content.ReadAsStringAsync();
                    }
                    else
                    {
                        Console.WriteLine("[WARNING] Primary equity master URL returned " + response.StatusCode + ", trying fallback...");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[WARNING] Primary equity master URL failed: " + ex.Message + ", trying fallback...");
                }

                if (string.IsNullOrWhiteSpace(csvContent))
                {
                    usedUrl = fallbackUrl;
                    try
                    {
                        var response = await client.GetAsync(fallbackUrl);
                        if (response.IsSuccessStatusCode)
                        {
                            csvContent = await response.Content.ReadAsStringAsync();
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[WARNING] Fallback equity master URL failed: " + ex.Message);
                    }
                }
            }

            // Save local copy or fallback to existing local copy if network failed
            string localFilePath = Path.Combine(GetAppBaseDirectory(), "EQUITY_L.csv");
            if (!string.IsNullOrWhiteSpace(csvContent))
            {
                try
                {
                    File.WriteAllText(localFilePath, csvContent, System.Text.Encoding.UTF8);
                    Console.WriteLine("[INFO] Saved local EQUITY_L.csv copy to " + localFilePath);
                }
                catch (Exception exFile)
                {
                    Console.WriteLine("[WARNING] Could not write local EQUITY_L.csv: " + exFile.Message);
                }
            }
            else if (File.Exists(localFilePath))
            {
                try
                {
                    csvContent = File.ReadAllText(localFilePath);
                    Console.WriteLine("[INFO] Loaded existing local EQUITY_L.csv: " + localFilePath);
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(csvContent))
            {
                statusCallback("Failed to download or load NSE Equity Master.");
                DatabaseHelper.UpdateDownloadStatus("EQUITY_L", "NSE Equity Master (EQUITY_L.csv)", primaryUrl, "Failed", 0);
                return;
            }

            var items = ParseEquityMasterCsv(csvContent);
            if (items.Count == 0)
            {
                statusCallback("No valid EQ stocks parsed from CSV.");
                DatabaseHelper.UpdateDownloadStatus("EQUITY_L", "NSE Equity Master (EQUITY_L.csv)", primaryUrl, "Failed (0 records)", 0);
                return;
            }

            statusCallback(string.Format("Saving {0} NSE EQ stocks to database and FTS index...", items.Count));
            DatabaseHelper.SaveEquitiesMaster(items);

            DatabaseHelper.UpdateDownloadStatus("EQUITY_L", "NSE Equity Master (EQUITY_L.csv)", usedUrl, "Up to date", items.Count);
            statusCallback(string.Format("Updated {0} NSE EQ stocks in database.", items.Count));
            Console.WriteLine(string.Format("[INFO] Successfully saved {0} NSE EQ stocks to SQLite and FTS.", items.Count));
        }

        public static async Task DownloadAndProcessNseBhavcopyAsync(Action<string> statusCallback = null, bool force = false)
        {
            if (statusCallback == null) statusCallback = msg => { };

            // Check if already updated today
            if (!force)
            {
                var prevStatus = DatabaseHelper.GetDownloadStatus("BHAVCOPY");
                if (prevStatus != null && !string.IsNullOrEmpty(prevStatus.LastDownloadTime))
                {
                    DateTime lastTime;
                    if (DateTime.TryParse(prevStatus.LastDownloadTime, out lastTime))
                    {
                        if (lastTime.Date == DateTime.Today.Date && prevStatus.RecordCount > 0)
                        {
                            statusCallback(string.Format("NSE Bhavcopy is already up-to-date today ({0} stocks).", prevStatus.RecordCount));
                            Console.WriteLine(string.Format("[INFO] NSE Bhavcopy already updated today ({0:yyyy-MM-dd}). Skipping download.", lastTime));
                            return;
                        }
                    }
                }
            }

            statusCallback("Locating latest NSE Bhavcopy report (PRDDMMYY.zip)...");
            Console.WriteLine("[INFO] Starting NSE Bhavcopy report download...");

            byte[] zipBytes = null;
            string usedUrl = "";
            DateTime reportDate = DateTime.Today;

            using (var client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Add("Accept", "*/*");

                // Check dates starting from today and going back up to 7 days
                for (int d = 0; d < 7; d++)
                {
                    DateTime testDate = DateTime.Today.AddDays(-d);
                    string ddMMyy = testDate.ToString("ddMMyy");
                    string fileName = string.Format("PR{0}.zip", ddMMyy);
                    string primaryUrl = string.Format("https://nsearchives.nseindia.com/archives/equities/bhavcopy/pr/{0}", fileName);
                    string fallbackUrl = string.Format("https://archives.nseindia.com/archives/equities/bhavcopy/pr/{0}", fileName);

                    foreach (var url in new[] { primaryUrl, fallbackUrl })
                    {
                        try
                        {
                            statusCallback(string.Format("Checking Bhavcopy for {0:dd-MMM-yyyy}...", testDate));
                            var resp = await client.GetAsync(url);
                            if (resp.IsSuccessStatusCode)
                            {
                                zipBytes = await resp.Content.ReadAsByteArrayAsync();
                                if (zipBytes != null && zipBytes.Length > 1000)
                                {
                                    usedUrl = url;
                                    reportDate = testDate;
                                    Console.WriteLine(string.Format("[INFO] Successfully downloaded Bhavcopy zip from: {0} ({1:N0} bytes)", url, zipBytes.Length));
                                    break;
                                }
                            }
                        }
                        catch (Exception exDl)
                        {
                            Console.WriteLine(string.Format("[DEBUG] Bhavcopy URL check {0} error: {1}", url, exDl.Message));
                        }
                    }

                    if (zipBytes != null) break;
                }
            }

            if (zipBytes == null || zipBytes.Length == 0)
            {
                statusCallback("Failed to download NSE Bhavcopy zip. Trying local fallback if available...");
                string localZip = Path.Combine(GetAppBaseDirectory(), "PR_latest.zip");
                if (File.Exists(localZip))
                {
                    try
                    {
                        zipBytes = File.ReadAllBytes(localZip);
                        usedUrl = "local:" + localZip;
                    }
                    catch { }
                }
            }

            if (zipBytes == null || zipBytes.Length == 0)
            {
                statusCallback("Unable to obtain NSE Bhavcopy zip file.");
                return;
            }

            // Save copy locally for fast offline access
            try
            {
                string localZip = Path.Combine(GetAppBaseDirectory(), "PR_latest.zip");
                File.WriteAllBytes(localZip, zipBytes);
            }
            catch { }

            statusCallback(string.Format("Parsing Bhavcopy report files for {0:dd-MMM-yyyy}...", reportDate));

            var pdVolumeMap = new Dictionary<string, Tuple<double, double>>(StringComparer.OrdinalIgnoreCase);
            var etfDataMap = new Dictionary<string, Tuple<double, double>>(StringComparer.OrdinalIgnoreCase);
            var mcapRawList = new List<Tuple<string, double, double>>();

            using (var zipStream = new MemoryStream(zipBytes))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Read))
            {
                // 1. Process pd*.csv (price and traded volume for EQ)
                var pdEntry = archive.Entries.FirstOrDefault(e => e.Name.StartsWith("pd", StringComparison.OrdinalIgnoreCase) && e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
                if (pdEntry != null)
                {
                    using (var stream = pdEntry.Open())
                    using (var reader = new StreamReader(stream))
                    {
                        string headerLine = reader.ReadLine();
                        if (headerLine != null)
                        {
                            var headers = SplitCsvLine(headerLine);
                            int idxSymbol = -1, idxSeries = -1, idxClose = -1, idxVol = -1;
                            for (int i = 0; i < headers.Count; i++)
                            {
                                string h = headers[i].Trim().ToUpperInvariant();
                                if (h == "SYMBOL") idxSymbol = i;
                                else if (h == "SECURITY" && idxSymbol < 0) idxSymbol = i;
                                else if (h == "SERIES") idxSeries = i;
                                else if (h == "CLOSE_PRICE") idxClose = i;
                                else if (h == "NET_TRDQTY" || h == "TRDQTY" || h == "TOTAL_TRADED_QUANTITY") idxVol = i;
                            }

                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                if (string.IsNullOrWhiteSpace(line)) continue;
                                var parts = SplitCsvLine(line);
                                if (idxSymbol < 0 || parts.Count <= idxSymbol) continue;
                                string sym = parts[idxSymbol].Trim().ToUpperInvariant();
                                string series = (idxSeries >= 0 && parts.Count > idxSeries) ? parts[idxSeries].Trim().ToUpperInvariant() : "";
                                if (series != "EQ") continue;

                                double closeP = 0.0;
                                if (idxClose >= 0 && parts.Count > idxClose) double.TryParse(parts[idxClose].Trim(), out closeP);

                                double vol = 0.0;
                                if (idxVol >= 0 && parts.Count > idxVol) double.TryParse(parts[idxVol].Trim(), out vol);

                                pdVolumeMap[sym] = Tuple.Create(closeP, vol);
                            }
                        }
                    }
                }

                // 2. Process etf*.csv (ETF prices and volumes)
                var etfEntry = archive.Entries.FirstOrDefault(e => e.Name.StartsWith("etf", StringComparison.OrdinalIgnoreCase) && e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
                if (etfEntry != null)
                {
                    using (var stream = etfEntry.Open())
                    using (var reader = new StreamReader(stream))
                    {
                        string headerLine = reader.ReadLine();
                        if (headerLine != null)
                        {
                            var headers = SplitCsvLine(headerLine);
                            int idxSym = -1, idxClose = -1, idxVol = -1;
                            for (int i = 0; i < headers.Count; i++)
                            {
                                string h = headers[i].Trim().ToUpperInvariant();
                                if (h == "SYMBOL" || h == "SECURITY") idxSym = i;
                                else if (h == "CLOSE_PRICE" || h == "CLOSE" || h == "LAST_PRICE") idxClose = i;
                                else if (h == "NET_TRDQTY" || h == "TRDQTY" || h == "TOTAL_TRADED_QUANTITY" || h == "QTY") idxVol = i;
                            }

                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                if (string.IsNullOrWhiteSpace(line)) continue;
                                var parts = SplitCsvLine(line);
                                if (idxSym < 0 || parts.Count <= idxSym) continue;
                                string sym = parts[idxSym].Trim().ToUpperInvariant();
                                if (string.IsNullOrEmpty(sym) || sym == "SYMBOL") continue;

                                double closeP = 0.0;
                                if (idxClose >= 0 && parts.Count > idxClose) double.TryParse(parts[idxClose].Trim(), out closeP);

                                double vol = 0.0;
                                if (idxVol >= 0 && parts.Count > idxVol) double.TryParse(parts[idxVol].Trim(), out vol);

                                etfDataMap[sym] = Tuple.Create(closeP, vol);
                            }
                        }
                    }
                }

                // 3. Process mcap*.csv (official NSE Market Cap and Close Price)
                var mcapEntry = archive.Entries.FirstOrDefault(e => e.Name.StartsWith("mcap", StringComparison.OrdinalIgnoreCase) && e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
                if (mcapEntry != null)
                {
                    using (var stream = mcapEntry.Open())
                    using (var reader = new StreamReader(stream))
                    {
                        string headerLine = reader.ReadLine();
                        if (headerLine != null)
                        {
                            var headers = SplitCsvLine(headerLine);
                            int idxSym = -1, idxSeries = -1, idxMcap = -1, idxClose = -1;
                            for (int i = 0; i < headers.Count; i++)
                            {
                                string h = headers[i].Trim().ToUpperInvariant();
                                if (h == "SYMBOL") idxSym = i;
                                else if (h == "SERIES") idxSeries = i;
                                else if (h.Contains("MARKET CAP")) idxMcap = i;
                                else if (h.Contains("CLOSE PRICE")) idxClose = i;
                            }

                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                if (string.IsNullOrWhiteSpace(line)) continue;
                                var parts = SplitCsvLine(line);
                                if (idxSym < 0 || parts.Count <= idxSym) continue;

                                string sym = parts[idxSym].Trim().ToUpperInvariant();
                                if (string.IsNullOrEmpty(sym) || sym == "TOTAL" || sym == "LISTED" || sym == "PERMITTED" || sym == "SYMBOL") continue;

                                string series = (idxSeries >= 0 && parts.Count > idxSeries) ? parts[idxSeries].Trim().ToUpperInvariant() : "";
                                // Exclude empty series summary lines
                                if (string.IsNullOrEmpty(series)) continue;

                                double mcap = 0.0;
                                if (idxMcap >= 0 && parts.Count > idxMcap) double.TryParse(parts[idxMcap].Trim(), out mcap);

                                double closeP = 0.0;
                                if (idxClose >= 0 && parts.Count > idxClose) double.TryParse(parts[idxClose].Trim(), out closeP);

                                mcapRawList.Add(Tuple.Create(sym, mcap, closeP));
                            }
                        }
                    }
                }
            }

            if (mcapRawList.Count == 0)
            {
                statusCallback("No market cap records found inside Bhavcopy archive.");
                return;
            }

            statusCallback(string.Format("Assigning ranks and cap categories for {0} stocks...", mcapRawList.Count));

            // Sort descending by Market Cap
            var sortedStocks = mcapRawList.OrderByDescending(x => x.Item2).ToList();
            var stockItems = new List<BhavcopyStockItem>(sortedStocks.Count);

            for (int i = 0; i < sortedStocks.Count; i++)
            {
                var entry = sortedStocks[i];
                string sym = entry.Item1;
                double mcap = entry.Item2;
                double closePrice = entry.Item3;
                int rank = i + 1;

                double volume = 0.0;
                Tuple<double, double> pdInfo;
                if (pdVolumeMap.TryGetValue(sym, out pdInfo))
                {
                    volume = pdInfo.Item2;
                    if (closePrice <= 0 && pdInfo.Item1 > 0) closePrice = pdInfo.Item1;
                }

                // Cap Category based on official NSE Market Cap Rank:
                // Large Cap: 1 - 100
                // Mid Cap: 101 - 250
                // Small Cap: 251 - 500
                // Micro Cap: 501+
                string capCategory = "Micro Cap";
                if (rank <= 100) capCategory = "Large Cap";
                else if (rank <= 250) capCategory = "Mid Cap";
                else if (rank <= 500) capCategory = "Small Cap";

                stockItems.Add(new BhavcopyStockItem
                {
                    Symbol = sym,
                    ClosePrice = closePrice,
                    MarketCap = mcap,
                    Volume = volume,
                    Rank = rank,
                    CapCategory = capCategory
                });
            }

            statusCallback(string.Format("Saving {0} stock records to database...", stockItems.Count));
            DatabaseHelper.UpdateEquitiesFromBhavcopy(stockItems);

            if (etfDataMap.Count > 0)
            {
                statusCallback(string.Format("Updating {0} ETFs with latest Bhavcopy volumes...", etfDataMap.Count));
                DatabaseHelper.UpdateEtfsFromBhavcopy(etfDataMap);
            }

            DatabaseHelper.UpdateDownloadStatus("BHAVCOPY", "NSE Bhavcopy Report (PRDDMMYY.zip)", usedUrl, "Up to date", stockItems.Count);

            statusCallback(string.Format("Bhavcopy update complete! {0} stocks and {1} ETFs updated.", stockItems.Count, etfDataMap.Count));
            Console.WriteLine(string.Format("[INFO] Successfully updated {0} stocks and {1} ETFs from Bhavcopy {2:dd-MMM-yyyy}.", stockItems.Count, etfDataMap.Count, reportDate));
        }

        public static async Task UpdateMarketCapForEquitiesAsync(Action<string> statusCallback = null, bool force = false)
        {
            if (statusCallback == null) statusCallback = msg => { };

            // Check if already updated today
            if (!force)
            {
                var prevStatus = DatabaseHelper.GetDownloadStatus("MCAP");
                if (prevStatus != null && !string.IsNullOrEmpty(prevStatus.LastDownloadTime))
                {
                    DateTime lastTime;
                    if (DateTime.TryParse(prevStatus.LastDownloadTime, out lastTime))
                    {
                        if (lastTime.Date == DateTime.Today.Date && prevStatus.RecordCount > 0)
                        {
                            statusCallback(string.Format("Market Cap is already up-to-date today ({0} stocks).", prevStatus.RecordCount));
                            Console.WriteLine(string.Format("[INFO] Market Cap already updated today ({0:yyyy-MM-dd}). Skipping download.", lastTime));
                            return;
                        }
                    }
                }
            }

            var symbols = DatabaseHelper.GetAllEquitySymbols();
            if (symbols == null || symbols.Count == 0)
            {
                statusCallback("No equity symbols found in database to update market cap.");
                return;
            }

            statusCallback(string.Format("Initializing Yahoo Finance quote session for {0} stocks...", symbols.Count));
            Console.WriteLine(string.Format("[INFO] Starting Market Cap batch update for {0} stocks...", symbols.Count));

            var cookieContainer = new CookieContainer();
            var handler = new HttpClientHandler { CookieContainer = cookieContainer };

            using (var client = new HttpClient(handler))
            {
                client.Timeout = TimeSpan.FromSeconds(60);
                string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
                client.DefaultRequestHeaders.Add("User-Agent", userAgent);

                try
                {
                    await client.GetAsync("https://fc.yahoo.com");
                }
                catch { }

                string crumb = "";
                try
                {
                    var crumbResponse = await client.GetAsync("https://query1.finance.yahoo.com/v1/test/getcrumb");
                    if (crumbResponse.IsSuccessStatusCode)
                    {
                        crumb = (await crumbResponse.Content.ReadAsStringAsync()).Trim();
                    }
                }
                catch (Exception exCrumb)
                {
                    Console.WriteLine("[WARNING] Yahoo crumb error: " + exCrumb.Message);
                }

                // Batch symbols in chunks of 70
                int chunkSize = 70;
                var batches = new List<List<string>>();
                for (int i = 0; i < symbols.Count; i += chunkSize)
                {
                    batches.Add(symbols.Skip(i).Take(chunkSize).ToList());
                }

                var resultMap = new Dictionary<string, Tuple<double, double>>(StringComparer.OrdinalIgnoreCase);
                object lockObj = new object();
                int processedBatches = 0;
                int totalBatches = batches.Count;

                var semaphore = new System.Threading.SemaphoreSlim(4, 4);
                var tasks = batches.Select(async batch =>
                {
                    await semaphore.WaitAsync();
                    try
                    {
                        var yahooSymbols = batch.Select(s => s + ".NS").ToList();
                        string joined = string.Join(",", yahooSymbols);
                        string quoteUrl = "https://query1.finance.yahoo.com/v7/finance/quote?symbols=" + Uri.EscapeDataString(joined);
                        if (!string.IsNullOrEmpty(crumb))
                        {
                            quoteUrl += "&crumb=" + Uri.EscapeDataString(crumb);
                        }

                        // Try up to 2 times with backoff
                        bool success = false;
                        for (int attempt = 0; attempt < 2 && !success; attempt++)
                        {
                            try
                            {
                                if (attempt > 0) await Task.Delay(500);
                                var resp = await client.GetAsync(quoteUrl);
                                if (resp.IsSuccessStatusCode)
                                {
                                    string jsonStr = await resp.Content.ReadAsStringAsync();
                                    var jObj = JObject.Parse(jsonStr);
                                    var quoteResponse = jObj["quoteResponse"];
                                    if (quoteResponse != null)
                                    {
                                        var results = quoteResponse["result"] as JArray;
                                        if (results != null)
                                        {
                                            lock (lockObj)
                                            {
                                                foreach (var item in results)
                                                {
                                                    string yfSym = item["symbol"] != null ? item["symbol"].ToString() : "";
                                                    string cleanSym = yfSym.EndsWith(".NS", StringComparison.OrdinalIgnoreCase) 
                                                        ? yfSym.Substring(0, yfSym.Length - 3) 
                                                        : yfSym;

                                                    double price = item["regularMarketPrice"] != null ? Convert.ToDouble(item["regularMarketPrice"]) : 0.0;
                                                    double mcap = item["marketCap"] != null ? Convert.ToDouble(item["marketCap"]) : 0.0;

                                                    resultMap[cleanSym] = Tuple.Create(price, mcap);
                                                }
                                            }
                                        }
                                    }
                                    success = true;
                                }
                            }
                            catch { }
                        }
                    }
                    catch (Exception exBatch)
                    {
                        Console.WriteLine("[WARNING] Batch quote error: " + exBatch.Message);
                    }
                    finally
                    {
                        semaphore.Release();
                        System.Threading.Interlocked.Increment(ref processedBatches);
                        statusCallback(string.Format("Updating Market Caps... ({0}/{1} batches, {2} quotes received)", processedBatches, totalBatches, resultMap.Count));
                    }
                }).ToList();

                await Task.WhenAll(tasks);

                statusCallback(string.Format("Saving {0} market cap records and ranking stocks...", resultMap.Count));
                DatabaseHelper.UpdateEquitiesMarketCap(resultMap);

                string mcapSourceUrl = "https://query1.finance.yahoo.com/v7/finance/quote";
                DatabaseHelper.UpdateDownloadStatus("MCAP", "Stock Market Capitalization (Yahoo Finance)", mcapSourceUrl, "Up to date", resultMap.Count);

                statusCallback(string.Format("Successfully updated Market Cap for {0} stocks.", resultMap.Count));
                Console.WriteLine(string.Format("[INFO] Successfully updated Market Cap for {0} stocks.", resultMap.Count));
            }
        }

        private static List<EquityMasterItem> ParseEquityMasterCsv(string csvContent)
        {
            var list = new List<EquityMasterItem>();
            if (string.IsNullOrWhiteSpace(csvContent)) return list;

            using (var reader = new StringReader(csvContent))
            {
                string headerLine = reader.ReadLine();
                if (headerLine == null) return list;

                var headers = SplitCsvLine(headerLine);
                int idxSymbol = -1;
                int idxName = -1;
                int idxSeries = -1;
                int idxListingDate = -1;
                int idxIsin = -1;
                int idxFaceValue = -1;

                for (int i = 0; i < headers.Count; i++)
                {
                    string h = headers[i].Trim().ToLower();
                    if (h == "symbol") idxSymbol = i;
                    else if (h.Contains("name of company") || h == "company name" || h == "name") idxName = i;
                    else if (h == "series") idxSeries = i;
                    else if (h.Contains("date of listing") || h == "listing date") idxListingDate = i;
                    else if (h.Contains("isin")) idxIsin = i;
                    else if (h.Contains("face value")) idxFaceValue = i;
                }

                if (idxSymbol == -1) idxSymbol = 0;
                if (idxName == -1) idxName = 1;
                if (idxSeries == -1) idxSeries = 2;

                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var parts = SplitCsvLine(line);
                    if (parts.Count <= Math.Max(idxSymbol, Math.Max(idxName, idxSeries))) continue;

                    string symbol = parts[idxSymbol].Trim().ToUpperInvariant();
                    if (string.IsNullOrEmpty(symbol) || string.Equals(symbol, "SYMBOL", StringComparison.OrdinalIgnoreCase)) continue;

                    string series = parts[idxSeries].Trim().ToUpperInvariant();
                    // Keep EQ series stocks (standard equities segment)
                    if (!string.Equals(series, "EQ", StringComparison.OrdinalIgnoreCase)) continue;

                    string companyName = (idxName >= 0 && parts.Count > idxName) ? parts[idxName].Trim() : "";
                    string listingDate = (idxListingDate >= 0 && parts.Count > idxListingDate) ? parts[idxListingDate].Trim() : "";
                    if (!string.IsNullOrEmpty(listingDate))
                    {
                        DateTime dt;
                        if (DateTime.TryParse(listingDate, out dt))
                        {
                            listingDate = dt.ToString("yyyy-MM-dd");
                        }
                    }
                    string isin = (idxIsin >= 0 && parts.Count > idxIsin) ? parts[idxIsin].Trim() : "";
                    double faceValue = 0.0;
                    if (idxFaceValue >= 0 && parts.Count > idxFaceValue)
                    {
                        double.TryParse(parts[idxFaceValue].Trim(), out faceValue);
                    }

                    list.Add(new EquityMasterItem
                    {
                        Symbol = symbol,
                        CompanyName = companyName,
                        Series = series,
                        ListingDate = listingDate,
                        Isin = isin,
                        FaceValue = faceValue
                    });
                }
            }
            return list;
        }

        private static List<Etf> ParseEtfJsonFromNseIn(string jsonStr)
        {
            var list = new List<Etf>();
            if (string.IsNullOrWhiteSpace(jsonStr)) return list;

            try
            {
                var jsonObj = JObject.Parse(jsonStr);
                var dataObj = jsonObj["data"] as JObject;
                var items = dataObj != null ? dataObj["data"] as JArray : null;
                if (items == null)
                {
                    items = jsonObj["data"] as JArray;
                }

                if (items != null)
                {
                    foreach (var token in items)
                    {
                        var item = token as JObject;
                        if (item == null) continue;

                        string symbol = item["symbol"] != null ? item["symbol"].ToString().Trim().ToUpperInvariant() : "";
                        if (string.IsNullOrEmpty(symbol)) continue;

                        string companyName = item["companyName"] != null ? item["companyName"].ToString().Trim() : "";
                        string assets = item["assets"] != null ? item["assets"].ToString().Trim() : "";
                        string mainCategory = item["mainCatagory"] != null ? item["mainCatagory"].ToString().Trim() : "";
                        string subCategory = item["subCatagory"] != null ? item["subCatagory"].ToString().Trim() : "";

                        if (string.IsNullOrEmpty(subCategory)) subCategory = mainCategory;
                        if (string.IsNullOrEmpty(subCategory)) subCategory = assets;
                        if (string.IsNullOrEmpty(mainCategory)) mainCategory = "ETF";

                        double volume = 0.0;
                        if (item["totalTradedVolume"] != null)
                        {
                            double.TryParse(item["totalTradedVolume"].ToString(), out volume);
                        }

                        double lastPrice = 0.0;
                        if (item["lastPrice"] != null)
                        {
                            double.TryParse(item["lastPrice"].ToString(), out lastPrice);
                        }

                        list.Add(new Etf
                        {
                            Symbol = symbol,
                            SecurityName = string.IsNullOrEmpty(companyName) ? assets : companyName,
                            Underlying = assets,
                            Category = mainCategory,
                            SubCategory = subCategory,
                            Volume = volume,
                            LastPrice = lastPrice,
                            IsYahooAccessible = true
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to parse ETF JSON: " + ex.Message);
            }

            return list;
        }

        private static void SaveEtfsToCsv(List<Etf> etfs, string filePath)
        {
            if (etfs == null || etfs.Count == 0) return;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("SYMBOL,UNDERLYING ASSET,CATEGORY,SUB-CATEGORY,LTP,VOLUME");
            foreach (var e in etfs)
            {
                sb.AppendLine(string.Format("\"{0}\",\"{1}\",\"{2}\",\"{3}\",{4},{5}",
                    e.Symbol.Replace("\"", "\"\""),
                    (e.Underlying ?? "").Replace("\"", "\"\""),
                    (e.Category ?? "").Replace("\"", "\"\""),
                    (e.SubCategory ?? "").Replace("\"", "\"\""),
                    e.LastPrice,
                    e.Volume));
            }
            File.WriteAllText(filePath, sb.ToString(), System.Text.Encoding.UTF8);
        }

        public static async Task VerifyYahooFinanceAccessibilityAsync(List<Etf> etfs, Action<string> statusCallback = null)
        {
            if (etfs == null || etfs.Count == 0) return;

            // Group by normalized sub-category
            var grouped = new Dictionary<string, List<Etf>>(StringComparer.OrdinalIgnoreCase);
            foreach (var etf in etfs)
            {
                string key = etf.SubCategory;
                if (string.IsNullOrWhiteSpace(key)) key = etf.Underlying;
                if (string.IsNullOrWhiteSpace(key)) key = etf.Category;
                if (string.IsNullOrWhiteSpace(key)) key = "OTHER";
                key = key.Trim();

                List<Etf> groupList;
                if (!grouped.TryGetValue(key, out groupList))
                {
                    groupList = new List<Etf>();
                    grouped[key] = groupList;
                }
                groupList.Add(etf);
            }

            // Within each group, sort by volume descending
            foreach (var kvp in grouped)
            {
                kvp.Value.Sort((a, b) => b.Volume.CompareTo(a.Volume));
            }

            // Test candidates in parallel
            var semaphore = new System.Threading.SemaphoreSlim(15, 15);
            var tasks = new List<Task>();

            foreach (var kvp in grouped)
            {
                var candidateList = kvp.Value;
                tasks.Add(Task.Run(async () =>
                {
                    await semaphore.WaitAsync();
                    try
                    {
                        bool found = false;
                        for (int i = 0; i < candidateList.Count; i++)
                        {
                            var candidate = candidateList[i];
                            bool ok = await IsYahooFinanceAccessibleAsync(candidate.Symbol);
                            if (ok)
                            {
                                candidate.IsYahooAccessible = true;
                                found = true;
                                break;
                            }
                            else
                            {
                                candidate.IsYahooAccessible = false;
                            }
                        }

                        if (!found && candidateList.Count > 0)
                        {
                            candidateList[0].IsYahooAccessible = true;
                        }
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }));
            }

            await Task.WhenAll(tasks);
            if (statusCallback != null)
            {
                statusCallback(string.Format("Verified Yahoo Finance accessibility for {0} ETF sub-categories.", grouped.Count));
            }
        }

        public static async Task<bool> IsYahooFinanceAccessibleAsync(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return false;
            try
            {
                string yfSymbol = symbol.Trim().ToUpperInvariant();
                if (!yfSymbol.EndsWith(".NS") && !yfSymbol.Contains(".") && !yfSymbol.StartsWith("^") && !yfSymbol.Contains("=") && !yfSymbol.Contains("-"))
                {
                    yfSymbol += ".NS";
                }
                string url = string.Format("https://query1.finance.yahoo.com/v8/finance/chart/{0}?interval=1d&range=5d", Uri.EscapeDataString(yfSymbol));
                using (var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5)))
                {
                    var resp = await YahooHttpClient.GetAsync(url, cts.Token);
                    if (!resp.IsSuccessStatusCode) return false;
                    string s = await resp.Content.ReadAsStringAsync();
                    var j = JObject.Parse(s);
                    var res = j["chart"] != null ? j["chart"]["result"] as JArray : null;
                    if (res != null && res.Count > 0 && res[0]["timestamp"] != null)
                    {
                        var ts = res[0]["timestamp"] as JArray;
                        return ts != null && ts.Count > 0;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static List<Etf> ParseEtfCsv(string csvContent)
        {
            var list = new List<Etf>();
            if (string.IsNullOrWhiteSpace(csvContent)) return list;

            using (var reader = new StringReader(csvContent))
            {
                string headerLine = reader.ReadLine();
                if (headerLine == null) return list;

                var headers = SplitCsvLine(headerLine);
                int idxSymbol = -1;
                int idxName = -1;
                int idxUnderlying = -1;
                int idxCategory = -1;
                int idxSubCategory = -1;
                int idxVolume = -1;
                int idxLtp = -1;

                for (int i = 0; i < headers.Count; i++)
                {
                    string h = headers[i].Trim().ToLower();
                    if (h == "symbol") idxSymbol = i;
                    else if (h == "securityname" || h == "security name" || h == "company name" || h == "companyname") idxName = i;
                    else if (h == "underlying" || h == "underlying asset") idxUnderlying = i;
                    else if (h == "category" || h == "main category" || h == "maincatagory") idxCategory = i;
                    else if (h == "sub-category" || h == "sub category" || h == "subcatagory" || h == "subcategory") idxSubCategory = i;
                    else if (h == "volume" || h == "total traded volume" || h == "totaltradedvolume") idxVolume = i;
                    else if (h == "ltp" || h == "last price" || h == "lastprice") idxLtp = i;
                }

                if (idxSymbol == -1) idxSymbol = 0;

                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    var parts = SplitCsvLine(line);
                    if (parts.Count <= idxSymbol) continue;

                    string symbol = parts[idxSymbol].Trim().ToUpper();
                    if (string.IsNullOrEmpty(symbol) || string.Equals(symbol, "SYMBOL", StringComparison.OrdinalIgnoreCase)) continue;

                    string underlying = (idxUnderlying >= 0 && parts.Count > idxUnderlying) ? parts[idxUnderlying].Trim() : "";
                    string securityName = (idxName >= 0 && parts.Count > idxName) ? parts[idxName].Trim() : "";
                    string category = (idxCategory >= 0 && parts.Count > idxCategory) ? parts[idxCategory].Trim() : "";
                    string subCategory = (idxSubCategory >= 0 && parts.Count > idxSubCategory) ? parts[idxSubCategory].Trim() : "";
                    
                    double volume = 0;
                    if (idxVolume >= 0 && parts.Count > idxVolume)
                    {
                        double.TryParse(parts[idxVolume].Replace(",", "").Trim(), out volume);
                    }

                    double ltp = 0;
                    if (idxLtp >= 0 && parts.Count > idxLtp)
                    {
                        double.TryParse(parts[idxLtp].Replace(",", "").Trim(), out ltp);
                    }

                    if (string.IsNullOrEmpty(securityName)) securityName = underlying;
                    if (string.IsNullOrEmpty(underlying)) underlying = securityName;
                    if (string.IsNullOrEmpty(subCategory)) subCategory = category;
                    if (string.IsNullOrEmpty(subCategory)) subCategory = underlying;
                    if (string.IsNullOrEmpty(category)) category = "ETF";

                    list.Add(new Etf
                    {
                        Symbol = symbol,
                        SecurityName = securityName,
                        Underlying = underlying,
                        Category = category,
                        SubCategory = subCategory,
                        Volume = volume,
                        LastPrice = ltp,
                        IsYahooAccessible = true
                    });
                }
            }
            return list;
        }

        private static List<string> SplitCsvLine(string line)
        {
            var fields = new List<string>();
            bool inQuotes = false;
            var currentField = new System.Text.StringBuilder();

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                }
                else if (c == ',' && !inQuotes)
                {
                    fields.Add(currentField.ToString().Trim(' ', '"'));
                    currentField.Clear();
                }
                else
                {
                    currentField.Append(c);
                }
            }
            fields.Add(currentField.ToString().Trim(' ', '"'));
            return fields;
        }

        public static async Task<List<Candle>> DownloadNseEtfHistoricalDataAsync(string symbol, Action<string> statusCallback = null)
        {
            if (statusCallback == null) statusCallback = msg => {};
            
            statusCallback(string.Format("Downloading historical data for {0} from NSE...", symbol));
            
            string fromDateStr = DateTime.Today.AddYears(-5).ToString("dd-MM-yyyy");
            string toDateStr = DateTime.Today.ToString("dd-MM-yyyy");
            
            string apiUrl = string.Format(
                "https://www.nseindia.com/api/historicalOR/generateSecurityWiseHistoricalData?from={0}&to={1}&symbol={2}&type=priceVolumeDeliverable&series=ALL&csv=true",
                fromDateStr, toDateStr, Uri.EscapeDataString(symbol)
            );
            
            try
            {
                statusCallback("Warming up session cookies...");
                await EnsureSessionWarmedUpAsync();
                
                statusCallback("Fetching CSV data from NSE...");
                var response = await SharedHttpClient.GetAsync(apiUrl);
                if (!response.IsSuccessStatusCode)
                {
                    throw new Exception("NSE historical API returned status: " + response.StatusCode);
                }
                
                string csvText = await response.Content.ReadAsStringAsync();
                var lines = csvText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                
                var candles = new List<Candle>();
                
                for (int i = 1; i < lines.Length; i++)
                {
                    var line = lines[i];
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    
                    var fields = SplitCsvLine(line);
                    if (fields.Count < 11) continue;
                    
                    string dateStr = fields[2];
                    DateTime dt;
                    if (!DateTime.TryParseExact(dateStr, "dd-MMM-yyyy", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out dt))
                    {
                        continue;
                    }
                    
                    double open = double.Parse(fields[4].Replace(",", ""));
                    double high = double.Parse(fields[5].Replace(",", ""));
                    double low = double.Parse(fields[6].Replace(",", ""));
                    double close = double.Parse(fields[8].Replace(",", ""));
                    
                    int volume = 0;
                    int.TryParse(fields[10].Replace(",", ""), out volume);
                    
                    candles.Add(new Candle
                    {
                        Date = dt,
                        Timestamp = (long)(dt.ToUniversalTime() - new DateTime(1970, 1, 1)).TotalSeconds,
                        Open = open,
                        High = high,
                        Low = low,
                        Close = close,
                        Volume = volume
                    });
                }
                
                candles.Sort((a, b) => a.Date.CompareTo(b.Date));
                statusCallback(string.Format("Successfully downloaded {0} candles.", candles.Count));
                return candles;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Download NSE ETF historical data failed: " + ex.Message);
                throw;
            }
        }

        public static async Task DownloadAllEtfsHistoricalDataAsync(List<string> symbols, Action<string, double> progressCallback, System.Threading.CancellationToken cancellationToken)
        {
            try
            {
                progressCallback("Initializing NSE session cookies...", 0);
                await EnsureSessionWarmedUpAsync();

                string fromDateStr = DateTime.Today.AddYears(-5).ToString("dd-MM-yyyy");
                string toDateStr = DateTime.Today.ToString("dd-MM-yyyy");

                int successCount = 0;
                int failCount = 0;

                for (int i = 0; i < symbols.Count; i++)
                {
                    if (cancellationToken.IsCancellationRequested) break;

                    string symbol = symbols[i];
                    double progressPct = (double)(i + 1) / symbols.Count * 100;
                    progressCallback(string.Format("Downloading {0} ({1}/{2})...", symbol, i + 1, symbols.Count), progressPct);

                    try
                    {
                        string apiUrl = string.Format(
                            "https://www.nseindia.com/api/historicalOR/generateSecurityWiseHistoricalData?from={0}&to={1}&symbol={2}&type=priceVolumeDeliverable&series=ALL&csv=true",
                            fromDateStr, toDateStr, Uri.EscapeDataString(symbol)
                        );

                        var response = await SharedHttpClient.GetAsync(apiUrl);
                        if (!response.IsSuccessStatusCode)
                        {
                            throw new Exception("HTTP status " + response.StatusCode);
                        }

                        string csvText = await response.Content.ReadAsStringAsync();
                        var lines = csvText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        var candles = new List<Candle>();

                        for (int j = 1; j < lines.Length; j++)
                        {
                            var line = lines[j];
                            if (string.IsNullOrWhiteSpace(line)) continue;

                            var fields = SplitCsvLine(line);
                            if (fields.Count < 11) continue;

                            string dateStr = fields[2];
                            DateTime dt;
                            if (!DateTime.TryParseExact(dateStr, "dd-MMM-yyyy", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out dt))
                            {
                                continue;
                            }

                            double open = double.Parse(fields[4].Replace(",", ""));
                            double high = double.Parse(fields[5].Replace(",", ""));
                            double low = double.Parse(fields[6].Replace(",", ""));
                            double close = double.Parse(fields[8].Replace(",", ""));

                            int volume = 0;
                            int.TryParse(fields[10].Replace(",", ""), out volume);

                            candles.Add(new Candle
                            {
                                Date = dt,
                                Timestamp = (long)(dt.ToUniversalTime() - new DateTime(1970, 1, 1)).TotalSeconds,
                                Open = open,
                                High = high,
                                Low = low,
                                Close = close,
                                Volume = volume
                            });
                        }

                        candles.Sort((a, b) => a.Date.CompareTo(b.Date));
                        if (candles.Count > 0)
                        {
                            DatabaseHelper.SaveEtfCandles(symbol, candles);
                            successCount++;
                        }
                        else
                        {
                            failCount++;
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(string.Format("[WARNING] Failed to download ETF {0}: {1}", symbol, ex.Message));
                        failCount++;
                    }

                    // Polite delay to avoid rate limit
                    await Task.Delay(1000, cancellationToken);
                }

                progressCallback(string.Format("Download complete. Success: {0}, Failed: {1}.", successCount, failCount), 100);
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Download all ETFs failed: " + ex.Message);
                throw;
            }
        }

        public static async Task<List<Candle>> DownloadNseEtfHistoricalDataIncrementalAsync(string symbol, string fromDateStr, string toDateStr)
        {
            string apiUrl = string.Format(
                "https://www.nseindia.com/api/historicalOR/generateSecurityWiseHistoricalData?from={0}&to={1}&symbol={2}&type=priceVolumeDeliverable&series=ALL&csv=true",
                fromDateStr, toDateStr, Uri.EscapeDataString(symbol)
            );
            
            try
            {
                await EnsureSessionWarmedUpAsync();
                
                var response = await SharedHttpClient.GetAsync(apiUrl);
                if (!response.IsSuccessStatusCode) return new List<Candle>();
                
                string csvText = await response.Content.ReadAsStringAsync();
                var lines = csvText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var candles = new List<Candle>();
                
                for (int i = 1; i < lines.Length; i++)
                {
                    var line = lines[i];
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    
                    var fields = SplitCsvLine(line);
                    if (fields.Count < 11) continue;
                    
                    string dateStr = fields[2];
                    DateTime dt;
                    if (!DateTime.TryParseExact(dateStr, "dd-MMM-yyyy", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out dt))
                    {
                        continue;
                    }
                    
                    double open = double.Parse(fields[4].Replace(",", ""));
                    double high = double.Parse(fields[5].Replace(",", ""));
                    double low = double.Parse(fields[6].Replace(",", ""));
                    double close = double.Parse(fields[8].Replace(",", ""));
                    
                    int volume = 0;
                    int.TryParse(fields[10].Replace(",", ""), out volume);
                    
                    candles.Add(new Candle
                    {
                        Date = dt,
                        Timestamp = (long)(dt.ToUniversalTime() - new DateTime(1970, 1, 1)).TotalSeconds,
                        Open = open,
                        High = high,
                        Low = low,
                        Close = close,
                        Volume = volume
                    });
                }
                
                candles.Sort((a, b) => a.Date.CompareTo(b.Date));
                return candles;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Download NSE ETF incremental historical data failed: " + ex.Message);
                return new List<Candle>();
            }
        }
    }
}
