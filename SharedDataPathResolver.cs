using System;
using System.IO;

namespace EquityAvwapApp
{
    public static class SharedDataPathResolver
    {
        private static readonly string _sharedDataPath;

        static SharedDataPathResolver()
        {
            string appDir = AppDomain.CurrentDomain.BaseDirectory;
            _sharedDataPath = appDir;

            // Migrate settings.json from parent folder if present in parent but not in app folder
            try
            {
                string localSettings = Path.Combine(appDir, "settings.json");
                if (!File.Exists(localSettings))
                {
                    string baseDir = appDir;
                    for (int i = 0; i < 5; i++)
                    {
                        string tokenTest = Path.Combine(baseDir, "fyers_access_token.txt");
                        string settingsTest = Path.Combine(baseDir, "settings.json");
                        string csvTest = Path.Combine(baseDir, "fyers_instrument_token_file.csv");

                        if (File.Exists(tokenTest) || File.Exists(settingsTest) || File.Exists(csvTest))
                        {
                            string parentSettings = Path.Combine(baseDir, "settings.json");
                            if (File.Exists(parentSettings) && parentSettings != localSettings)
                            {
                                File.Copy(parentSettings, localSettings, true);
                                Console.WriteLine(string.Format("[INFO] SharedDataPathResolver: Migrated settings.json from {0} to {1}", parentSettings, localSettings));
                            }
                            break;
                        }

                        var parent = Directory.GetParent(baseDir);
                        if (parent == null) break;
                        baseDir = parent.FullName;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[WARNING] SharedDataPathResolver: Failed to migrate settings: " + ex.Message);
            }
        }

        public static string SharedDataPath
        {
            get { return _sharedDataPath; }
        }

        public static string GetTokenFilePath()
        {
            return Path.Combine(_sharedDataPath, "fyers_access_token.txt");
        }

        public static string GetInstrumentTokensFilePath()
        {
            return Path.Combine(_sharedDataPath, "fyers_instrument_token_file.csv");
        }

        public static string GetSettingsFilePath()
        {
            return Path.Combine(_sharedDataPath, "settings.json");
        }
    }
}
