using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace EquityAvwapApp
{
    /// <summary>
    /// High-speed packed binary cache for daily OHLCV candles.
    /// Stores all symbols contiguously in candles_cache.bin (48 bytes per candle)
    /// with an index in candles_index.bin for O(1) symbol lookup and single-pass bulk loading.
    /// </summary>
    public static class BinaryCandleCache
    {
        private const uint IndexMagic = 0x43415657; // "WAVC"
        private const int FormatVersion = 1;
        private const int RecordSizeBytes = 48; // long(8) + 4*double(32) + long(8)

        private static readonly object CacheLock = new object();
        private static volatile bool _isDirty = false;
        private static Dictionary<string, SymbolIndexEntry> _cachedIndex = null;
        private static DateTime _cachedIndexWriteUtc = DateTime.MinValue;

        public static string DataFilePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "candles_cache.bin"); }
        }

        public static string IndexFilePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "candles_index.bin"); }
        }

        public class SymbolIndexEntry
        {
            public string Symbol { get; set; }
            public long ByteOffset { get; set; }
            public int Count { get; set; }
            public long FirstTimestamp { get; set; }
            public long LastTimestamp { get; set; }
        }

        public class CacheStats
        {
            public bool Exists { get; set; }
            public bool IsDirty { get; set; }
            public int SymbolCount { get; set; }
            public long TotalCandles { get; set; }
            public double FileSizeMb { get; set; }
            public DateTime LastBuiltUtc { get; set; }
            public long RebuildDurationMs { get; set; }
        }

        public static void MarkDirty()
        {
            _isDirty = true;
            _cachedIndex = null;
        }

        public static bool NeedsRebuild()
        {
            if (_isDirty) return true;
            if (!File.Exists(DataFilePath) || !File.Exists(IndexFilePath)) return true;
            return false;
        }

        public static CacheStats GetStats()
        {
            var stats = new CacheStats
            {
                Exists = File.Exists(DataFilePath) && File.Exists(IndexFilePath),
                IsDirty = _isDirty
            };

            if (!stats.Exists) return stats;

            try
            {
                var fi = new FileInfo(DataFilePath);
                stats.FileSizeMb = fi.Length / (1024.0 * 1024.0);
                stats.LastBuiltUtc = fi.LastWriteTimeUtc;

                var index = ReadIndexInternal();
                stats.SymbolCount = index.Count;
                long total = 0;
                foreach (var entry in index.Values)
                {
                    total += entry.Count;
                }
                stats.TotalCandles = total;
            }
            catch { }

            return stats;
        }

        /// <summary>
        /// Rebuilds candles_cache.bin and candles_index.bin from SQLite daily_candles in a single sequential pass.
        /// </summary>
        public static CacheStats RebuildFromDatabase()
        {
            lock (CacheLock)
            {
                var sw = Stopwatch.StartNew();
                string tempDataPath = DataFilePath + ".tmp";
                string tempIndexPath = IndexFilePath + ".tmp";

                var indexEntries = new List<SymbolIndexEntry>();
                long totalCandles = 0;

                try
                {
                    using (var conn = DatabaseHelper.GetConnection())
                    {
                        conn.Open();
                        string sql = "SELECT symbol, date, open, high, low, close, volume FROM daily_candles ORDER BY symbol ASC, date ASC;";
                        using (var cmd = new SQLiteCommand(sql, conn))
                        {
                            cmd.CommandTimeout = 120;
                            using (var reader = cmd.ExecuteReader())
                            using (var dataFs = new FileStream(tempDataPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144))
                            using (var dataBw = new BinaryWriter(dataFs))
                            {
                                string currentSymbol = null;
                                long currentOffset = 0;
                                int currentCount = 0;
                                long firstTs = 0;
                                long lastTs = 0;

                                while (reader.Read())
                                {
                                    string sym = reader["symbol"].ToString().Trim().ToUpperInvariant();
                                    string dateStr = reader["date"].ToString();
                                    DateTime dt;
                                    if (!DateTime.TryParseExact(dateStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dt))
                                    {
                                        if (!DateTime.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dt))
                                        {
                                            continue;
                                        }
                                    }

                                    long ts = (long)(dt.Date - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                                    double open = Convert.ToDouble(reader["open"]);
                                    double high = Convert.ToDouble(reader["high"]);
                                    double low = Convert.ToDouble(reader["low"]);
                                    double close = Convert.ToDouble(reader["close"]);
                                    long volume = Convert.ToInt64(reader["volume"]);

                                    if (!string.Equals(sym, currentSymbol, StringComparison.Ordinal))
                                    {
                                        if (currentSymbol != null && currentCount > 0)
                                        {
                                            indexEntries.Add(new SymbolIndexEntry
                                            {
                                                Symbol = currentSymbol,
                                                ByteOffset = currentOffset,
                                                Count = currentCount,
                                                FirstTimestamp = firstTs,
                                                LastTimestamp = lastTs
                                            });
                                        }

                                        currentSymbol = sym;
                                        currentOffset = dataFs.Position;
                                        currentCount = 0;
                                        firstTs = ts;
                                    }

                                    dataBw.Write(ts);
                                    dataBw.Write(open);
                                    dataBw.Write(high);
                                    dataBw.Write(low);
                                    dataBw.Write(close);
                                    dataBw.Write(volume);

                                    lastTs = ts;
                                    currentCount++;
                                    totalCandles++;
                                }

                                if (currentSymbol != null && currentCount > 0)
                                {
                                    indexEntries.Add(new SymbolIndexEntry
                                    {
                                        Symbol = currentSymbol,
                                        ByteOffset = currentOffset,
                                        Count = currentCount,
                                        FirstTimestamp = firstTs,
                                        LastTimestamp = lastTs
                                    });
                                }
                            }
                        }
                    }

                    // Write index file
                    using (var idxFs = new FileStream(tempIndexPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                    using (var idxBw = new BinaryWriter(idxFs, Encoding.UTF8))
                    {
                        idxBw.Write(IndexMagic);
                        idxBw.Write(FormatVersion);
                        idxBw.Write(DateTime.UtcNow.Ticks);
                        idxBw.Write(indexEntries.Count);

                        foreach (var entry in indexEntries)
                        {
                            idxBw.Write(entry.Symbol);
                            idxBw.Write(entry.ByteOffset);
                            idxBw.Write(entry.Count);
                            idxBw.Write(entry.FirstTimestamp);
                            idxBw.Write(entry.LastTimestamp);
                        }
                    }

                    // Atomic swap
                    if (File.Exists(DataFilePath)) File.Delete(DataFilePath);
                    File.Move(tempDataPath, DataFilePath);

                    if (File.Exists(IndexFilePath)) File.Delete(IndexFilePath);
                    File.Move(tempIndexPath, IndexFilePath);

                    _isDirty = false;
                    _cachedIndex = null;
                    _cachedIndexWriteUtc = DateTime.MinValue;
                    sw.Stop();

                    double sizeMb = File.Exists(DataFilePath) ? new FileInfo(DataFilePath).Length / (1024.0 * 1024.0) : 0.0;
                    Console.WriteLine(string.Format("[BIN CACHE] Rebuilt candles_cache.bin: {0} symbols, {1:N0} candles ({2:F2} MB) in {3} ms.",
                        indexEntries.Count, totalCandles, sizeMb, sw.ElapsedMilliseconds));

                    return new CacheStats
                    {
                        Exists = true,
                        IsDirty = false,
                        SymbolCount = indexEntries.Count,
                        TotalCandles = totalCandles,
                        FileSizeMb = sizeMb,
                        LastBuiltUtc = DateTime.UtcNow,
                        RebuildDurationMs = sw.ElapsedMilliseconds
                    };
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[ERROR] BinaryCandleCache.RebuildFromDatabase failed: " + ex.Message);
                    try { if (File.Exists(tempDataPath)) File.Delete(tempDataPath); } catch { }
                    try { if (File.Exists(tempIndexPath)) File.Delete(tempIndexPath); } catch { }
                    throw;
                }
            }
        }

        private static Dictionary<string, SymbolIndexEntry> ReadIndexInternal()
        {
            if (!File.Exists(IndexFilePath))
            {
                _cachedIndex = null;
                return new Dictionary<string, SymbolIndexEntry>(StringComparer.OrdinalIgnoreCase);
            }

            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(IndexFilePath);
            if (_cachedIndex != null && lastWriteUtc == _cachedIndexWriteUtc)
            {
                return _cachedIndex;
            }

            var dict = new Dictionary<string, SymbolIndexEntry>(StringComparer.OrdinalIgnoreCase);

            using (var fs = new FileStream(IndexFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
            using (var br = new BinaryReader(fs, Encoding.UTF8))
            {
                uint magic = br.ReadUInt32();
                int version = br.ReadInt32();
                if (magic != IndexMagic || version != FormatVersion)
                {
                    throw new InvalidDataException("Unsupported candles_index.bin format.");
                }

                long ticks = br.ReadInt64();
                int count = br.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    var entry = new SymbolIndexEntry
                    {
                        Symbol = br.ReadString(),
                        ByteOffset = br.ReadInt64(),
                        Count = br.ReadInt32(),
                        FirstTimestamp = br.ReadInt64(),
                        LastTimestamp = br.ReadInt64()
                    };
                    dict[entry.Symbol] = entry;
                }
            }

            _cachedIndex = dict;
            _cachedIndexWriteUtc = lastWriteUtc;
            return dict;
        }

        /// <summary>
        /// Loads all candles from candles_cache.bin in a single sequential pass.
        /// Optionally restricts each symbol to at most maxRecentCandlesPerSymbol latest bars to reduce GC/memory.
        /// </summary>
        public static Dictionary<string, Candle[]> LoadAllCandles(int maxRecentCandlesPerSymbol = 0)
        {
            if (NeedsRebuild())
            {
                RebuildFromDatabase();
            }

            lock (CacheLock)
            {
                var result = new Dictionary<string, Candle[]>(StringComparer.OrdinalIgnoreCase);
                if (!File.Exists(DataFilePath) || !File.Exists(IndexFilePath))
                {
                    return result;
                }

                var index = ReadIndexInternal();
                if (index.Count == 0) return result;

                byte[] allBytes = File.ReadAllBytes(DataFilePath);
                DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

                foreach (var kvp in index)
                {
                    var entry = kvp.Value;
                    if (entry.Count <= 0) continue;

                    int startIdx = 0;
                    int takeCount = entry.Count;
                    if (maxRecentCandlesPerSymbol > 0 && entry.Count > maxRecentCandlesPerSymbol)
                    {
                        startIdx = entry.Count - maxRecentCandlesPerSymbol;
                        takeCount = maxRecentCandlesPerSymbol;
                    }

                    long startByte = entry.ByteOffset + (long)startIdx * RecordSizeBytes;
                    if (startByte + (long)takeCount * RecordSizeBytes > allBytes.Length) continue;

                    var arr = new Candle[takeCount];
                    long pos = startByte;
                    for (int i = 0; i < takeCount; i++)
                    {
                        long ts = BitConverter.ToInt64(allBytes, (int)pos);
                        double open = BitConverter.ToDouble(allBytes, (int)pos + 8);
                        double high = BitConverter.ToDouble(allBytes, (int)pos + 16);
                        double low = BitConverter.ToDouble(allBytes, (int)pos + 24);
                        double close = BitConverter.ToDouble(allBytes, (int)pos + 32);
                        long vol = BitConverter.ToInt64(allBytes, (int)pos + 40);
                        pos += RecordSizeBytes;

                        arr[i] = new Candle
                        {
                            Timestamp = ts,
                            Date = epoch.AddSeconds(ts),
                            Open = open,
                            High = high,
                            Low = low,
                            Close = close,
                            Volume = vol
                        };
                    }

                    result[entry.Symbol] = arr;
                }

                return result;
            }
        }

        /// <summary>
        /// Reads a single symbol's candles directly from candles_cache.bin using O(1) byte offset seek.
        /// </summary>
        public static List<Candle> TryGetCandlesForSymbol(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return null;

            lock (CacheLock)
            {
                try
                {
                    if (!File.Exists(DataFilePath) || !File.Exists(IndexFilePath)) return null;

                    var index = ReadIndexInternal();
                    SymbolIndexEntry entry;
                    if (!index.TryGetValue(symbol.Trim().ToUpperInvariant(), out entry) || entry.Count <= 0)
                    {
                        return null;
                    }

                    int byteLen = entry.Count * RecordSizeBytes;
                    byte[] buf = new byte[byteLen];
                    using (var fs = new FileStream(DataFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        fs.Seek(entry.ByteOffset, SeekOrigin.Begin);
                        int read = fs.Read(buf, 0, byteLen);
                        if (read < byteLen) return null;
                    }

                    DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                    var list = new List<Candle>(entry.Count);
                    int pos = 0;
                    for (int i = 0; i < entry.Count; i++)
                    {
                        long ts = BitConverter.ToInt64(buf, pos);
                        double open = BitConverter.ToDouble(buf, pos + 8);
                        double high = BitConverter.ToDouble(buf, pos + 16);
                        double low = BitConverter.ToDouble(buf, pos + 24);
                        double close = BitConverter.ToDouble(buf, pos + 32);
                        long vol = BitConverter.ToInt64(buf, pos + 40);
                        pos += RecordSizeBytes;

                        list.Add(new Candle
                        {
                            Timestamp = ts,
                            Date = epoch.AddSeconds(ts),
                            Open = open,
                            High = high,
                            Low = low,
                            Close = close,
                            Volume = vol
                        });
                    }
                    return list;
                }
                catch
                {
                    return null;
                }
            }
        }
    }
}
