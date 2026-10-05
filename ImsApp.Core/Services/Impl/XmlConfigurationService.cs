/*
 * Configuration service backed by an XML profile.
 *
 * Location: profile.xml next to the executable. Portable; nothing is written to the
 * user profile directory.
 *
 * Every Set is flushed immediately, so closing the window or stopping the debugger
 * right after an edit loses nothing.
 *
 * File format:
 *   <ImsAppProfile version="1">
 *     <Section name="NETWORK">
 *       <Entry key="PCSCF_HOST">192.168.8.202</Entry>
 *     </Section>
 *   </ImsAppProfile>
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using ImsApp.Core.Events;
using ImsApp.Core.Logging;
using ImsApp.Core.Model;

namespace ImsApp.Core.Services.Impl
{
    public class XmlConfigurationService : IConfigurationService
    {
        private static readonly ILog LOG = LogManager.GetLogger(typeof(XmlConfigurationService));

        private const string RootName = "ImsAppProfile";
        private const string Version = "1";

        private readonly string _path;
        private readonly object _sync = new object();
        private readonly Dictionary<string, Dictionary<string, string>> _data
            = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Suspends the automatic flush while loading, so entries are not written one by one.</summary>
        private bool _suspendSave;

        public event EventHandler<ConfigurationEventArgs> onConfigurationEvent;

        public XmlConfigurationService(string path = null)
        {
            _path = path ?? DefaultPath();

            // Load now, not in Start(): Prism creates the view models during
            // CreateShell(), before OnInitialized(), and they would all read defaults.
            LoadFromDisk();
        }

        /// <summary>
        /// Next to the executable (portable), never the user profile directory.
        /// AppContext.BaseDirectory holds for single-file and ordinary publishing alike.
        /// </summary>
        public static string DefaultPath()
        {
            return Path.Combine(AppContext.BaseDirectory, "profile.xml");
        }

        public string FilePath { get { return _path; } }

        #region IService

        /// <summary>The constructor already loaded once; calling this again simply re-reads.</summary>
        public bool Start()
        {
            return LoadFromDisk();
        }

        private bool LoadFromDisk()
        {
            lock (_sync)
            {
                _suspendSave = true;
                try
                {
                    if (!File.Exists(_path))
                    {
                        LOG.Info(String.Format("No profile at '{0}', using defaults", _path));
                        return true;
                    }

                    var doc = XDocument.Load(_path);
                    _data.Clear();

                    foreach (var section in doc.Root?.Elements("Section") ?? Enumerable.Empty<XElement>())
                    {
                        var name = (string)section.Attribute("name");
                        if (String.IsNullOrEmpty(name)) continue;

                        var bag = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var entry in section.Elements("Entry"))
                        {
                            var key = (string)entry.Attribute("key");
                            if (!String.IsNullOrEmpty(key)) bag[key] = entry.Value;
                        }
                        _data[name] = bag;
                    }

                    LOG.Debug(String.Format("Profile loaded from '{0}'", _path));
                    return true;
                }
                catch (Exception ex)
                {
                    LOG.Error(String.Format("Failed to load profile from '{0}'", _path), ex);
                    return false;
                }
                finally { _suspendSave = false; }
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

                    var doc = new XDocument(
                        new XDeclaration("1.0", "utf-8", null),
                        new XElement(RootName,
                            new XAttribute("version", Version),
                            _data.OrderBy(s => s.Key).Select(s =>
                                new XElement("Section",
                                    new XAttribute("name", s.Key),
                                    s.Value.OrderBy(e => e.Key).Select(e =>
                                        new XElement("Entry",
                                            new XAttribute("key", e.Key),
                                            e.Value ?? String.Empty))))));

                    // Temp file then swap, so an interrupted write cannot corrupt the profile.
                    var tmp = _path + ".tmp";
                    doc.Save(tmp);
                    if (File.Exists(_path)) File.Replace(tmp, _path, null);
                    else File.Move(tmp, _path);

                    return true;
                }
                catch (Exception ex)
                {
                    LOG.Error(String.Format("Failed to save profile to '{0}'", _path), ex);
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
            bool changed;
            lock (_sync)
            {
                Dictionary<string, string> section;
                if (!_data.TryGetValue(folder.ToString(), out section) || section == null)
                {
                    section = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    _data[folder.ToString()] = section;
                }

                string old;
                changed = !section.TryGetValue(entry.ToString(), out old) || old != value;
                section[entry.ToString()] = value;
            }

            // Flush now; see the file header.
            if (changed && !_suspendSave) Save();

            if (changed)
            {
                var h = onConfigurationEvent;
                if (h != null)
                {
                    try { h(this, new ConfigurationEventArgs(folder, entry, value)); }
                    catch (Exception ex) { LOG.Warn("onConfigurationEvent handler threw", ex); }
                }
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
