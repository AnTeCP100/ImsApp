using System.Runtime.CompilerServices;
using ImsApp.Core.Services;
using Prism.Mvvm;

using C = ImsApp.Core.Model.Configuration.ConfFolder;
using E = ImsApp.Core.Model.Configuration.ConfEntry;

namespace ImsApp.ViewModels
{
    /// <summary>
    /// Base for view models backed by the configuration file.
    ///
    /// Every property change writes straight back to IConfigurationService, so no save
    /// button is needed.
    /// </summary>
    public abstract class ConfigBackedViewModel : BindableBase
    {
        protected readonly IConfigurationService Config;

        protected ConfigBackedViewModel(IConfigurationService config)
        {
            Config = config;
        }

        /// <summary>True while loading, to stop the write-back re-entering.</summary>
        protected bool IsLoading { get; set; }

        protected bool SetCfg(ref string field, string value, C folder, E entry,
                              [CallerMemberName] string propertyName = null)
        {
            if (!SetProperty(ref field, value, propertyName)) return false;
            if (!IsLoading) Config.Set(folder, entry, value ?? string.Empty);
            return true;
        }

        protected bool SetCfg(ref int field, int value, C folder, E entry,
                              [CallerMemberName] string propertyName = null)
        {
            if (!SetProperty(ref field, value, propertyName)) return false;
            if (!IsLoading) Config.Set(folder, entry, value);
            return true;
        }

        protected bool SetCfg(ref bool field, bool value, C folder, E entry,
                              [CallerMemberName] string propertyName = null)
        {
            if (!SetProperty(ref field, value, propertyName)) return false;
            if (!IsLoading) Config.Set(folder, entry, value);
            return true;
        }

        /// <summary>Flush the current settings to disk.</summary>
        protected void Persist()
        {
            (Config as ImsApp.Core.Services.Impl.XmlConfigurationService)?.Save();
        }
    }
}
