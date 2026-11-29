using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Input;
using MaxRumsey.OzStripsPlugin.GUI.DTO;
using MaxRumsey.OzStripsPlugin.GUI.Shared;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using vatsys;
using static MaxRumsey.OzStripsPlugin.GUI.Shared.ConnectionMetadataDTO;

namespace MaxRumsey.OzStripsPlugin.GUI;

/// <summary>
/// Handles communications by the sockets.
/// </summary>
public sealed class SocketConn : IAsyncDisposable
{
    private readonly MainFormController _mainForm;
    private readonly HubConnection _connection;
    private readonly BayManager _bayManager;
    private readonly bool _isDebug = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VisualStudioEdition"));
    private readonly SemaphoreSlim _connectionSemaphore = new(1, 1);

    private readonly HttpClient _httpClient = new();

    private readonly ILogger<SocketConn> _logger = Telemetry.LoggerFactory.CreateLogger<SocketConn>();

    private readonly Counter<int> _aerodromeChanged = Telemetry.Meter.CreateCounter<int>("SocketConn.AerodromeSubscription");
    private readonly Counter<int> _cdmSyncCounter = Telemetry.Meter.CreateCounter<int>("SocketConn.CDMSync");
    private readonly Counter<int> _stripSyncCounter = Telemetry.Meter.CreateCounter<int>("SocketConn.StripSync");

    private bool _enableAutoReconnect = true;
    private DateTime _lastDesyncResolution = DateTime.MinValue;
    private volatile bool _synchronised;

    private bool FreshClient
    {
        get
        {
            return _aerodromeSubscriptionRegistered is null ? true : (DateTime.Now - _aerodromeSubscriptionRegistered) < TimeSpan.FromMinutes(1);
        }
    }

    private bool _versionShown;
    private bool _isDisposed;
    private DateTime? _aerodromeSubscriptionRegistered;

