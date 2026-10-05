using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using ImsApp.Services;
using ImsApp.ViewModels;
using ImsApp.Views;
using ImsApp.Core.Model;
using ImsApp.Core.Services;
using ImsApp.Core.Services.Impl;
using ImsApp.Core.Utils;
using Microsoft.Extensions.Logging;
using ImsApp.Core.Logging;
using CoreLog = ImsApp.Core.Logging.LogManager;

namespace ImsApp
{
    public partial class App : PrismApplication
    {
        protected override Window CreateShell()
        {
            return Container.Resolve<MainWindow>();
        }

        protected override void RegisterTypes(IContainerRegistry containerRegistry)
        {
            // The configuration service is built by hand rather than by the container
            // because logging has to be configured from it before anything else can log,
            // and the container would otherwise decide that order for us.
            var config = new XmlConfigurationService();
            containerRegistry.RegisterInstance<IConfigurationService>(config);

            ConfigureLogging(config);

            // ── Core services (singletons: one SIP stack for the whole app) ──
            containerRegistry.RegisterSingleton<ISipService, SipService>();

            // ── UI layer services ──
            containerRegistry.RegisterSingleton<IUiDispatcher, UiDispatcher>();
            containerRegistry.RegisterSingleton<IAudioDeviceService, AudioDeviceService>();
            containerRegistry.RegisterSingleton<IMessagingService, MessagingService>();
            containerRegistry.RegisterSingleton<ICallService, CallService>();
            containerRegistry.RegisterSingleton<IConversationLauncher, ConversationLauncher>();

            // ── Navigation ──
            containerRegistry.RegisterForNavigation<AccountView>();
            containerRegistry.RegisterForNavigation<SettingsView>();
            containerRegistry.RegisterForNavigation<ContactsView>();
        }

        /// <summary>
        /// Handlers are hooked in the constructor rather than in OnStartup, so they are
        /// in place before Prism initialises anything and a failure during start-up is
        /// still recorded. They do not depend on the logger being up yet.
        /// </summary>
        public App()
        {
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        }

        #region 日誌與例外

        /// <summary>Where log files and the crash file live: logs\ next to the executable.</summary>
        private static string LogDirectory
        {
            get { return Path.Combine(AppContext.BaseDirectory, "logs"); }
        }

        /// <summary>
        /// Wire up logging according to GENERAL/APP_MODE in profile.xml.
        ///
        /// Debug   - Debug level, written to logs\imsapp-*.log. Verbose, and the extra
        ///           work lands on doubango's event thread, so it is opt-in.
        /// Release - Warning level, Visual Studio output window only, no file.
        ///
        /// Crashes are written to logs\crash.log in both modes; evidence of the app
        /// dying must not depend on somebody having turned logging on beforehand.
        /// </summary>
        private static void ConfigureLogging(IConfigurationService config)
        {
            string mode;
            try
            {
                mode = config.Get(Configuration.ConfFolder.GENERAL, Configuration.ConfEntry.APP_MODE,
                                  Configuration.DEFAULT_GENERAL_APP_MODE);

                // Write the resolved value back so the entry is visible in profile.xml
                // and can be switched without knowing the key by heart.
                config.Set(Configuration.ConfFolder.GENERAL, Configuration.ConfEntry.APP_MODE, mode);
            }
            catch
            {
                mode = Configuration.DEFAULT_GENERAL_APP_MODE;
            }

            bool debug = Configuration.IsDebugAppMode(mode);
            string filePath = null;

            CoreLog.Factory = LoggerFactory.Create(b =>
            {
                b.AddDebug();
                b.SetMinimumLevel(debug ? LogLevel.Debug : LogLevel.Warning);

                if (!debug) return;

                try
                {
                    var provider = new FileLoggerProvider(new FileLoggerOptions
                    {
                        Directory = LogDirectory,
                        MinimumLevel = LogLevel.Debug,
                        KeepFiles = 10,
                    });
                    filePath = provider.FilePath;
                    b.AddProvider(provider);
                }
                catch (Exception ex)
                {
                    // No file logging is a degraded mode, not a reason to refuse to start.
                    WriteCrashFile("Failed to start file logging", ex);
                }
            });

            var log = CoreLog.Factory?.CreateLogger<App>();
            if (log == null) return;

            if (debug) log.LogInformation("APP_MODE=Debug, logging to {Path}", filePath ?? "(file logging unavailable)");
            else log.LogWarning("APP_MODE={Mode}: only warnings and errors are recorded. Set APP_MODE to Debug in profile.xml for a full log.", mode);

            // Environment banner at the top of every log. Comparing two machines is a
            // recurring exercise here and this is the line that makes it possible.
            try
            {
                log.LogInformation("ImsApp {Version} on {Os}, {Bits}-bit process, profile {Profile}",
                                   System.Reflection.Assembly.GetExecutingAssembly().GetName().Version,
                                   Environment.OSVersion.VersionString,
                                   IntPtr.Size * 8,
                                   XmlConfigurationService.DefaultPath());
            }
            catch { /* the banner is a nicety */ }
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Record("Unhandled exception on the UI thread", e.Exception);

            // Keep running. A managed exception escaping an event handler is almost
            // never a reason to take the whole app down, and the alternative is losing
            // an in-progress call along with it.
            e.Handled = true;
        }

