using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Newtonsoft.Json.Linq;

namespace EquityAvwapApp
{
    public partial class StockInfoWindow : Window
    {
        private class FundamentalPoint
        {
            public string Label { get; set; }
            public double Revenue { get; set; }
            public double NetIncome { get; set; }
            public double MarginPct { get { return Revenue > 0 ? (NetIncome / Revenue) * 100.0 : 0.0; } }
        }

        private string _symbol;
        private List<FundamentalPoint> _quarterlyTrends = new List<FundamentalPoint>();
        private List<FundamentalPoint> _annualTrends = new List<FundamentalPoint>();

        public StockInfoWindow(string symbol)
        {
            InitializeComponent();
            _symbol = symbol;
            TxtTitle.Text = string.Format("{0} - Stock Information", symbol);
            
            this.Loaded += StockInfoWindow_Loaded;
        }

        private async void StockInfoWindow_Loaded(object sender, RoutedEventArgs e)
        {
            await FetchAndDisplayAsync(_symbol);
        }

        public async void LoadSymbol(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return;
            if (string.Equals(_symbol, symbol, StringComparison.OrdinalIgnoreCase)) return;

            _symbol = symbol;
            TxtTitle.Text = string.Format("{0} - Stock Information", symbol);
            await FetchAndDisplayAsync(symbol);
        }

        private async Task FetchAndDisplayAsync(string requestedSymbol)
        {
            try
            {
                TxtLoading.Text = string.Format("Fetching {0} data from Yahoo Finance...", requestedSymbol);
                TxtLoading.Foreground = System.Windows.Media.Brushes.Gray;
                TxtLoading.Visibility = Visibility.Visible;

                string jsonStr = await NseScraper.GetYahooStockQuoteSummaryAsync(requestedSymbol);
                if (!string.Equals(_symbol, requestedSymbol, StringComparison.OrdinalIgnoreCase)) return;

                ParseAndDisplayInfo(jsonStr);
            }
            catch (Exception ex)
            {
                if (!string.Equals(_symbol, requestedSymbol, StringComparison.OrdinalIgnoreCase)) return;
                TxtLoading.Text = "Failed to fetch stock information:\n" + ex.Message;
                TxtLoading.Foreground = System.Windows.Media.Brushes.Red;
                TxtLoading.Visibility = Visibility.Visible;
            }
        }

        private void ParseAndDisplayInfo(string jsonStr)
        {
            var jsonObj = JObject.Parse(jsonStr);
            var quoteSummary = jsonObj["quoteSummary"];
            var result = quoteSummary != null && quoteSummary["result"] != null ? quoteSummary["result"][0] : null;

            if (result == null)
            {
                throw new Exception("No result found in Yahoo Finance response.");
            }

            var assetProfile = result["assetProfile"] as JObject;
            var financialData = result["financialData"] as JObject;
            var summaryDetail = result["summaryDetail"] as JObject;

            // 1. Asset Profile Info
            if (assetProfile != null)
            {
                TxtSector.Text = assetProfile["sector"] != null ? assetProfile["sector"].ToString() : "N/A";
                TxtIndustry.Text = assetProfile["industry"] != null ? assetProfile["industry"].ToString() : "N/A";
                TxtEmployees.Text = FormatNumber(assetProfile["fullTimeEmployees"]);
                TxtDescription.Text = assetProfile["longBusinessSummary"] != null ? assetProfile["longBusinessSummary"].ToString() : "No business description available.";
            }

            // 2. Valuation & Market Data Info
            if (summaryDetail != null)
            {
                TxtMarketCap.Text = FormatCurrency(summaryDetail["marketCap"]);
                TxtPeRatio.Text = FormatFloat(summaryDetail["trailingPE"]);
                TxtForwardPe.Text = FormatFloat(summaryDetail["forwardPE"]);
                TxtDividendYield.Text = FormatPercentage(summaryDetail["dividendYield"]);
                Txt52WeekHigh.Text = FormatCurrency(summaryDetail["fiftyTwoWeekHigh"]);
                Txt52WeekLow.Text = FormatCurrency(summaryDetail["fiftyTwoWeekLow"]);
                TxtVolume.Text = FormatNumber(summaryDetail["volume"]);
                TxtAvgVolume.Text = FormatNumber(summaryDetail["averageVolume"]);
            }

            // 3. Financial Info
            if (financialData != null)
            {
                TxtRevenue.Text = FormatCurrency(financialData["totalRevenue"]);
                TxtGrossProfits.Text = FormatCurrency(financialData["grossProfits"]);
                TxtFcf.Text = FormatCurrency(financialData["freeCashflow"]);
                TxtCash.Text = FormatCurrency(financialData["totalCash"]);
                TxtDebt.Text = FormatCurrency(financialData["totalDebt"]);
                TxtRecommendation.Text = financialData["recommendationKey"] != null ? financialData["recommendationKey"].ToString().ToUpper() : "N/A";
            }

            // Toggle Visibility
            TxtLoading.Visibility = Visibility.Collapsed;
            PnlContent.Visibility = Visibility.Visible;
            TxtSubTitle.Text = "Data fetched successfully from Yahoo Finance.";

            // 4. Fundamental Trends (Quarterly & Annual)
            _quarterlyTrends = ExtractTrends(result, true);
            _annualTrends = ExtractTrends(result, false);
            RenderFundamentalChart();
        }