    /// <summary>
    /// Initializes a new instance of the <see cref="SocketConn"/> class.
    /// </summary>
    /// <param name="bayManager">The bay manager.</param>
    /// <param name="mainForm">The main form instance.</param>
    public SocketConn(BayManager bayManager, MainFormController mainForm)
    {
        _connection = new HubConnectionBuilder()
            .WithUrl(OzStripsConfig.socketioaddr + "ozstrips/hub/v2")
            .WithAutomaticReconnect()
            .Build();

        _bayManager = bayManager;
        _mainForm = mainForm;

        _connection.Closed += async (error) => await ConnectionStateChanged(ConnectionState.DISCONNECTED, error);
        _connection.Reconnected += async (connId) => await ConnectionStateChanged(ConnectionState.CONNECTED);
        _connection.Reconnecting += async (error) => await ConnectionStateChanged(ConnectionState.RECONNECTING, error);

        RegisterListener<StripDTO?>("StripUpdate", async scDTO =>
        {
            if (scDTO is not null)
            {
                InvokeOnGUI(() =>
                {
                    using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.StripUpdate");
                    activity?.SetTag("ozstrips.callsign", scDTO.StripKey.Callsign);
                    _bayManager.StripRepository.UpdateStripData(scDTO, bayManager);
                });
            }
        });

        RegisterListener<StripDTO[]>("StripCache", async scDTO =>
        {
            if (scDTO is not null && FreshClient)
            {
                InvokeOnGUI(() =>
                {
                    using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.StripCache");
                    _bayManager.StripRepository.LoadCache(scDTO ?? [], bayManager, this);
                });
            }
        });

        RegisterListener("UpdateCache", async () =>
        {
            if (!FreshClient)
            {
                InvokeOnGUI(async () =>
                {
                    using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.UpdateCache");
                    try
                    {
                        await SendCache();
                    }
                    catch (Exception ex)
                    {
                        Util.LogError(ex);
                    }
                });
            }
        });

        RegisterListener("SendCDM", async () =>
        {
            if (!FreshClient)
            {
                InvokeOnGUI(async () =>
                {
                    using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.SendCDM");
                    try
                    {
                        await SendCDMFull();
                    }
                    catch (Exception ex)
                    {
                        Util.LogError(ex);
                    }
                });
            }
        });

        RegisterListener<string?>("Atis", async code =>
        {
            if (code is not null)
            {
                InvokeOnGUI(() =>
                {
                    using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.Atis");
                    mainForm.SetATISCode(code);
                });
            }
        });

        RegisterListener<string?>("Metar", async metar =>
        {
            if (metar is not null)
            {
                InvokeOnGUI(() =>
                {
                    using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.Metar");
                    mainForm.SetMetar(metar);
                });
            }
        });

        RegisterListener<BayDTO?>("BayUpdate", async bayDTO =>
        {
            if (bayDTO is not null)
            {
                InvokeOnGUI(() =>
                {
                    using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.BayUpdate");
                    activity?.SetTag("ozstrips.bay", bayDTO.bay.ToString());
                    bayManager.BayRepository.UpdateOrder(bayDTO);
                });
            }
        });

        RegisterListener<string?>("GetStripStatus", async acid =>
        {
            if (acid is not null)
            {
                InvokeOnGUI(() =>
                {
                    using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.GetStripStatus");
                    _bayManager.StripRepository.GetStripStatus(acid, this);
                });
            }
        });

        RegisterListener<string?>("Message", async message =>
        {
            if (message is not null)
            {
                InvokeOnGUI(() =>
                {
                    using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.Message");
                    Util.ShowWarnBox(message);
                });
            }
        });

        RegisterListener<AerodromeState?>("AerodromeStateUpdate", async state =>
        {
            if (state is not null)
            {
                using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.AerodromeStateUpdate");
                _bayManager.AerodromeState = state;
                InvokeOnGUI(() => AerodromeStateChanged?.Invoke(this, EventArgs.Empty));
            }
        });

        RegisterListener<string[]?>("NewPDC", async pdcs =>
        {
            if (pdcs is not null && pdcs.Length > 0)
            {
                using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.NewPDC");
                InvokeOnGUI(() => NewPDCsReceived?.Invoke(this, pdcs));
            }
        });

        RegisterListener<string?>("VersionInfo", async appversion =>
        {
            if (appversion is null)
            {
                return;
            }

            using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.VersionInfo");
            activity?.SetTag("version", appversion);

            if (!_versionShown && appversion != OzStripsConfig.version && !AerodromeManager.InhibitVersionCheck)
            {
                _versionShown = true;
                InvokeOnGUI(() => Util.ShowInfoBox("New Update Available: " + appversion));
            }
        });

        RegisterListener("OutOfSync", async () =>
        {
            InvokeOnGUI(async () =>
            {
                using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Received.OutOfSync");
                if (DateTime.Now - _lastDesyncResolution < TimeSpan.FromSeconds(5))
                {
                    return;
                }

                var res = Util.ShowQuestionBox("Client became desynchronised from server. Reconnect?");
                if (res == DialogResult.Yes)
                {
                    _lastDesyncResolution = DateTime.Now;
                    await SubscribeToAerodrome();
                }
                else
                {
                    _lastDesyncResolution = DateTime.Now;
                    _enableAutoReconnect = false;
                    Disconnect();
                }
            });
        });
    }

    /// <summary>
    /// An event called when the aerodrome state changes.
    /// </summary>
    public event EventHandler? AerodromeStateChanged;

    /// <summary>
    /// An event called when the server type changes.
    /// </summary>
    public event EventHandler? ServerTypeChanged;

    /// <summary>
    /// An event called when new PDCs are received from server.
    /// </summary>
    public event EventHandler<string[]>? NewPDCsReceived;

    /// <summary>
    /// Gets the messages, used for debugging.
    /// </summary>
    public List<string> Messages { get; } = [];

    /// <summary>
    /// Gets or sets the aerodrome identification token.
    /// </summary>
    public AerodromeIdentificationToken AIT { get; set; } = new();

    /// <summary>
    /// Gets the connection state.
    /// </summary>
    public ConnectionState State { get; private set; } = SocketConn.ConnectionState.DISCONNECTED;

    /// <summary>
    /// Gets a value indicating whether we should be able to send strip and bay updates to the server.
    /// </summary>
    public bool HaveSendPerms
    {
        get
        {
            return Network.Me.IsRealATC || _isDebug;
        }
    }

    private static bool MainFormValid => MainFormController.Instance?.IsDisposed == false && MainFormController.Instance.Visible;

    /// <summary>
    /// Gets a value indicating whether the user has permission to send data to server.
    /// </summary>
    private bool CanSendDTO
    {
        get
        {
            return _connection.State == HubConnectionState.Connected && (Network.Me.IsRealATC || _isDebug) && _synchronised && !_isDisposed;
        }
    }

