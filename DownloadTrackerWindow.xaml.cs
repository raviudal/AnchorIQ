using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace EquityAvwapApp
{
    public partial class DownloadTrackerWindow : Window
    {
        private ObservableCollection<DownloadStatusItem> _items = new ObservableCollection<DownloadStatusItem>();

        public DownloadTrackerWindow()
        {
            InitializeComponent();
            Loaded += DownloadTrackerWindow_Loaded;
        }

        private void DownloadTrackerWindow_Loaded(object sender, RoutedEventArgs e)
        {
            ReloadStatusList();
        }

        private void ReloadStatusList()
        {
            var dbList = DatabaseHelper.GetAllDownloadStatuses();
            var dict = new Dictionary<string, DownloadStatusItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in dbList)
            {
                dict[item.ResourceKey] = item;
            }

            // Ensure our standard 4 daily resources are always shown
            var standardKeys = new[]
            {
                new { Key = "EQUITY_L", Name = "NSE Equity Master (EQUITY_L.csv)", Url = "https://nsearchives.nseindia.com/content/equities/EQUITY_L.csv" },
                new { Key = "BHAVCOPY", Name = "NSE Bhavcopy Report (PRDDMMYY.zip)", Url = "https://nsearchives.nseindia.com/archives/equities/bhavcopy/pr/" },
                new { Key = "ETF_LIST", Name = "NSE ETF Master & Data", Url = "https://nseindia.in/market-data/exchange-traded-funds-etf" },
                new { Key = "INDICES", Name = "Nifty Indices & Constituents", Url = "https://www.niftyindices.com" }
            };

            var displayList = new List<DownloadStatusItem>();
            foreach (var std in standardKeys)
            {
                DownloadStatusItem item;
                if (dict.TryGetValue(std.Key, out item))
                {
                    displayList.Add(item);
                }
                else
                {
                    displayList.Add(new DownloadStatusItem
                    {
                        ResourceKey = std.Key,
                        ResourceName = std.Name,
                        SourceUrl = std.Url,
                        Status = "Not yet downloaded",
                        LastDownloadTime = "Never",
                        RecordCount = 0
                    });
                }
            }

            _items = new ObservableCollection<DownloadStatusItem>(displayList);
            DgDownloads.ItemsSource = _items;
        }

        private async void BtnRefreshSingle_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn == null || btn.Tag == null) return;
            string key = btn.Tag.ToString();

            btn.IsEnabled = false;
            PbStatus.Visibility = Visibility.Visible;
            PbStatus.IsIndeterminate = true;
            TbStatusMsg.Text = string.Format("Refreshing {0}...", key);

            try
            {
                if (key == "EQUITY_L")
                {
                    await Task.Run(() => NseScraper.ScrapeNseEquityMasterAsync(msg =>
                    {
                        Dispatcher.Invoke(() => TbStatusMsg.Text = msg);
                    }, force: true));
                }
                else if (key == "BHAVCOPY" || key == "MCAP")
                {
                    await Task.Run(() => NseScraper.DownloadAndProcessNseBhavcopyAsync(msg =>
                    {
                        Dispatcher.Invoke(() => TbStatusMsg.Text = msg);
                    }, force: true));
                }
                else if (key == "ETF_LIST")
                {
                    await Task.Run(() => NseScraper.ScrapeNseEtfListAsync(msg =>
                    {
                        Dispatcher.Invoke(() => TbStatusMsg.Text = msg);
                    }));
                }
                else if (key == "INDICES")
                {
                    await Task.Run(() => NseScraper.ScrapeNseIndicesAsync(msg =>
                    {
                        Dispatcher.Invoke(() => TbStatusMsg.Text = msg);
                    }));
                }

                TbStatusMsg.Text = string.Format("Successfully updated {0}!", key);
                ReloadStatusList();
            }
            catch (Exception ex)
            {
                TbStatusMsg.Text = string.Format("Error updating {0}: {1}", key, ex.Message);
            }
            finally
            {
                btn.IsEnabled = true;
                PbStatus.Visibility = Visibility.Collapsed;
                PbStatus.IsIndeterminate = false;
            }
        }

        private async void BtnRefreshAll_Click(object sender, RoutedEventArgs e)
        {
            BtnRefreshAll.IsEnabled = false;
            PbStatus.Visibility = Visibility.Visible;
            PbStatus.IsIndeterminate = true;

            try
            {
                TbStatusMsg.Text = "Updating NSE Equity Master...";
                await Task.Run(() => NseScraper.ScrapeNseEquityMasterAsync(msg =>
                {
                    Dispatcher.Invoke(() => TbStatusMsg.Text = msg);
                }, force: true));

                TbStatusMsg.Text = "Updating Bhavcopy (Market Cap, Price, Volume)...";
                await Task.Run(() => NseScraper.DownloadAndProcessNseBhavcopyAsync(msg =>
                {
                    Dispatcher.Invoke(() => TbStatusMsg.Text = msg);
                }, force: true));

                TbStatusMsg.Text = "Updating NSE ETF List...";
                await Task.Run(() => NseScraper.ScrapeNseEtfListAsync(msg =>
                {
                    Dispatcher.Invoke(() => TbStatusMsg.Text = msg);
                }));

                TbStatusMsg.Text = "Updating Nifty Indices...";
                await Task.Run(() => NseScraper.ScrapeNseIndicesAsync(msg =>
                {
                    Dispatcher.Invoke(() => TbStatusMsg.Text = msg);
                }));

                TbStatusMsg.Text = "All daily datasets refreshed successfully!";
                ReloadStatusList();
            }
            catch (Exception ex)
            {
                TbStatusMsg.Text = "Failed during refresh: " + ex.Message;
            }
            finally
            {
                BtnRefreshAll.IsEnabled = true;
                PbStatus.Visibility = Visibility.Collapsed;
                PbStatus.IsIndeterminate = false;
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
