# TradingView Advanced Charting Library Package

This package contains the complete standalone **TradingView Advanced Charts** library and HTML runner template, configured for desktop and web applications. It can be directly embedded into **WPF / C# (WebView2)**, **Python (PySide6 / PyQt6 QWebEngineView)**, or **Electron / Browser**.

---

## 📁 Package Contents

```
tradingview_advanced_chart_package/
├── charting_library/              # Full TradingView Advanced Charting Library (v29.5.0)
│   ├── bundles/                  # All JS, CSS, and SVG chunks/modules
│   ├── charting_library.standalone.js
│   ├── charting_library.js
│   ├── charting_library.d.ts
│   └── customTvStyles.css
├── charting_library.standalone.js # Standalone build in root for easy relative import
├── advanced_chart.html           # Universal, modular HTML runner with multi-timeframe & live ticks
├── scanner_chart.html            # The production runner used in the Equity AVWAP screener app
└── README.md                     # This integration & migration guide
```

---

## 🚀 Migrating from Lightweight Charts to Advanced Charts

| Feature | Lightweight Charts | TradingView Advanced Charts |
| :--- | :--- | :--- |
| **Drawing Tools** | None (manual canvas overlays) | Full native suite (Trend lines, Fib, Channels, Text) |
| **Indicators** | Code your own / None built-in | 100+ native indicators (RSI, MACD, Bollinger, EMAs) |
| **Timeframe Switching** | Re-instantiate or manually redraw | Native top toolbar with `1m`, `5m`, `15m`, `1h`, `1D` |
| **Drawings Persistence** | Difficult / custom serialization | Native `settings_adapter` + auto-save delegates |
| **Order / Position Lines** | Manual horizontal price lines | Native `chart.createOrderLine()` & `createPositionLine()` |

---

## 🛠️ How to Embed and Use in Your Apps

### 1. Python (PySide6 / PyQt6 QWebEngineView)

```python
import os
from PySide6.QtCore import QUrl
from PySide6.QtWebEngineWidgets import QWebEngineView

# 1. Point directly to advanced_chart.html
chart_path = os.path.abspath("tradingview_advanced_chart_package/advanced_chart.html")

view = QWebEngineView()
view.setUrl(QUrl.fromLocalFile(chart_path))

# 2. To feed historical data to the chart:
bars_json = """
{
  "symbol": "RELIANCE",
  "resolution": "60",
  "bars": [
    { "time": 1700000000000, "open": 2400.0, "high": 2420.0, "low": 2390.0, "close": 2415.0, "volume": 150000 },
    { "time": 1700003600000, "open": 2415.0, "high": 2435.0, "low": 2410.0, "close": 2428.0, "volume": 120000 }
  ]
}
"""
view.page().runJavaScript(f"loadHistoricalBars({bars_json});")

# 3. To stream a real-time price tick:
tick_json = '{"time": 1700003600000, "open": 2415.0, "high": 2440.0, "low": 2410.0, "close": 2438.5, "volume": 135000}'
view.page().runJavaScript(f"updateLastCandle({tick_json});")

# 4. To switch symbol programmatically:
view.page().runJavaScript("changeSymbol('TCS', '15');")
```

---

### 2. C# / WPF (Microsoft WebView2)

```csharp
// 1. Point WebView2 to the HTML file:
string htmlPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tradingview_advanced_chart_package", "advanced_chart.html");
await webView.EnsureCoreWebView2Async();
webView.CoreWebView2.Navigate(htmlPath);

// 2. Load historical bars:
string payload = JsonConvert.SerializeObject(new {
    symbol = "RELIANCE",
    resolution = "60",
    bars = myBarList // List<{ long time, double open, double high, double low, double close, double volume }>
});
await webView.CoreWebView2.ExecuteScriptAsync($"loadHistoricalBars({payload});");

// 3. Push real-time price tick:
string tick = JsonConvert.SerializeObject(new {
    time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    open = 2415.0,
    high = 2440.0,
    low = 2410.0,
    close = 2438.5,
    volume = 135000
});
await webView.CoreWebView2.ExecuteScriptAsync($"updateLastCandle({tick});");
```

---

## 📡 JavaScript API Reference (`advanced_chart.html`)

All methods are attached directly to `window`:

| Function | Arguments | Description |
| :--- | :--- | :--- |
| `loadHistoricalBars(payload)` | `{ symbol, resolution, bars }` | Pushes historical OHLCV data array to the chart and resets view. |
| `updateLastCandle(candle)` | `{ time, open, high, low, close, volume }` | Updates the live/forming candle or appends a new one. Dispatches to all active subscribers. |
| `changeSymbol(symbol, resolution)` | `symbol: string, resolution?: string` | Changes the current active ticker (e.g. `"NIFTYBEES"`, `"15"`). |
| `changeResolution(resolution)` | `resolution: string` | Changes timeframe (`"1"`, `"5"`, `"15"`, `"60"`, `"180"`, `"D"`). |
| `drawOrderLines(position, stopLoss)`| `position: number, stopLoss: number` | Draws interactive blue entry and red stop-loss lines on the chart. |

---

## 🔄 Host Communication Callbacks

When events happen inside the chart, `advanced_chart.html` invokes `sendHostMessage(action, payload)`. It automatically routes to:
- **C# WebView2**: `window.chrome.webview.postMessage(json)`
- **Python QWebChannel**: `window.pyBridge.onMessage(json)`
- **Web Browser / iframe**: `window.parent.postMessage(json, "*")`

Events sent by the chart:
1. `timeframe_changed`: Triggered when the user clicks a timeframe button (e.g., `1h`, `3h`, `D`).
   ```json
   { "action": "timeframe_changed", "symbol": "COFORGE", "resolution": "180" }
   ```
2. `request_bars`: Triggered when TradingView requests more historical data.
   ```json
   { "action": "request_bars", "symbol": "COFORGE", "resolution": "60", "from": 1690000000, "to": 1700000000 }
   ```
3. `chart_status`: Status message to display in the host app status bar.
   ```json
   { "action": "chart_status", "message": "🟢 Subscribed real-time: COFORGE (60)" }
   ```
4. `save_setting` / `remove_setting`: Key-value persistence for chart indicators and user preferences.
