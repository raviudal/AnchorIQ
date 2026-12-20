using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace EquityAvwapApp
{
    public class AppSettings
    {
        public string Theme { get; set; }
        public int HistoryDays { get; set; }
        public string WatchlistStocks { get; set; }
        public string Accounts { get; set; }
        public double AvwapOpacity { get; set; }
        public int DefaultZoomDays { get; set; }
        public bool ShowSma { get; set; }
        public bool ShowAvwap { get; set; }
        public bool ShowRs { get; set; }
        public int RsSmaPeriod { get; set; }
        public int FetchMonths15m { get; set; }
        public int FetchMonths1h { get; set; }
        public int FetchMonths3h { get; set; }
        public int FetchMonthsDaily { get; set; }
        public int FetchMonthsWeekly { get; set; }
        public int FetchMonthsMonthly { get; set; }

        public AppSettings()
        {
            Theme = "Dark";
            HistoryDays = 30;
            WatchlistStocks = "MANKIND,RELIANCE,SBIN,HDFCBANK,TCS,BHARTIARTL,ICICIBANK,INFY,BAJFINANCE,HINDUNILVR,ITC,LT,HCLTECH,KOTAKBANK,SUNPHARMA,M&M,MARUTI,AXISBANK,ULTRACEMCO,NTPC,BAJAJFSV,TITAN,ADANIPORTS,ADANIENT,ONGC,BEL,POWERGRID,WIPRO,TATAMOTORS,JSWSTEEL,COALINDIA,NESTLEIND,BAJAJ-AUTO,ASIANPAINT,TRENT,JIOFIN,TATASTEEL,GRASIM,SBILIFE,HDFCLIFE,TECHM,HINDALCO,EICHERMOT,SHRIRAMFIN,CIPLA,TATACONSUM,DRREDDY,APOLLOHOSP,HEROMOTOCO,INDUSINDBK";
            Accounts = "Main, Demat 1, Demat 2";
            AvwapOpacity = 0.55;
            DefaultZoomDays = 365;
            ShowSma = true;
            ShowAvwap = true;
            ShowRs = true;
            RsSmaPeriod = 20;
            FetchMonths15m = 1;
            FetchMonths1h = 6;
            FetchMonths3h = 6;
            FetchMonthsDaily = 24;
            FetchMonthsWeekly = 60;
            FetchMonthsMonthly = 120;
        }

        public List<string> GetAccountsList()
        {
            if (string.IsNullOrWhiteSpace(Accounts)) return new List<string> { "Main" };
            var list = new List<string>();
            var tokens = Accounts.Split(new[] { ',', '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var tok in tokens)
            {
                string clean = tok.Trim();
                if (!string.IsNullOrEmpty(clean) && !list.Any(x => string.Equals(x, clean, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Add(clean);
                }
            }
            if (list.Count == 0) list.Add("Main");
            return list;
        }
    }

    public static class SettingsManager
    {
        private static string SettingsPath
        {
            get { return SharedDataPathResolver.GetSettingsFilePath(); }
        }

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    string json = File.ReadAllText(SettingsPath);
                    var settings = JsonConvert.DeserializeObject<AppSettings>(json);
                    if (settings != null)
                    {
                        if (string.IsNullOrEmpty(settings.WatchlistStocks))
                        {
                            settings.WatchlistStocks = new AppSettings().WatchlistStocks;
                            Save(settings);
                        }
                        if (string.IsNullOrEmpty(settings.Accounts))
                        {
                            settings.Accounts = new AppSettings().Accounts;
                            Save(settings);
                        }
                        return settings;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(string.Format("[WARNING] Settings failed to load: {0}. Loading defaults.", ex.Message));
            }
            return new AppSettings();
        }

        public static void Save(AppSettings settings)
        {
            try
            {
                string json = JsonConvert.SerializeObject(settings, Formatting.Indented);
                File.WriteAllText(SettingsPath, json);
                Console.WriteLine("[INFO] AppSettings saved successfully.");
            }
            catch (Exception ex)
            {
                Console.WriteLine(string.Format("[ERROR] Settings failed to save: {0}", ex.Message));
            }
        }
    }
}