    /// <summary>
    /// Syncs the strip controller.
    /// </summary>
    /// <param name="sc">The strip controller.</param>
    public void SyncSC(Strip sc)
    {
        StripDTO scDTO = sc;
        if (CanSendDTO)
        {
            using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.SyncStrip");
            activity?.AddTag("acid", sc.FDR.Callsign);

            _stripSyncCounter.Add(1);

            _logger.LogDebug("Syncing strip for {callsign}.", sc.StripKey.Callsign);
            LogMessageContent("StripChange", scDTO, false);
            FireAndForget(_connection.InvokeAsync("StripChange", scDTO, GetMessageMetadata()));
        }
    }

    /// <summary>
    /// Soft-syncs a list of strips to the server. If this strip exists on the server, it wont be synced.
    /// </summary>
    /// <param name="sc">The strip controllers.</param>
    public void SoftSyncStrip(Strip sc)
    {
        var scDTO = (StripDTO)sc;
        if (CanSendDTO)
        {
            using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.SoftSyncStrip");

            activity?.AddTag("ozstrips.callsign", scDTO.StripKey.Callsign);

            _logger.LogTrace("SoftSyncing strip {acid}", scDTO.StripKey.Callsign);

            LogMessageContent("SoftSyncStrip", scDTO, false);

            FireAndForget(_connection.InvokeAsync("SoftSyncStrip", scDTO, GetMessageMetadata()));
        }
    }

    /// <summary>
    /// Sends strip status to the server.
    /// </summary>
    /// <param name="strip">Strip object.</param>
    /// <param name="acid">Strip callsign.</param>
    public void SendStripStatus(Strip? strip, string acid)
    {
        using var activity = Telemetry.ActivitySource.StartActivity("SendStripStatus");
        activity?.AddTag("acid", acid);

        _logger.LogDebug("Sending strip status for {callsign}.", acid);

        if (CanSendDTO)
        {
            LogMessageContent("StripStatus", strip is null ? null : (StripDTO)strip, false);
        }

        if (CanSendDTO && strip is not null)
        {
            FireAndForget(_connection.SendAsync("StripStatus", (StripDTO)strip, acid, GetMessageMetadata()));
        }
        else if (CanSendDTO)
        {
            FireAndForget(_connection.SendAsync("StripStatus", null, acid, GetMessageMetadata()));
        }
    }

    /// <summary>
    /// Sends a CDM update to the server.
    /// </summary>
    /// <param name="strip">Strip.</param>
    /// <param name="state">Current state.</param>
    public void SendCDMUpdate(Strip strip, CDMState state)
    {
        using var activity = Telemetry.ActivitySource.StartActivity("SendCDMUpdate");
        activity?.SetTag("ozstrips.callsign", strip.StripKey.Callsign);
        activity?.SetTag("ozstrips.cdm.state", state);
        activity?.SetTag("ozstrips.cdm.rwy", strip.RWY);

        _cdmSyncCounter.Add(1);

        var dto = new CDMAircraftDTO()
        {
            Key = strip.StripKey,
            State = state,
            RWY = strip.RWY,
        };

        var list = new CDMAircraftList();
        list.CheckAndAddAircraft(dto, _bayManager);

        if (CanSendDTO && list.Count > 0)
        {
            _logger.LogDebug("Sending CDM update.");
            LogMessageContent("UplinkCDMAircraft", list, false);
            FireAndForget(_connection.SendAsync("UplinkCDMAircraft", list, GetMessageMetadata()));
        }
        else if (CanSendDTO)
        {
            _logger.LogWarning("Aircraft CDM update was not sent.");
        }
    }

    /// <summary>
    /// Requests routes for a given sc.
    /// </summary>
    /// <param name="sc">The strip controller.</param>
    /// <returns>Task.</returns>
    public async Task RequestRoutes(Strip sc)
    {
        try
        {
            _logger.LogTrace("Requesting routes for {callsign}.", sc.StripKey.Callsign);
            LogMessageContent("GetRoutes", sc.StripKey, false);

            if (_connection.State == HubConnectionState.Connected && _synchronised)
            {
                var routes = await _connection.InvokeAsync<RouteDTO[]?>("GetRoutes", sc.StripKey, GetMessageMetadata());

                if (
                    routes is null ||
                    routes.Length == 0)
                {
                    return;
                }

                sc.ValidRoutes = routes;
            }
        }
        catch (TimeoutException)
        {
        }
        catch (HubException)
        {
        }
        catch (System.Text.Json.JsonException)
        {
        }
    }

