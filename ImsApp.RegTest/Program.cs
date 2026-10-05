// Phase 1 check: IMS-AKA registration through ImsApp.Core.
//
// This is a regression comparison. Behaviour must match Phase 0, where doubango was
// called directly:
//     REGISTER(nonce="") -> 401 AKAv1-MD5 -> REGISTER(response=...) -> 200 OK
//
// Usage:
//   dotnet run -- --password 0xLTE.Model.AkaKey
//   dotnet run -- --password <K> --pcscf 192.168.8.202 --port 5060
//   dotnet run -- --baseline baseline.json     create or compare the baseline

using System;
using System.Collections.Generic;
using System.Threading;
using ImsApp.Core.Logging;
using ImsApp.Core.Model;
using ImsApp.Core.Services;
using ImsApp.Core.Services.Impl;
using ImsApp.Core.Sip.Events;
using Microsoft.Extensions.Logging;

namespace ImsApp.RegTest
{
    internal static class Program
    {
        // ── Overridable from the command line ───────────────────────
        static string Realm = "ims.mnc001.mcc001.3gppnetwork.org";
        static string User = "100";
        static string DisplayName = "tel:100";
        static string Password = "";
        static string PcscfHost = "192.168.8.202";
        static int PcscfPort = 5060;
        static string Transport = "udp";
        static string Amf = "0x0000";
        static string OperatorId = "0x00000000000000000000000000000000";
        static string LocalIp = null;
        static string BaselinePath = null;
        static bool Verbose = false;
        // ────────────────────────────────────────────────────────────

        static readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        static volatile bool _registered;
        static readonly List<string> Trace = new List<string>();

        static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            if (!ParseArgs(args)) return 1;

            if (string.IsNullOrEmpty(Password))
            {
                Fail("--password is required (the subscriber's K in the HSS)");
                return 1;
            }

            // Core's logging reaches Microsoft.Extensions.Logging through the log4net shim.
            LogManager.Factory = LoggerFactory.Create(b =>
            {
                b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
                b.SetMinimumLevel(Verbose ? LogLevel.Debug : LogLevel.Information);
            });

            Banner();

            // Use a temp file so the user's own settings.json is left alone.
            var cfgPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ImsApp.RegTest.settings.json");
            var config = new JsonConfigurationService(cfgPath);
            config.Start();
            ApplySettings(config);

            var sip = new SipService(config);
            UriUtilsBootstrap(config);

            sip.onRegistrationEvent += OnRegistration;
            sip.onStackEvent += OnStack;

            try
            {
                Step("Starting SipService");
                if (!sip.Start()) { Fail("SipService.Start() failed"); return 2; }

                sip.DefaultIdentity = $"sip:{User}@{Realm}";

                Step("Sending REGISTER");
                if (!sip.Register()) { Fail("SipService.Register() failed"); return 3; }

                if (!Done.Wait(TimeSpan.FromSeconds(25)))
                {
                    Fail("Timed out waiting for the registration result (25s)");
                    Console.WriteLine($"  -> check that {PcscfHost}:{PcscfPort} is reachable and the local source address is right");
                    return 4;
                }

                if (_registered)
                {
                    Console.WriteLine();
                    Ok("Registered: IMS-AKA authentication completed through ImsApp.Core");
                    Console.WriteLine("  Phase 1 passes: Core behaves the same as calling doubango directly");
                    Console.WriteLine();

                    Step("Sending un-REGISTER");
                    sip.UnRegister();
                    Thread.Sleep(1500);

                    return HandleBaseline();
                }

                Fail("Registration failed; see the events above");
                HandleBaseline();
                return 5;
            }
            catch (DllNotFoundException ex)
            {
                Fail("Native DLL not found: " + ex.Message);
                Console.WriteLine("  -> check that the 15 tiny*.dll files were copied to the output directory with ImsApp.Core");
                return 10;
            }
            catch (BadImageFormatException ex)
            {
                Fail("Bitness mismatch: " + ex.Message + "\n  -> the project must be PlatformTarget=x86");
                return 11;
            }
            catch (Exception ex) { Fail(ex.ToString()); return 12; }
            finally
            {
                sip.onRegistrationEvent -= OnRegistration;
                sip.onStackEvent -= OnStack;
                try { sip.Stop(); } catch { /* a failed teardown does not affect the result */ }
            }
        }

