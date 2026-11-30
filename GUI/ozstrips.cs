using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using System.Timers;
using System.Windows.Forms;
using MaxRumsey.OzStripsPlugin.GUI;
using MaxRumsey.OzStripsPlugin.GUI.DTO;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Newtonsoft.Json;
using vatsys;
using vatsys.Plugin;

namespace MaxRumsey.OzStripsPlugin.GUI;

/// <summary>
/// The main VatSys plugin implementation.
/// </summary>
[Export(typeof(IPlugin))]
public sealed class OzStrips : IPlugin, IDisposable, ILabelPlugin
{
    private const string _versionUrl = "https://raw.githubusercontent.com/maxrumsey/OzStrips/master/Version.json";
    private static readonly HttpClient _httpClient = new();
    private static readonly Version _version = new(OzStripsConfig.version);
    private readonly CustomToolStripMenuItem _ozStripsOpener;
    private readonly CustomToolStripMenuItem _pdcWatcher;
    private readonly PluginUpdateService? _updateService;
    private readonly AerodromeManager _aerodromeManager;
    private MainForm? _gui;

    private System.Timers.Timer? _connectionTimer;
    private bool _readyForConnection;

    private readonly ILogger<OzStrips> _logger;
    private readonly Counter<long> _loaded;
    private readonly Counter<long> _opened;

    /// <summary>
    /// Initializes a new instance of the <see cref="OzStrips"/> class.
    /// </summary>
    public OzStrips()
    {
        try
        {
            SetAndCreateEnvVar();
        }
        catch (Exception ex)
        {
            Util.LogError(ex);
        }

        Telemetry.Initialize();

        _logger = Telemetry.LoggerFactory.CreateLogger<OzStrips>();
        _loaded = Telemetry.Meter.CreateCounter<long>("ozstrips_plugin_loaded", description: "Counts the number of times the OzStrips plugin has been loaded.");
        _opened = Telemetry.Meter.CreateCounter<long>("ozstrips_window_opened", description: "Counts the number of times the OzStrips window has been opened.");

        EnsureDpiAwareness();

        _aerodromeManager = new();
        _aerodromeManager.OpenGUI += OpenGUI;

        Network.Connected += Connected;
        Network.Disconnected += Disconnected;
        _ozStripsOpener = new(CustomToolStripMenuItemWindowType.Main, CustomToolStripMenuItemCategory.Windows, new ToolStripMenuItem("OzStripsv0950!"));
        _ozStripsOpener.Item.Click += OpenGUI;
        MMI.AddCustomMenuItem(_ozStripsOpener);
        MMI.SelectedTrackChanged += SelectedAirTrackChanged;
        MMI.SelectedGroundTrackChanged += SelectedGroundTrackChanged;
        Network.OnlinePilotsChanged += Network_OnlinePilotsChanged;

        _loaded.Add(1);

        AppDomain.CurrentDomain.ProcessExit += ProcessExit;

        // Catch the crash path too — otherwise a fault-exit app never flushes
        AppDomain.CurrentDomain.UnhandledException += UnhandledException;

        _aerodromeManager.Initialize();

        _ = CheckVersion();

        _pdcWatcher = new CustomToolStripMenuItem(CustomToolStripMenuItemWindowType.Main, CustomToolStripMenuItemCategory.Tools, new ToolStripMenuItem("Pending PDCs"));
        _pdcWatcher.Item.Click += OpenPDCWatcher;
        MMI.AddCustomMenuItem(_pdcWatcher);

        try
        {
            _updateService = new PluginUpdateService(this, _version, _logger);
            _updateService.Start();
        }
        catch (Exception ex)
        {
            Util.LogError(ex);
        }
    }

    /// <summary>
    /// Gets the name of the plugin.
    /// </summary>
    public string Name => "OzStrips Connector";

    /// <summary>
    /// Happens when a FDR update happens.
    /// </summary>
    /// <param name="updated">The information about the update.</param>
    public void OnFDRUpdate(FDP2.FDR updated)
    {
        if (_gui?.IsHandleCreated == true)
        {
            MMI.InvokeOnGUI(() => _ = _gui.Controller.UpdateFDR(updated));
        }
    }

