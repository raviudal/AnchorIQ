using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace EquityAvwapApp
{
    public partial class DbManagerWindow : Window
    {
        private bool _isDownloading = false;
        private List<DatabaseHelper.StockCandleStatusItem> _allStockStatuses = new List<DatabaseHelper.StockCandleStatusItem>();

        public DbManagerWindow()
        {
            InitializeComponent();
            this.Loaded += DbManagerWindow_Loaded;
        }

        private async void DbManagerWindow_Loaded(object sender, RoutedEventArgs e)
        {
            RefreshStats();
            LoadWatchlists();
            await LoadStockDataStatusesAsync();
        }

        private void RefreshStats()
        {
            try
            {
                TbDbPath.Text = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "screener_cache.db");
                TbTotalCandles.Text = DatabaseHelper.GetTotalCachedCandlesCount().ToString("N0");
                TbCachedStocks.Text = DatabaseHelper.GetCachedStocksCount().ToString("N0");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Error loading statistics: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void LoadWatchlists()
        {
            try
            {
                var indices = DatabaseHelper.GetIndices();
                CbDownloadWatchlist.ItemsSource = indices;
                if (indices.Count > 0)
                {
                    CbDownloadWatchlist.SelectedIndex = 0;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Error loading watchlists: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            if (_isDownloading)
            {
                var res = MessageBox.Show("A download is currently in progress. Are you sure you want to close this window?", "Confirm Close", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (res == MessageBoxResult.No) return;
            }
            this.Close();
        }

        private void BtnClearCache_Click(object sender, RoutedEventArgs e)
        {
            var res = MessageBox.Show("This will delete all daily historical price candles from the cache database. Are you sure?", "Confirm Clear Cache", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (res == MessageBoxResult.Yes)
            {
                try
                {
                    DatabaseHelper.ClearDailyCandles();
                    RefreshStats();
                    MessageBox.Show("Historical data cache cleared successfully.", "Clear Cache", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Failed to clear database cache: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private async void BtnDownloadSingle_Click(object sender, RoutedEventArgs e)
        {
            string symbol = TxtSingleSymbol.Text.Trim().ToUpper();
            if (string.IsNullOrEmpty(symbol))
            {
                MessageBox.Show("Please enter a stock symbol first.", "Symbol Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SetUiState(true);
            PbDownloadProgress.IsIndeterminate = true;
            PbDownloadProgress.Visibility = Visibility.Visible;
            TbDownloadStatus.Text = string.Format("Downloading data for {0}...", symbol);

            long period1 = 0; // IPO default
            long period2 = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;

            if (RbSingleRangeFiveYears.IsChecked == true)
            {
                period1 = (long)(DateTime.UtcNow.AddYears(-5) - new DateTime(1970, 1, 1)).TotalSeconds;
            }
            else if (RbSingleRangeOneYear.IsChecked == true)
            {
                period1 = (long)(DateTime.UtcNow.AddYears(-1) - new DateTime(1970, 1, 1)).TotalSeconds;
            }

            try
            {
                var candles = await Task.Run(() => NseScraper.DownloadYahooFinanceHistoricalDataAsync(symbol, period1, period2));
                await Task.Run(() => DatabaseHelper.SaveDailyCandles(symbol, candles));

                TbDownloadStatus.Text = string.Format("Successfully downloaded and saved {0} candles for {1}.", candles.Count, symbol);
                RefreshStats();
            }
            catch (Exception ex)
            {
                TbDownloadStatus.Text = string.Format("Error downloading {0}: {1}", symbol, ex.Message);
                MessageBox.Show("Failed to download data:\n" + ex.Message, "Download Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                PbDownloadProgress.Visibility = Visibility.Collapsed;
                PbDownloadProgress.IsIndeterminate = false;
                SetUiState(false);
            }
        }

        private async void BtnDownloadWatchlist_Click(object sender, RoutedEventArgs e)
        {
            var selectedIndex = CbDownloadWatchlist.SelectedItem as IndexInfo;
            if (selectedIndex == null)
            {
                MessageBox.Show("Please select a watchlist to download.", "Watchlist Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SetUiState(true);
            PbDownloadProgress.Value = 0;
            PbDownloadProgress.Visibility = Visibility.Visible;

            long period1 = 0; // IPO default
            long period2 = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;

            if (RbRangeFiveYears.IsChecked == true)
            {
                period1 = (long)(DateTime.UtcNow.AddYears(-5) - new DateTime(1970, 1, 1)).TotalSeconds;
            }
            else if (RbRangeOneYear.IsChecked == true)
            {
                period1 = (long)(DateTime.UtcNow.AddYears(-1) - new DateTime(1970, 1, 1)).TotalSeconds;
            }

            try
            {
                var stocks = await Task.Run(() => DatabaseHelper.GetConstituents(selectedIndex.Id));
                if (stocks.Count == 0)
                {
                    MessageBox.Show("This watchlist is currently empty. Please select another watchlist or load its stocks in the main window first.", "No Stocks", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                TbDownloadStatus.Text = string.Format("Found {0} stocks in {1}. Starting bulk download...", stocks.Count, selectedIndex.Name);

                int successCount = 0;
                int failCount = 0;

                for (int i = 0; i < stocks.Count; i++)
                {
                    string stock = stocks[i];
                    double progressVal = (double)(i + 1) / stocks.Count * 100;
                    PbDownloadProgress.Value = progressVal;
                    TbDownloadStatus.Text = string.Format("Downloading {0} ({1}/{2})...", stock, i + 1, stocks.Count);

                    try
                    {
                        var candles = await Task.Run(() => NseScraper.DownloadYahooFinanceHistoricalDataAsync(stock, period1, period2));
                        await Task.Run(() => DatabaseHelper.SaveDailyCandles(stock, candles));
                        successCount++;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[WARNING] Failed to bulk download {0}: {1}", stock, ex.Message);
                        failCount++;
                    }

                    // Refresh stats periodically
                    if (i % 5 == 0) RefreshStats();

                    // Short delay to respect Yahoo Finance rate limits
                    await Task.Delay(100);
                }

                RefreshStats();
                TbDownloadStatus.Text = string.Format("Watchlist download complete. Success: {0}, Failed: {1}.", successCount, failCount);
                MessageBox.Show(string.Format("Bulk download finished for {0}!\n- Successful: {1}\n- Failed: {2}", selectedIndex.Name, successCount, failCount),
                                "Bulk Download Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                TbDownloadStatus.Text = "Bulk download aborted: " + ex.Message;
                MessageBox.Show("An error occurred during bulk download:\n" + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                PbDownloadProgress.Visibility = Visibility.Collapsed;
                SetUiState(false);
            }
        }

        private void SetUiState(bool isDownloading)
        {
            _isDownloading = isDownloading;
            BtnDownloadWatchlist.IsEnabled = !isDownloading;
            BtnDownloadSingle.IsEnabled = !isDownloading;
            BtnClearCache.IsEnabled = !isDownloading;
            CbDownloadWatchlist.IsEnabled = !isDownloading;
            TxtSingleSymbol.IsEnabled = !isDownloading;
            RbRangeIpo.IsEnabled = !isDownloading;
            RbRangeFiveYears.IsEnabled = !isDownloading;
            RbRangeOneYear.IsEnabled = !isDownloading;
            RbSingleRangeIpo.IsEnabled = !isDownloading;
            RbSingleRangeFiveYears.IsEnabled = !isDownloading;
            RbSingleRangeOneYear.IsEnabled = !isDownloading;
            if (BtnUpdateOutdated != null) BtnUpdateOutdated.IsEnabled = !isDownloading;
            if (BtnRefreshDataStatus != null) BtnRefreshDataStatus.IsEnabled = !isDownloading;
        }

        private async Task LoadStockDataStatusesAsync()
        {
            try
            {
                DateTime expectedEod = NseScraper.GetLatestCompletedEodDateIst();
                if (TbExpectedEod != null)
                {
                    TbExpectedEod.Text = string.Format("Latest EOD: {0:yyyy-MM-dd}", expectedEod);
                }
                _allStockStatuses = await Task.Run(() => DatabaseHelper.GetAllStockCandleStatuses(expectedEod));
                ApplyDataStatusFilter();
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ERROR] LoadStockDataStatusesAsync failed: " + ex.Message);
            }
        }

        private void ApplyDataStatusFilter()
        {
            if (DgStockDataStatus == null || _allStockStatuses == null) return;
            string statusFilter = "All";
            var item = CbDataStatusFilter != null ? CbDataStatusFilter.SelectedItem as ComboBoxItem : null;
            if (item != null && item.Tag != null) statusFilter = item.Tag.ToString();

            string search = TxtDataSearch != null ? TxtDataSearch.Text.Trim().ToUpperInvariant() : "";

            IEnumerable<DatabaseHelper.StockCandleStatusItem> q = _allStockStatuses;
            if (statusFilter != "All")
            {
                q = q.Where(x => string.Equals(x.Status, statusFilter, StringComparison.OrdinalIgnoreCase));
            }
            if (!string.IsNullOrEmpty(search))
            {
                q = q.Where(x => x.Symbol.ToUpperInvariant().Contains(search) ||
                                 (!string.IsNullOrEmpty(x.CompanyName) && x.CompanyName.ToUpperInvariant().Contains(search)));
            }
            DgStockDataStatus.ItemsSource = q.ToList();
        }

        private void CbDataStatusFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            ApplyDataStatusFilter();
        }

        private void TxtDataSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded) return;
            ApplyDataStatusFilter();
        }

        private async void BtnRefreshDataStatus_Click(object sender, RoutedEventArgs e)
        {
            RefreshStats();
            await LoadStockDataStatusesAsync();
        }

        private async void DgStockDataStatus_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var selected = DgStockDataStatus != null ? DgStockDataStatus.SelectedItem as DatabaseHelper.StockCandleStatusItem : null;
            if (selected == null) return;

            if (TbCandlePreviewHeader != null)
            {
                TbCandlePreviewHeader.Text = string.Format("Loading cached candles for {0}...", selected.Symbol);
            }

            try
            {
                var candles = await Task.Run(() =>
                {
                    var bin = BinaryCandleCache.TryGetCandlesForSymbol(selected.Symbol);
                    if (bin != null && bin.Count > 0) return bin;
                    return DatabaseHelper.GetDailyCandles(selected.Symbol);
                });

                candles.Reverse(); // Newest first
                if (DgCandlePreview != null) DgCandlePreview.ItemsSource = candles;
                if (TbCandlePreviewHeader != null)
                {
                    TbCandlePreviewHeader.Text = string.Format("{0}: {1:N0} cached daily candles (newest first)", selected.Symbol, candles.Count);
                }
            }
            catch (Exception ex)
            {
                if (TbCandlePreviewHeader != null) TbCandlePreviewHeader.Text = "Error loading candles: " + ex.Message;
            }
        }

        private async void BtnUpdateOutdated_Click(object sender, RoutedEventArgs e)
        {
            if (_allStockStatuses == null || _allStockStatuses.Count == 0)
            {
                await LoadStockDataStatusesAsync();
            }

            var missing = _allStockStatuses.Where(x => x.Status == "Missing").Select(x => x.Symbol).ToList();
            var outdated = _allStockStatuses.Where(x => x.Status == "Outdated").Select(x => x.Symbol).ToList();

            if (missing.Count == 0 && outdated.Count == 0)
            {
                MessageBox.Show("All stocks are already up to date with the latest completed EOD!", "Up to Date", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            SetUiState(true);
            PbDownloadProgress.IsIndeterminate = true;
            PbDownloadProgress.Visibility = Visibility.Visible;

            try
            {
                if (missing.Count > 0)
                {
                    TbDownloadStatus.Text = string.Format("Bulk downloading 2Y history for {0:N0} missing stocks...", missing.Count);
                    await NseScraper.RunBulkDownloadAsync(missing, "1d", "2y");
                }
                if (outdated.Count > 0)
                {
                    TbDownloadStatus.Text = string.Format("Updating 1M candles for {0:N0} outdated stocks...", outdated.Count);
                    await NseScraper.RunBulkDownloadAsync(outdated, "1d", "1mo");
                }

                TbDownloadStatus.Text = "Rebuilding .BIN cache...";
                await Task.Run(() => BinaryCandleCache.RebuildFromDatabase());

                RefreshStats();
                await LoadStockDataStatusesAsync();
                TbDownloadStatus.Text = "All missing/outdated stocks updated and .BIN cache rebuilt!";
            }
            catch (Exception ex)
            {
                TbDownloadStatus.Text = "Update failed: " + ex.Message;
                MessageBox.Show("Failed to update stocks:\n" + ex.Message, "Update Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                PbDownloadProgress.Visibility = Visibility.Collapsed;
                PbDownloadProgress.IsIndeterminate = false;
                SetUiState(false);
            }
        }
    }
}