        // ── Configuration ───────────────────────────────────────────
        static void ApplySettings(IConfigurationService c)
        {
            var F = typeof(Configuration.ConfFolder);
            void S(Configuration.ConfFolder f, Configuration.ConfEntry e, string v) => c.Set(f, e, v);
            void SI(Configuration.ConfFolder f, Configuration.ConfEntry e, int v) => c.Set(f, e, v);
            void SB(Configuration.ConfFolder f, Configuration.ConfEntry e, bool v) => c.Set(f, e, v);

            S(Configuration.ConfFolder.IDENTITY, Configuration.ConfEntry.IMPI, $"{User}@{Realm}");
            S(Configuration.ConfFolder.IDENTITY, Configuration.ConfEntry.IMPU, $"sip:{User}@{Realm}");
            S(Configuration.ConfFolder.IDENTITY, Configuration.ConfEntry.PASSWORD, Password);
            S(Configuration.ConfFolder.IDENTITY, Configuration.ConfEntry.DISPLAY_NAME, DisplayName);

            S(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.REALM, Realm);
            S(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_HOST, PcscfHost);
            SI(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_PORT, PcscfPort);
            S(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.TRANSPORT, Transport);
            SB(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_DISCOVERY_DNS, false);
            SB(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.SIGCOMP, false);
            SB(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.EARLY_IMS, false);

            // Set this on a multi-NIC machine, or Via/Contact get an address the far
            // end cannot reach.
            var bind = LocalIp ?? PickLocalIp(PcscfHost);
            if (!string.IsNullOrEmpty(bind))
            {
                S(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.LOCAL_IP, bind);
                Console.WriteLine($"  local IP  {bind}");
            }

            S(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IMSAKA_AMF, Amf);
            S(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IMSAKA_OPID, OperatorId);
            SB(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IPSEC_SEC_AGREE, false);

            // Not used in a voice and SMS build; explicitly off.
            SB(Configuration.ConfFolder.XCAP, Configuration.ConfEntry.ENABLED, false);
            SB(Configuration.ConfFolder.RCS, Configuration.ConfEntry.PRESENCE_PUB, false);
            SB(Configuration.ConfFolder.RCS, Configuration.ConfEntry.PRESENCE_SUB, false);
            SB(Configuration.ConfFolder.RCS, Configuration.ConfEntry.RLS, false);
            SB(Configuration.ConfFolder.RCS, Configuration.ConfEntry.MWI, false);
            SB(Configuration.ConfFolder.NATT, Configuration.ConfEntry.USE_STUN_FOR_SIP, false);
            SB(Configuration.ConfFolder.NATT, Configuration.ConfEntry.STUN_DISCO, false);
        }

        static void UriUtilsBootstrap(IConfigurationService c)
        {
            ImsApp.Core.Utils.UriUtils.ConfigurationService = c;
        }

        // ── Events ──────────────────────────────────────────────────
        static void OnRegistration(object sender, RegistrationEventArgs e)
        {
            Record($"REG {e.Type} {e.SipCode} {e.Phrase}");
            Console.WriteLine($"  [REG] {e.Type}  {e.SipCode} {e.Phrase}");

            if (e.Type == RegistrationEventTypes.REGISTRATION_OK) { _registered = true; Done.Set(); }
            else if (e.Type == RegistrationEventTypes.REGISTRATION_NOK) { _registered = false; Done.Set(); }
        }

        static void OnStack(object sender, StackEventArgs e)
        {
            Record($"STACK {e.Type} {e.Phrase}");
            Console.WriteLine($"  [STACK] {e.Type} {e.Phrase}");
        }

        static void Record(string s) { lock (Trace) Trace.Add(s); }

