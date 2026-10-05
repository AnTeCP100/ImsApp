/*
 * log4net compatibility shim over Microsoft.Extensions.Logging, so the several
 * hundred LOG.Debug(...) / LOG.Error(...) calls inherited from Boghe keep working.
 * Porting a file means swapping "using log4net;" for "using ImsApp.Core.Logging;".
 */
using System;
using Microsoft.Extensions.Logging;

namespace ImsApp.Core.Logging
{
    public interface ILog
    {
        bool IsDebugEnabled { get; }
        bool IsInfoEnabled { get; }

        void Debug(object message);
        void Debug(object message, Exception exception);
        void DebugFormat(string format, params object[] args);

        void Info(object message);
        void Info(object message, Exception exception);
        void InfoFormat(string format, params object[] args);

        void Warn(object message);
        void Warn(object message, Exception exception);
        void WarnFormat(string format, params object[] args);

        void Error(object message);
        void Error(object message, Exception exception);
        void ErrorFormat(string format, params object[] args);

        void Fatal(object message);
        void Fatal(object message, Exception exception);
    }

    /// <summary>
    /// Stands in for log4net's LogManager. Set <see cref="Factory"/> at startup;
    /// until then every log call is silently discarded.
    /// </summary>
    public static class LogManager
    {
        private static ILoggerFactory _factory;

        public static ILoggerFactory Factory
        {
            get { return _factory; }
            set { _factory = value; }
        }

        public static ILog GetLogger(Type type)
        {
            return new Log4NetAdapter(type != null ? type.FullName : "ImsApp.Core");
        }

        public static ILog GetLogger(string name)
        {
            return new Log4NetAdapter(name);
        }

        internal static ILogger Resolve(string category)
        {
            var f = _factory;
            return f != null ? f.CreateLogger(category) : null;
        }
    }

    internal sealed class Log4NetAdapter : ILog
    {
        private readonly string _category;

        internal Log4NetAdapter(string category)
        {
            _category = category;
        }

        // Resolved on every call, so Factory may be set after the logger exists.
        private ILogger L => LogManager.Resolve(_category);

        private static string Str(object m) => m?.ToString() ?? string.Empty;

        private void Write(LogLevel level, object message, Exception ex = null)
        {
            var l = L;
            if (l == null || !l.IsEnabled(level)) return;
#pragma warning disable CA2254 // messages come from existing code, not structured templates
            if (ex == null) l.Log(level, "{Message}", Str(message));
            else l.Log(level, ex, "{Message}", Str(message));
#pragma warning restore CA2254
        }

        private void WriteFormat(LogLevel level, string format, object[] args)
        {
            var l = L;
            if (l == null || !l.IsEnabled(level)) return;
            string text;
            try { text = args != null && args.Length > 0 ? string.Format(format, args) : format; }
            catch (FormatException) { text = format; }
#pragma warning disable CA2254
            l.Log(level, "{Message}", text);
#pragma warning restore CA2254
        }

        public bool IsDebugEnabled { get { var l = L; return l != null && l.IsEnabled(LogLevel.Debug); } }
        public bool IsInfoEnabled { get { var l = L; return l != null && l.IsEnabled(LogLevel.Information); } }

        public void Debug(object m) => Write(LogLevel.Debug, m);
        public void Debug(object m, Exception e) => Write(LogLevel.Debug, m, e);
        public void DebugFormat(string f, params object[] a) => WriteFormat(LogLevel.Debug, f, a);

        public void Info(object m) => Write(LogLevel.Information, m);
        public void Info(object m, Exception e) => Write(LogLevel.Information, m, e);
        public void InfoFormat(string f, params object[] a) => WriteFormat(LogLevel.Information, f, a);

        public void Warn(object m) => Write(LogLevel.Warning, m);
        public void Warn(object m, Exception e) => Write(LogLevel.Warning, m, e);
        public void WarnFormat(string f, params object[] a) => WriteFormat(LogLevel.Warning, f, a);

        public void Error(object m) => Write(LogLevel.Error, m);
        public void Error(object m, Exception e) => Write(LogLevel.Error, m, e);
        public void ErrorFormat(string f, params object[] a) => WriteFormat(LogLevel.Error, f, a);

        public void Fatal(object m) => Write(LogLevel.Critical, m);
        public void Fatal(object m, Exception e) => Write(LogLevel.Critical, m, e);
    }
}