    /// <summary>
    /// Updates the radar track.
    /// </summary>
    /// <param name="updated">The updated details about the radar track.</param>
    /// <remarks>
    /// Not needed for this plugin. But you could for instance, use the new position of the
    /// radar track or its change in state (cancelled, etc.) to do some processing.
    /// </remarks>
    public void OnRadarTrackUpdate(RDP.RadarTrack updated)
    {
    }

    /// <summary>
    /// Stops the plugin: closes the window and its server connection, and unhooks everything registered with vatSys.
    /// The plugin updater calls this before a hot-swap, so the replacement instance starts from a clean slate.
    /// </summary>
    public void Dispose()
    {
        _updateService?.Dispose();

        Network.Connected -= Connected;
        Network.Disconnected -= Disconnected;
        Network.OnlinePilotsChanged -= Network_OnlinePilotsChanged;
        MMI.SelectedTrackChanged -= SelectedAirTrackChanged;
        MMI.SelectedGroundTrackChanged -= SelectedGroundTrackChanged;
        _aerodromeManager.OpenGUI -= OpenGUI;

        _ozStripsOpener.Item.Click -= OpenGUI;
        _pdcWatcher.Item.Click -= OpenPDCWatcher;
        MMI.RemoveCustomMenuItem(_ozStripsOpener);
        MMI.RemoveCustomMenuItem(_pdcWatcher);

        if (_connectionTimer is not null)
        {
            _connectionTimer.Elapsed -= HandleConnected;
            _connectionTimer.Dispose();
        }

        _httpClient.Dispose();

        if (_gui?.IsDisposed == false)
        {
            _gui.Close();
        }

        _gui?.Dispose();

        AppDomain.CurrentDomain.ProcessExit -= ProcessExit;
        AppDomain.CurrentDomain.UnhandledException -= UnhandledException;
        Telemetry.Shutdown();
    }

    private static void ProcessExit(object sender, EventArgs e) => Telemetry.Shutdown();

    private static void UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var logger = Telemetry.LoggerFactory.CreateLogger("UnhandledException");
        logger.LogError(e.ExceptionObject as Exception, "Unhandled UI thread exception");

