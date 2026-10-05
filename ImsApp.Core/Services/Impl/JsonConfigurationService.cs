/*
 * Configuration service storing JSON at an explicit path, replacing Boghe's
 * IsolatedStorage-backed IsfConfigurationService:
 *
 *     %LocalAppData%\ImsApp\settings.json
 *
 * The shape is a two-level dictionary: { "NETWORK": { "REALM": "..." }, "IDENTITY": { ... } }
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using ImsApp.Core.Events;
using ImsApp.Core.Logging;
using ImsApp.Core.Model;

namespace ImsApp.Core.Services.Impl
{
    public class JsonConfigurationService : IConfigurationService
    {
        private static readonly ILog LOG = LogManager.GetLogger(typeof(JsonConfigurationService));

        private readonly string _path;
        private readonly object _sync = new object();
        private Dictionary<string, Dictionary<string, string>> _data
            = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        public event EventHandler<ConfigurationEventArgs> onConfigurationEvent;

        /// <param name="path">Path to the settings file; null means the default location.</param>
        public JsonConfigurationService(string path = null)
        {
            _path = path ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ImsApp", "settings.json");
        }

        public string FilePath { get { return _path; } }

        #region IService

        public bool Start()
        {
            lock (_sync)
            {
                try
                {
                    if (File.Exists(_path))
                    {
                        var json = File.ReadAllText(_path);
                        var parsed = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(json);
                        if (parsed != null)
                        {
                            _data = new Dictionary<string, Dictionary<string, string>>(parsed, StringComparer.OrdinalIgnoreCase);
                        }
                        LOG.Debug(String.Format("Configuration loaded from '{0}'", _path));
                    }
                    else
                    {
                        LOG.Info(String.Format("No configuration file at '{0}', using defaults", _path));
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    LOG.Error(String.Format("Failed to load configuration from '{0}'", _path), ex);
                    return false;
                }
            }
        }

        public bool Stop()
        {
            return Save();
        }

        #endregion

        public bool Save()
        {
            lock (_sync)
            {
                try
                {
                    var dir = Path.GetDirectoryName(_path);
                    if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    var json = JsonSerializer.Serialize(_data, new JsonSerializerOptions { WriteIndented = true });

                    // Temp file then swap, so an interrupted write cannot corrupt the file.
                    var tmp = _path + ".tmp";
                    File.WriteAllText(tmp, json);
                    if (File.Exists(_path)) File.Replace(tmp, _path, null);
                    else File.Move(tmp, _path);

                    return true;
                }
                catch (Exception ex)
                {
                    LOG.Error(String.Format("Failed to save configuration to '{0}'", _path), ex);
                    return false;
                }
            }
        }

        #region IConfigurationService

        public string Get(Configuration.ConfFolder folder, Configuration.ConfEntry entry, string defaultValue)
        {
            lock (_sync)
            {
                Dictionary<string, string> section;
                string value;
                if (_data.TryGetValue(folder.ToString(), out section) &&
                    section != null &&
                    section.TryGetValue(entry.ToString(), out value) &&
                    value != null)
                {
                    return value;
                }
                return defaultValue;
            }
        }

        public int Get(Configuration.ConfFolder folder, Configuration.ConfEntry entry, int defaultValue)
        {
            var raw = Get(folder, entry, (string)null);
            int parsed;
            return (raw != null && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                ? parsed : defaultValue;
        }

        public bool Get(Configuration.ConfFolder folder, Configuration.ConfEntry entry, bool defaultValue)
        {
            var raw = Get(folder, entry, (string)null);
            bool parsed;
            return (raw != null && bool.TryParse(raw, out parsed)) ? parsed : defaultValue;
        }

        public bool Set(Configuration.ConfFolder folder, Configuration.ConfEntry entry, string value)
        {
            lock (_sync)
            {
                Dictionary<string, string> section;
                if (!_data.TryGetValue(folder.ToString(), out section) || section == null)
                {
                    section = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    _data[folder.ToString()] = section;
                }
                section[entry.ToString()] = value;
            }

            var h = onConfigurationEvent;
            if (h != null)
            {
                try { h(this, new ConfigurationEventArgs(folder, entry, value)); }
                catch (Exception ex) { LOG.Warn("onConfigurationEvent handler threw", ex); }
            }
            return true;
        }

        public bool Set(Configuration.ConfFolder folder, Configuration.ConfEntry entry, int value)
        {
            return Set(folder, entry, value.ToString(CultureInfo.InvariantCulture));
        }

        public bool Set(Configuration.ConfFolder folder, Configuration.ConfEntry entry, bool value)
        {
            return Set(folder, entry, value.ToString());
        }

        #endregion
    }
}