    /// <summary>
    /// Requests strip data from the server.
    /// </summary>
    /// <param name="strip">Strip to fetch.</param>
    /// <returns>Task.</returns>
    public async Task RequestStrip(Strip strip)
    {
        if (_connection.State == HubConnectionState.Connected && _synchronised)
        {
            _logger.LogDebug("Requesting strip data for {callsign}.", strip.StripKey.Callsign);

            LogMessageContent("RequestStrip", strip.StripKey, false);
            var dto = await _connection.InvokeAsync<StripDTO?>("RequestStrip", strip.StripKey, GetMessageMetadata());

            if (dto is not null)
            {
                _bayManager.StripRepository.UpdateStripData(dto, _bayManager);
            }
        }
    }

    /// <summary>
    /// Sends a Hoppies PDC to the server.
    /// </summary>
    /// <param name="strip">Strip.</param>
    /// <param name="text">PDC text.</param>
    /// <returns>Task.</returns>
    public async Task SendPDC(Strip strip, string text)
    {
        if (CanSendDTO)
        {
            _logger.LogDebug("Sending PDC to server for {callsign}.", strip.StripKey.Callsign);
            LogMessageContent("SendPDC", text, false);
            await _connection.InvokeAsync("SendPDC", (StripDTO)strip, text, GetMessageMetadata());
        }
    }

    /// <summary>
    /// Sync the bay to the socket.
    /// </summary>
    /// <param name="bayChange">The bay to sync.</param>
    public void SyncBay(BayChange bayChange)
    {
        if (CanSendDTO)
        {
            _logger.LogDebug("Sending bay change to server: {bayChange}", bayChange);

            LogMessageContent("BayChange", bayChange, false);
            FireAndForget(_connection.SendAsync("BayChange", bayChange, GetMessageMetadata()));
        }
    }

    /// <summary>
    /// Sends circuit activity status to the server.
    /// </summary>
    /// <param name="status">Circuit enabled.</param>
    public void RequestCircuit(bool status)
    {
        if (CanSendDTO)
        {
            _logger.LogDebug("Sending circuit activity status to server: {status}", status);
            LogMessageContent("UpdateCircuitMode", status, false);
            FireAndForget(_connection.SendAsync("UpdateCircuitMode", status, GetMessageMetadata()));
        }
    }

    /// <summary>
    /// Requests an authenticaiton token from the server.
    /// </summary>
    /// <returns>Token or string.Empty if it failed.</returns>
    public async Task<string> RequestAuthenticationToken()
    {
        if (CanSendDTO)
        {
            return await _connection.InvokeAsync<string>("Authenticate");
        }

        return string.Empty;
    }

    /// <summary>
    /// Sends coordinator bay activity status to the server.
    /// </summary>
    /// <param name="status">Circuit enabled.</param>
    public void RequestCoordinator(bool status)
    {
        if (CanSendDTO)
        {
            _logger.LogDebug("Sending coordinator activity status to server: {status}", status);
            LogMessageContent("UpdateCoordinatorMode", status, false);
            FireAndForget(_connection.SendAsync("UpdateCoordinatorMode", status, GetMessageMetadata()));
        }
    }

    /// <summary>
    /// Sends new CDM parameters to the server.
    /// </summary>
    /// <param name="param">CDM Parameters.</param>
    public void SendCDMParameters(CDMParameters param)
    {
        if (CanSendDTO)
        {
            _logger.LogDebug("Sending CDM parameters to server.");
            LogMessageContent("ChangeCDMParameters", param, false);
            FireAndForget(_connection.SendAsync("ChangeCDMParameters", param, GetMessageMetadata()));
        }
    }

