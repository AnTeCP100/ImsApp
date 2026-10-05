using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ImsApp.Core
{
    /// <summary>
    /// Lets doubango's 15 native DLLs live in a native\ sub-directory of the output
    /// directory instead of sitting flat next to the exe.
    ///
    /// SetDllDirectory rather than NativeLibrary.SetDllImportResolver: the resolver
    /// only covers DllImports declared in this assembly, and tinyWRAP's own
    /// dependencies (tinySIP, tinyDAV, tinyNET, ...) are resolved by the Windows
    /// loader, which never consults it.
    ///
    /// ModuleInitializer rather than an explicit call: the path must be set before the
    /// first P/Invoke, and touching any tinyWRAP type triggers tinyWRAPPINVOKE's static
    /// constructor.
    ///
    /// Does nothing if native\ is absent, so DLLs sitting flat in the output directory
    /// still work.
    /// </summary>
    internal static class NativeSearchPath
    {
        /// <summary>Must match DoubangoNativeDir in ImsApp.Core.csproj.</summary>
        private const string NativeDirName = "native";

#pragma warning disable CA2255 // deliberate: the search path must be in place before
        // the first P/Invoke, and no caller can reliably run an init method earlier
        // because touching any tinyWRAP type triggers tinyWRAPPINVOKE's static ctor.
        [ModuleInitializer]
        internal static void Init()
        {
            try
            {
                var dir = Path.Combine(AppContext.BaseDirectory, NativeDirName);
                if (!Directory.Exists(dir)) return;

                if (!SetDllDirectory(dir))
                {
                    // LogManager is not configured this early.
                    System.Diagnostics.Debug.WriteLine(
                        $"[NativeSearchPath] SetDllDirectory failed, Win32 error {Marshal.GetLastWin32Error()}: {dir}");
                }
            }
            catch (Exception ex)
            {
                // An exception here surfaces as a TypeInitializationException that says
                // nothing about the cause. Fail quietly and let the real load error show.
                System.Diagnostics.Debug.WriteLine($"[NativeSearchPath] {ex}");
            }
        }

#pragma warning restore CA2255

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetDllDirectory(string lpPathName);
    }
}