        private double? GetRawValue(JToken token)
        {
            if (token == null) return null;
            
            if (token is JObject)
            {
                var rawToken = token["raw"];
                if (rawToken != null && rawToken.Type != JTokenType.Null)
                {
                    return Convert.ToDouble(rawToken);
                }
            }
            else if (token is JValue)
            {
                if (token.Type != JTokenType.Null)
                {
                    try
                    {
                        return Convert.ToDouble(((JValue)token).Value);
                    }
                    catch
                    {
                        return null;
                    }
                }
            }
            return null;
        }

        private string FormatCurrency(JToken token)
        {
            double? raw = GetRawValue(token);
            if (!raw.HasValue) return "N/A";
            double val = raw.Value;
            
            string internFormat = "";
            if (val >= 1e12) internFormat = string.Format(CultureInfo.InvariantCulture, "₹{0:F2} T", val / 1e12);
            else if (val >= 1e9) internFormat = string.Format(CultureInfo.InvariantCulture, "₹{0:F2} B", val / 1e9);
            else if (val >= 1e6) internFormat = string.Format(CultureInfo.InvariantCulture, "₹{0:F2} M", val / 1e6);
            else internFormat = string.Format(CultureInfo.InvariantCulture, "₹{0:N2}", val);

            string indianFormat = "";
            if (val >= 1e7)
            {
                double crores = val / 1e7;
                if (crores >= 1e5)
                {
                    double lakhCrores = crores / 1e5;
                    indianFormat = string.Format(CultureInfo.InvariantCulture, "₹{0:F2} Lakh Cr", lakhCrores);
                }
                else
                {
                    indianFormat = string.Format(CultureInfo.InvariantCulture, "₹{0:N2} Cr", crores);
                }
            }
            else if (val >= 1e5)
            {
                double lakhs = val / 1e5;
                indianFormat = string.Format(CultureInfo.InvariantCulture, "₹{0:N2} Lakh", lakhs);
            }

            if (!string.IsNullOrEmpty(indianFormat))
            {
                return string.Format("{0} (~{1})", internFormat, indianFormat);
            }
            return internFormat;
        }

        private string FormatNumber(JToken token)
        {
            double? raw = GetRawValue(token);
            if (!raw.HasValue) return "N/A";
            double val = raw.Value;
            if (val >= 1e9) return string.Format(CultureInfo.InvariantCulture, "{0:F2} B", val / 1e9);
            if (val >= 1e6) return string.Format(CultureInfo.InvariantCulture, "{0:F2} M", val / 1e6);
            return string.Format(CultureInfo.InvariantCulture, "{0:N0}", val);
        }

        private string FormatFloat(JToken token)
        {
            double? raw = GetRawValue(token);
            if (!raw.HasValue) return "N/A";
            return string.Format(CultureInfo.InvariantCulture, "{0:F2}", raw.Value);
        }

        private string FormatPercentage(JToken token)
        {
            double? raw = GetRawValue(token);
            if (!raw.HasValue) return "N/A";
            return string.Format(CultureInfo.InvariantCulture, "{0:F2}%", raw.Value * 100.0);
        }