    /// <summary>
    /// Sets the aerodrome based on the bay manager.
    /// </summary>
    /// <returns>Task.</returns>
    /// <exception cref="Exception">Server error.</exception>
    /// <exception cref="ArgumentNullException">Connection data was not returned.</exception>
    /// <exception cref="ArgumentException">Connection data did not match our copy.</exception>
    public async Task SubscribeToAerodrome()
    {
        using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.SubscribeToAerodrome");
        activity?.AddTag("conn.SignalRState", _connection.State.ToString());

        _aerodromeChanged.Add(1);

        try
        {
            try
            {
                AIT.ICAOCode = _bayManager.AerodromeName;
            }
            catch
            {
                return;
            }

            if (_connection.State == HubConnectionState.Connected) // was is io connected.
            {
                var connmetadata = new ConnectionMetadataDTO()
                {
                    Version = OzStripsConfig.version,
                    APIVersion = "2",
                    AIT = AIT,
                    Callsign = Network.Me.Callsign,
                    TraceID = Activity.Current?.Id ?? string.Empty,
                    VatsimID = Network.ControllerId,
                };

                LogMessageContent("SubscribeToAerodrome", connmetadata, false);

                _synchronised = false;
                var response = await _connection.InvokeAsync<AerodromeSubscriptionResponse>("SubscribeToAerodrome", connmetadata);
                _synchronised = true;

                if (response.Error is not null)
                {
                    activity?.AddException(response.Error);
                    throw response.Error;
                }
                else if (response is null)
                {
                    throw new ArgumentNullException("Subscription response was not included after aerodrome subscription.");
                }
                else if (!response.AIT.IsMatch(AIT))
                {
                    throw new ArgumentException("Server details did not match retained details.");
                }

                InvokeOnGUI(() =>
                {
                    _bayManager.StripRepository.LoadCache(response.StripCache ?? [], _bayManager, this);

                    using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.SubscribeToAerodrome.LoadBays");
                    foreach (var bay in response.Bays ?? [])
                    {
                        if (bay is not null)
                        {
                            _bayManager.BayRepository.UpdateOrder(bay);
                        }
                    }

                    _bayManager.StripRepository.SoftSyncAll(this);
                });

                _aerodromeSubscriptionRegistered = DateTime.Now;
            }
            else
            {
                _enableAutoReconnect = true;
                await Connect();
            }
        }
        catch (Exception ex)
        {
            Util.LogError(ex);
        }
    }

    /// <summary>
    /// Sends the cache to the server.
    /// </summary>
    /// <returns>Task.</returns>
    public async Task SendCache()
    {
        var cacheDTO = CreateCacheDTO();
        if (CanSendDTO)
        {
            _logger.LogTrace("Sending strip cache to server.");
            LogMessageContent("StripCache", cacheDTO, false);
            await _connection.SendAsync("StripCache", cacheDTO, GetMessageMetadata());
        }
    }

    /// <summary>
    /// Uplinks all CDM-active aircraft to the server.
    /// </summary>
    /// <returns>Task.</returns>
    public async Task SendCDMFull()
    {
        using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.SendCDMFull");

        var clearedBay = _bayManager.BayRepository.Bays.FirstOrDefault(x => x.BayTypes.Contains(StripBay.BAY_CLEARED));

        var activeStrips = new List<Strip>();
        var pushedStrips = _bayManager.StripRepository.Strips.Where(x => x.CurrentBay is >= StripBay.BAY_PUSHED and <= StripBay.BAY_RUNWAY);
        var depStrips = _bayManager.StripRepository.Strips.Where(x =>
        {
            var pilot = Network.GetOnlinePilots.Find(y => y.Callsign == x.FDR.Callsign);

            return pilot is not null && pilot.GroundSpeed > 50;
        });

        if (clearedBay is not null)
        {
            var barFound = false;

            foreach (var strip in clearedBay.Strips)
            {
                if (strip.Type == StripItemType.QUEUEBAR)
                {
                    barFound = true;
                    break;
                }
                else if (strip.Type == StripItemType.STRIP)
                {
                    activeStrips.Add(strip.Strip!);
                }
            }

            if (!barFound)
            {
                activeStrips.Clear();
            }
        }

        activeStrips.AddRange(_bayManager.StripRepository.Strips.Where(x => x.CurrentBay == StripBay.BAY_COORDINATOR));

        activeStrips = activeStrips.Distinct().ToList();

        var cdmDTOs = new CDMAircraftList(
        pushedStrips.Select(x => new CDMAircraftDTO()
        {
            Key = x.StripKey,
            State = CDMState.PUSHED,
            RWY = x.RWY,
        }).ToList(),
        _bayManager);

        cdmDTOs.OverwriteAndAddAiraftList(
        activeStrips.Select(x => new CDMAircraftDTO()
        {
            Key = x.StripKey,
            State = CDMState.ACTIVE,
            RWY = x.RWY,
        }).ToList(),
        _bayManager);

        cdmDTOs.OverwriteAndAddAiraftList(
        depStrips.Select(x => new CDMAircraftDTO()
        {
            Key = x.StripKey,
            State = CDMState.COMPLETE,
            RWY = x.RWY,
        }).ToList(),
        _bayManager);

        if (CanSendDTO)
        {
            _logger.LogDebug("CDM uplink of {count} aircraft to server.", cdmDTOs.Count);
            activity?.AddTag("ozstrips.pushedStripsCount", pushedStrips.Count());
            activity?.AddTag("ozstrips.depStripsCount", depStrips.Count());
            activity?.AddTag("ozstrips.activeStripsCount", activeStrips.Count);

            LogMessageContent("UplinkCDMAircraft", cdmDTOs, false);
            FireAndForget(_connection.SendAsync("UplinkCDMAircraft", cdmDTOs, GetMessageMetadata()));
        }
    }

