# AnchorIQ

> Fast Windows desktop equity scanner, Anchored VWAP (AVWAP) cloud visualizer, and paper-trading workbench for NSE stocks, ETFs, and global macro instruments.

**AnchorIQ** combines a native **C# WPF (.NET Framework 4.8)** backend, an **O(1) packed binary candle cache**, and **TradingView Advanced Charting Library** inside WebView2 to deliver instant chart switching and parallel multi-core AVWAP scanning.

---

## Features

- **Blazing-Fast Day-Timeframe Charts**
  - Loads daily OHLCV candles from a packed binary cache (`candles_cache.bin`, 48 bytes/bar) with an in-memory index for O(1) disk seeks.
  - Skips AVWAP calculation entirely when AVWAP overlay is disabled; runs `Parallel.For` off the UI thread when enabled.
  - Non-blocking background layout/drawing auto-save in TradingView WebView2 (`scanner_chart.html`).
  - Live candle streaming guard prevents previous-stock ticks from bleeding onto newly selected charts.

- **AVWAP Cloud Scanner**
  - Parallel multi-core scanning directly from `candles_cache.bin` on `D`/`W`/`M` timeframes.
  - Focused strategies:
    - **Custom AVWAP Cloud (Near Top)**
    - **Tight Blue AVWAP Band (<5%)**
  - Relative Strength (RS) vs. NIFTY 50 ratio tracking and reversal filtering.

- **Pure C# Parallel Data Engine**
  - Replaces Python `yfinance` with a fast, in-process C# parallel Yahoo Finance `v8/finance/chart` downloader (`NseScraper.cs`).
  - **Automatic Split/Bonus Detection & Self-Healing**: Compares newly downloaded daily closes against cached SQLite candles on overlapping dates. Any retroactive adjustment >15% automatically triggers a full adjusted history re-download (`period1=0`) and refreshes the `.bin` cache.
  - Daily 15:50 IST automated EOD updater.

- **Paper Trading & Portfolio Management**
  - Simulated Buy/Sell execution with two-way Quantity ↔ Amount synchronization.
  - Stop Loss & Target guidelines drawn directly on the TradingView chart.
  - Real-time P&L tracking with brokerage/tax breakdown (STT, GST, Exchange, SEBI, Stamp Duty).

- **Data Management Utilities**
  - **Master Directory** (NSE Equity Master & Bhavcopy market cap ranking).
  - **DB Manager** & **ETF DB Manager** for inspecting and updating cached candles.
  - **Download Tracker**, **Stock Info** fundamentals viewer, **Settings**, and **Live Log Viewer**.

---

## Architecture

| Component | Technology |
|---|---|
| Desktop Shell & Compute | C# WPF (.NET Framework 4.8), `Parallel.For`, `SemaphoreSlim` |
| Charting | TradingView Advanced Charting Library v29.5.0 via WebView2 |
| Local Database | SQLite (`screener_cache.db`, WAL mode) |
| High-Speed Daily Cache | Packed binary store (`candles_cache.bin` + `candles_index.bin`) |
| Market Data | Yahoo Finance HTTP API (`v7`/`v8`/`v10`) & NSE Archives/APIs |

### Key Files

```text
├── MainWindow.xaml / .cs          # Main 3-tab UI (Chart, Trades, Master Directory), scanner, EOD timer
├── BinaryCandleCache.cs           # O(1) packed binary cache with in-memory index
├── DatabaseHelper.cs              # SQLite schema, migrations, candles, trades, drawings
├── NseScraper.cs                  # Pure C# parallel downloader, NSE scrapers, split/bonus auto-fix
├── Models.cs                      # Data models (ScanResult, Trade, Candle, AppLogger)
├── Settings.cs                    # settings.json persistence
├── scanner_chart.html             # TradingView Charting Library WebView2 host & C#-JS bridge
├── TradeChartWindow.xaml / .cs    # Popup chart with Entry / SL / Target lines
├── StockInfoWindow.xaml / .cs     # Company profile & financials chart
├── DbManagerWindow.xaml / .cs     # Daily stock cache manager
├── EtfDbManagerWindow.xaml / .cs  # ETF historical data manager
├── DownloadTrackerWindow.xaml/.cs # Daily NSE dataset sync tracker
├── SettingsWindow.xaml / .cs      # App settings dialog
└── LogWindow.xaml / .cs           # Live application log viewer
```

---

## Getting Started

### Prerequisites
- Windows 10/11
- .NET Framework 4.8
- Microsoft Edge WebView2 Runtime

### Quick Run (No Build Needed)
After cloning or downloading the ZIP, just double-click **`EquityAvwapApp.exe`** (or **`Run_AnchorIQ.bat`**).

All required runtime DLLs, `charting_library`, `scanner_chart.html`, `EQUITY_L.csv`, and `nse_etf_data.csv` are already included in the repo root.

> **Note:** On first launch, AnchorIQ automatically creates `screener_cache.db`, `candles_cache.bin`, and `settings.json` locally (excluded from Git because the populated database/cache files exceed GitHub's 100 MB file limit). Use **Download Tracker** / **DB Manager** to sync historical candles.

### Build from Source (Optional)
```powershell
MSBuild.exe EquityAvwapApp.csproj /property:Configuration=Debug /t:Build
.\bin\Debug\EquityAvwapApp.exe
```