        if (e.IsTerminating)
        {
            Telemetry.Shutdown();
        }
    }

    private static void OpenPDCWatcher(object sender, EventArgs e)
    {
        MMI.InvokeOnGUI(() =>
        {
            var pdcForm = new PDCWatcher();
            pdcForm.Show(Application.OpenForms["MainForm"]);
        });
    }

    /// <summary>
    /// Checks the version of the plugin.
    /// If we are running or a old verison, or the version failed to load,
    /// it will add to VatSys error list and prompt the user to update.
    /// </summary>
    /// <returns>A task to monitor async operations.</returns>
    private static async Task CheckVersion()
    {
        try
        {
            var response = await _httpClient.GetStringAsync(_versionUrl).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(response))
            {
                Util.LogError(new("Could not get the version information from the OzStrips server. Cannot validate if latest version."));
                return;
            }

            var version = JsonConvert.DeserializeObject<Version>(response);

            if (version is null)
            {
                Util.LogError(new("Could not load the version information for OzStrips."));
                return;
            }

            if (version.Major == _version.Major && version.Minor == _version.Minor && version.Build == _version.Build)
            {
                return;
            }

            if (AerodromeManager.InhibitVersionCheck)
            {
                return;
            }

            Errors.Add(new("A new version of the plugin is available."), "OzStrips");
        }
        catch
        {
        }
    }

    private static void SetAndCreateEnvVar()
    {
        var appdata_path = Util.SetAndReturnDLLVar();
        var assembly_folder = Util.PluginDirectory;
        Directory.CreateDirectory(appdata_path);
        try
        {
            File.Copy(assembly_folder + @"\libSkiaSharp.adll", appdata_path + "libSkiaSharp.dll", true);
        }
        catch
        {
            Errors.Add(new("Failed to load an internal Ozstrips file. This may be because you have another vatSys window open, and in this case, can be disregarded."), "Ozstrips");
        }
    }

    private void Network_OnlinePilotsChanged(object sender, Network.PilotUpdateEventArgs e)
    {
        if (e.Removed && _gui?.IsDisposed == false)
        {
            MMI.InvokeOnGUI(() => _gui.Controller.HandleDisconnect(e));
        }
    }

    /// <summary>
    /// A callback if a connection is made to VATSIM.
    /// </summary>
    /// <param name="sender">The sender.</param>
    /// <param name="e">A empty event arguments.</param>
    private void Connected(object sender, EventArgs e)
    {
        _connectionTimer = new()
        {
            Interval = 10000,
            AutoReset = false,
        };
        _connectionTimer.Elapsed += HandleConnected;
        _connectionTimer.Start();
    }

    private void HandleConnected(object sender, ElapsedEventArgs e)
    {
        _readyForConnection = true;
        if (_gui?.IsHandleCreated == true)
        {
            MMI.InvokeOnGUI(() => _gui.Controller.MarkConnectionReadiness(_readyForConnection));
        }
    }

    /// <summary>
    /// A callback if a disconnection is made with VATSIM.
    /// </summary>
    /// <param name="sender">The sender.</param>
    /// <param name="e">A empty event arguments.</param>
    private void Disconnected(object sender, EventArgs e)
    {
        _readyForConnection = false;
        if (_connectionTimer?.Enabled == true)
        {
            _connectionTimer.Stop();
        }

        if (_gui?.IsHandleCreated == true)
        {
            MMI.InvokeOnGUI(() => _gui.Controller.DisconnectVATSIM());
            _gui.Controller.MarkConnectionReadiness(_readyForConnection);
        }
    }

    private void ErrorHandler(object sender, UnhandledExceptionEventArgs ex)
    {
        var error = ex.ExceptionObject as Exception;
        if (error is not null)
        {
            File.WriteAllText(Helpers.GetFilesFolder() + "ozstrips_log.txt", error.Message + "\n" + error.StackTrace);
        }
    }

    private void OpenGUI(object sender, EventArgs e)
    {
        MMI.InvokeOnGUI(OpenGUI);
    }

    private void OpenGUI()
    {
        _opened.Add(1);

        if (_gui?.IsDisposed != false)
        {
            _gui = new(_readyForConnection, _aerodromeManager);
        }
        else if (_gui.Visible)
        {
            if (_gui.WindowState == FormWindowState.Minimized)
            {
                _gui.WindowState = FormWindowState.Normal;
            }

            return;
        }

        var vatSysMainForm = Application.OpenForms["MainForm"];

        if (vatSysMainForm == null)
        {
            return;
        }

        _gui.Show(vatSysMainForm);
    }

    /// <summary>
    /// Fired on the last selected air track being sent.
    /// </summary>
    /// <param name="obj">Event obj.</param>
    /// <param name="args">Event Args.</param>
    private void SelectedAirTrackChanged(object obj, EventArgs args)
    {
        FDP2.FDR? fdr = null;
        if (MMI.SelectedTrack is not null)
        {
            fdr = MMI.SelectedTrack.GetFDR();
        }

        if (_gui?.IsDisposed == false && fdr is not null)
        {
            MMI.InvokeOnGUI(() => _gui.Controller.SetSelectedTrack(fdr.Callsign, false));
        }
        else if (_gui?.IsDisposed == false)
        {
            MMI.InvokeOnGUI(() => _gui.Controller.SetSelectedTrack(null, false));
        }
    }

    /// <summary>
    /// Fired on the last selected air track being sent.
    /// </summary>
    /// <param name="obj">Event obj.</param>
    /// <param name="args">Event Args.</param>
    private void SelectedGroundTrackChanged(object obj, EventArgs args)
    {
        if (_gui?.IsDisposed == false && MMI.SelectedGroundTrack is not null)
        {
            MMI.InvokeOnGUI(() => _gui.Controller.SetSelectedTrack(MMI.SelectedGroundTrack.GetPilot().Callsign, true));
        }
        else if (_gui?.IsDisposed == false)
        {
            MMI.InvokeOnGUI(() => _gui.Controller.SetSelectedTrack(null, true));
        }
    }

    // Thanks Eoin!
    private void EnsureDpiAwareness()
    {
        try
        {
            var vatSysPath = GetVatSysExecutablePath();
            if (vatSysPath == null)
            {
                return;
            }

            const string registryPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
            const string dpiValue = "DPIUNAWARE";

            using var key = Registry.CurrentUser.OpenSubKey(registryPath, writable: false);
            var existingValue = key?.GetValue(vatSysPath) as string;

            // If already set, exit early
            if (existingValue != null && existingValue.Contains(dpiValue))
            {
                return;
            }

            // Set the registry key
            using var writableKey = Registry.CurrentUser.OpenSubKey(registryPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(registryPath);

            writableKey.SetValue(vatSysPath, dpiValue, RegistryValueKind.String);

            // Restart vatSys to apply the DPI setting
            RestartVatSys();
        }
        catch (Exception ex)
        {
            Util.LogError(ex, Name);
        }
    }

    private void RestartVatSys()
    {
        try
        {
            var vatSysPath = GetVatSysExecutablePath();
            if (vatSysPath != null)
            {
                System.Diagnostics.Process.Start(vatSysPath);
                Environment.Exit(0);
            }
        }
        catch (Exception ex)
        {
            Util.LogError(ex, Name);
        }
    }

    private static string? GetVatSysExecutablePath()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Sawbe\vatSys");
            var installPath = key?.GetValue("Path") as string;

            if (string.IsNullOrEmpty(installPath))
            {
                return null;
            }

            var exePath = Path.Combine(installPath, "bin", "vatSys.exe");
            return File.Exists(exePath) ? exePath : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Gets the custom label item.
    /// </summary>
    /// <param name="itemType">Item type.</param>
    /// <param name="track">Track.</param>
    /// <param name="flightDataRecord">FDR.</param>
    /// <param name="radarTrack">RadarTrack.</param>
    /// <returns>Custom label item.</returns>
    public CustomLabelItem? GetCustomLabelItem(string itemType, Track track, FDP2.FDR? flightDataRecord, RDP.RadarTrack radarTrack)
    {
        try
        {
            if (flightDataRecord is null)
            {
                return null;
            }

            var strip = _gui?.GetStripByFDR(flightDataRecord);

            if (strip is null)
            {
                return null;
            }

            var item = new CustomLabelItem()
            {
                Type = itemType,
                OnMouseClick = _ =>
                {
                    try
                    {
                        MainForm.OpenWindow(strip, itemType);
                    }
                    catch (Exception ex)
                    {
                        Util.LogError(ex);
                    }
                },
            };

            switch (itemType)
            {
                case "OZSTRIPS_BAY":
                    if (!string.IsNullOrEmpty(strip.AllocatedBay) && string.IsNullOrEmpty(strip.Gate))
                    {
                        item.Text = strip.AllocatedBay;
                    }

                    item.Text = strip.Gate;
                    break;
                case "OZSTRIPS_REMARKS":
                    item.Text = strip.Remark;
                    break;
                case "OZSTRIPS_CLX":
                    item.Text = strip.CLX;
                    break;
                default:
                    return null;
            }

            item.Text = string.IsNullOrEmpty(item.Text) ? "      " : item.Text;

            return item;
        }
        catch (Exception ex)
        {
            Util.LogError(ex);
            return null;
        }
    }

    /// <summary>
    /// Gets the ASD track custom colour.
    /// </summary>
    /// <param name="track">Aircraft track.</param>
    /// <returns>Null.</returns>
    public CustomColour? SelectASDTrackColour(Track track)
    {
        return null;
    }

    /// <summary>
    /// Gets ground track custom colour.
    /// </summary>
    /// <param name="track">Aircraft track.</param>
    /// <returns>Null.</returns>
    public CustomColour? SelectGroundTrackColour(Track track)
    {
        return null;
    }
}