    /// <summary>
    /// Creates a connection to the server.
    /// </summary>
    /// <returns>Task.</returns>
    public async Task Connect()
    {
        using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.Connect");

        try
        {
            AddMessage("#Attempting connection " + OzStripsConfig.socketioaddr);
            await _connectionSemaphore.WaitAsync();

            // try-catch to ensure semaphore is released.
            try
            {
                while (!_isDisposed)
                {
                    if (State != ConnectionState.DISCONNECTED)
                    {
                        activity?.SetTag("conn.state", State.ToString());
                        return;
                    }

                    // Try to catch internet errors etc
                    try
                    {
                        if (!MainFormController.ReadyForConnection || !CanConnectToCurrentServer())
                        {
                            _logger.LogWarning("Connection attempt aborted due to MainForm not ready or server type not allowed.");
                            return;
                        }

                        Task startTask;

                        using (ExecutionContext.SuppressFlow())
                        {
                            startTask = _connection.StartAsync();
                        }

                        await startTask;

                        break;
                    }
                    catch (Exception ex)
                    {
                        activity?.AddException(ex);
                        Errors.Add(ex, "OzStrips - Server Connection Failed");
                        await Task.Delay(TimeSpan.FromSeconds(10 + ((new Random().NextDouble() * 4) - 2)));
                    }
                }
            }
            finally
            {
                _connectionSemaphore.Release();
            }
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            if (Network.IsOfficialServer)
            {
                AIT.Suffix = string.Empty;
            }
            else
            {
                var suffix = "SWEATBOX";

                var res = await _httpClient.GetAsync($"https://{Network.ServerIP}/session?cid=" + Network.ControllerId);
                var text = await res.Content.ReadAsStringAsync();
                var tok = JsonSerializer.Deserialize<SweatboxSession>(text);

                if (res.IsSuccessStatusCode && tok?.SessionId.Length > 8)
                {
                    suffix = tok.SessionId[^8..];
                }

                AIT.Suffix = suffix;
            }

            ServerTypeChanged?.Invoke(this, EventArgs.Empty);

            await ConnectionStateChanged(ConnectionState.CONNECTED);
            activity?.SetTag("conn.state", State.ToString());
        }
        catch (Exception ex)
        {
            Util.LogError(ex);
            activity?.AddException(ex);
        }
    }

    /// <summary>
    /// Disconnects the io.
    /// </summary>
    public void Disconnect()
    {
        _logger.LogInformation("Disconnected");
        _connection.StopAsync();
    }

    /// <summary>
    /// Marks the server as desynchronised when effecting an aerodrome change.
    /// </summary>
    public void MarkDesynchronised()
    {
        _synchronised = false;
    }

    /// <summary>
    /// Creates the cache data transfer object.
    /// </summary>
    /// <returns>The cache data transfer object.</returns>
    private CacheDTO CreateCacheDTO()
    {
        return new() { strips = _bayManager.StripRepository.Strips.Select(x => (StripDTO)x).ToList(), };
    }

    private static bool CanConnectToCurrentServer()
    {
        return true;
    }

    private void AddMessage(string message)
    {
        lock (Messages)
        {
            Messages.Add(message);
        }
    }

