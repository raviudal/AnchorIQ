using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;

namespace EquityAvwapApp
{
    public class GlobalMacroInstrument
    {
        public int Id { get; set; }
        public string Symbol { get; set; }
        public string Name { get; set; }
        public string YahooTicker { get; set; }
        public string Category { get; set; }
        public int DisplayOrder { get; set; }
        public bool IsActive { get; set; }
    }

    public class IndexInfo
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public string Symbol { get; set; }
        public string CsvUrl { get; set; }
        public string Category { get; set; }
        public string LastUpdated { get; set; }
    }

    public static class DatabaseHelper
    {
        private static readonly string DbPath;
        private static readonly string ConnectionString;
        private static readonly object LockObj = new object();

        static DatabaseHelper()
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

            DbPath = Path.Combine(baseDir, "screener_cache.db");
            ConnectionString = string.Format("Data Source={0};Version=3;FailIfMissing=False;", DbPath);
            InitializeDatabase();
        }

        public static SQLiteConnection GetConnection()
        {
            return new SQLiteConnection(ConnectionString);
        }

        public static string GetDbFilePath()
        {
            return DbPath;
        }

        private static void InitializeDatabase()
        {
            lock (LockObj)
            {
                try
                {
                    using (var conn = new SQLiteConnection(ConnectionString))
                    {
                        conn.Open();

                        // Enable WAL mode for high concurrency
                        using (var cmd = new SQLiteCommand("PRAGMA journal_mode=WAL;", conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create indices table
                        string createIndicesTable = @"
                            CREATE TABLE IF NOT EXISTS indices (
                                id INTEGER PRIMARY KEY AUTOINCREMENT,
                                name TEXT UNIQUE,
                                symbol TEXT,
                                csv_url TEXT,
                                category TEXT,
                                last_updated TEXT
                            );";
                        using (var cmd = new SQLiteCommand(createIndicesTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Try to add category column if indices table already exists but has no category column
                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE indices ADD COLUMN category TEXT;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                            Console.WriteLine("[INFO] SQLite Schema migration successful: 'category' column added.");
                        }
                        catch { /* Column already exists */ }

                        // Create constituents table
                        string createConstituentsTable = @"
                            CREATE TABLE IF NOT EXISTS index_constituents (
                                index_id INTEGER,
                                symbol TEXT,
                                company_name TEXT,
                                PRIMARY KEY (index_id, symbol),
                                FOREIGN KEY (index_id) REFERENCES indices(id) ON DELETE CASCADE
                            );";
                        using (var cmd = new SQLiteCommand(createConstituentsTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create cache metadata table
                        string createMetadataTable = @"
                            CREATE TABLE IF NOT EXISTS cache_metadata (
                                key TEXT PRIMARY KEY,
                                value TEXT,
                                last_updated TEXT
                            );";
                        using (var cmd = new SQLiteCommand(createMetadataTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create chart settings table (persists tool settings, properties, favorites)
                        string createChartSettingsTable = @"
                            CREATE TABLE IF NOT EXISTS chart_settings (
                                key TEXT PRIMARY KEY,
                                value TEXT,
                                updated_at TEXT
                            );";
                        using (var cmd = new SQLiteCommand(createChartSettingsTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create chart layout state table (persists full chart layout and all drawings across sessions)
                        string createChartStateTable = @"
                            CREATE TABLE IF NOT EXISTS chart_state (
                                id INTEGER PRIMARY KEY,
                                state_json TEXT,
                                updated_at TEXT
                            );";
                        using (var cmd = new SQLiteCommand(createChartStateTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create stock drawings table (persists drawings specifically per stock symbol)
                        string createStockDrawingsTable = @"
                            CREATE TABLE IF NOT EXISTS stock_drawings (
                                symbol TEXT PRIMARY KEY,
                                drawings_json TEXT,
                                updated_at TEXT
                            );";
                        using (var cmd = new SQLiteCommand(createStockDrawingsTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create daily candles table
                        string createDailyCandlesTable = @"
                            CREATE TABLE IF NOT EXISTS daily_candles (
                                symbol TEXT NOT NULL,
                                date TEXT NOT NULL,
                                open REAL NOT NULL,
                                high REAL NOT NULL,
                                low REAL NOT NULL,
                                close REAL NOT NULL,
                                volume INTEGER NOT NULL,
                                PRIMARY KEY (symbol, date)
                            );";
                        using (var cmd = new SQLiteCommand(createDailyCandlesTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create index for fast symbol searches
                        string createSymbolIndex = "CREATE INDEX IF NOT EXISTS idx_daily_candles_symbol ON daily_candles(symbol);";
                        using (var cmd = new SQLiteCommand(createSymbolIndex, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create trades table
                        string createTradesTable = @"
                            CREATE TABLE IF NOT EXISTS trades (
                                id INTEGER PRIMARY KEY AUTOINCREMENT,
                                timestamp TEXT,
                                stock TEXT,
                                type TEXT,
                                quantity INTEGER,
                                price REAL,
                                total_value REAL,
                                status TEXT DEFAULT 'OPEN',
                                exit_price REAL,
                                exit_timestamp TEXT,
                                realized_pnl REAL,
                                is_entry INTEGER DEFAULT 1,
                                parent_trade_id INTEGER,
                                brokerage REAL DEFAULT 0,
                                other_charges REAL DEFAULT 0,
                                stoploss REAL,
                                tf TEXT,
                                note TEXT,
                                stt REAL DEFAULT 0,
                                gst REAL DEFAULT 0,
                                exchange_fees REAL DEFAULT 0,
                                sebi REAL DEFAULT 0,
                                stamp_duty REAL DEFAULT 0,
                                target REAL,
                                account TEXT DEFAULT 'Main'
                            );";
                        using (var cmd = new SQLiteCommand(createTradesTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create etfs table
                        string createEtfsTable = @"
                            CREATE TABLE IF NOT EXISTS etfs (
                                symbol TEXT PRIMARY KEY,
                                security_name TEXT,
                                underlying TEXT,
                                category TEXT,
                                sub_category TEXT,
                                volume REAL DEFAULT 0,
                                last_price REAL DEFAULT 0,
                                is_yahoo_accessible INTEGER DEFAULT 1
                            );";
                        using (var cmd = new SQLiteCommand(createEtfsTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Safely migrate existing etfs table columns if needed
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE etfs ADD COLUMN category TEXT;", conn)) cmd.ExecuteNonQuery(); } catch { }
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE etfs ADD COLUMN sub_category TEXT;", conn)) cmd.ExecuteNonQuery(); } catch { }
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE etfs ADD COLUMN volume REAL DEFAULT 0;", conn)) cmd.ExecuteNonQuery(); } catch { }
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE etfs ADD COLUMN last_price REAL DEFAULT 0;", conn)) cmd.ExecuteNonQuery(); } catch { }
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE etfs ADD COLUMN is_yahoo_accessible INTEGER DEFAULT 1;", conn)) cmd.ExecuteNonQuery(); } catch { }

                        // Create etf_candles table
                        string createEtfCandlesTable = @"
                            CREATE TABLE IF NOT EXISTS etf_candles (
                                symbol TEXT NOT NULL,
                                date TEXT NOT NULL,
                                open REAL NOT NULL,
                                high REAL NOT NULL,
                                low REAL NOT NULL,
                                close REAL NOT NULL,
                                volume INTEGER NOT NULL,
                                PRIMARY KEY (symbol, date)
                            );";
                        using (var cmd = new SQLiteCommand(createEtfCandlesTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create index for fast ETF symbol searches
                        string createEtfSymbolIndex = "CREATE INDEX IF NOT EXISTS idx_etf_candles_symbol ON etf_candles(symbol);";
                        using (var cmd = new SQLiteCommand(createEtfSymbolIndex, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create full_history_symbols table to track symbols that have full IPO history synced
                        string createFullHistoryTable = @"
                            CREATE TABLE IF NOT EXISTS full_history_symbols (
                                symbol TEXT PRIMARY KEY,
                                synced_at TEXT
                            );";
                        using (var cmd = new SQLiteCommand(createFullHistoryTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create equities_master table for all NSE EQ segment stocks
                        string createEquitiesMasterTable = @"
                            CREATE TABLE IF NOT EXISTS equities_master (
                                symbol TEXT PRIMARY KEY,
                                company_name TEXT,
                                series TEXT,
                                listing_date TEXT,
                                isin TEXT,
                                face_value REAL
                            );
                            CREATE INDEX IF NOT EXISTS idx_equities_symbol ON equities_master(symbol);
                            CREATE INDEX IF NOT EXISTS idx_equities_name ON equities_master(company_name);";
                        using (var cmd = new SQLiteCommand(createEquitiesMasterTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create FTS virtual table for fast full-text searching
                        try
                        {
                            using (var cmd = new SQLiteCommand("CREATE VIRTUAL TABLE IF NOT EXISTS equities_fts USING fts4(symbol, company_name);", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        }
                        catch { }

                        // Create download_tracker table to keep track of daily downloaded/cached files
                        string createDownloadTrackerTable = @"
                            CREATE TABLE IF NOT EXISTS download_tracker (
                                resource_key TEXT PRIMARY KEY,
                                resource_name TEXT,
                                source_url TEXT,
                                status TEXT,
                                last_download_time TEXT,
                                record_count INTEGER
                            );";
                        using (var cmd = new SQLiteCommand(createDownloadTrackerTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Safe column migrations for market cap and user category
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE equities_master ADD COLUMN market_cap REAL DEFAULT 0;", conn)) cmd.ExecuteNonQuery(); } catch { }
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE equities_master ADD COLUMN mcap_category TEXT;", conn)) cmd.ExecuteNonQuery(); } catch { }
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE equities_master ADD COLUMN mcap_rank INTEGER DEFAULT 0;", conn)) cmd.ExecuteNonQuery(); } catch { }
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE equities_master ADD COLUMN current_price REAL DEFAULT 0;", conn)) cmd.ExecuteNonQuery(); } catch { }
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE equities_master ADD COLUMN volume REAL DEFAULT 0;", conn)) cmd.ExecuteNonQuery(); } catch { }
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE equities_master ADD COLUMN last_mcap_update TEXT;", conn)) cmd.ExecuteNonQuery(); } catch { }
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE equities_master ADD COLUMN user_category TEXT;", conn)) cmd.ExecuteNonQuery(); } catch { }
                        try { using (var cmd = new SQLiteCommand("ALTER TABLE etfs ADD COLUMN user_category TEXT;", conn)) cmd.ExecuteNonQuery(); } catch { }

                        // Migrate any existing dd-MMM-yyyy listing dates to sortable yyyy-MM-dd
                        try
                        {
                            using (var selCmd = new SQLiteCommand("SELECT symbol, listing_date FROM equities_master WHERE listing_date LIKE '%-%-%';", conn))
                            using (var reader = selCmd.ExecuteReader())
                            {
                                var dateUpdates = new List<Tuple<string, string>>();
                                while (reader.Read())
                                {
                                    string sym = reader["symbol"].ToString();
                                    string ld = reader["listing_date"] != null ? reader["listing_date"].ToString() : "";
                                    DateTime dt;
                                    if (DateTime.TryParse(ld, out dt))
                                    {
                                        string sortable = dt.ToString("yyyy-MM-dd");
                                        if (sortable != ld)
                                        {
                                            dateUpdates.Add(Tuple.Create(sym, sortable));
                                        }
                                    }
                                }
                                reader.Close();
                                if (dateUpdates.Count > 0)
                                {
                                    using (var trans = conn.BeginTransaction())
                                    {
                                        using (var upCmd = new SQLiteCommand("UPDATE equities_master SET listing_date = @ld WHERE symbol = @sym;", conn, trans))
                                        {
                                            upCmd.Parameters.Add("@ld", System.Data.DbType.String);
                                            upCmd.Parameters.Add("@sym", System.Data.DbType.String);
                                            foreach (var pair in dateUpdates)
                                            {
                                                upCmd.Parameters["@ld"].Value = pair.Item2;
                                                upCmd.Parameters["@sym"].Value = pair.Item1;
                                                upCmd.ExecuteNonQuery();
                                            }
                                        }
                                        trans.Commit();
                                    }
                                }
                            }
                        }
                        catch { }

                        // Migrations to add columns to existing trades table
                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN status TEXT DEFAULT 'OPEN';", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN exit_price REAL;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN exit_timestamp TEXT;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN realized_pnl REAL;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN is_entry INTEGER DEFAULT 1;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN parent_trade_id INTEGER;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN brokerage REAL DEFAULT 0;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN other_charges REAL DEFAULT 0;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN stoploss REAL;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN tf TEXT;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN note TEXT;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN stt REAL DEFAULT 0;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN gst REAL DEFAULT 0;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN exchange_fees REAL DEFAULT 0;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN sebi REAL DEFAULT 0;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN stamp_duty REAL DEFAULT 0;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN account TEXT DEFAULT 'Main';", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        try
                        {
                            using (var cmd = new SQLiteCommand("ALTER TABLE trades ADD COLUMN target REAL;", conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        // Tag existing exit trades in the database as is_entry = 0 based on matching exit timestamp
                        try
                        {
                            string updateExitsQuery = @"
                                UPDATE trades 
                                SET is_entry = 0 
                                WHERE timestamp IN (SELECT exit_timestamp FROM trades WHERE exit_timestamp IS NOT NULL);";
                            using (var cmd = new SQLiteCommand(updateExitsQuery, conn))
                            {
                                cmd.ExecuteNonQuery();
                            }
                        } catch { }

                        // Clean up invalid indices or constituents
                        using (var cmd = new SQLiteCommand("DELETE FROM indices WHERE name = 'INDIA VIX' OR symbol = 'INDIA VIX';", conn))
                        {
                            cmd.ExecuteNonQuery();
                        }
                        using (var cmd = new SQLiteCommand("DELETE FROM index_constituents WHERE symbol = '400';", conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Create global_macro_instruments table
                        string createMacroTable = @"
                            CREATE TABLE IF NOT EXISTS global_macro_instruments (
                                id INTEGER PRIMARY KEY AUTOINCREMENT,
                                symbol TEXT UNIQUE NOT NULL,
                                name TEXT NOT NULL,
                                yahoo_ticker TEXT NOT NULL,
                                category TEXT NOT NULL,
                                display_order INTEGER DEFAULT 0,
                                is_active INTEGER DEFAULT 1
                            );
                            CREATE INDEX IF NOT EXISTS idx_macro_symbol ON global_macro_instruments(symbol);
                            CREATE INDEX IF NOT EXISTS idx_macro_category ON global_macro_instruments(category);";
                        using (var cmd = new SQLiteCommand(createMacroTable, conn))
                        {
                            cmd.ExecuteNonQuery();
                        }

                        // Populate default global macro instruments in requested display order:
                        // 1. Gold, 2. Nifty 50, 3. VIX, 4. Major Indian Indices, 5. Remaining Global Indices/Macro
                        var defaults = new[]
                        {
                            new { Symbol = "GOLD", Name = "Gold (Comex)", Ticker = "GC=F", Category = "Commodities & Energy", Order = 1 },
                            new { Symbol = "BTCUSD", Name = "Bitcoin (USD)", Ticker = "BTC-USD", Category = "Crypto", Order = 2 },
                            new { Symbol = "NIFTY50", Name = "Nifty 50", Ticker = "^NSEI", Category = "Indian Indices", Order = 3 },
                            new { Symbol = "INDIAVIX", Name = "India VIX", Ticker = "^INDIAVIX", Category = "Volatility", Order = 3 },
                            new { Symbol = "VIX", Name = "CBOE Volatility Index", Ticker = "^VIX", Category = "Volatility", Order = 4 },

                            new { Symbol = "BANKNIFTY", Name = "Nifty Bank", Ticker = "^NSEBANK", Category = "Indian Indices", Order = 5 },
                            new { Symbol = "SENSEX", Name = "BSE Sensex", Ticker = "^BSESN", Category = "Indian Indices", Order = 6 },
                            new { Symbol = "FINNIFTY", Name = "Nifty Fin Service", Ticker = "NIFTY_FIN_SERVICE.NS", Category = "Indian Indices", Order = 7 },
                            new { Symbol = "NIFTYMIDCAP50", Name = "Nifty Midcap 50", Ticker = "^NSEMDCP50", Category = "Indian Indices", Order = 8 },
                            new { Symbol = "NIFTYSMALLCAP", Name = "Nifty Smallcap 100", Ticker = "^CNXSC", Category = "Indian Indices", Order = 9 },
                            new { Symbol = "NIFTYMICROCAP", Name = "Nifty Microcap 250", Ticker = "NIFTY_MICROCAP250.NS", Category = "Indian Indices", Order = 10 },
                            new { Symbol = "NIFTYIT", Name = "Nifty IT", Ticker = "^CNXIT", Category = "Indian Indices", Order = 11 },
                            new { Symbol = "NIFTYAUTO", Name = "Nifty Auto", Ticker = "^CNXAUTO", Category = "Indian Indices", Order = 12 },
                            new { Symbol = "NIFTYPHARMA", Name = "Nifty Pharma", Ticker = "^CNXPHARMA", Category = "Indian Indices", Order = 13 },
                            new { Symbol = "NIFTYFMCG", Name = "Nifty FMCG", Ticker = "^CNXFMCG", Category = "Indian Indices", Order = 14 },
                            new { Symbol = "NIFTYMETAL", Name = "Nifty Metal", Ticker = "^CNXMETAL", Category = "Indian Indices", Order = 15 },
                            new { Symbol = "NIFTYENERGY", Name = "Nifty Energy", Ticker = "^CNXENERGY", Category = "Indian Indices", Order = 16 },

                            new { Symbol = "VT", Name = "Vanguard Total World Stock ETF", Ticker = "VT", Category = "World Indices / ETFs", Order = 17 },
                            new { Symbol = "ACWI", Name = "iShares MSCI ACWI ETF", Ticker = "ACWI", Category = "World Indices / ETFs", Order = 18 },
                            new { Symbol = "NASDAQ", Name = "Nasdaq 100", Ticker = "^IXIC", Category = "US & Global Indices", Order = 19 },
                            new { Symbol = "SP500", Name = "S&P 500", Ticker = "^GSPC", Category = "US & Global Indices", Order = 20 },
                            new { Symbol = "DOW", Name = "Dow Jones 30", Ticker = "^DJI", Category = "US & Global Indices", Order = 21 },
                            new { Symbol = "RUSSELL", Name = "Russell 2000", Ticker = "^RUT", Category = "US & Global Indices", Order = 22 },
                            new { Symbol = "NIKKEI", Name = "Nikkei 225 (Japan)", Ticker = "^N225", Category = "US & Global Indices", Order = 23 },
                            new { Symbol = "HANGSENG", Name = "Hang Seng (HK)", Ticker = "^HSI", Category = "US & Global Indices", Order = 24 },
                            new { Symbol = "DAX", Name = "DAX (Germany)", Ticker = "^GDAXI", Category = "US & Global Indices", Order = 25 },
                            new { Symbol = "FTSE", Name = "FTSE 100 (UK)", Ticker = "^FTSE", Category = "US & Global Indices", Order = 26 },

                            new { Symbol = "DXY", Name = "US Dollar Index", Ticker = "DX-Y.NYB", Category = "Currencies & Rates", Order = 27 },
                            new { Symbol = "US10Y", Name = "US 10-Year Bond Yield", Ticker = "^TNX", Category = "Currencies & Rates", Order = 28 },
                            new { Symbol = "USDINR", Name = "USD / INR Exchange Rate", Ticker = "USDINR=X", Category = "Currencies & Rates", Order = 29 },

                            new { Symbol = "BRENT", Name = "Brent Crude Oil", Ticker = "BZ=F", Category = "Commodities & Energy", Order = 30 },
                            new { Symbol = "WTICRUDE", Name = "WTI Crude Oil", Ticker = "CL=F", Category = "Commodities & Energy", Order = 31 },
                            new { Symbol = "SILVER", Name = "Silver (Comex)", Ticker = "SI=F", Category = "Commodities & Energy", Order = 32 },
                            new { Symbol = "COPPER", Name = "Copper (Comex)", Ticker = "HG=F", Category = "Commodities & Energy", Order = 33 }
                        };

                        using (var tx = conn.BeginTransaction())
                        {
                            foreach (var d in defaults)
                            {
                                using (var ins = new SQLiteCommand("INSERT OR REPLACE INTO global_macro_instruments (symbol, name, yahoo_ticker, category, display_order, is_active) VALUES (@sym, @name, @tick, @cat, @ord, 1);", conn, tx))
                                {
                                    ins.Parameters.AddWithValue("@sym", d.Symbol);
                                    ins.Parameters.AddWithValue("@name", d.Name);
                                    ins.Parameters.AddWithValue("@tick", d.Ticker);
                                    ins.Parameters.AddWithValue("@cat", d.Category);
                                    ins.Parameters.AddWithValue("@ord", d.Order);
                                    ins.ExecuteNonQuery();
                                }
                            }
                            tx.Commit();
                        }
                        Console.WriteLine("[INFO] Synchronized default global macro instruments into SQLite.");
                    }
                    Console.WriteLine("[INFO] Database initialized successfully at " + DbPath);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Failed to initialize SQLite database: " + ex.Message);
                }
            }
        }

        public static List<GlobalMacroInstrument> GetGlobalMacroInstruments(string subCategory = null)
        {
            var list = new List<GlobalMacroInstrument>();
            lock (LockObj)
            {
                try
                {
                    using (var conn = new SQLiteConnection(ConnectionString))
                    {
                        conn.Open();
                        string query = "SELECT id, symbol, name, yahoo_ticker, category, display_order, is_active FROM global_macro_instruments WHERE is_active = 1 ";
                        if (!string.IsNullOrEmpty(subCategory))
                        {
                            query += "AND category = @subCat ";
                        }
                        query += "ORDER BY display_order ASC, name ASC;";

                        using (var cmd = new SQLiteCommand(query, conn))
                        {
                            if (!string.IsNullOrEmpty(subCategory))
                            {
                                cmd.Parameters.AddWithValue("@subCat", subCategory);
                            }
                            using (var reader = cmd.ExecuteReader())
                            {
                                while (reader.Read())
                                {
                                    list.Add(new GlobalMacroInstrument
                                    {
                                        Id = Convert.ToInt32(reader["id"]),
                                        Symbol = reader["symbol"].ToString(),
                                        Name = reader["name"].ToString(),
                                        YahooTicker = reader["yahoo_ticker"].ToString(),
                                        Category = reader["category"].ToString(),
                                        DisplayOrder = reader["display_order"] != DBNull.Value ? Convert.ToInt32(reader["display_order"]) : 0,
                                        IsActive = reader["is_active"] != DBNull.Value ? Convert.ToInt32(reader["is_active"]) == 1 : true
                                    });
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Failed to get global macro instruments: " + ex.Message);
                }
            }
            return list;
        }

        public static string GetMacroYahooTicker(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return null;
            string symUpper = symbol.Trim().ToUpperInvariant();

            // Known aliases and direct index symbols
            if (symUpper == "NIFTY" || symUpper == "NIFTY 50" || symUpper == "NIFTY50" || symUpper == "^NSEI") return "^NSEI";
            if (symUpper == "BANKNIFTY" || symUpper == "NIFTY BANK" || symUpper == "NIFTYBANK" || symUpper == "^NSEBANK") return "^NSEBANK";
            if (symUpper == "FINNIFTY" || symUpper == "NIFTY FIN SERVICE" || symUpper == "NIFTY FINANCIAL SERVICES" || symUpper == "^CNXFIN") return "^CNXFIN";
            if (symUpper == "NIFTYIT" || symUpper == "NIFTY IT" || symUpper == "^CNXIT") return "^CNXIT";
            if (symUpper == "MIDCPNIFTY" || symUpper == "NIFTY MIDCAP 50" || symUpper == "^NSEMDCP50") return "^NSEMDCP50";
            if (symUpper == "SENSEX" || symUpper == "^BSESN") return "^BSESN";
            if (symUpper == "SNP500" || symUpper == "S&P500" || symUpper == "SPX" || symUpper == "GSPC" || symUpper == "SP500" || symUpper == "^GSPC") return "^GSPC";
            if (symUpper == "NASDAQ" || symUpper == "IXIC" || symUpper == "NDX" || symUpper == "COMP" || symUpper == "^IXIC") return "^IXIC";
            if (symUpper == "RUSSELL" || symUpper == "RUT" || symUpper == "RUT2000" || symUpper == "RUSSELL2000" || symUpper == "^RUT") return "^RUT";
            if (symUpper == "HANGSENG" || symUpper == "HSI" || symUpper == "HANG SENG" || symUpper == "^HSI") return "^HSI";
            if (symUpper == "FTSE" || symUpper == "FTSE100" || symUpper == "^FTSE") return "^FTSE";
            if (symUpper == "DOW" || symUpper == "DJI" || symUpper == "DOWJONES" || symUpper == "^DJI") return "^DJI";
            if (symUpper == "NIKKEI" || symUpper == "N225" || symUpper == "NIKKEI225" || symUpper == "^N225") return "^N225";
            if (symUpper == "DAX" || symUpper == "GDAXI" || symUpper == "^GDAXI") return "^GDAXI";
            if (symUpper == "DXY" || symUpper == "USDX" || symUpper == "DX-Y.NYB") return "DX-Y.NYB";
            if (symUpper == "US10Y" || symUpper == "TNX" || symUpper == "^TNX") return "^TNX";
            if (symUpper == "BRENT" || symUpper == "BRENTCRUDE" || symUpper == "BZ=F") return "BZ=F";
            if (symUpper == "WTICRUDE" || symUpper == "WTI" || symUpper == "CRUDEOIL" || symUpper == "CL=F") return "CL=F";
            if (symUpper == "GOLD" || symUpper == "GC=F") return "GC=F";
            if (symUpper == "BTCUSD" || symUpper == "BTC-USD" || symUpper == "BITCOIN") return "BTC-USD";
            if (symUpper == "SILVER" || symUpper == "SI=F") return "SI=F";
            if (symUpper == "COPPER" || symUpper == "HG=F") return "HG=F";
            if (symUpper == "VIX" || symUpper == "^VIX") return "^VIX";
            if (symUpper == "INDIAVIX" || symUpper == "^INDIAVIX") return "^INDIAVIX";
            if (symUpper == "VT") return "VT";
            if (symUpper == "ACWI") return "ACWI";
            if (symUpper == "USDINR" || symUpper == "USDINR=X") return "USDINR=X";

            lock (LockObj)
            {
                try
                {
                    using (var conn = new SQLiteConnection(ConnectionString))
                    {
                        conn.Open();
                        using (var cmd = new SQLiteCommand("SELECT yahoo_ticker FROM global_macro_instruments WHERE UPPER(symbol) = @sym OR UPPER(yahoo_ticker) = @sym LIMIT 1;", conn))
                        {
                            cmd.Parameters.AddWithValue("@sym", symUpper);
                            object val = cmd.ExecuteScalar();
                            if (val != null && val != DBNull.Value) return val.ToString();
                        }
                    }
                }
                catch { }
            }
            return null;
        }

        public static List<IndexInfo> GetIndices()
        {
            var rawList = new List<IndexInfo>();
            lock (LockObj)
            {
                try
                {
                    using (var conn = new SQLiteConnection(ConnectionString))
                    {
                        conn.Open();
                        string query = "SELECT id, name, symbol, csv_url, category, last_updated FROM indices ORDER BY name ASC;";
                        using (var cmd = new SQLiteCommand(query, conn))
                        using (var reader = cmd.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                string cat = reader["category"] != DBNull.Value && reader["category"] != null ? reader["category"].ToString().Trim() : "";
                                string normCat = "";
                                if (cat.IndexOf("BROAD", StringComparison.OrdinalIgnoreCase) >= 0)
                                    normCat = "BROAD MARKET INDICES";
                                else if (cat.IndexOf("SECTOR", StringComparison.OrdinalIgnoreCase) >= 0)
                                    normCat = "SECTORAL INDICES";
                                else if (cat.IndexOf("THEMATIC", StringComparison.OrdinalIgnoreCase) >= 0)
                                    normCat = "THEMATIC INDICES";
                                else
                                    continue; // Exclude all other sections!

                                rawList.Add(new IndexInfo
                                {
                                    Id = Convert.ToInt32(reader["id"]),
                                    Name = reader["name"].ToString(),
                                    Symbol = reader["symbol"].ToString(),
                                    CsvUrl = reader["csv_url"].ToString(),
                                    Category = normCat,
                                    LastUpdated = reader["last_updated"].ToString()
                                });
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Error reading indices: " + ex.Message);
                }
            }

            var result = new List<IndexInfo>();

            // 1. GLOBAL MACRO (only Global Macro (All) in the dropdown)
            result.Add(new IndexInfo { Id = -100, Name = "Global Macro (All)", Symbol = "GLOBAL_MACRO_ALL", Category = "GLOBAL MACRO", CsvUrl = "" });

            // 2. BROAD MARKET INDICES
            result.AddRange(rawList.Where(i => i.Category == "BROAD MARKET INDICES").OrderBy(i => i.Name));

            // 3. SECTORAL INDICES
            result.AddRange(rawList.Where(i => i.Category == "SECTORAL INDICES").OrderBy(i => i.Name));

            // 4. THEMATIC INDICES
            result.AddRange(rawList.Where(i => i.Category == "THEMATIC INDICES").OrderBy(i => i.Name));

            return result;
        }

        public static int SaveIndex(string name, string symbol, string csvUrl, string category = null)
        {
            lock (LockObj)
            {
                try
                {
                    using (var conn = new SQLiteConnection(ConnectionString))
                    {
                        conn.Open();
                        
                        // Check if exists
                        string checkQuery = "SELECT id FROM indices WHERE name = @name;";
                        using (var cmd = new SQLiteCommand(checkQuery, conn))
                        {
                            cmd.Parameters.AddWithValue("@name", name);
                            var val = cmd.ExecuteScalar();
                            if (val != null)
                            {
                                int id = Convert.ToInt32(val);
                                // Update url, symbol and category
                                string updateQuery = "UPDATE indices SET symbol = @symbol, csv_url = @csv_url" +
                                                     (category != null ? ", category = @category" : "") +
                                                     " WHERE id = @id;";
                                using (var upCmd = new SQLiteCommand(updateQuery, conn))
                                {
                                    upCmd.Parameters.AddWithValue("@symbol", symbol);
                                    upCmd.Parameters.AddWithValue("@csv_url", csvUrl);
                                    if (category != null)
                                    {
                                        upCmd.Parameters.AddWithValue("@category", category);
                                    }
                                    upCmd.Parameters.AddWithValue("@id", id);
                                    upCmd.ExecuteNonQuery();
                                }
                                return id;
                            }
                        }

                        // Insert new
                        string insertQuery = "INSERT INTO indices (name, symbol, csv_url, category, last_updated) VALUES (@name, @symbol, @csv_url, @category, @last_updated); SELECT last_insert_rowid();";
                        using (var cmd = new SQLiteCommand(insertQuery, conn))
                        {
                            cmd.Parameters.AddWithValue("@name", name);
                            cmd.Parameters.AddWithValue("@symbol", symbol);
                            cmd.Parameters.AddWithValue("@csv_url", csvUrl);
                            cmd.Parameters.AddWithValue("@category", category ?? "OTHER INDICES");
                            cmd.Parameters.AddWithValue("@last_updated", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                            var newId = cmd.ExecuteScalar();
                            return Convert.ToInt32(newId);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Error saving index '" + name + "': " + ex.Message);
                    return -1;
                }
            }
        }

        public static void SaveConstituents(int indexId, List<string> symbols)
        {
            if (indexId <= 0) return;
            lock (LockObj)
            {
                try
                {
                    using (var conn = new SQLiteConnection(ConnectionString))
                    {
                        conn.Open();
                        using (var transaction = conn.BeginTransaction())
                        {
                            // Clear existing
                            string deleteQuery = "DELETE FROM index_constituents WHERE index_id = @index_id;";
                            using (var cmd = new SQLiteCommand(deleteQuery, conn, transaction))
                            {
                                cmd.Parameters.AddWithValue("@index_id", indexId);
                                cmd.ExecuteNonQuery();
                            }

                            // Insert new symbols (deduplicated + INSERT OR IGNORE so duplicate entries in NSE JSON never abort the transaction)
                            string insertQuery = "INSERT OR IGNORE INTO index_constituents (index_id, symbol, company_name) VALUES (@index_id, @symbol, @company_name);";
                            using (var cmd = new SQLiteCommand(insertQuery, conn, transaction))
                            {
                                var paramIndexId = cmd.Parameters.Add("@index_id", System.Data.DbType.Int32);
                                var paramSymbol = cmd.Parameters.Add("@symbol", System.Data.DbType.String);
                                var paramCompany = cmd.Parameters.Add("@company_name", System.Data.DbType.String);

                                paramIndexId.Value = indexId;
                                paramCompany.Value = ""; // metadata default

                                var seenSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var symbol in symbols)
                                {
                                    if (string.IsNullOrWhiteSpace(symbol)) continue;
                                    string cleanSym = symbol.Trim().ToUpper();
                                    if (!seenSymbols.Add(cleanSym)) continue;
                                    paramSymbol.Value = cleanSym;
                                    cmd.ExecuteNonQuery();
                                }
                            }

                            // Update last_updated timestamp on index
                            string updateTimeQuery = "UPDATE indices SET last_updated = @last_updated WHERE id = @id;";
                            using (var cmd = new SQLiteCommand(updateTimeQuery, conn, transaction))
                            {
                                cmd.Parameters.AddWithValue("@last_updated", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                                cmd.Parameters.AddWithValue("@id", indexId);
                                cmd.ExecuteNonQuery();
                            }

                            transaction.Commit();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Error saving constituents for index_id " + indexId + ": " + ex.Message);
                }
            }
        }

        public static List<string> GetConstituents(int indexId)
        {
            var list = new List<string>();
            lock (LockObj)
            {
                try
                {
                    using (var conn = new SQLiteConnection(ConnectionString))
                    {
                        conn.Open();
                        string query = "SELECT symbol FROM index_constituents WHERE index_id = @index_id ORDER BY symbol ASC;";
                        using (var cmd = new SQLiteCommand(query, conn))
                        {
                            cmd.Parameters.AddWithValue("@index_id", indexId);
                            using (var reader = cmd.ExecuteReader())
                            {
                                while (reader.Read())
                                {
                                    list.Add(reader["symbol"].ToString());
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Error fetching constituents for index_id " + indexId + ": " + ex.Message);
                }
            }
            return list;
        }

        public static void SetCacheMetadata(string key, string value)
        {
            lock (LockObj)
            {
                try
                {
                    using (var conn = new SQLiteConnection(ConnectionString))
                    {
                        conn.Open();
                        string query = @"
                            INSERT OR REPLACE INTO cache_metadata (key, value, last_updated) 
                            VALUES (@key, @value, @last_updated);";
                        using (var cmd = new SQLiteCommand(query, conn))
                        {
                            cmd.Parameters.AddWithValue("@key", key);
                            cmd.Parameters.AddWithValue("@value", value);
                            cmd.Parameters.AddWithValue("@last_updated", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                            cmd.ExecuteNonQuery();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Error setting cache metadata for '" + key + "': " + ex.Message);
                }
            }
        }

        public static string GetCacheMetadata(string key)
        {
            lock (LockObj)
            {
                try
                {
                    using (var conn = new SQLiteConnection(ConnectionString))
                    {
                        conn.Open();
                        string query = "SELECT value FROM cache_metadata WHERE key = @key;";
                        using (var cmd = new SQLiteCommand(query, conn))
                        {
                            cmd.Parameters.AddWithValue("@key", key);
                            var val = cmd.ExecuteScalar();
                            return val != null ? val.ToString() : null;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Error getting cache metadata for '" + key + "': " + ex.Message);
                    return null;
                }
            }
        }

        public static void SaveDailyCandles(string symbol, List<Candle> candles)
        {
            if (candles == null || candles.Count == 0) return;
            string cleanSymbol = symbol.Trim().ToUpper();

            using (var conn = GetConnection())
            {
                conn.Open();
                using (var transaction = conn.BeginTransaction())
                {
                    string insertSql = @"
                        INSERT OR REPLACE INTO daily_candles (symbol, date, open, high, low, close, volume)
                        VALUES (@symbol, @date, @open, @high, @low, @close, @volume);";

                    using (var cmd = new SQLiteCommand(insertSql, conn, transaction))
                    {
                        cmd.Parameters.Add("@symbol", System.Data.DbType.String);
                        cmd.Parameters.Add("@date", System.Data.DbType.String);
                        cmd.Parameters.Add("@open", System.Data.DbType.Double);
                        cmd.Parameters.Add("@high", System.Data.DbType.Double);
                        cmd.Parameters.Add("@low", System.Data.DbType.Double);
                        cmd.Parameters.Add("@close", System.Data.DbType.Double);
                        cmd.Parameters.Add("@volume", System.Data.DbType.Int64);

                        foreach (var candle in candles)
                        {
                            cmd.Parameters["@symbol"].Value = cleanSymbol;
                            cmd.Parameters["@date"].Value = candle.Date.ToString("yyyy-MM-dd");
                            cmd.Parameters["@open"].Value = candle.Open;
                            cmd.Parameters["@high"].Value = candle.High;
                            cmd.Parameters["@low"].Value = candle.Low;
                            cmd.Parameters["@close"].Value = candle.Close;
                            cmd.Parameters["@volume"].Value = candle.Volume;

                            cmd.ExecuteNonQuery();
                        }
                    }
                    transaction.Commit();
                }
            }
            BinaryCandleCache.MarkDirty();
        }

        public static void SaveDailyCandlesBulk(Dictionary<string, List<Candle>> stockCandlesMap)
        {
            if (stockCandlesMap == null || stockCandlesMap.Count == 0) return;

            using (var conn = GetConnection())
            {
                conn.Open();
                using (var transaction = conn.BeginTransaction())
                {
                    string insertSql = @"
                        INSERT OR REPLACE INTO daily_candles (symbol, date, open, high, low, close, volume)
                        VALUES (@symbol, @date, @open, @high, @low, @close, @volume);";

                    using (var cmd = new SQLiteCommand(insertSql, conn, transaction))
                    {
                        cmd.Parameters.Add("@symbol", System.Data.DbType.String);
                        cmd.Parameters.Add("@date", System.Data.DbType.String);
                        cmd.Parameters.Add("@open", System.Data.DbType.Double);
                        cmd.Parameters.Add("@high", System.Data.DbType.Double);
                        cmd.Parameters.Add("@low", System.Data.DbType.Double);
                        cmd.Parameters.Add("@close", System.Data.DbType.Double);
                        cmd.Parameters.Add("@volume", System.Data.DbType.Int64);

                        foreach (var kvp in stockCandlesMap)
                        {
                            string cleanSymbol = kvp.Key.Trim().ToUpper();
                            if (kvp.Value == null) continue;

                            foreach (var candle in kvp.Value)
                            {
                                cmd.Parameters["@symbol"].Value = cleanSymbol;
                                cmd.Parameters["@date"].Value = candle.Date.ToString("yyyy-MM-dd");
                                cmd.Parameters["@open"].Value = candle.Open;
                                cmd.Parameters["@high"].Value = candle.High;
                                cmd.Parameters["@low"].Value = candle.Low;
                                cmd.Parameters["@close"].Value = candle.Close;
                                cmd.Parameters["@volume"].Value = candle.Volume;

                                cmd.ExecuteNonQuery();
                            }
                        }
                    }
                    transaction.Commit();
                }
            }
            BinaryCandleCache.MarkDirty();
        }

        public static Dictionary<string, DateTime> GetLatestDailyCandleDates(List<string> symbols)
        {
            var result = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            if (symbols == null || symbols.Count == 0) return result;

            using (var conn = GetConnection())
            {
                conn.Open();
                using (var cmd = new SQLiteCommand("SELECT symbol, MAX(date) AS max_date FROM daily_candles GROUP BY symbol;", conn))
                {
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string sym = reader["symbol"].ToString();
                            string maxDateStr = reader["max_date"].ToString();
                            DateTime dt;
                            if (DateTime.TryParse(maxDateStr, out dt))
                            {
                                result[sym] = dt;
                            }
                        }
                    }
                }
            }
            return result;
        }

        public static List<Candle> GetDailyCandles(string symbol)
        {
            var list = new List<Candle>();
            string cleanSymbol = symbol.Trim().ToUpper();

            using (var conn = GetConnection())
            {
                conn.Open();
                string querySql = @"
                    SELECT date, open, high, low, close, volume
                    FROM daily_candles
                    WHERE symbol = @symbol
                    ORDER BY date ASC;";

                using (var cmd = new SQLiteCommand(querySql, conn))
                {
                    cmd.Parameters.AddWithValue("@symbol", cleanSymbol);
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string dateStr = reader["date"].ToString();
                            DateTime dateVal;
                            if (!DateTime.TryParse(dateStr, out dateVal))
                            {
                                dateVal = DateTime.Today;
                            }

                            DateTime dtUtc = DateTime.SpecifyKind(dateVal.Date, DateTimeKind.Utc);
                            long unixSeconds = (long)(dtUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

                            list.Add(new Candle
                            {
                                Date = dateVal,
                                Timestamp = unixSeconds,
                                Open = Convert.ToDouble(reader["open"]),
                                High = Convert.ToDouble(reader["high"]),
                                Low = Convert.ToDouble(reader["low"]),
                                Close = Convert.ToDouble(reader["close"]),
                                Volume = reader["volume"] != DBNull.Value ? Convert.ToInt64(reader["volume"]) : 0L
                            });
                        }
                    }
                }
            }
            return list;
        }

        public static int GetTotalCachedCandlesCount()
        {
            try
            {
                using (var conn = GetConnection())
                {
                    conn.Open();
                    using (var cmd = new SQLiteCommand("SELECT COUNT(*) FROM daily_candles;", conn))
                    {
                        return Convert.ToInt32(cmd.ExecuteScalar());
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to get total cached candles: " + ex.Message);
                return 0;
            }
        }

        public static int GetCachedStocksCount()
        {
            try
            {
                using (var conn = GetConnection())
                {
                    conn.Open();
                    using (var cmd = new SQLiteCommand("SELECT COUNT(DISTINCT symbol) FROM daily_candles;", conn))
                    {
                        return Convert.ToInt32(cmd.ExecuteScalar());
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to get distinct cached stocks: " + ex.Message);
                return 0;
            }
        }

        public class StockCandleStatusItem
        {
            public string Symbol { get; set; }
            public string CompanyName { get; set; }
            public string FirstDate { get; set; }
            public string LastDate { get; set; }
            public int CandleCount { get; set; }
            public string Status { get; set; }
        }

        public static List<StockCandleStatusItem> GetAllStockCandleStatuses(DateTime expectedEodDate)
        {
            var list = new List<StockCandleStatusItem>();
            try
            {
                var candleAgg = new Dictionary<string, Tuple<string, string, int>>(StringComparer.OrdinalIgnoreCase);
                using (var conn = GetConnection())
                {
                    conn.Open();
                    string aggSql = "SELECT symbol, MIN(date) AS min_dt, MAX(date) AS max_dt, COUNT(*) AS cnt FROM daily_candles GROUP BY symbol;";
                    using (var cmd = new SQLiteCommand(aggSql, conn))
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string sym = reader["symbol"].ToString().Trim().ToUpperInvariant();
                            string minDt = reader["min_dt"] != DBNull.Value ? reader["min_dt"].ToString() : "-";
                            string maxDt = reader["max_dt"] != DBNull.Value ? reader["max_dt"].ToString() : "-";
                            int cnt = Convert.ToInt32(reader["cnt"]);
                            candleAgg[sym] = Tuple.Create(minDt, maxDt, cnt);
                        }
                    }

                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    string masterSql = "SELECT symbol, company_name FROM equities_master ORDER BY symbol ASC;";
                    using (var cmd = new SQLiteCommand(masterSql, conn))
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string sym = reader["symbol"].ToString().Trim().ToUpperInvariant();
                            string name = reader["company_name"] != DBNull.Value ? reader["company_name"].ToString() : sym;
                            seen.Add(sym);

                            Tuple<string, string, int> agg;
                            if (candleAgg.TryGetValue(sym, out agg))
                            {
                                DateTime lastDt;
                                bool isUpToDate = DateTime.TryParse(agg.Item2, out lastDt) && lastDt.Date >= expectedEodDate.Date;
                                list.Add(new StockCandleStatusItem
                                {
                                    Symbol = sym,
                                    CompanyName = name,
                                    FirstDate = agg.Item1,
                                    LastDate = agg.Item2,
                                    CandleCount = agg.Item3,
                                    Status = isUpToDate ? "Up to Date (EOD)" : "Outdated"
                                });
                            }
                            else
                            {
                                list.Add(new StockCandleStatusItem
                                {
                                    Symbol = sym,
                                    CompanyName = name,
                                    FirstDate = "-",
                                    LastDate = "-",
                                    CandleCount = 0,
                                    Status = "Missing"
                                });
                            }
                        }
                    }

                    // Include any cached symbols not in equities_master (e.g. ^NSEI or ETFs)
                    foreach (var kvp in candleAgg)
                    {
                        if (seen.Contains(kvp.Key)) continue;
                        DateTime lastDt;
                        bool isUpToDate = DateTime.TryParse(kvp.Value.Item2, out lastDt) && lastDt.Date >= expectedEodDate.Date;
                        list.Add(new StockCandleStatusItem
                        {
                            Symbol = kvp.Key,
                            CompanyName = kvp.Key.StartsWith("^") ? "Benchmark Index" : kvp.Key,
                            FirstDate = kvp.Value.Item1,
                            LastDate = kvp.Value.Item2,
                            CandleCount = kvp.Value.Item3,
                            Status = isUpToDate ? "Up to Date (EOD)" : "Outdated"
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] GetAllStockCandleStatuses failed: " + ex.Message);
            }
            return list;
        }

        public static bool HasFullHistory(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return false;
            string cleanSymbol = symbol.Trim().ToUpper();
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        using (var cmd = new SQLiteCommand("SELECT COUNT(*) FROM full_history_symbols WHERE symbol = @sym;", conn))
                        {
                            cmd.Parameters.AddWithValue("@sym", cleanSymbol);
                            return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
                        }
                    }
                }
                catch { return false; }
            }
        }

        public static void MarkFullHistory(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return;
            string cleanSymbol = symbol.Trim().ToUpper();
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        using (var cmd = new SQLiteCommand("INSERT OR REPLACE INTO full_history_symbols (symbol, synced_at) VALUES (@sym, @ts);", conn))
                        {
                            cmd.Parameters.AddWithValue("@sym", cleanSymbol);
                            cmd.Parameters.AddWithValue("@ts", DateTime.UtcNow.ToString("o"));
                            cmd.ExecuteNonQuery();
                        }
                    }
                }
                catch { }
            }
        }

        public static void ClearDailyCandles()
        {
            try
            {
                using (var conn = GetConnection())
                {
                    conn.Open();
                    using (var cmd = new SQLiteCommand("DELETE FROM daily_candles;", conn))
                    {
                        cmd.ExecuteNonQuery();
                    }
                    using (var cmd = new SQLiteCommand("DELETE FROM full_history_symbols;", conn))
                    {
                        cmd.ExecuteNonQuery();
                    }
                    using (var cmd = new SQLiteCommand("VACUUM;", conn))
                    {
                        cmd.ExecuteNonQuery();
                    }
                }
                Console.WriteLine("[INFO] SQLite Database daily_candles cache cleared and optimized.");
                BinaryCandleCache.MarkDirty();
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to clear daily_candles database cache: " + ex.Message);
            }
        }

        public static int GetTotalEtfCandlesCount()
        {
            try
            {
                using (var conn = GetConnection())
                {
                    conn.Open();
                    using (var cmd = new SQLiteCommand("SELECT COUNT(*) FROM etf_candles;", conn))
                    {
                        return Convert.ToInt32(cmd.ExecuteScalar());
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to get total cached ETF candles: " + ex.Message);
                return 0;
            }
        }

        public static int GetCachedEtfsCount()
        {
            try
            {
                using (var conn = GetConnection())
                {
                    conn.Open();
                    using (var cmd = new SQLiteCommand("SELECT COUNT(DISTINCT symbol) FROM etf_candles;", conn))
                    {
                        return Convert.ToInt32(cmd.ExecuteScalar());
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to get distinct cached ETFs: " + ex.Message);
                return 0;
            }
        }

        public static void ClearEtfCandles()
        {
            try
            {
                using (var conn = GetConnection())
                {
                    conn.Open();
                    using (var cmd = new SQLiteCommand("DELETE FROM etf_candles;", conn))
                    {
                        cmd.ExecuteNonQuery();
                    }
                    using (var cmd = new SQLiteCommand("VACUUM;", conn))
                    {
                        cmd.ExecuteNonQuery();
                    }
                }
                Console.WriteLine("[INFO] SQLite Database etf_candles cache cleared and optimized.");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] Failed to clear ETF candles cache: " + ex.Message);
                throw;
            }
        }

        public static int SaveTrade(string stock, string type, int qty, double price, int isEntry = 1, int? parentTradeId = null, double brokerage = 20.0, double otherCharges = 0.0, string timestamp = null, string tf = null, double? stt = null, double? gst = null, double? exchangeFees = null, double? sebi = null, double? stampDuty = null, string account = "Main")
        {
            if (!stt.HasValue || !gst.HasValue || !exchangeFees.HasValue || !sebi.HasValue || !stampDuty.HasValue)
            {
                var details = CalculateDetailedCharges(type, qty, price, brokerage);
                stt = details.STT;
                gst = details.GST;
                exchangeFees = details.ExchangeFees;
                sebi = details.SEBI;
                stampDuty = details.StampDuty;
                otherCharges = details.TotalOtherCharges;
            }

            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        string query = @"
                            INSERT INTO trades (timestamp, stock, account, type, quantity, price, total_value, is_entry, parent_trade_id, brokerage, other_charges, stoploss, tf, note, stt, gst, exchange_fees, sebi, stamp_duty) 
                            VALUES (@ts, @stk, @acc, @typ, @qty, @prc, @tot, @ise, @pid, @brk, @otc, @sl, @tf, @nt, @stt, @gst, @exf, @seb, @std);
                            SELECT last_insert_rowid();";
                        using (var cmd = new SQLiteCommand(query, conn))
                        {
                            cmd.Parameters.AddWithValue("@ts", timestamp ?? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                            cmd.Parameters.AddWithValue("@stk", stock);
                            cmd.Parameters.AddWithValue("@acc", string.IsNullOrEmpty(account) ? "Main" : account);
                            cmd.Parameters.AddWithValue("@typ", type);
                            cmd.Parameters.AddWithValue("@qty", qty);
                            cmd.Parameters.AddWithValue("@prc", price);
                            cmd.Parameters.AddWithValue("@tot", qty * price);
                            cmd.Parameters.AddWithValue("@ise", isEntry);
                            cmd.Parameters.AddWithValue("@pid", (object)parentTradeId ?? DBNull.Value);
                            cmd.Parameters.AddWithValue("@brk", brokerage);
                            cmd.Parameters.AddWithValue("@otc", otherCharges);
                            cmd.Parameters.AddWithValue("@sl", DBNull.Value);
                            cmd.Parameters.AddWithValue("@tf", (object)tf ?? DBNull.Value);
                            cmd.Parameters.AddWithValue("@nt", DBNull.Value);
                            cmd.Parameters.AddWithValue("@stt", stt.Value);
                            cmd.Parameters.AddWithValue("@gst", gst.Value);
                            cmd.Parameters.AddWithValue("@exf", exchangeFees.Value);
                            cmd.Parameters.AddWithValue("@seb", sebi.Value);
                            cmd.Parameters.AddWithValue("@std", stampDuty.Value);
                            
                            return Convert.ToInt32(cmd.ExecuteScalar());
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Failed to save trade: " + ex.Message);
                }
            }
            return 0;
        }

        public static List<Trade> GetTrades()
        {
            var list = new List<Trade>();
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        string query = "SELECT id, timestamp, stock, account, type, quantity, price, total_value, status, exit_price, exit_timestamp, realized_pnl, brokerage, other_charges, stoploss, target, tf, note, stt, gst, exchange_fees, sebi, stamp_duty FROM trades WHERE is_entry = 1 ORDER BY id DESC;";
                        using (var cmd = new SQLiteCommand(query, conn))
                        using (var rdr = cmd.ExecuteReader())
                        {
                            while (rdr.Read())
                            {
                                list.Add(new Trade
                                {
                                    Id = Convert.ToInt32(rdr["id"]),
                                    Timestamp = rdr["timestamp"].ToString(),
                                    Stock = rdr["stock"].ToString(),
                                    Account = (rdr["account"] != DBNull.Value && !string.IsNullOrEmpty(rdr["account"].ToString())) ? rdr["account"].ToString() : "Main",
                                    Type = rdr["type"].ToString(),
                                    Quantity = Convert.ToInt32(rdr["quantity"]),
                                    Price = Convert.ToDouble(rdr["price"]),
                                    TotalValue = Convert.ToDouble(rdr["total_value"]),
                                    Status = rdr["status"] != DBNull.Value ? rdr["status"].ToString() : "OPEN",
                                    ExitPrice = rdr["exit_price"] != DBNull.Value ? Convert.ToDouble(rdr["exit_price"]) : (double?)null,
                                    ExitTimestamp = rdr["exit_timestamp"] != DBNull.Value ? rdr["exit_timestamp"].ToString() : null,
                                    RealizedPnL = rdr["realized_pnl"] != DBNull.Value ? Convert.ToDouble(rdr["realized_pnl"]) : (double?)null,
                                    Brokerage = rdr["brokerage"] != DBNull.Value ? Convert.ToDouble(rdr["brokerage"]) : 0.0,
                                    OtherCharges = rdr["other_charges"] != DBNull.Value ? Convert.ToDouble(rdr["other_charges"]) : 0.0,
                                    StopLoss = rdr["stoploss"] != DBNull.Value ? Convert.ToDouble(rdr["stoploss"]) : (double?)null,
                                    Target = rdr["target"] != DBNull.Value ? Convert.ToDouble(rdr["target"]) : (double?)null,
                                    TF = rdr["tf"] != DBNull.Value ? rdr["tf"].ToString() : null,
                                    Note = rdr["note"] != DBNull.Value ? rdr["note"].ToString() : null,
                                    STT = rdr["stt"] != DBNull.Value ? Convert.ToDouble(rdr["stt"]) : 0.0,
                                    GST = rdr["gst"] != DBNull.Value ? Convert.ToDouble(rdr["gst"]) : 0.0,
                                    ExchangeFees = rdr["exchange_fees"] != DBNull.Value ? Convert.ToDouble(rdr["exchange_fees"]) : 0.0,
                                    SEBI = rdr["sebi"] != DBNull.Value ? Convert.ToDouble(rdr["sebi"]) : 0.0,
                                    StampDuty = rdr["stamp_duty"] != DBNull.Value ? Convert.ToDouble(rdr["stamp_duty"]) : 0.0
                                });
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Failed to fetch trades: " + ex.Message);
                }
            }
            return list;
        }

        public static void UpdateTradeAccount(int tradeId, string account)
        {
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        string query = "UPDATE trades SET account = @acc WHERE id = @id;";
                        using (var cmd = new SQLiteCommand(query, conn))
                        {
                            cmd.Parameters.AddWithValue("@acc", string.IsNullOrEmpty(account) ? "Main" : account);
                            cmd.Parameters.AddWithValue("@id", tradeId);
                            cmd.ExecuteNonQuery();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Failed to update trade account: " + ex.Message);
                }
            }
        }

        public static DetailedCharges CalculateDetailedCharges(string type, int quantity, double price, double brokerage)
        {
            double turnover = quantity * price;
            
            // STT: 0.1% for both buy and sell (delivery)
            double stt = turnover * 0.001; 
            
            // Exchange transaction charges: 0.00297% (NSE)
            double exchangeCharges = turnover * 0.0000297;
            
            // SEBI charges: 0.0001% (₹10 per crore)
            double sebiCharges = turnover * 0.0000001;
            
            // Stamp duty: 0.015% (buy side only)
            double stampDuty = string.Equals(type, "BUY", StringComparison.OrdinalIgnoreCase) ? turnover * 0.00015 : 0.0;
            
            // GST: 18% of (Brokerage + Exchange Charges + SEBI Charges)
            double gst = (brokerage + exchangeCharges + sebiCharges) * 0.18;
            
            return new DetailedCharges
            {
                STT = stt,
                ExchangeFees = exchangeCharges,
                SEBI = sebiCharges,
                StampDuty = stampDuty,
                GST = gst,
                TotalOtherCharges = stt + exchangeCharges + sebiCharges + stampDuty + gst
            };
        }

        public static double CalculateOtherCharges(string type, int quantity, double price, double brokerage)
        {
            return CalculateDetailedCharges(type, quantity, price, brokerage).TotalOtherCharges;
        }

        public static void CloseTrade(int tradeId, double exitPrice, string exitTimestamp, double realizedPnL, double exitBrokerage, double exitOtherCharges)
        {
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        // First, retrieve the entry detailed charges
                        double entryBrokerage = 0.0;
                        double entryOtherCharges = 0.0;
                        double entryStt = 0.0;
                        double entryGst = 0.0;
                        double entryEx = 0.0;
                        double entrySebi = 0.0;
                        double entryStamp = 0.0;
                        int qty = 0;
                        string type = "BUY";
                        string getQuery = "SELECT quantity, type, brokerage, other_charges, stt, gst, exchange_fees, sebi, stamp_duty FROM trades WHERE id = @id;";
                        using (var cmd = new SQLiteCommand(getQuery, conn))
                        {
                            cmd.Parameters.AddWithValue("@id", tradeId);
                            using (var rdr = cmd.ExecuteReader())
                            {
                                if (rdr.Read())
                                {
                                    qty = Convert.ToInt32(rdr["quantity"]);
                                    type = rdr["type"].ToString();
                                    entryBrokerage = rdr["brokerage"] != DBNull.Value ? Convert.ToDouble(rdr["brokerage"]) : 0.0;
                                    entryOtherCharges = rdr["other_charges"] != DBNull.Value ? Convert.ToDouble(rdr["other_charges"]) : 0.0;
                                    entryStt = rdr["stt"] != DBNull.Value ? Convert.ToDouble(rdr["stt"]) : 0.0;
                                    entryGst = rdr["gst"] != DBNull.Value ? Convert.ToDouble(rdr["gst"]) : 0.0;
                                    entryEx = rdr["exchange_fees"] != DBNull.Value ? Convert.ToDouble(rdr["exchange_fees"]) : 0.0;
                                    entrySebi = rdr["sebi"] != DBNull.Value ? Convert.ToDouble(rdr["sebi"]) : 0.0;
                                    entryStamp = rdr["stamp_duty"] != DBNull.Value ? Convert.ToDouble(rdr["stamp_duty"]) : 0.0;
                                }
                            }
                        }

                        // Calculate exit detailed charges
                        string oppositeType = string.Equals(type, "BUY", StringComparison.OrdinalIgnoreCase) ? "SELL" : "BUY";
                        var exitDetails = CalculateDetailedCharges(oppositeType, qty, exitPrice, exitBrokerage);

                        // Update with combined totals
                        string query = @"
                            UPDATE trades 
                            SET status = 'CLOSED', 
                                exit_price = @ep, 
                                exit_timestamp = @et, 
                                realized_pnl = @rp,
                                brokerage = @brk,
                                other_charges = @otc,
                                stt = @stt,
                                gst = @gst,
                                exchange_fees = @exf,
                                sebi = @seb,
                                stamp_duty = @std
                            WHERE id = @id;";
                        using (var cmd = new SQLiteCommand(query, conn))
                        {
                            cmd.Parameters.AddWithValue("@ep", exitPrice);
                            cmd.Parameters.AddWithValue("@et", exitTimestamp);
                            cmd.Parameters.AddWithValue("@rp", realizedPnL);
                            cmd.Parameters.AddWithValue("@brk", entryBrokerage + exitBrokerage);
                            cmd.Parameters.AddWithValue("@otc", entryOtherCharges + exitDetails.TotalOtherCharges);
                            cmd.Parameters.AddWithValue("@stt", entryStt + exitDetails.STT);
                            cmd.Parameters.AddWithValue("@gst", entryGst + exitDetails.GST);
                            cmd.Parameters.AddWithValue("@exf", entryEx + exitDetails.ExchangeFees);
                            cmd.Parameters.AddWithValue("@seb", entrySebi + exitDetails.SEBI);
                            cmd.Parameters.AddWithValue("@std", entryStamp + exitDetails.StampDuty);
                            cmd.Parameters.AddWithValue("@id", tradeId);
                            cmd.ExecuteNonQuery();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Failed to close trade: " + ex.Message);
                }
            }
        }

        public static bool DeleteTrade(int tradeId)
        {
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        string query = "DELETE FROM trades WHERE id = @id OR parent_trade_id = @id;";
                        using (var cmd = new SQLiteCommand(query, conn))
                        {
                            cmd.Parameters.AddWithValue("@id", tradeId);
                            cmd.ExecuteNonQuery();
                        }
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Failed to delete trade: " + ex.Message);
                    return false;
                }
            }
        }

        public static void UpdateTradeFields(int id, double price, int quantity, double? stoploss, double? target, string note, string account = null)
        {
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        // 1. Calculate new entry charges based on the updated price and quantity
                        double brokerage = 20.0;
                        string type = "BUY"; 
                        string status = "OPEN";
                        double exitPrice = 0.0;
                        string getQuery = "SELECT type, status, exit_price FROM trades WHERE id = @id;";
                        using (var cmd = new SQLiteCommand(getQuery, conn))
                        {
                            cmd.Parameters.AddWithValue("@id", id);
                            using (var rdr = cmd.ExecuteReader())
                            {
                                if (rdr.Read())
                                {
                                    type = rdr["type"].ToString();
                                    status = rdr["status"].ToString();
                                    exitPrice = rdr["exit_price"] != DBNull.Value ? Convert.ToDouble(rdr["exit_price"]) : 0.0;
                                }
                            }
                        }

                        var entryDetails = CalculateDetailedCharges(type, quantity, price, brokerage);
                        double totalBrokerage = brokerage;
                        double totalOtherCharges = entryDetails.TotalOtherCharges;
                        double totalStt = entryDetails.STT;
                        double totalGst = entryDetails.GST;
                        double totalEx = entryDetails.ExchangeFees;
                        double totalSebi = entryDetails.SEBI;
                        double totalStamp = entryDetails.StampDuty;

                        if (string.Equals(status, "CLOSED", StringComparison.OrdinalIgnoreCase) && exitPrice > 0)
                        {
                            double exitBrokerage = 20.0;
                            string oppositeType = string.Equals(type, "BUY", StringComparison.OrdinalIgnoreCase) ? "SELL" : "BUY";
                            var exitDetails = CalculateDetailedCharges(oppositeType, quantity, exitPrice, exitBrokerage);
                            
                            totalBrokerage = brokerage + exitBrokerage;
                            totalOtherCharges = entryDetails.TotalOtherCharges + exitDetails.TotalOtherCharges;
                            totalStt = entryDetails.STT + exitDetails.STT;
                            totalGst = entryDetails.GST + exitDetails.GST;
                            totalEx = entryDetails.ExchangeFees + exitDetails.ExchangeFees;
                            totalSebi = entryDetails.SEBI + exitDetails.SEBI;
                            totalStamp = entryDetails.StampDuty + exitDetails.StampDuty;
                        }

                        // 2. Calculate new realized P&L if closed
                        double? realizedPnL = null;
                        if (string.Equals(status, "CLOSED", StringComparison.OrdinalIgnoreCase) && exitPrice > 0)
                        {
                            if (string.Equals(type, "BUY", StringComparison.OrdinalIgnoreCase))
                            {
                                realizedPnL = (exitPrice - price) * quantity;
                            }
                            else
                            {
                                realizedPnL = (price - exitPrice) * quantity;
                            }
                        }

                        // 3. Update the trade row
                        string updateQuery = @"
                            UPDATE trades 
                            SET price = @prc, 
                                quantity = @qty, 
                                total_value = @tot, 
                                stoploss = @sl, 
                                target = @tgt, 
                                note = @nt,
                                brokerage = @brk,
                                other_charges = @otc,
                                stt = @stt,
                                gst = @gst,
                                exchange_fees = @exf,
                                sebi = @seb,
                                stamp_duty = @std" + 
                                (realizedPnL.HasValue ? ", realized_pnl = @rp" : "") + 
                                (!string.IsNullOrEmpty(account) ? ", account = @acc" : "") +
                            " WHERE id = @id;";

                        using (var cmd = new SQLiteCommand(updateQuery, conn))
                        {
                            cmd.Parameters.AddWithValue("@prc", price);
                            cmd.Parameters.AddWithValue("@qty", quantity);
                            cmd.Parameters.AddWithValue("@tot", price * quantity);
                            cmd.Parameters.AddWithValue("@sl", (object)stoploss ?? DBNull.Value);
                            cmd.Parameters.AddWithValue("@tgt", (object)target ?? DBNull.Value);
                            cmd.Parameters.AddWithValue("@nt", (object)note ?? DBNull.Value);
                            cmd.Parameters.AddWithValue("@brk", totalBrokerage);
                            cmd.Parameters.AddWithValue("@otc", totalOtherCharges);
                            cmd.Parameters.AddWithValue("@stt", totalStt);
                            cmd.Parameters.AddWithValue("@gst", totalGst);
                            cmd.Parameters.AddWithValue("@exf", totalEx);
                            cmd.Parameters.AddWithValue("@seb", totalSebi);
                            cmd.Parameters.AddWithValue("@std", totalStamp);
                            if (!string.IsNullOrEmpty(account))
                            {
                                cmd.Parameters.AddWithValue("@acc", account);
                            }
                            cmd.Parameters.AddWithValue("@id", id);
                            if (realizedPnL.HasValue)
                            {
                                cmd.Parameters.AddWithValue("@rp", realizedPnL.Value);
                            }
                            cmd.ExecuteNonQuery();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] Failed to update trade fields: " + ex.Message);
                }
            }
        }

        public static void SaveEtfs(List<Etf> etfs)
        {
            if (etfs == null || etfs.Count == 0) return;
            using (var conn = GetConnection())
            {
                conn.Open();
                using (var transaction = conn.BeginTransaction())
                {
                    string insertQuery = @"
                        INSERT INTO etfs (symbol, security_name, underlying, category, sub_category, volume, last_price, is_yahoo_accessible) 
                        VALUES (@sym, @name, @und, @cat, @subcat, @vol, @lp, @ya)
                        ON CONFLICT(symbol) DO UPDATE SET 
                            security_name = excluded.security_name,
                            underlying = excluded.underlying,
                            category = excluded.category,
                            sub_category = excluded.sub_category,
                            volume = excluded.volume,
                            last_price = excluded.last_price,
                            is_yahoo_accessible = excluded.is_yahoo_accessible;";
                    
                    using (var cmd = new SQLiteCommand(insertQuery, conn))
                    {
                        foreach (var etf in etfs)
                        {
                            cmd.Parameters.Clear();
                            cmd.Parameters.AddWithValue("@sym", etf.Symbol ?? "");
                            cmd.Parameters.AddWithValue("@name", etf.SecurityName ?? "");
                            cmd.Parameters.AddWithValue("@und", etf.Underlying ?? "");
                            cmd.Parameters.AddWithValue("@cat", etf.Category ?? "");
                            cmd.Parameters.AddWithValue("@subcat", etf.SubCategory ?? "");
                            cmd.Parameters.AddWithValue("@vol", etf.Volume);
                            cmd.Parameters.AddWithValue("@lp", etf.LastPrice);
                            cmd.Parameters.AddWithValue("@ya", etf.IsYahooAccessible ? 1 : 0);
                            cmd.ExecuteNonQuery();
                        }
                    }
                    transaction.Commit();
                }
            }
        }

        public static List<Etf> GetEtfs(string searchQuery = null)
        {
            var list = new List<Etf>();
            using (var conn = GetConnection())
            {
                conn.Open();
                string query = "SELECT symbol, security_name, underlying, category, sub_category, volume, last_price, is_yahoo_accessible FROM etfs";
                if (!string.IsNullOrEmpty(searchQuery))
                {
                    query += " WHERE symbol LIKE @q OR security_name LIKE @q OR underlying LIKE @q OR sub_category LIKE @q";
                }
                query += " ORDER BY symbol ASC;";

                using (var cmd = new SQLiteCommand(query, conn))
                {
                    if (!string.IsNullOrEmpty(searchQuery))
                    {
                        cmd.Parameters.AddWithValue("@q", "%" + searchQuery.Trim() + "%");
                    }
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string sym = reader["symbol"] != null ? reader["symbol"].ToString() : "";
                            string name = reader["security_name"] != null ? reader["security_name"].ToString() : "";
                            string und = reader["underlying"] != null ? reader["underlying"].ToString() : "";
                            string cat = reader["category"] != DBNull.Value && reader["category"] != null ? reader["category"].ToString() : "";
                            string subCat = reader["sub_category"] != DBNull.Value && reader["sub_category"] != null ? reader["sub_category"].ToString() : "";
                            double vol = reader["volume"] != DBNull.Value && reader["volume"] != null ? Convert.ToDouble(reader["volume"]) : 0.0;
                            double lp = reader["last_price"] != DBNull.Value && reader["last_price"] != null ? Convert.ToDouble(reader["last_price"]) : 0.0;
                            bool ya = reader["is_yahoo_accessible"] != DBNull.Value && reader["is_yahoo_accessible"] != null ? (Convert.ToInt32(reader["is_yahoo_accessible"]) == 1) : true;

                            list.Add(new Etf
                            {
                                Symbol = sym,
                                SecurityName = name,
                                Underlying = und,
                                Category = cat,
                                SubCategory = subCat,
                                Volume = vol,
                                LastPrice = lp,
                                IsYahooAccessible = ya
                            });
                        }
                    }
                }
            }
            return list;
        }

        public static List<Etf> GetTopEtfPerSubCategory(string searchQuery = null)
        {
            var all = GetEtfs(searchQuery);
            if (all.Count == 0) return all;

            // Group all ETFs by sub-category first (case-insensitive, trimmed)
            var grouped = new Dictionary<string, List<Etf>>(StringComparer.OrdinalIgnoreCase);
            foreach (var etf in all)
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

            // For each subcategory, pick the highest volume ETF that is Yahoo-accessible (or highest volume overall if none)
            var result = new List<Etf>();
            foreach (var kvp in grouped)
            {
                var accessible = kvp.Value.Where(e => e.IsYahooAccessible).OrderByDescending(e => e.Volume).FirstOrDefault();
                if (accessible != null)
                {
                    result.Add(accessible);
                }
                else
                {
                    var fallback = kvp.Value.OrderByDescending(e => e.Volume).FirstOrDefault();
                    if (fallback != null) result.Add(fallback);
                }
            }

            return result.OrderByDescending(e => e.Volume).ToList();
        }

        public static bool IsEtfSymbol(string symbol)
        {
            using (var conn = GetConnection())
            {
                conn.Open();
                string query = "SELECT COUNT(*) FROM etfs WHERE symbol = @s;";
                using (var cmd = new SQLiteCommand(query, conn))
                {
                    cmd.Parameters.AddWithValue("@s", symbol.Trim().ToUpper());
                    object result = cmd.ExecuteScalar();
                    if (result != null)
                    {
                        return Convert.ToInt64(result) > 0;
                    }
                    return false;
                }
            }
        }

        public static void SaveEtfCandles(string symbol, List<Candle> candles)
        {
            if (candles == null || candles.Count == 0) return;
            using (var conn = GetConnection())
            {
                conn.Open();
                using (var transaction = conn.BeginTransaction())
                {
                    string insertQuery = @"
                        INSERT INTO etf_candles (symbol, date, open, high, low, close, volume) 
                        VALUES (@sym, @dt, @op, @hi, @lo, @cl, @vol)
                        ON CONFLICT(symbol, date) DO UPDATE SET 
                            open = excluded.open,
                            high = excluded.high,
                            low = excluded.low,
                            close = excluded.close,
                            volume = excluded.volume;";
                    
                    using (var cmd = new SQLiteCommand(insertQuery, conn))
                    {
                        foreach (var c in candles)
                        {
                            cmd.Parameters.Clear();
                            cmd.Parameters.AddWithValue("@sym", symbol);
                            cmd.Parameters.AddWithValue("@dt", c.Date.ToString("yyyy-MM-dd"));
                            cmd.Parameters.AddWithValue("@op", c.Open);
                            cmd.Parameters.AddWithValue("@hi", c.High);
                            cmd.Parameters.AddWithValue("@lo", c.Low);
                            cmd.Parameters.AddWithValue("@cl", c.Close);
                            cmd.Parameters.AddWithValue("@vol", c.Volume);
                            cmd.ExecuteNonQuery();
                        }
                    }
                    transaction.Commit();
                }
            }
        }

        public static List<Candle> GetEtfCandles(string symbol)
        {
            var list = new List<Candle>();
            using (var conn = GetConnection())
            {
                conn.Open();
                string query = "SELECT date, open, high, low, close, volume FROM etf_candles WHERE symbol = @sym ORDER BY date ASC;";
                using (var cmd = new SQLiteCommand(query, conn))
                {
                    cmd.Parameters.AddWithValue("@sym", symbol);
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            DateTime dt = DateTime.Parse(reader["date"].ToString());
                            list.Add(new Candle
                            {
                                Date = dt,
                                Timestamp = (long)(dt.ToUniversalTime() - new DateTime(1970, 1, 1)).TotalSeconds,
                                Open = Convert.ToDouble(reader["open"]),
                                High = Convert.ToDouble(reader["high"]),
                                Low = Convert.ToDouble(reader["low"]),
                                Close = Convert.ToDouble(reader["close"]),
                                Volume = reader["volume"] != DBNull.Value ? Convert.ToInt64(reader["volume"]) : 0L
                            });
                        }
                    }
                }
            }
            return list;
        }

        #region Chart Settings and Drawings Persistence

        public static void SaveChartSetting(string key, string value)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        string sql = @"
                            INSERT INTO chart_settings (key, value, updated_at)
                            VALUES (@key, @value, @updated_at)
                            ON CONFLICT(key) DO UPDATE SET
                                value = excluded.value,
                                updated_at = excluded.updated_at;";
                        using (var cmd = new SQLiteCommand(sql, conn))
                        {
                            cmd.Parameters.AddWithValue("@key", key);
                            cmd.Parameters.AddWithValue("@value", value ?? string.Empty);
                            cmd.Parameters.AddWithValue("@updated_at", DateTime.UtcNow.ToString("o"));
                            cmd.ExecuteNonQuery();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[DB ERR] SaveChartSetting: " + ex.Message);
                }
            }
        }

        public static void RemoveChartSetting(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        string sql = "DELETE FROM chart_settings WHERE key = @key;";
                        using (var cmd = new SQLiteCommand(sql, conn))
                        {
                            cmd.Parameters.AddWithValue("@key", key);
                            cmd.ExecuteNonQuery();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[DB ERR] RemoveChartSetting: " + ex.Message);
                }
            }
        }

        public static Dictionary<string, string> GetAllChartSettings()
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        string sql = "SELECT key, value FROM chart_settings;";
                        using (var cmd = new SQLiteCommand(sql, conn))
                        using (var reader = cmd.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                string k = reader["key"] != DBNull.Value ? reader["key"].ToString() : null;
                                string v = reader["value"] != DBNull.Value ? reader["value"].ToString() : null;
                                if (!string.IsNullOrEmpty(k))
                                {
                                    dict[k] = v ?? string.Empty;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[DB ERR] GetAllChartSettings: " + ex.Message);
                }
            }
            return dict;
        }

        public static void SaveChartState(string stateJson, string symbol = null)
        {
            if (string.IsNullOrEmpty(stateJson)) return;
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        string sql = @"
                            INSERT INTO chart_state (id, state_json, updated_at)
                            VALUES (1, @state_json, @updated_at)
                            ON CONFLICT(id) DO UPDATE SET
                                state_json = excluded.state_json,
                                updated_at = excluded.updated_at;";
                        using (var cmd = new SQLiteCommand(sql, conn))
                        {
                            cmd.Parameters.AddWithValue("@state_json", stateJson);
                            cmd.Parameters.AddWithValue("@updated_at", DateTime.UtcNow.ToString("o"));
                            cmd.ExecuteNonQuery();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[DB ERR] SaveChartState: " + ex.Message);
                }
            }
        }

        public static string GetChartState()
        {
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        string sql = "SELECT state_json FROM chart_state WHERE id = 1 LIMIT 1;";
                        using (var cmd = new SQLiteCommand(sql, conn))
                        {
                            var result = cmd.ExecuteScalar();
                            return result != null && result != DBNull.Value ? result.ToString() : null;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[DB ERR] GetChartState: " + ex.Message);
                    return null;
                }
            }
        }

        public static void SaveStockDrawings(string symbol, string drawingsJson)
        {
            if (string.IsNullOrEmpty(symbol)) return;
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        string sql = @"
                            INSERT INTO stock_drawings (symbol, drawings_json, updated_at)
                            VALUES (@symbol, @drawings_json, @updated_at)
                            ON CONFLICT(symbol) DO UPDATE SET
                                drawings_json = excluded.drawings_json,
                                updated_at = excluded.updated_at;";
                        using (var cmd = new SQLiteCommand(sql, conn))
                        {
                            cmd.Parameters.AddWithValue("@symbol", symbol.Trim().ToUpperInvariant());
                            cmd.Parameters.AddWithValue("@drawings_json", drawingsJson ?? "[]");
                            cmd.Parameters.AddWithValue("@updated_at", DateTime.UtcNow.ToString("o"));
                            cmd.ExecuteNonQuery();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[DB ERR] SaveStockDrawings: " + ex.Message);
                }
            }
        }

        public static string GetStockDrawings(string symbol)
        {
            if (string.IsNullOrEmpty(symbol)) return null;
            lock (LockObj)
            {
                try
                {
                    using (var conn = GetConnection())
                    {
                        conn.Open();
                        string sql = "SELECT drawings_json FROM stock_drawings WHERE symbol = @symbol LIMIT 1;";
                        using (var cmd = new SQLiteCommand(sql, conn))
                        {
                            cmd.Parameters.AddWithValue("@symbol", symbol.Trim().ToUpperInvariant());
                            var result = cmd.ExecuteScalar();
                            return result != null && result != DBNull.Value ? result.ToString() : null;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[DB ERR] GetStockDrawings: " + ex.Message);
                    return null;
                }
            }
        }

        #endregion

        #region Equities Master & Full-Text Search (FTS)

        public static void SaveEquitiesMaster(List<EquityMasterItem> items)
        {
            if (items == null || items.Count == 0) return;
            using (var conn = GetConnection())
            {
                conn.Open();
                using (var transaction = conn.BeginTransaction())
                {
                    string insertQuery = @"
                        INSERT INTO equities_master (symbol, company_name, series, listing_date, isin, face_value)
                        VALUES (@sym, @name, @ser, @ld, @isin, @fv)
                        ON CONFLICT(symbol) DO UPDATE SET
                            company_name = excluded.company_name,
                            series = excluded.series,
                            listing_date = excluded.listing_date,
                            isin = excluded.isin,
                            face_value = excluded.face_value;";

                    using (var cmd = new SQLiteCommand(insertQuery, conn))
                    {
                        foreach (var item in items)
                        {
                            cmd.Parameters.Clear();
                            cmd.Parameters.AddWithValue("@sym", item.Symbol ?? "");
                            cmd.Parameters.AddWithValue("@name", item.CompanyName ?? "");
                            cmd.Parameters.AddWithValue("@ser", item.Series ?? "EQ");
                            cmd.Parameters.AddWithValue("@ld", item.ListingDate ?? "");
                            cmd.Parameters.AddWithValue("@isin", item.Isin ?? "");
                            cmd.Parameters.AddWithValue("@fv", item.FaceValue);
                            cmd.ExecuteNonQuery();
                        }
                    }

                    // Update FTS virtual table
                    try
                    {
                        using (var clearCmd = new SQLiteCommand("DELETE FROM equities_fts;", conn))
                        {
                            clearCmd.ExecuteNonQuery();
                        }
                        using (var ftsCmd = new SQLiteCommand("INSERT INTO equities_fts (symbol, company_name) VALUES (@sym, @name);", conn))
                        {
                            foreach (var item in items)
                            {
                                ftsCmd.Parameters.Clear();
                                ftsCmd.Parameters.AddWithValue("@sym", item.Symbol ?? "");
                                ftsCmd.Parameters.AddWithValue("@name", item.CompanyName ?? "");
                                ftsCmd.ExecuteNonQuery();
                            }
                        }
                    }
                    catch (Exception exFts)
                    {
                        Console.WriteLine("[WARNING] equities_fts sync: " + exFts.Message);
                    }

                    transaction.Commit();
                }
            }
        }

        public static List<EquityMasterItem> SearchEquities(string query, int limit = 25)
        {
            var list = new List<EquityMasterItem>();
            if (string.IsNullOrWhiteSpace(query)) return list;
            string clean = query.Trim();

            using (var conn = GetConnection())
            {
                conn.Open();

                // 1. Try FTS match first
                bool ftsWorked = false;
                try
                {
                    string ftsQuery = clean.Replace("\"", "").Replace("'", "").Replace("*", "").Trim() + "*";
                    string ftsSql = @"
                        SELECT e.symbol, e.company_name, e.series, e.listing_date, e.isin, e.face_value,
                               e.market_cap, e.mcap_category, e.mcap_rank, e.current_price, e.user_category, e.last_mcap_update
                        FROM equities_master e
                        JOIN equities_fts f ON f.symbol = e.symbol
                        WHERE equities_fts MATCH @match
                        ORDER BY 
                            CASE WHEN e.symbol = @exact THEN 0
                                 WHEN e.symbol LIKE @prefix THEN 1
                                 WHEN e.company_name LIKE @prefix THEN 2
                                 ELSE 3 END,
                            e.symbol ASC
                        LIMIT @lim;";

                    using (var cmd = new SQLiteCommand(ftsSql, conn))
                    {
                        cmd.Parameters.AddWithValue("@match", ftsQuery);
                        cmd.Parameters.AddWithValue("@exact", clean.ToUpperInvariant());
                        cmd.Parameters.AddWithValue("@prefix", clean.ToUpperInvariant() + "%");
                        cmd.Parameters.AddWithValue("@lim", limit);

                        using (var reader = cmd.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                list.Add(new EquityMasterItem
                                {
                                    Symbol = reader["symbol"].ToString(),
                                    CompanyName = reader["company_name"].ToString(),
                                    Series = reader["series"].ToString(),
                                    ListingDate = reader["listing_date"].ToString(),
                                    Isin = reader["isin"].ToString(),
                                    FaceValue = reader["face_value"] != DBNull.Value ? Convert.ToDouble(reader["face_value"]) : 0.0,
                                    MarketCap = reader["market_cap"] != DBNull.Value ? Convert.ToDouble(reader["market_cap"]) : 0.0,
                                    MarketCapCategory = reader["mcap_category"] != DBNull.Value ? reader["mcap_category"].ToString() : "",
                                    MarketCapRank = reader["mcap_rank"] != DBNull.Value ? Convert.ToInt32(reader["mcap_rank"]) : 0,
                                    CurrentPrice = reader["current_price"] != DBNull.Value ? Convert.ToDouble(reader["current_price"]) : 0.0,
                                    UserCategory = reader["user_category"] != DBNull.Value ? reader["user_category"].ToString() : "",
                                    LastMcapUpdate = reader["last_mcap_update"] != DBNull.Value ? reader["last_mcap_update"].ToString() : ""
                                });
                            }
                        }
                    }
                    ftsWorked = true;
                }
                catch
                {
                    ftsWorked = false;
                }

                // 2. Fallback to standard indexed search if FTS returned nothing or failed
                if (!ftsWorked || list.Count == 0)
                {
                    string standardSql = @"
                        SELECT symbol, company_name, series, listing_date, isin, face_value,
                               market_cap, mcap_category, mcap_rank, current_price, user_category, last_mcap_update
                        FROM equities_master
                        WHERE symbol LIKE @prefix OR symbol LIKE @any OR company_name LIKE @any
                        ORDER BY 
                            CASE WHEN symbol = @exact THEN 0
                                 WHEN symbol LIKE @prefix THEN 1
                                 WHEN company_name LIKE @prefix THEN 2
                                 ELSE 3 END,
                            symbol ASC
                        LIMIT @lim;";

                    using (var cmd = new SQLiteCommand(standardSql, conn))
                    {
                        cmd.Parameters.AddWithValue("@exact", clean.ToUpperInvariant());
                        cmd.Parameters.AddWithValue("@prefix", clean.ToUpperInvariant() + "%");
                        cmd.Parameters.AddWithValue("@any", "%" + clean + "%");
                        cmd.Parameters.AddWithValue("@lim", limit);

                        using (var reader = cmd.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                string sym = reader["symbol"].ToString();
                                if (!list.Any(x => string.Equals(x.Symbol, sym, StringComparison.OrdinalIgnoreCase)))
                                {
                                    list.Add(new EquityMasterItem
                                    {
                                        Symbol = sym,
                                        CompanyName = reader["company_name"].ToString(),
                                        Series = reader["series"].ToString(),
                                        ListingDate = reader["listing_date"].ToString(),
                                        Isin = reader["isin"].ToString(),
                                        FaceValue = reader["face_value"] != DBNull.Value ? Convert.ToDouble(reader["face_value"]) : 0.0,
                                        MarketCap = reader["market_cap"] != DBNull.Value ? Convert.ToDouble(reader["market_cap"]) : 0.0,
                                        MarketCapCategory = reader["mcap_category"] != DBNull.Value ? reader["mcap_category"].ToString() : "",
                                        MarketCapRank = reader["mcap_rank"] != DBNull.Value ? Convert.ToInt32(reader["mcap_rank"]) : 0,
                                        CurrentPrice = reader["current_price"] != DBNull.Value ? Convert.ToDouble(reader["current_price"]) : 0.0,
                                        UserCategory = reader["user_category"] != DBNull.Value ? reader["user_category"].ToString() : "",
                                        LastMcapUpdate = reader["last_mcap_update"] != DBNull.Value ? reader["last_mcap_update"].ToString() : ""
                                    });
                                }
                            }
                        }
                    }
                }
            }
            return list;
        }

        public static List<string> GetAllEquitySymbols()
        {
            var list = new List<string>();
            using (var conn = GetConnection())
            {
                conn.Open();
                using (var cmd = new SQLiteCommand("SELECT symbol FROM equities_master ORDER BY symbol ASC;", conn))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(reader["symbol"].ToString());
                    }
                }
            }
            return list;
        }

        public static void UpdateEquitiesMarketCap(Dictionary<string, Tuple<double, double>> quoteData)
        {
            if (quoteData == null || quoteData.Count == 0) return;

            // 1. Sort symbols by market cap descending to compute exact market cap rank
            // Tuple: Item1 = Price, Item2 = MarketCap
            var rankedList = quoteData
                .Where(kvp => kvp.Value.Item2 > 0)
                .OrderByDescending(kvp => kvp.Value.Item2)
                .ToList();

            var rankMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rankedList.Count; i++)
            {
                rankMap[rankedList[i].Key] = i + 1; // 1-based rank
            }

            string nowIso = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            using (var conn = GetConnection())
            {
                conn.Open();
                using (var transaction = conn.BeginTransaction())
                {
                    string updateSql = @"
                        UPDATE equities_master
                        SET market_cap = @mcap,
                            mcap_category = @cat,
                            mcap_rank = @rank,
                            current_price = @price,
                            last_mcap_update = @update_time
                        WHERE symbol = @sym;";

                    using (var cmd = new SQLiteCommand(updateSql, conn))
                    {
                        foreach (var kvp in quoteData)
                        {
                            string sym = kvp.Key;
                            double price = kvp.Value.Item1;
                            double mcap = kvp.Value.Item2;

                            int rank = 0;
                            if (rankMap.ContainsKey(sym))
                            {
                                rank = rankMap[sym];
                            }

                            string cat = MarketCapHelper.GetCategoryByRank(rank);

                            cmd.Parameters.Clear();
                            cmd.Parameters.AddWithValue("@sym", sym);
                            cmd.Parameters.AddWithValue("@price", price);
                            cmd.Parameters.AddWithValue("@mcap", mcap);
                            cmd.Parameters.AddWithValue("@cat", cat);
                            cmd.Parameters.AddWithValue("@rank", rank);
                            cmd.Parameters.AddWithValue("@update_time", nowIso);
                            cmd.ExecuteNonQuery();
                        }
                    }

                    transaction.Commit();
                }
            }
        }

        public static void UpdateEquitiesFromBhavcopy(List<BhavcopyStockItem> items)
        {
            if (items == null || items.Count == 0) return;

            string nowIso = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            using (var conn = GetConnection())
            {
                conn.Open();
                using (var transaction = conn.BeginTransaction())
                {
                    string updateSql = @"
                        UPDATE equities_master
                        SET current_price = @price,
                            market_cap = @mcap,
                            mcap_category = @cat,
                            mcap_rank = @rank,
                            volume = @vol,
                            last_mcap_update = @update_time
                        WHERE symbol = @sym;";

                    using (var cmd = new SQLiteCommand(updateSql, conn, transaction))
                    {
                        cmd.Parameters.Add("@price", System.Data.DbType.Double);
                        cmd.Parameters.Add("@mcap", System.Data.DbType.Double);
                        cmd.Parameters.Add("@cat", System.Data.DbType.String);
                        cmd.Parameters.Add("@rank", System.Data.DbType.Int32);
                        cmd.Parameters.Add("@vol", System.Data.DbType.Double);
                        cmd.Parameters.Add("@update_time", System.Data.DbType.String);
                        cmd.Parameters.Add("@sym", System.Data.DbType.String);

                        foreach (var item in items)
                        {
                            cmd.Parameters["@price"].Value = item.ClosePrice;
                            cmd.Parameters["@mcap"].Value = item.MarketCap;
                            cmd.Parameters["@cat"].Value = item.CapCategory ?? "-";
                            cmd.Parameters["@rank"].Value = item.Rank;
                            cmd.Parameters["@vol"].Value = item.Volume;
                            cmd.Parameters["@update_time"].Value = nowIso;
                            cmd.Parameters["@sym"].Value = item.Symbol;
                            cmd.ExecuteNonQuery();
                        }
                    }

                    transaction.Commit();
                }
            }
        }

        public static void UpdateEtfsFromBhavcopy(Dictionary<string, Tuple<double, double>> etfData)
        {
            if (etfData == null || etfData.Count == 0) return;
            using (var conn = GetConnection())
            {
                conn.Open();
                using (var transaction = conn.BeginTransaction())
                {
                    string updateSql = "UPDATE etfs SET last_price = @lp, volume = @vol WHERE symbol = @sym;";
                    using (var cmd = new SQLiteCommand(updateSql, conn, transaction))
                    {
                        cmd.Parameters.Add("@lp", System.Data.DbType.Double);
                        cmd.Parameters.Add("@vol", System.Data.DbType.Double);
                        cmd.Parameters.Add("@sym", System.Data.DbType.String);

                        foreach (var kvp in etfData)
                        {
                            cmd.Parameters["@lp"].Value = kvp.Value.Item1;
                            cmd.Parameters["@vol"].Value = kvp.Value.Item2;
                            cmd.Parameters["@sym"].Value = kvp.Key;
                            cmd.ExecuteNonQuery();
                        }
                    }
                    transaction.Commit();
                }
            }
        }

        public static List<MasterSymbolItem> GetAllMasterSymbols(string segmentFilter = "All", string capFilter = "All", string search = null)
        {
            var list = new List<MasterSymbolItem>();
            string cleanSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

            using (var conn = GetConnection())
            {
                conn.Open();

                bool includeStocks = string.Equals(segmentFilter, "All", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(segmentFilter, "Stocks", StringComparison.OrdinalIgnoreCase);
                bool includeEtfs = string.Equals(segmentFilter, "All", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(segmentFilter, "ETFs", StringComparison.OrdinalIgnoreCase);

                // 1. Fetch Stocks
                if (includeStocks)
                {
                    string stockSql = @"
                        SELECT symbol, company_name, series, listing_date, current_price, market_cap, mcap_category, mcap_rank, volume, user_category, last_mcap_update
                        FROM equities_master
                        WHERE 1=1";

                    if (!string.IsNullOrEmpty(capFilter) && !string.Equals(capFilter, "All", StringComparison.OrdinalIgnoreCase))
                    {
                        stockSql += " AND mcap_category = @cap";
                    }

                    if (!string.IsNullOrEmpty(cleanSearch))
                    {
                        stockSql += " AND (symbol LIKE @q OR company_name LIKE @q OR user_category LIKE @q OR listing_date LIKE @q)";
                    }

                    stockSql += " ORDER BY CASE WHEN mcap_rank > 0 THEN mcap_rank ELSE 999999 END ASC, symbol ASC;";

                    using (var cmd = new SQLiteCommand(stockSql, conn))
                    {
                        if (!string.IsNullOrEmpty(capFilter) && !string.Equals(capFilter, "All", StringComparison.OrdinalIgnoreCase))
                        {
                            cmd.Parameters.AddWithValue("@cap", capFilter);
                        }
                        if (!string.IsNullOrEmpty(cleanSearch))
                        {
                            cmd.Parameters.AddWithValue("@q", "%" + cleanSearch + "%");
                        }

                        using (var reader = cmd.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                list.Add(new MasterSymbolItem
                                {
                                    Symbol = reader["symbol"].ToString(),
                                    Name = reader["company_name"].ToString(),
                                    Segment = "Stock",
                                    SubCategory = reader["series"] != DBNull.Value ? reader["series"].ToString() : "",
                                    ListingDate = reader["listing_date"] != DBNull.Value ? reader["listing_date"].ToString() : "-",
                                    CurrentPrice = reader["current_price"] != DBNull.Value ? Convert.ToDouble(reader["current_price"]) : 0.0,
                                    MarketCap = reader["market_cap"] != DBNull.Value ? Convert.ToDouble(reader["market_cap"]) : 0.0,
                                    MarketCapCategory = reader["mcap_category"] != DBNull.Value ? reader["mcap_category"].ToString() : "-",
                                    MarketCapRank = reader["mcap_rank"] != DBNull.Value ? Convert.ToInt32(reader["mcap_rank"]) : 0,
                                    Volume = reader["volume"] != DBNull.Value ? Convert.ToDouble(reader["volume"]) : 0.0,
                                    UserCategory = reader["user_category"] != DBNull.Value ? reader["user_category"].ToString() : "",
                                    LastUpdated = reader["last_mcap_update"] != DBNull.Value ? reader["last_mcap_update"].ToString() : ""
                                });
                            }
                        }
                    }
                }

                // 2. Fetch ETFs (if capFilter is "All", since ETFs don't have MarketCap rank)
                if (includeEtfs && (string.Equals(capFilter, "All", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(capFilter)))
                {
                    string etfSql = @"
                        SELECT symbol, security_name, underlying, sub_category, volume, last_price, user_category
                        FROM etfs
                        WHERE 1=1";

                    if (!string.IsNullOrEmpty(cleanSearch))
                    {
                        etfSql += " AND (symbol LIKE @q OR security_name LIKE @q OR underlying LIKE @q OR sub_category LIKE @q OR user_category LIKE @q)";
                    }

                    etfSql += " ORDER BY volume DESC, symbol ASC;";

                    using (var cmd = new SQLiteCommand(etfSql, conn))
                    {
                        if (!string.IsNullOrEmpty(cleanSearch))
                        {
                            cmd.Parameters.AddWithValue("@q", "%" + cleanSearch + "%");
                        }

                        using (var reader = cmd.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                string subCat = reader["sub_category"] != DBNull.Value ? reader["sub_category"].ToString() : "";
                                if (string.IsNullOrWhiteSpace(subCat)) subCat = reader["underlying"] != DBNull.Value ? reader["underlying"].ToString() : "";

                                list.Add(new MasterSymbolItem
                                {
                                    Symbol = reader["symbol"].ToString(),
                                    Name = reader["security_name"] != DBNull.Value ? reader["security_name"].ToString() : "",
                                    Segment = "ETF",
                                    SubCategory = subCat,
                                    ListingDate = "-",
                                    CurrentPrice = reader["last_price"] != DBNull.Value ? Convert.ToDouble(reader["last_price"]) : 0.0,
                                    MarketCap = 0.0,
                                    MarketCapCategory = "ETF",
                                    MarketCapRank = 0,
                                    Volume = reader["volume"] != DBNull.Value ? Convert.ToDouble(reader["volume"]) : 0.0,
                                    UserCategory = reader["user_category"] != DBNull.Value ? reader["user_category"].ToString() : "",
                                    LastUpdated = ""
                                });
                            }
                        }
                    }
                }
            }

            return list;
        }

        public static List<MasterSymbolItem> GetAllMasterSymbols(string capFilter = "All", string search = null)
        {
            return GetAllMasterSymbols("All", capFilter, search);
        }

        public static void SaveUserCategory(string symbol, string segment, string userCategory)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return;
            string cleanSym = symbol.Trim().ToUpperInvariant();
            string cleanCat = userCategory != null ? userCategory.Trim() : "";

            using (var conn = GetConnection())
            {
                conn.Open();
                if (string.Equals(segment, "ETF", StringComparison.OrdinalIgnoreCase))
                {
                    using (var cmd = new SQLiteCommand("UPDATE etfs SET user_category = @cat WHERE symbol = @sym;", conn))
                    {
                        cmd.Parameters.AddWithValue("@cat", cleanCat);
                        cmd.Parameters.AddWithValue("@sym", cleanSym);
                        cmd.ExecuteNonQuery();
                    }
                }
                else
                {
                    using (var cmd = new SQLiteCommand("UPDATE equities_master SET user_category = @cat WHERE symbol = @sym;", conn))
                    {
                        cmd.Parameters.AddWithValue("@cat", cleanCat);
                        cmd.Parameters.AddWithValue("@sym", cleanSym);
                        cmd.ExecuteNonQuery();
                    }
                }
            }
        }

        public static int GetEquitiesMasterCount()
        {
            using (var conn = GetConnection())
            {
                conn.Open();
                using (var cmd = new SQLiteCommand("SELECT COUNT(*) FROM equities_master;", conn))
                {
                    var result = cmd.ExecuteScalar();
                    return result != null && result != DBNull.Value ? Convert.ToInt32(result) : 0;
                }
            }
        }

        #endregion

        #region Daily Downloads & Cache Tracker

        public static void UpdateDownloadStatus(string resourceKey, string resourceName, string sourceUrl, string status, int recordCount)
        {
            if (string.IsNullOrEmpty(resourceKey)) return;
            using (var conn = GetConnection())
            {
                conn.Open();
                string sql = @"
                    INSERT INTO download_tracker (resource_key, resource_name, source_url, status, last_download_time, record_count)
                    VALUES (@key, @name, @url, @status, @time, @cnt)
                    ON CONFLICT(resource_key) DO UPDATE SET
                        resource_name = excluded.resource_name,
                        source_url = excluded.source_url,
                        status = excluded.status,
                        last_download_time = excluded.last_download_time,
                        record_count = excluded.record_count;";

                using (var cmd = new SQLiteCommand(sql, conn))
                {
                    cmd.Parameters.AddWithValue("@key", resourceKey);
                    cmd.Parameters.AddWithValue("@name", resourceName ?? resourceKey);
                    cmd.Parameters.AddWithValue("@url", sourceUrl ?? "");
                    cmd.Parameters.AddWithValue("@status", status ?? "Success");
                    cmd.Parameters.AddWithValue("@time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                    cmd.Parameters.AddWithValue("@cnt", recordCount);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        public static DownloadStatusItem GetDownloadStatus(string resourceKey)
        {
            using (var conn = GetConnection())
            {
                conn.Open();
                string sql = "SELECT resource_key, resource_name, source_url, status, last_download_time, record_count FROM download_tracker WHERE resource_key = @key;";
                using (var cmd = new SQLiteCommand(sql, conn))
                {
                    cmd.Parameters.AddWithValue("@key", resourceKey);
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            return new DownloadStatusItem
                            {
                                ResourceKey = reader["resource_key"].ToString(),
                                ResourceName = reader["resource_name"].ToString(),
                                SourceUrl = reader["source_url"].ToString(),
                                Status = reader["status"].ToString(),
                                LastDownloadTime = reader["last_download_time"].ToString(),
                                RecordCount = reader["record_count"] != DBNull.Value ? Convert.ToInt32(reader["record_count"]) : 0
                            };
                        }
                    }
                }
            }
            return null;
        }

        public static List<DownloadStatusItem> GetAllDownloadStatuses()
        {
            var list = new List<DownloadStatusItem>();
            using (var conn = GetConnection())
            {
                conn.Open();
                string sql = "SELECT resource_key, resource_name, source_url, status, last_download_time, record_count FROM download_tracker ORDER BY resource_name ASC;";
                using (var cmd = new SQLiteCommand(sql, conn))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(new DownloadStatusItem
                        {
                            ResourceKey = reader["resource_key"].ToString(),
                            ResourceName = reader["resource_name"].ToString(),
                            SourceUrl = reader["source_url"].ToString(),
                            Status = reader["status"].ToString(),
                            LastDownloadTime = reader["last_download_time"].ToString(),
                            RecordCount = reader["record_count"] != DBNull.Value ? Convert.ToInt32(reader["record_count"]) : 0
                        });
                    }
                }
            }
            return list;
        }

        #endregion
    }

    public class DetailedCharges
    {
        public double STT { get; set; }
        public double ExchangeFees { get; set; }
        public double SEBI { get; set; }
        public double StampDuty { get; set; }
        public double GST { get; set; }
        public double TotalOtherCharges { get; set; }
    }
}
