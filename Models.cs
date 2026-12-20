using System;

namespace EquityAvwapApp
{
    public struct InstrumentToken
    {
        public string TradingSymbol;
        public string Name;
        public double Strike;
        public string Expiry;
        public string InstrumentType;
        public string Exchange;
        public int LotSize;
        public string FileType;
    }

    public class Candle
    {
        public long Timestamp { get; set; }
        public DateTime Date { get; set; }
        public double Open { get; set; }
        public double High { get; set; }
        public double Low { get; set; }
        public double Close { get; set; }
        public long Volume { get; set; }
        public int OpenInterest { get; set; }
    }

    public class QuoteData
    {
        public double LastPrice { get; set; }
        public double NetChange { get; set; }
        public double NetChangePercent { get; set; }
        public double PreviousClose { get; set; }
    }

    public class ScanResult : System.ComponentModel.INotifyPropertyChanged
    {
        private string _stock;
        private string _tradingSymbol;
        private string _status;
        private string _rsStatus;
        private double _percentReturn;
        private double? _performanceRatio;

        public string Stock
        {
            get { return _stock; }
            set { _stock = value; OnPropertyChanged("Stock"); }
        }

        public string TradingSymbol
        {
            get { return _tradingSymbol; }
            set { _tradingSymbol = value; OnPropertyChanged("TradingSymbol"); }
        }

        public string Status
        {
            get { return _status; }
            set { _status = value; OnPropertyChanged("Status"); }
        }

        public string RsStatus
        {
            get { return _rsStatus; }
            set { _rsStatus = value; OnPropertyChanged("RsStatus"); }
        }

        public double PercentReturn
        {
            get { return _percentReturn; }
            set { _percentReturn = value; OnPropertyChanged("PercentReturn"); }
        }

        public double? PerformanceRatio
        {
            get { return _performanceRatio; }
            set { _performanceRatio = value; OnPropertyChanged("PerformanceRatio"); }
        }

        private bool _isFilteredIn = true;
        private double _rowOpacity = 1.0;

        public bool IsFilteredIn
        {
            get { return _isFilteredIn; }
            set
            {
                _isFilteredIn = value;
                OnPropertyChanged("IsFilteredIn");
                RowOpacity = value ? 1.0 : 0.4;
            }
        }

        public double RowOpacity
        {
            get { return _rowOpacity; }
            set { _rowOpacity = value; OnPropertyChanged("RowOpacity"); }
        }

        private double _distanceToCloud = 0.0;

        public double DistanceToCloud
        {
            get { return _distanceToCloud; }
            set { _distanceToCloud = value; OnPropertyChanged("DistanceToCloud"); }
        }

        private double _distanceToTopCloud = 0.0;
        public double DistanceToTopCloud
        {
            get { return _distanceToTopCloud; }
            set 
            { 
                _distanceToTopCloud = value; 
                OnPropertyChanged("DistanceToTopCloud"); 
                OnPropertyChanged("DistanceToTopCloudFormatted");
            }
        }

        public string DistanceToTopCloudFormatted
        {
            get
            {
                if (Math.Abs(_distanceToTopCloud) > 999) return "N/A";
                string sign = _distanceToTopCloud > 0 ? "+" : "";
                return string.Format("{0}{1:F1}%", sign, _distanceToTopCloud);
            }
        }

        private double _distanceToBottomCloud = 0.0;
        public double DistanceToBottomCloud
        {
            get { return _distanceToBottomCloud; }
            set { _distanceToBottomCloud = value; OnPropertyChanged("DistanceToBottomCloud"); }
        }

        private bool _isNearTopCloud = false;
        public bool IsNearTopCloud
        {
            get { return _isNearTopCloud; }
            set { _isNearTopCloud = value; OnPropertyChanged("IsNearTopCloud"); }
        }

        private bool _isReversal = false;