        private List<FundamentalPoint> ExtractTrends(JToken result, bool quarterly)
        {
            var list = new List<FundamentalPoint>();
            if (result == null) return list;

            // Primary: earnings.financialsChart
            var earnings = result["earnings"] as JObject;
            var chart = earnings != null ? earnings["financialsChart"] as JObject : null;
            var arr = chart != null ? chart[quarterly ? "quarterly" : "yearly"] as JArray : null;
            if (arr != null && arr.Count > 0)
            {
                foreach (var item in arr)
                {
                    string lbl = item["date"] != null ? item["date"].ToString() : "";
                    double? rev = GetRawValue(item["revenue"]);
                    double? inc = GetRawValue(item["earnings"]);
                    if (!string.IsNullOrEmpty(lbl) && (rev.HasValue || inc.HasValue))
                    {
                        list.Add(new FundamentalPoint { Label = lbl, Revenue = rev ?? 0, NetIncome = inc ?? 0 });
                    }
                }
            }

            // Fallback: incomeStatementHistory / incomeStatementHistoryQuarterly
            if (list.Count == 0)
            {
                var histObj = result[quarterly ? "incomeStatementHistoryQuarterly" : "incomeStatementHistory"] as JObject;
                var stmts = histObj != null ? histObj["incomeStatementHistory"] as JArray : null;
                if (stmts != null)
                {
                    foreach (var st in stmts.Reverse())
                    {
                        var endDt = st["endDate"] as JObject;
                        string lbl = endDt != null && endDt["fmt"] != null ? endDt["fmt"].ToString() : "";
                        if (lbl.Length >= 7) lbl = lbl.Substring(0, 7);
                        double? rev = GetRawValue(st["totalRevenue"]);
                        double? inc = GetRawValue(st["netIncome"]);
                        if (!string.IsNullOrEmpty(lbl) && (rev.HasValue || inc.HasValue))
                        {
                            list.Add(new FundamentalPoint { Label = lbl, Revenue = rev ?? 0, NetIncome = inc ?? 0 });
                        }
                    }
                }
            }

            return list;
        }

        private void TrendPeriod_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            RenderFundamentalChart();
        }

