using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace EquityAvwapApp
{
    public partial class EtfDbManagerWindow : Window
    {
        private bool _isDownloading = false;
        private CancellationTokenSource _cts;

        public EtfDbManagerWindow()
        {
            InitializeComponent();
            this.Loaded += EtfDbManagerWindow_Loaded;
        }

        private void EtfDbManagerWindow_Loaded(object sender, RoutedEventArgs e)
        {
            RefreshStats();
        }

        private void RefreshStats()
        {
            try
            {
                TbDbPath.Text = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "screener_cache.db");
                TbTotalCandles.Text = DatabaseHelper.GetTotalEtfCandlesCount().ToString("N0");
                TbCachedEtfs.Text = DatabaseHelper.GetCachedEtfsCount().ToString("N0");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Error loading statistics: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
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
            var res = MessageBox.Show("This will delete all historical daily price candles for all ETFs from the cache database. Are you sure?", "Confirm Clear Cache", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (res == MessageBoxResult.Yes)
            {
                try
                {
                    DatabaseHelper.ClearEtfCandles();
                    RefreshStats();
                    MessageBox.Show("ETF historical data cache cleared successfully.", "Clear Cache", MessageBoxButton.OK, MessageBoxImage.Information);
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
                MessageBox.Show("Please enter an ETF symbol first.", "Symbol Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SetUiState(true);
            PbDownloadProgress.IsIndeterminate = true;
            PbDownloadProgress.Visibility = Visibility.Visible;
            TbDownloadStatus.Text = string.Format("Downloading data for {0}...", symbol);

            try
            {
                var candles = await Task.Run(() => NseScraper.DownloadNseEtfHistoricalDataAsync(symbol, msg =>
                {
                    Dispatcher.Invoke(() => TbDownloadStatus.Text = msg);
                }));

                await Task.Run(() => DatabaseHelper.SaveEtfCandles(symbol, candles));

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

        private async void BtnDownloadAll_Click(object sender, RoutedEventArgs e)
        {
            List<Etf> etfs = null;
            try
            {
                etfs = DatabaseHelper.GetEtfs();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to retrieve ETFs list: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (etfs == null || etfs.Count == 0)
            {
                MessageBox.Show("No ETFs found in your database. Please load the ETF categories list on startup first.", "Empty ETFs List", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var symbols = etfs.Select(x => x.Symbol).ToList();

            SetUiState(true);
            BtnCancelAll.IsEnabled = true;
            PbDownloadProgress.Value = 0;
            PbDownloadProgress.Visibility = Visibility.Visible;

            _cts = new CancellationTokenSource();

            try
            {
                await Task.Run(() => NseScraper.DownloadAllEtfsHistoricalDataAsync(
                    symbols,
                    (msg, progress) =>
                    {
                        Dispatcher.Invoke(() =>
                        {
                            TbDownloadStatus.Text = msg;
                            PbDownloadProgress.Value = progress;
                        });
                    },
                    _cts.Token
                ));

                RefreshStats();
                if (_cts.Token.IsCancellationRequested)
                {
                    TbDownloadStatus.Text = "Download cancelled by user.";
                    MessageBox.Show("Bulk download cancelled.", "Cancelled", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else
                {
                    MessageBox.Show("Bulk download complete for all ETFs!", "Bulk Download Complete", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                TbDownloadStatus.Text = "Bulk download aborted: " + ex.Message;
                MessageBox.Show("An error occurred during bulk download:\n" + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                PbDownloadProgress.Visibility = Visibility.Collapsed;
                BtnCancelAll.IsEnabled = false;
                SetUiState(false);
                if (_cts != null)
                {
                    _cts.Dispose();
                    _cts = null;
                }
            }
        }

        private void BtnCancelAll_Click(object sender, RoutedEventArgs e)
        {
            if (_cts != null)
            {
                _cts.Cancel();
                BtnCancelAll.IsEnabled = false;
                TbDownloadStatus.Text = "Cancelling download... please wait...";
            }
        }

        private void SetUiState(bool isDownloading)
        {
            _isDownloading = isDownloading;
            BtnDownloadAll.IsEnabled = !isDownloading;
            BtnDownloadSingle.IsEnabled = !isDownloading;
            BtnClearCache.IsEnabled = !isDownloading;
            TxtSingleSymbol.IsEnabled = !isDownloading;
        }
    }
}