        private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            // IsTerminating is true here for anything we cannot recover from, including
            // exceptions thrown on doubango's event thread. Nothing can stop the process
            // at this point; all that is left is to get the evidence onto disk.
            Record(e.IsTerminating ? "Unhandled exception, process is terminating" : "Unhandled exception",
                   e.ExceptionObject as Exception);
        }

        private void OnUnobservedTaskException(object sender, System.Threading.Tasks.UnobservedTaskExceptionEventArgs e)
        {
            Record("Unobserved task exception", e.Exception);
            e.SetObserved();
        }

        /// <summary>Log it, force the queued lines out, and append to the crash file.</summary>
        private static void Record(string what, Exception ex)
        {
            try { CoreLog.Factory?.CreateLogger<App>()?.LogCritical(ex, "{What}", what); } catch { }
            try { FileLoggerProvider.FlushAll(); } catch { }
            WriteCrashFile(what, ex);
        }

        /// <summary>
        /// Direct append, no logger involved. This runs when the process may be a few
        /// milliseconds from death, so it must not depend on the logging pipeline or on
        /// APP_MODE being set to Debug.
        /// </summary>
        private static void WriteCrashFile(string what, Exception ex)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(
                    Path.Combine(LogDirectory, "crash.log"),
                    string.Format("{0:yyyy-MM-dd HH:mm:ss.fff} {1}{2}{3}{2}{2}",
                                  DateTime.Now, what, Environment.NewLine,
                                  ex != null ? ex.ToString() : "(no exception object)"));
            }
            catch { /* nothing left to try */ }
        }

        #endregion

        protected override void OnInitialized()
        {
            // The configuration service only loads existing settings once started.
            var config = Container.Resolve<IConfigurationService>();
            config.Start();

            // UriUtils needs the configuration service to obtain the realm.
            UriUtils.ConfigurationService = config;

            AutoDetectLocalIp(config);

            base.OnInitialized();
        }

        /// <summary>
        /// Detect the local source address once at startup.
        ///
        /// It goes into SIP's Via and Contact, i.e. "send responses here". A stale value
        /// from the previous run looks nothing like a configuration problem: REGISTER
        /// goes out and the server answers, but the answer is sent to an address that no
        /// longer exists locally, so all that shows is REGISTER retrying until it times
        /// out.
        ///
        /// In OnInitialized() rather than SettingsViewModel, because that page is
        /// AutoWireViewModel and its view model does not exist until the tab is opened,
        /// by which time the stack may already have started on the old value.
        ///
        /// Only overwritten when unset or no longer present locally, so that on a
        /// multi-NIC machine the interface the user deliberately chose survives.
        /// </summary>
        private static void AutoDetectLocalIp(IConfigurationService config)
        {
            try
            {
                var current = config.Get(Configuration.ConfFolder.NETWORK,
                                         Configuration.ConfEntry.LOCAL_IP,
                                         Configuration.DEFAULT_NETWORK_LOCAL_IP);

                if (!string.IsNullOrWhiteSpace(current) && IsStillLocalAddress(current))
                {
                    CoreLog.Factory?.CreateLogger<App>()
                        .LogInformation("本機來源位址沿用既有設定 {Ip}", current);
                    return;
                }

                var pcscf = config.Get(Configuration.ConfFolder.NETWORK,
                                       Configuration.ConfEntry.PCSCF_HOST,
                                       Configuration.DEFAULT_NETWORK_PCSCF_HOST);

                var detected = SettingsViewModel.PickLocalIp(pcscf);
                if (string.IsNullOrWhiteSpace(detected))
                {
                    // Leave the existing value alone: it may still be right, whereas
                    // clearing it lets doubango pick and that is less predictable.
                    CoreLog.Factory?.CreateLogger<App>()
                        .LogWarning("No local address on {Pcscf}'s subnet; keeping '{Ip}'", pcscf, current);
                    return;
                }

                config.Set(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.LOCAL_IP, detected);
                CoreLog.Factory?.CreateLogger<App>()
                    .LogInformation("Local source address auto-detected: '{Old}' -> {New} (P-CSCF {Pcscf})",
                                    current, detected, pcscf);
            }
            catch (System.Exception ex)
            {
                // Detection failing must not block startup.
                CoreLog.Factory?.CreateLogger<App>().LogWarning(ex, "Local source address auto-detection failed");
            }
        }

        /// <summary>Whether the configured address is still bound to an operational local NIC.</summary>
        private static bool IsStillLocalAddress(string ip)
        {
            if (!System.Net.IPAddress.TryParse(ip, out var target)) return false;

            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.Equals(target)) return true;
                }
            }
            return false;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { Container.Resolve<IConversationLauncher>().CloseAll(); } catch { }
            try { (Container.Resolve<ICallService>() as CallService)?.Dispose(); } catch { }
            try { (Container.Resolve<IMessagingService>() as MessagingService)?.Dispose(); } catch { }

            // Shutdown: unregister, stop the stack, save.
            try
            {
                var sip = Container.Resolve<ISipService>();
                if (sip.IsRegistered) sip.UnRegister();
                sip.Stop();
            }
            catch { /* 收尾失敗不阻擋關閉 */ }

            try { Container.Resolve<IConfigurationService>().Stop(); }
            catch { /* 同上 */ }

            base.OnExit(e);
        }
    }
}