        public bool IsReversal
        {
            get { return _isReversal; }
            set { _isReversal = value; OnPropertyChanged("IsReversal"); }
        }

        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            var handler = PropertyChanged;
            if (handler != null)
            {
                handler(this, new System.ComponentModel.PropertyChangedEventArgs(name));
            }
        }
    }

    public static class AppLogger
    {
        private static readonly System.Text.StringBuilder _logBuffer = new System.Text.StringBuilder();
        private static readonly object _lock = new object();
        public static event Action<string> OnLogAdded;

        public static void Log(string message)
        {
            if (message == null) return;
            string formatted = string.Format("[{0:yyyy-MM-dd HH:mm:ss}] {1}", DateTime.Now, message);
            lock (_lock)
            {
                _logBuffer.AppendLine(formatted);
            }
            var handler = OnLogAdded;
            if (handler != null)
            {
                handler(formatted + Environment.NewLine);
            }

            try
            {
                System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "run_log.txt"), formatted + Environment.NewLine);
            }
            catch { }
        }

        public static string GetLogs()
        {
            lock (_lock)
            {
                return _logBuffer.ToString();
            }
        }

        public static void Clear()
        {
            lock (_lock)
            {
                _logBuffer.Clear();
            }
            try
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "run_log.txt"), string.Empty);
            }
            catch { }
        }
    }

    public class ConsoleWriter : System.IO.TextWriter
    {
        private readonly Action<string> _logAction;
        private readonly System.Text.StringBuilder _currentLine = new System.Text.StringBuilder();

        public ConsoleWriter(Action<string> logAction)
        {
            _logAction = logAction;
        }

        public override System.Text.Encoding Encoding
        {
            get { return System.Text.Encoding.UTF8; }
        }

        public override void Write(char value)
        {
            if (value == '\n')
            {
                _logAction(_currentLine.ToString().TrimEnd('\r'));
                _currentLine.Clear();
            }
            else
            {
                _currentLine.Append(value);
            }
        }

        public override void Write(string value)
        {
            if (value != null)
            {
                _logAction(value.TrimEnd('\r', '\n'));
            }
        }

        public override void WriteLine(string value)
        {
            if (value != null)
            {
                _logAction(value);
            }
        }
    }

    public class Trade : System.ComponentModel.INotifyPropertyChanged
    {
        private double _brokerage;
        private double _otherCharges;

        public double Brokerage
        {
            get { return _brokerage; }
            set { _brokerage = value; OnPropertyChanged("Brokerage"); }
        }

        private double _stt;
        private double _gst;
        private double _exchangeFees;
        private double _sebi;
        private double _stampDuty;

        public double STT
        {
            get { return _stt; }
            set { _stt = value; OnPropertyChanged("STT"); }
        }

        public double GST
        {
            get { return _gst; }
            set { _gst = value; OnPropertyChanged("GST"); }
        }

        public double ExchangeFees
        {
            get { return _exchangeFees; }
            set { _exchangeFees = value; OnPropertyChanged("ExchangeFees"); }
        }

        public double SEBI
        {
            get { return _sebi; }
            set { _sebi = value; OnPropertyChanged("SEBI"); }
        }

        public double StampDuty
        {
            get { return _stampDuty; }
            set { _stampDuty = value; OnPropertyChanged("StampDuty"); }
        }

        public double OtherCharges
        {
            get { return _otherCharges; }
            set { _otherCharges = value; OnPropertyChanged("OtherCharges"); }
        }

        private double? _stopLoss;
        private double? _target;
        private string _tf;
        private string _note;

        public double? StopLoss
        {
            get { return _stopLoss; }
            set 
            { 
                _stopLoss = value; 
                OnPropertyChanged("StopLoss"); 
                OnPropertyChanged("StopLossDisplay"); 
                CheckStopLossAndTarget();
            }
        }

        public double? Target
        {
            get { return _target; }
            set 
            { 
                _target = value; 
                OnPropertyChanged("Target"); 
                OnPropertyChanged("TargetDisplay"); 
                CheckStopLossAndTarget();
            }
        }

        public string StopLossDisplay
        {
            get
            {
                if (!_stopLoss.HasValue || Price <= 0) return _stopLoss.HasValue ? _stopLoss.Value.ToString("F2") : "";
                double pct = ((_stopLoss.Value - Price) / Price) * 100.0;
                return string.Format("{0:F2} ({1:+0.00;-0.00;0.00}%)", _stopLoss.Value, pct);
            }
        }

        public string TargetDisplay
        {
            get
            {
                if (!_target.HasValue || Price <= 0) return _target.HasValue ? _target.Value.ToString("F2") : "";
                double pct = ((_target.Value - Price) / Price) * 100.0;
                return string.Format("{0:F2} ({1:+0.00;-0.00;0.00}%)", _target.Value, pct);
            }
        }

        public string TF
        {
            get { return _tf; }
            set { _tf = value; OnPropertyChanged("TF"); }
        }

        public string Note
        {
            get { return _note; }
            set { _note = value; OnPropertyChanged("Note"); }
        }

        private int _id;
        private string _timestamp;
        private string _stock;
        private string _account = "Main";
        private string _type;
        private int _quantity;
        private double _price;
        private double _totalValue;
        private double _currentPrice;
        private double _pnL;
        private double _pnLPercent;

        public int Id
        {
            get { return _id; }
            set { _id = value; OnPropertyChanged("Id"); }
        }
        public string Timestamp
        {
            get { return _timestamp; }
            set { _timestamp = value; OnPropertyChanged("Timestamp"); }
        }
        public string Stock
        {
            get { return _stock; }
            set { _stock = value; OnPropertyChanged("Stock"); }
        }
        public string Account
        {
            get { return _account; }
            set { _account = value; OnPropertyChanged("Account"); }
        }
        public string Type
        {
            get { return _type; }
            set { _type = value; OnPropertyChanged("Type"); }
        }
        public int Quantity
        {
            get { return _quantity; }
            set 
            { 
                _quantity = value; 
                OnPropertyChanged("Quantity"); 
                TotalValue = _quantity * _price;
                RecalculatePnL();
            }
        }
        public double Price
        {
            get { return _price; }
            set 
            { 
                _price = value; 
                OnPropertyChanged("Price"); 
                OnPropertyChanged("StopLossDisplay"); 
                OnPropertyChanged("TargetDisplay"); 
                TotalValue = _quantity * _price;
                RecalculatePnL();
            }
        }
        public double TotalValue
        {
            get { return _totalValue; }
            set { _totalValue = value; OnPropertyChanged("TotalValue"); }
        }
        private string _status = "OPEN";
        private double? _exitPrice;
        private string _exitTimestamp;
        private double? _realizedPnL;

        public string Status
        {
            get { return _status; }
            set 
            { 
                _status = value; 
                OnPropertyChanged("Status"); 
                OnPropertyChanged("IsExitEnabled"); 
                RecalculatePnL();
            }
        }

        public double? ExitPrice
        {
            get { return _exitPrice; }
            set 
            { 
                _exitPrice = value; 
                OnPropertyChanged("ExitPrice"); 
                RecalculatePnL();
            }
        }

        public string ExitTimestamp
        {
            get { return _exitTimestamp; }
            set { _exitTimestamp = value; OnPropertyChanged("ExitTimestamp"); }
        }

        public double? RealizedPnL
        {
            get { return _realizedPnL; }
            set { _realizedPnL = value; OnPropertyChanged("RealizedPnL"); }
        }

        public bool IsExitEnabled
        {
            get { return string.Equals(_status, "OPEN", StringComparison.OrdinalIgnoreCase); }
        }

        public double CurrentPrice
        {
            get { return _currentPrice; }
            set 
            { 
                _currentPrice = value; 
                OnPropertyChanged("CurrentPrice");
                RecalculatePnL();
                CheckStopLossAndTarget();
            }
        }
        public double PnL
        {
            get { return _pnL; }
            set { _pnL = value; OnPropertyChanged("PnL"); }
        }
        public double PnLPercent
        {
            get { return _pnLPercent; }
            set { _pnLPercent = value; OnPropertyChanged("PnLPercent"); }
        }
        public bool IsProfit
        {
            get { return _pnL >= 0; }
        }

        private bool _isStopLossHit = false;
        public bool IsStopLossHit
        {
            get { return _isStopLossHit; }
            set { _isStopLossHit = value; OnPropertyChanged("IsStopLossHit"); }
        }

        private bool _isTargetHit = false;
        public bool IsTargetHit
        {
            get { return _isTargetHit; }
            set { _isTargetHit = value; OnPropertyChanged("IsTargetHit"); }
        }

        public void CheckStopLossAndTarget()
        {
            if (!string.Equals(_status, "OPEN", StringComparison.OrdinalIgnoreCase))
            {
                IsStopLossHit = false;
                IsTargetHit = false;
                return;
            }

            double cur = _currentPrice > 0 ? _currentPrice : _price;
            if (cur <= 0)
            {
                IsStopLossHit = false;
                IsTargetHit = false;
                return;
            }

            bool slHit = false;
            if (_stopLoss.HasValue && _stopLoss.Value > 0)
            {
                if (string.Equals(_type, "BUY", StringComparison.OrdinalIgnoreCase))
                {
                    slHit = cur <= _stopLoss.Value;
                }
                else if (string.Equals(_type, "SELL", StringComparison.OrdinalIgnoreCase))
                {
                    slHit = cur >= _stopLoss.Value;
                }
            }
            IsStopLossHit = slHit;

            bool targetHit = false;
            if (_target.HasValue && _target.Value > 0)
            {
                if (string.Equals(_type, "BUY", StringComparison.OrdinalIgnoreCase))
                {
                    targetHit = cur >= _target.Value;
                }
                else if (string.Equals(_type, "SELL", StringComparison.OrdinalIgnoreCase))
                {
                    targetHit = cur <= _target.Value;
                }
            }
            IsTargetHit = targetHit;
        }

        public void RecalculatePnLPublic()
        {
            RecalculatePnL();
            CheckStopLossAndTarget();
        }

        private void RecalculatePnL()
        {
            if (string.Equals(_status, "CLOSED", StringComparison.OrdinalIgnoreCase))
            {
                if (_exitPrice.HasValue && _exitPrice.Value > 0 && _price > 0)
                {
                    if (string.Equals(_type, "BUY", StringComparison.OrdinalIgnoreCase))
                    {
                        PnL = (_exitPrice.Value - _price) * _quantity;
                        PnLPercent = ((_exitPrice.Value - _price) / _price) * 100.0;
                    }
                    else
                    {
                        PnL = (_price - _exitPrice.Value) * _quantity;
                        PnLPercent = ((_price - _exitPrice.Value) / _price) * 100.0;
                    }
                }
                return;
            }

            if (_currentPrice <= 0 || _price <= 0) return;
            if (string.Equals(_type, "BUY", StringComparison.OrdinalIgnoreCase))
            {
                PnL = (_currentPrice - _price) * _quantity;
                PnLPercent = ((_currentPrice - _price) / _price) * 100.0;
            }
            else // SELL
            {
                PnL = (_price - _currentPrice) * _quantity;
                PnLPercent = ((_price - _currentPrice) / _price) * 100.0;
            }
            OnPropertyChanged("IsProfit");
        }

        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            if (PropertyChanged != null)
            {
                PropertyChanged(this, new System.ComponentModel.PropertyChangedEventArgs(name));
            }
        }
    }

    public class Etf
    {
        public string Symbol { get; set; }
        public string SecurityName { get; set; }
        public string Underlying { get; set; }
        public string Category { get; set; }
        public string SubCategory { get; set; }
        public double Volume { get; set; }
        public double LastPrice { get; set; }
        public bool IsYahooAccessible { get; set; }
    }

    public static class MarketCapHelper
    {
        public static string FormatMarketCap(double mcapInRupees)
        {
            if (mcapInRupees <= 0) return "-";
            double cr = mcapInRupees / 10000000.0; // 1 Cr = 10^7
            if (cr >= 100000.0)
            {
                return string.Format("₹{0:N2} Lakh Cr", cr / 100000.0);
            }
            if (cr >= 1000.0)
            {
                return string.Format("₹{0:N0} Cr", cr);
            }
            return string.Format("₹{0:N0} Cr", cr);
        }

        public static string GetCategoryByRank(int rank)
        {
            if (rank <= 0) return "-";
            if (rank <= 100) return "Large Cap";
            if (rank <= 250) return "Mid Cap";
            if (rank <= 500) return "Small Cap";
            return "Micro Cap";
        }
    }

    public class EquityMasterItem
    {
        public string Symbol { get; set; }
        public string CompanyName { get; set; }
        public string Series { get; set; }
        public string ListingDate { get; set; }
        public string Isin { get; set; }
        public double FaceValue { get; set; }

        public double MarketCap { get; set; }
        public string MarketCapCategory { get; set; }
        public int MarketCapRank { get; set; }
        public double CurrentPrice { get; set; }
        public string UserCategory { get; set; }
        public string LastMcapUpdate { get; set; }

        public string MarketCapFormatted
        {
            get { return MarketCapHelper.FormatMarketCap(MarketCap); }
        }

        public string BadgeText
        {
            get
            {
                if (string.IsNullOrEmpty(MarketCapCategory) || MarketCapCategory == "-") return "";
                if (MarketCapRank > 0)
                {
                    return string.Format("{0} #{1} • {2}", MarketCapCategory, MarketCapRank, MarketCapFormatted);
                }
                return string.Format("{0} • {1}", MarketCapCategory, MarketCapFormatted);
            }
        }

        public string DisplayText
        {
            get { return string.Format("{0} — {1}", Symbol, CompanyName); }
        }

        public string DisplaySubtitle
        {
            get
            {
                if (!string.IsNullOrEmpty(ListingDate) && ListingDate != "-")
                {
                    return string.Format("{0} • Listed: {1}", CompanyName, ListingDate);
                }
                return CompanyName;
            }
        }
    }

    public class BhavcopyStockItem
    {
        public string Symbol { get; set; }
        public string Name { get; set; }
        public string Series { get; set; }
        public double ClosePrice { get; set; }
        public double MarketCap { get; set; }
        public double Volume { get; set; }
        public int Rank { get; set; }
        public string CapCategory { get; set; }
    }

    public class MasterSymbolItem : System.ComponentModel.INotifyPropertyChanged
    {
        private string _userCategory;

        public string Symbol { get; set; }
        public string Name { get; set; }
        public string Segment { get; set; } // "Stock" or "ETF"
        public string SubCategory { get; set; } // ETF SubCategory or Stock Series
        public string ListingDate { get; set; } // NSE listing / IPO date
        public double CurrentPrice { get; set; }
        public double MarketCap { get; set; }
        public string MarketCapFormatted
        {
            get { return MarketCapHelper.FormatMarketCap(MarketCap); }
        }
        public string MarketCapCategory { get; set; }
        public int MarketCapRank { get; set; }
        public double Volume { get; set; }

        public string UserCategory
        {
            get { return _userCategory; }
            set
            {
                if (_userCategory != value)
                {
                    _userCategory = value;
                    OnPropertyChanged("UserCategory");
                }
            }
        }

        public string LastUpdated { get; set; }

        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            if (PropertyChanged != null)
            {
                PropertyChanged(this, new System.ComponentModel.PropertyChangedEventArgs(name));
            }
        }
    }

    public class DownloadStatusItem : System.ComponentModel.INotifyPropertyChanged
    {
        private string _status;
        private string _lastDownloadTime;
        private int _recordCount;

        public string ResourceKey { get; set; }
        public string ResourceName { get; set; }
        public string SourceUrl { get; set; }

        public string Status
        {
            get { return _status; }
            set { _status = value; OnPropertyChanged("Status"); }
        }

        public string LastDownloadTime
        {
            get { return _lastDownloadTime; }
            set { _lastDownloadTime = value; OnPropertyChanged("LastDownloadTime"); }
        }

        public int RecordCount
        {
            get { return _recordCount; }
            set { _recordCount = value; OnPropertyChanged("RecordCount"); }
        }

        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            if (PropertyChanged != null)
            {
                PropertyChanged(this, new System.ComponentModel.PropertyChangedEventArgs(name));
            }
        }
    }
}
