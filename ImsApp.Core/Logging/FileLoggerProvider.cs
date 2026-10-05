/*
 * File logging for ImsApp, gated by the APP_MODE profile entry.
 *
 * Why a hand-written provider: Microsoft.Extensions.Logging ships no file provider,
 * and pulling in Serilog/NReco would add a NuGet restore to a build that currently
 * needs no network. This is about a hundred lines and has no dependency beyond
 * Logging.Abstractions, which ImsApp.Core already references.
 *
 * Why a background writer: most log calls arrive on doubango's single event thread
 * (SipService.Callback.cs). Writing to disk there would stall every INVITE and BYE
 * queued behind it, which is exactly the kind of "the app stopped responding" this
 * logging is meant to explain. Producers only enqueue, and drop rather than block
 * when the queue is full - losing a line is always better than stalling SIP.
 */
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace ImsApp.Core.Logging
{
    public sealed class FileLoggerOptions
    {
        /// <summary>Directory to write into. Created if missing.</summary>
        public string Directory { get; set; }

        /// <summary>Lines below this level are discarded before they reach the queue.</summary>
        public LogLevel MinimumLevel { get; set; } = LogLevel.Debug;

        /// <summary>How many previous runs to keep. One file per app start.</summary>
        public int KeepFiles { get; set; } = 10;

        /// <summary>Queue depth. Beyond this, lines are dropped and counted.</summary>
        public int QueueCapacity { get; set; } = 20000;
    }

    public sealed class FileLoggerProvider : ILoggerProvider
    {
        private const string FilePrefix = "imsapp-";
        private const string FileSuffix = ".log";

        private static readonly List<FileLoggerProvider> Live = new List<FileLoggerProvider>();

        private readonly FileLoggerOptions _options;
        private readonly BlockingCollection<string> _queue;
        private readonly Thread _writer;
        private readonly ManualResetEventSlim _idle = new ManualResetEventSlim(true);
        private StreamWriter _out;
        private int _dropped;
        private bool _disposed;

        public string FilePath { get; private set; }

        public FileLoggerProvider(FileLoggerOptions options)
        {
            _options = options ?? new FileLoggerOptions();
            if (string.IsNullOrWhiteSpace(_options.Directory))
            {
                _options.Directory = Path.Combine(AppContext.BaseDirectory, "logs");
            }

            System.IO.Directory.CreateDirectory(_options.Directory);
            Prune();

            // No Date.Now format ambiguity across locales: fixed invariant pattern.
            FilePath = Path.Combine(_options.Directory,
                FilePrefix + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + FileSuffix);

            _out = new StreamWriter(
                new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
                new UTF8Encoding(false));

            _queue = new BlockingCollection<string>(Math.Max(256, _options.QueueCapacity));

            _writer = new Thread(WriteLoop);
            _writer.IsBackground = true;
            _writer.Name = "ImsApp log writer";
            _writer.Start();

            lock (Live) Live.Add(this);
        }

        public ILogger CreateLogger(string categoryName)
        {
            return new FileLogger(this, categoryName);
        }

        internal bool IsEnabled(LogLevel level)
        {
            return !_disposed && level != LogLevel.None && level >= _options.MinimumLevel;
        }

        internal void Enqueue(string line)
        {
            if (_disposed) return;

            // TryAdd, never Add: a full queue must not block doubango's event thread.
            if (!_queue.TryAdd(line))
            {
                Interlocked.Increment(ref _dropped);
            }
        }

        private void WriteLoop()
        {
            try
            {
                foreach (var line in _queue.GetConsumingEnumerable())
                {
                    _idle.Reset();
                    try
                    {
                        _out.WriteLine(line);
                        // Flush whenever the queue drains, so a crash keeps everything
                        // written so far. Under load the buffer still batches.
                        if (_queue.Count == 0) _out.Flush();
                    }
                    catch { /* a failed write must not take the app down */ }
                    finally { _idle.Set(); }
                }
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        /// <summary>
        /// Push everything queued so far to disk. Called from the global exception
        /// handlers: the process may be about to die and the last few lines are the
        /// ones that matter.
        /// </summary>
        public static void FlushAll(int timeoutMs = 2000)
        {
            FileLoggerProvider[] providers;
            lock (Live) providers = Live.ToArray();

            foreach (var p in providers)
            {
                try { p.Flush(timeoutMs); } catch { }
            }
        }

        private void Flush(int timeoutMs)
        {
            var deadline = Environment.TickCount + timeoutMs;
            while (_queue.Count > 0 && Environment.TickCount < deadline)
            {
                Thread.Sleep(10);
            }
            _idle.Wait(Math.Max(0, deadline - Environment.TickCount));
            try { _out?.Flush(); } catch { }
        }

        private void Prune()
        {
            try
            {
                var keep = Math.Max(1, _options.KeepFiles) - 1;
                var files = System.IO.Directory
                    .GetFiles(_options.Directory, FilePrefix + "*" + FileSuffix)
                    .OrderByDescending(f => f, StringComparer.Ordinal)
                    .Skip(keep);

                foreach (var f in files)
                {
                    try { File.Delete(f); } catch { /* in use by another instance */ }
                }
            }
            catch { /* pruning is housekeeping, never fatal */ }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            lock (Live) Live.Remove(this);

            try
            {
                int dropped = Interlocked.Exchange(ref _dropped, 0);
                if (dropped > 0)
                {
                    _queue.TryAdd(FileLogger.Format(LogLevel.Warning, "FileLogger",
                        dropped + " log line(s) dropped: the writer could not keep up", null));
                }

                _queue.CompleteAdding();
                _writer.Join(3000);
            }
            catch { }

            try { _out?.Flush(); _out?.Dispose(); } catch { }
            _out = null;
        }

        private sealed class FileLogger : ILogger
        {
            private readonly FileLoggerProvider _provider;
            private readonly string _category;

            internal FileLogger(FileLoggerProvider provider, string category)
            {
                _provider = provider;
                _category = Shorten(category);
            }

            // The notnull constraint is part of ILogger's signature in
            // Logging.Abstractions 9.x and has to be repeated here even with nullable off.
            public IDisposable BeginScope<TState>(TState state) where TState : notnull { return NullScope.Instance; }

            public bool IsEnabled(LogLevel logLevel) { return _provider.IsEnabled(logLevel); }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
                                    Func<TState, Exception, string> formatter)
            {
                if (!IsEnabled(logLevel)) return;

                string message;
                try { message = formatter != null ? formatter(state, exception) : Convert.ToString(state); }
                catch { message = Convert.ToString(state); }

                if (string.IsNullOrEmpty(message) && exception == null) return;

                _provider.Enqueue(Format(logLevel, _category, message, exception));
            }

            internal static string Format(LogLevel level, string category, string message, Exception ex)
            {
                var sb = new StringBuilder(160);
                sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                sb.Append(' ').Append(Tag(level));
                sb.Append(" [t").Append(Environment.CurrentManagedThreadId).Append(']');
                sb.Append(' ').Append(category).Append(": ").Append(message);

                if (ex != null)
                {
                    sb.AppendLine();
                    sb.Append(ex);
                }
                return sb.ToString();
            }

            private static string Tag(LogLevel level)
            {
                switch (level)
                {
                    case LogLevel.Trace:       return "TRC";
                    case LogLevel.Debug:       return "DBG";
                    case LogLevel.Information: return "INF";
                    case LogLevel.Warning:     return "WRN";
                    case LogLevel.Error:       return "ERR";
                    case LogLevel.Critical:    return "CRT";
                    default:                   return "???";
                }
            }

            /// <summary>Full type names make every line unreadable; the last segment is enough.</summary>
            private static string Shorten(string category)
            {
                if (string.IsNullOrEmpty(category)) return "?";
                int i = category.LastIndexOf('.');
                return i >= 0 && i < category.Length - 1 ? category.Substring(i + 1) : category;
            }

            private sealed class NullScope : IDisposable
            {
                internal static readonly NullScope Instance = new NullScope();
                public void Dispose() { }
            }
        }
    }
}
