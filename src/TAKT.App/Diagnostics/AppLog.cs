using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace TAKT.App.Diagnostics;

/// <summary>
/// A minimal rolling log for field diagnosis.
/// </summary>
/// <remarks>
/// Deliberately not a logging framework. It exists to answer questions the code cannot answer
/// about itself on someone else's machine — why an endpoint's volume moved, and whether TAKT
/// is restarting engines it should be leaving alone — and it is sized for exactly that.
/// <para>
/// Written only from state transitions on the UI thread: engine lifecycle, apply decisions,
/// volume writes and observed volume changes, guard give-ups. Never from the render thread
/// (Core Architecture Principle 1), and nothing on the 4 Hz tick in the steady state.
/// </para>
/// <para>
/// Every failure is swallowed. A diagnostics facility that can stop the app it diagnoses is a
/// liability, and there is nothing useful to report to a user whose log file will not open.
/// </para>
/// </remarks>
public static class AppLog
{
    private const long MaxBytes = 1024 * 1024;

    private static readonly object Gate = new();
    private static string? _logPath;
    private static bool _headerWritten;

    /// <summary>Gets the configured directory containing the current session log.</summary>
    public static string? DirectoryPath
    {
        get
        {
            lock (Gate)
            {
                return _logPath == null ? null : Path.GetDirectoryName(_logPath);
            }
        }
    }

    /// <summary>
    /// Points the log at a directory beside the settings file and enables writing.
    /// </summary>
    /// <remarks>
    /// Scoped to the settings path rather than a fixed location so <c>TAKT_SETTINGS_PATH</c>
    /// keeps an isolated profile — the startup smoke test's — out of the user's own log.
    /// </remarks>
    /// <param name="settingsPath">Full path of the settings file.</param>
    public static void Configure(string settingsPath)
    {
        if (string.IsNullOrWhiteSpace(settingsPath))
        {
            return;
        }

        lock (Gate)
        {
            try
            {
                string directory = Path.Combine(
                    Path.GetDirectoryName(settingsPath) ?? ".",
                    "logs");
                Directory.CreateDirectory(directory);
                _logPath = Path.Combine(directory, "takt.log");
                _headerWritten = false;
            }
            catch
            {
                // No log this session. Never fatal.
                _logPath = null;
            }
        }
    }

    /// <summary>
    /// Appends one line, rolling the file when it outgrows its budget.
    /// </summary>
    /// <param name="message">The line to record.</param>
    public static void Write(string message)
    {
        if (_logPath == null || string.IsNullOrEmpty(message))
        {
            return;
        }

        lock (Gate)
        {
            string? path = _logPath;
            if (path == null)
            {
                return;
            }

            try
            {
                if (!_headerWritten)
                {
                    _headerWritten = true;
                    File.AppendAllText(path, BuildHeader(), Encoding.UTF8);
                }

                RollIfOversized(path);
                string line = string.Concat(
                    DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
                    "  ",
                    message,
                    Environment.NewLine);
                File.AppendAllText(path, line, Encoding.UTF8);
            }
            catch
            {
                // A locked, full, or vanished log is not worth a single user-visible symptom.
            }
        }
    }

    private static string BuildHeader()
    {
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
        return string.Concat(
            Environment.NewLine,
            "=== TAKT ",
            version,
            " started ",
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            " ===",
            Environment.NewLine);
    }

    private static void RollIfOversized(string path)
    {
        var current = new FileInfo(path);
        if (!current.Exists || current.Length < MaxBytes)
        {
            return;
        }

        // One generation back is enough: the interesting evidence is always recent, and an
        // unbounded pile of logs in a user's profile is its own bug.
        string previous = path + ".1";
        if (File.Exists(previous))
        {
            File.Delete(previous);
        }

        File.Move(path, previous);
    }
}
