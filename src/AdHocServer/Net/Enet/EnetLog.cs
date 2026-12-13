using System;

namespace Dpt.AdHoc.Net.Enet
{
    /// <summary>
    /// Minimal logging hook so the ENet stack stays free of any dependency on the
    /// server's <c>Dpt.AdHoc.Core.Log</c> (which would break the standalone build).
    ///
    /// The server wires <see cref="Sink"/> to <c>Log.Debug("ENET", ...)</c>; the
    /// self contained test leaves it null or points it at stdout.
    /// </summary>
    public static class EnetLog
    {
        /// <summary>Receives already prefixed log lines. Null disables logging.</summary>
        public static Action<string> Sink;

        /// <summary>When false only warnings and errors are forwarded.</summary>
        public static bool Verbose = true;

        /// <summary>Writes a debug level line.</summary>
        /// <param name="message">Text to log.</param>
        public static void Debug(string message)
        {
            Write(Verbose, message);
        }

        /// <summary>Writes an informational line.</summary>
        /// <param name="message">Text to log.</param>
        public static void Info(string message)
        {
            Write(true, message);
        }

        /// <summary>Writes a warning line.</summary>
        /// <param name="message">Text to log.</param>
        public static void Warn(string message)
        {
            Write(true, "WARN " + message);
        }

        /// <summary>Writes an error line.</summary>
        /// <param name="message">Text to log.</param>
        public static void Error(string message)
        {
            Write(true, "ERROR " + message);
        }

        private static void Write(bool enabled, string message)
        {
            if (!enabled) return;
            Action<string> sink = Sink;
            if (sink == null) return;
            try { sink("[ENET] " + message); }
            catch { /* a logger must never break the protocol */ }
        }
    }
}
