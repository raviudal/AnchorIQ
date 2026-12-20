using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace EquityAvwapApp
{
    public partial class SettingsWindow : Window
    {
        public SettingsWindow()
        {
            InitializeComponent();
            LoadSettings();
        }

        private void LoadSettings()
        {
            var settings = SettingsManager.Load();

            // Set Theme
            string theme = string.IsNullOrEmpty(settings.Theme) ? "Dark" : settings.Theme;
            foreach (ComboBoxItem item in CbTheme.Items)
            {
                if (string.Equals(item.Content.ToString(), theme, StringComparison.OrdinalIgnoreCase))
                {
                    CbTheme.SelectedItem = item;
                    break;
                }
            }

            // Set default Lookback Days
            TxtSettingsDays.Text = settings.HistoryDays > 0 ? settings.HistoryDays.ToString() : "30";

            // Set Opacity
            double opacity = settings.AvwapOpacity;
            if (opacity < 0.1 || opacity > 1.0) opacity = 0.55;
            SldSettingsOpacity.Value = opacity;
            TbSettingsOpacityVal.Text = opacity.ToString("F2");

            // Set Zoom Days Selection
            int zoomDays = settings.DefaultZoomDays;
            bool matched = false;
            foreach (ComboBoxItem item in CbSettingsZoom.Items)
            {
                if (Convert.ToInt32(item.Tag) == zoomDays)
                {
                    CbSettingsZoom.SelectedItem = item;
                    matched = true;
                    break;
                }
            }
            if (!matched)
            {
                CbSettingsZoom.SelectedIndex = 0; // Default to 1 Year (365)
            }

            // Set Accounts
            TxtSettingsAccounts.Text = !string.IsNullOrEmpty(settings.Accounts) ? settings.Accounts : "Main, Demat 1, Demat 2";
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            var settings = SettingsManager.Load();

            // Save Theme
            var selectedThemeItem = CbTheme.SelectedItem as ComboBoxItem;
            settings.Theme = selectedThemeItem != null ? selectedThemeItem.Content.ToString() : "Dark";

            // Save Days
            int days;
            if (int.TryParse(TxtSettingsDays.Text, out days) && days > 0)
            {
                settings.HistoryDays = days;
            }
            else
            {
                settings.HistoryDays = 30;
            }

            // Save Opacity
            settings.AvwapOpacity = SldSettingsOpacity.Value;

            // Save Zoom Days Selection
            var selectedZoom = CbSettingsZoom.SelectedItem as ComboBoxItem;
            settings.DefaultZoomDays = selectedZoom != null ? Convert.ToInt32(selectedZoom.Tag) : 365;

            // Save Accounts
            settings.Accounts = !string.IsNullOrWhiteSpace(TxtSettingsAccounts.Text) ? TxtSettingsAccounts.Text.Trim() : "Main";

            SettingsManager.Save(settings);
            DialogResult = true;
            Close();
        }

        private void SldSettingsOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TbSettingsOpacityVal != null)
            {
                TbSettingsOpacityVal.Text = e.NewValue.ToString("F2");
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