        // ── Regression baseline ─────────────────────────────────────
        static int HandleBaseline()
        {
            if (string.IsNullOrEmpty(BaselinePath)) return _registered ? 0 : 5;

            string[] current;
            lock (Trace) current = Trace.ToArray();

            if (!System.IO.File.Exists(BaselinePath))
            {
                System.IO.File.WriteAllLines(BaselinePath, current);
                Ok($"Baseline written to {BaselinePath} ({current.Length} events)");
                return _registered ? 0 : 5;
            }

            var baseline = System.IO.File.ReadAllLines(BaselinePath);
            var diffs = new List<string>();
            int n = Math.Max(baseline.Length, current.Length);
            for (int i = 0; i < n; i++)
            {
                var b = i < baseline.Length ? baseline[i] : "(none)";
                var c = i < current.Length ? current[i] : "(none)";
                if (b != c) diffs.Add($"    #{i + 1}  baseline: {b}\n         this run: {c}");
            }

            Console.WriteLine();
            if (diffs.Count == 0)
            {
                Ok($"Regression passed: all {current.Length} events match the baseline");
                return _registered ? 0 : 5;
            }

            Fail($"Regression found {diffs.Count} difference(s):");
            foreach (var d in diffs) Console.WriteLine(d);
            return 20;
        }

        // ── Helpers ─────────────────────────────────────────────────
        static string PickLocalIp(string peer)
        {
            if (!System.Net.IPAddress.TryParse(peer, out var peerIp)) return null;
            byte[] p = peerIp.GetAddressBytes();
            if (p.Length != 4) return null;

            string fallback = null;
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    byte[] a = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask;
                    if (mask != null)
                    {
                        byte[] m = mask.GetAddressBytes();
                        if (m.Length == 4)
                        {
                            bool same = true;
                            for (int i = 0; i < 4; i++) if ((a[i] & m[i]) != (p[i] & m[i])) { same = false; break; }
                            if (same) return ua.Address.ToString();
                        }
                    }
                    if (fallback == null && a[0] == p[0] && a[1] == p[1] && a[2] == p[2])
                        fallback = ua.Address.ToString();
                }
            }
            return fallback;
        }

        static bool ParseArgs(string[] a)
        {
            for (int i = 0; i < a.Length; i++)
            {
                string Next() => (i + 1 < a.Length) ? a[++i] : null;
                switch (a[i])
                {
                    case "--realm": Realm = Next(); break;
                    case "--user": User = Next(); break;
                    case "--display": DisplayName = Next(); break;
                    case "--password": case "-p": Password = Next(); break;
                    case "--pcscf": PcscfHost = Next(); break;
                    case "--port": PcscfPort = int.Parse(Next()); break;
                    case "--transport": Transport = Next(); break;
                    case "--local-ip": LocalIp = Next(); break;
                    case "--amf": Amf = Next(); break;
                    case "--opid": OperatorId = Next(); break;
                    case "--baseline": BaselinePath = Next() ?? "baseline.txt"; break;
                    case "--verbose": case "-v": Verbose = true; break;
                    case "--help": case "-h": Usage(); return false;
                    default: Fail($"Unknown argument: {a[i]}"); Usage(); return false;
                }
            }
            return true;
        }

        static void Usage() => Console.WriteLine(@"
Usage: dotnet run -- --password <K> [options]

  --password, -p <K>   the subscriber's key in the HSS (required)
  --user <id>          default 100
  --realm <domain>     default ims.mnc001.mcc001.3gppnetwork.org
  --pcscf <ip>         default 192.168.8.202
  --port <n>           default 5060
  --local-ip <ip>      defaults to a local address on the P-CSCF's subnet
  --baseline <file>    creates the baseline if absent, compares against it if present
  --verbose, -v        show Debug level logs
");

        static void Banner()
        {
            Console.WriteLine("┌──────────────────────────────────────────────┐");
            Console.WriteLine("│  Phase 1 - registration through ImsApp.Core   │");
            Console.WriteLine("└──────────────────────────────────────────────┘");
            Console.WriteLine($"  IMPU      sip:{User}@{Realm}");
            Console.WriteLine($"  P-CSCF    {PcscfHost}:{PcscfPort}/{Transport}");
            Console.WriteLine($"  bitness   {(IntPtr.Size == 4 ? "x86 ✓" : "x64 ✗ must be x86!")}");
        }

        static void Step(string s) => Console.WriteLine($"› {s}");
        static void Ok(string s) { var c = Console.ForegroundColor; Console.ForegroundColor = ConsoleColor.Green; Console.WriteLine($"✔ {s}"); Console.ForegroundColor = c; }
        static void Fail(string s) { var c = Console.ForegroundColor; Console.ForegroundColor = ConsoleColor.Red; Console.WriteLine($"✘ {s}"); Console.ForegroundColor = c; }
    }
}