        private void FundamentalChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!IsLoaded) return;
            RenderFundamentalChart();
        }

        private void RenderFundamentalChart()
        {
            if (FundamentalChartCanvas == null) return;
            FundamentalChartCanvas.Children.Clear();

            bool isQuarterly = RbTrendQuarterly != null && RbTrendQuarterly.IsChecked == true;
            var data = isQuarterly ? _quarterlyTrends : _annualTrends;
            if (data == null || data.Count == 0)
            {
                if (TxtTrendStatus != null) TxtTrendStatus.Text = "No fundamental trend data available for this symbol.";
                return;
            }

            if (TxtTrendStatus != null)
            {
                TxtTrendStatus.Text = string.Format("Showing {0} {1} periods (Source: Yahoo Finance)", data.Count, isQuarterly ? "quarterly" : "annual");
            }

            double w = FundamentalChartCanvas.ActualWidth;
            double h = FundamentalChartCanvas.ActualHeight;
            if (w < 60 || h < 60) return;

            double padLeft = 10, padRight = 10, padTop = 22, padBottom = 24;
            double plotW = w - padLeft - padRight;
            double plotH = h - padTop - padBottom;

            // Gridlines
            var gridBrush = new SolidColorBrush(Color.FromRgb(43, 43, 67));
            for (int g = 0; g <= 3; g++)
            {
                double gy = padTop + (plotH * g / 3.0);
                var line = new Line { X1 = padLeft, X2 = w - padRight, Y1 = gy, Y2 = gy, Stroke = gridBrush, StrokeThickness = 1 };
                FundamentalChartCanvas.Children.Add(line);
            }

            double maxVal = data.Max(d => Math.Max(d.Revenue, Math.Max(d.NetIncome, 0)));
            if (maxVal <= 0) maxVal = 1;

            double minMargin = data.Min(d => d.MarginPct);
            double maxMargin = data.Max(d => d.MarginPct);
            double marginSpan = Math.Max(maxMargin - minMargin, 1.0);

            int n = data.Count;
            double slotW = plotW / n;
            double barW = Math.Max(6, Math.Min(22, slotW * 0.30));

            var revBrush = new SolidColorBrush(Color.FromRgb(41, 98, 255));
            var incPosBrush = new SolidColorBrush(Color.FromRgb(38, 166, 154));
            var incNegBrush = new SolidColorBrush(Color.FromRgb(239, 83, 80));
            var marginBrush = new SolidColorBrush(Color.FromRgb(255, 167, 38));
            var marginPoints = new PointCollection();

            for (int i = 0; i < n; i++)
            {
                var d = data[i];
                double cx = padLeft + slotW * (i + 0.5);

                // Revenue bar
                double revH = Math.Max(2, (d.Revenue / maxVal) * plotH);
                var revRect = new Rectangle
                {
                    Width = barW,
                    Height = revH,
                    Fill = revBrush,
                    RadiusX = 2,
                    RadiusY = 2,
                    ToolTip = string.Format("{0} Revenue: {1}", d.Label, FormatCompactCr(d.Revenue))
                };
                Canvas.SetLeft(revRect, cx - barW - 1);
                Canvas.SetTop(revRect, padTop + plotH - revH);
                FundamentalChartCanvas.Children.Add(revRect);

                // Net Income bar
                double incH = Math.Max(2, (Math.Abs(d.NetIncome) / maxVal) * plotH);
                var incRect = new Rectangle
                {
                    Width = barW,
                    Height = incH,
                    Fill = d.NetIncome >= 0 ? incPosBrush : incNegBrush,
                    RadiusX = 2,
                    RadiusY = 2,
                    ToolTip = string.Format("{0} Net Income: {1} ({2:F1}%)", d.Label, FormatCompactCr(d.NetIncome), d.MarginPct)
                };
                Canvas.SetLeft(incRect, cx + 1);
                Canvas.SetTop(incRect, padTop + plotH - incH);
                FundamentalChartCanvas.Children.Add(incRect);

                // Period label
                var lbl = new TextBlock
                {
                    Text = d.Label,
                    Foreground = new SolidColorBrush(Color.FromRgb(170, 170, 170)),
                    FontSize = 10
                };
                Canvas.SetLeft(lbl, cx - 18);
                Canvas.SetTop(lbl, padTop + plotH + 4);
                FundamentalChartCanvas.Children.Add(lbl);

                // Margin % trendline point (mapped to upper 75% of plot)
                double normM = (d.MarginPct - minMargin) / marginSpan;
                double my = padTop + (plotH * 0.70) * (1.0 - normM) + (plotH * 0.05);
                marginPoints.Add(new Point(cx, my));
            }

            if (marginPoints.Count > 1)
            {
                var poly = new Polyline
                {
                    Points = marginPoints,
                    Stroke = marginBrush,
                    StrokeThickness = 2
                };
                FundamentalChartCanvas.Children.Add(poly);
            }

            for (int i = 0; i < marginPoints.Count; i++)
            {
                var pt = marginPoints[i];
                var dot = new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = marginBrush,
                    ToolTip = string.Format("{0} Net Margin: {1:F1}%", data[i].Label, data[i].MarginPct)
                };
                Canvas.SetLeft(dot, pt.X - 3);
                Canvas.SetTop(dot, pt.Y - 3);
                FundamentalChartCanvas.Children.Add(dot);

                var mLbl = new TextBlock
                {
                    Text = string.Format("{0:F0}%", data[i].MarginPct),
                    Foreground = marginBrush,
                    FontSize = 9,
                    FontWeight = FontWeights.SemiBold
                };
                Canvas.SetLeft(mLbl, pt.X - 10);
                Canvas.SetTop(mLbl, Math.Max(2, pt.Y - 14));
                FundamentalChartCanvas.Children.Add(mLbl);
            }
        }

        private string FormatCompactCr(double val)
        {
            double cr = val / 1e7;
            if (Math.Abs(cr) >= 1000) return string.Format(CultureInfo.InvariantCulture, "₹{0:N0} Cr", cr);
            return string.Format(CultureInfo.InvariantCulture, "₹{0:N1} Cr", cr);
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            this.Close();
        }
    }
}
