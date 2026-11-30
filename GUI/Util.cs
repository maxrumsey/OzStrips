using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using MaxRumsey.PluginUpdater;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using vatsys;

namespace MaxRumsey.OzStripsPlugin.GUI;

/// <summary>
/// Contains various helper methods.
/// </summary>
public static class Util
{
    private static ILogger? _logger;
    private static string? _pluginDirectory;

    /// <summary>
    /// Gets the directory OzStrips is installed in, where its bundled files (Strip.xml, AerodromeSettings.xml, ...) live.
    /// Use this instead of <c>Assembly.Location</c>: after a hot-swap, the plugin updater loads GUI.dll from a private
    /// copy outside the plugin folder, so <c>Location</c> no longer points here.
    /// </summary>
    internal static string PluginDirectory => _pluginDirectory ??= FindPluginDirectory();

    /// <summary>
    /// Determines whether a time is a "no time" sentinel (DateTime/DateTimeOffset.MaxValue).
    /// Checks the year rather than exact equality, because a MaxValue that has been
    /// interpreted as local time arrives shifted by the UTC offset (e.g. 9999-12-31 12:59Z in AEDT).
    /// </summary>
    /// <param name="time">Time to check.</param>
    /// <returns>Whether the time is unset.</returns>
    public static bool IsUnsetTime(DateTimeOffset time)
    {
        return time.UtcDateTime.Year >= DateTimeOffset.MaxValue.Year;
    }

    /// <summary>
    /// Creates an error box with a specified message.
    /// </summary>
    /// <param name="message">Message to display.</param>
    public static void ShowErrorBox(string message)
    {
        MessageBox.Show(Form.ActiveForm, message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    /// <summary>
    /// Creates an info box with a specified message.
    /// </summary>
    /// <param name="message">Message to display.</param>
    public static void ShowInfoBox(string message)
    {
        MessageBox.Show(Form.ActiveForm, message, "OzStrips", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>
    /// Creates an warning box with a specified message.
    /// </summary>
    /// <param name="message">Message to display.</param>
    public static void ShowWarnBox(string message)
    {
        MessageBox.Show(Form.ActiveForm, message, "OzStrips", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    /// <summary>
    /// Creates a question box with a specified message and returns the result.
    /// </summary>
    /// <param name="message">Message to show.</param>
    /// <returns>Question Result.</returns>
    public static DialogResult ShowQuestionBox(string message)
    {
        return MessageBox.Show(Form.ActiveForm, message, "OzStrips", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
    }

    private static string FindPluginDirectory()
    {
        try
        {
            return Path.GetDirectoryName(GetInstalledLocation());
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException)
        {
            // MaxRumsey.PluginUpdater.dll is missing: nothing can have been hot-swapped, so Location is right.
            return Path.GetDirectoryName(typeof(Util).Assembly.Location);
        }
    }

    // Separate and not inlined, so a missing updater DLL fails here and is caught by the caller.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string GetInstalledLocation() => Updater.GetInstalledLocation(typeof(Util).Assembly);

    /// <summary>
    /// Creates an env var for ozstrips DLLs and returns the path.
    /// </summary>
    /// <returns>Path where dlls will be copied to.</returns>
    public static string SetAndReturnDLLVar()
    {
        var appdata_path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + @"\ozstrips\";
        Environment.SetEnvironmentVariable("path", Environment.GetEnvironmentVariable("path") + ";" + appdata_path);
        return appdata_path;
    }

    /// <summary>
    /// Logs an error to vatsys, and posts it to the server.
    /// </summary>
    /// <param name="error">Exception.</param>
    /// <param name="source">Source string.</param>
    public static async void LogError(Exception error, string source = "OzStrips")
    {
        _logger ??= Telemetry.LoggerFactory.CreateLogger("Util");

        if (Debugger.IsAttached)
        {
            Debugger.Break();
        }

        Errors.Add(error, source);

        _logger.LogError(error, "An error occurred in {Source}", source);
    }

    /// <summary>
    /// Logs an error to vatsys, and posts it to the server.
    /// </summary>
    /// <param name="text">Text to log.</param>
    public static async void LogText(string text)
    {
        _logger ??= Telemetry.LoggerFactory.CreateLogger("Util");
        _logger.LogWarning(text);
    }

    /// <summary>
    /// Sets and saves an environment variable.
    /// </summary>
    /// <param name="name">Variable name.</param>
    /// <param name="value">Variable value.</param>
    public static void SetEnvVar(string name, object value)
    {
        Properties.OzStripsSettings.Default[name] = value;
        Properties.OzStripsSettings.Default.Save();
    }

    /// <summary>
    /// Gets a dictionary containing aerodrome waypoints that differ from the normal format.
    /// </summary>
    public static readonly Dictionary<string, string> DifferingAerodromeWaypoints = new()
    {
        { "YSSY", "TESAT" },
        { "YBCG", "GOMOL" },
        { "YBHM", "OVRON" },
        { "YMEN", "ESDAN" },
        { "YMHB", "TASUM" },
        { "YSNW", "NWA" },
        { "YPED", "DOLVU" },
    };
}