    private void InvokeOnGUI(Action action)
    {
        if (MainFormValid)
        {
            try
            {
                _mainForm.Invoke(() =>
                {
                    try
                    {
                        action();
                    }
                    catch (Exception ex)
                    {
                        Util.LogError(ex);
                    }
                });
            }

            // This is really stupid.
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task ConnectionStateChanged(ConnectionState newState, Exception? ex = null)
    {
        using var activity = Telemetry.ActivitySource.StartActivity("SocketConn.ConnectionStateChanged");
        activity?.AddTag("conn.newState", newState.ToString());
        activity?.AddTag("conn.oldState", State.ToString());

        if (_isDisposed || !MainFormValid)
        {
            activity?.Dispose();
            return;
        }

        if (ex is not null)
        {
            activity?.AddException(ex);
            AddMessage($"#Connection error: {ex.Message}");
        }

        if (newState == ConnectionState.CONNECTED && State is ConnectionState.RECONNECTING or ConnectionState.DISCONNECTED)
        {
            _aerodromeSubscriptionRegistered = DateTime.Now;
            State = ConnectionState.CONNECTED;

            if (!Network.IsConnected)
            {
                AddMessage("#Connected, but network is not. Rejecting.");
                Disconnect();
                return;
            }

            AddMessage("#Connected");

            await SubscribeToAerodrome();

            _mainForm.Invoke(_mainForm.SetConnStatus);
            _bayManager.StripRepository.MarkAllStripsAsAwaitingRoutes();
        }
        else if (newState == ConnectionState.DISCONNECTED && State is ConnectionState.RECONNECTING or ConnectionState.CONNECTED)
        {
            AddMessage("#Disconnected.");
            _aerodromeSubscriptionRegistered = null;
            State = ConnectionState.DISCONNECTED;

            _mainForm.Invoke(_mainForm.SetConnStatus);

            if (Network.IsConnected && _enableAutoReconnect)
            {
                await Connect();
            }
        }
        else if (newState == ConnectionState.RECONNECTING && State is ConnectionState.DISCONNECTED or ConnectionState.CONNECTED)
        {
            AddMessage("#Reconnecting.");
            if (!Network.IsConnected)
            {
                AddMessage("#Reconnecting, but network is not connected. Rejecting.");
                Disconnect();
                return;
            }

            _mainForm.Invoke(_mainForm.SetConnStatus);
        }
        else
        {
#if DEBUG
            Errors.Add(new($"Connection state changed in an unexpected manner {State} to {newState}."));
#endif
        }
    }

    /// <summary>
    /// SignalR connection status.
    /// </summary>
    public enum ConnectionState
    {
        /// <summary>
        /// Client is disconnected.
        /// </summary>
        DISCONNECTED,

        /// <summary>
        /// Client is connected.
        /// </summary>
        CONNECTED,

        /// <summary>
        /// Client is reconnecting.
        /// </summary>
        RECONNECTING,
    }

    private void RegisterListener<T>(string name, Func<T, Task> func)
    {
        _connection.On(name, async (MessageMetadata metadata, T arg) =>
        {
            try
            {
                if (!metadata.AIT.IsMatch(AIT))
                {
                    await SubscribeToAerodrome();
                    return;
                }

                var hasParent = ActivityContext.TryParse(metadata.TraceID, traceState: null, out var parentContext);

                using var activity = Telemetry.ActivitySource.StartActivity($"SocketConn.Received.{name}", ActivityKind.Server, hasParent ? parentContext : default);

                LogMessageContent(name, arg);

                await func(arg);
            }
            catch (Exception ex)
            {
                Util.LogError(ex);
            }
        });
    }

    private void RegisterListener(string name, Func<Task> func)
    {
        _connection.On(name, async () =>
        {
            try
            {
                LogMessageContent(name);

                await func();
            }
            catch (Exception ex)
            {
                Util.LogError(ex);
            }
        });
    }

    private void LogMessageContent(string funcName, object? args = null, bool server = true)
    {
        _logger.LogTrace($"{(server ? 's' : 'c')}-{funcName}");

        var json = string.Empty;

        if (args is not null)
        {
            json = System.Text.Json.JsonSerializer.Serialize(args);
        }

        AddMessage($"{(server ? 's' : 'c')}-{funcName}: {json}");
    }

    private MessageMetadata GetMessageMetadata()
    {
        return new()
        {
            AIT = AIT,
            TraceID = Activity.Current?.Id ?? string.Empty,
        };
    }

    private static void FireAndForget(Task task)
    {
        task.ContinueWith(
            t => Util.LogError(t.Exception!.InnerException!),
            TaskContinuationOptions.OnlyOnFaulted);

        task.ContinueWith(
            t => Util.LogError(new OperationCanceledException("A server invocation was cancelled.")),
            TaskContinuationOptions.OnlyOnCanceled);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        _isDisposed = true;
        await _connection.DisposeAsync();
    }
}
