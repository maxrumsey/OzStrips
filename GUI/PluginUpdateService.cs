using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MaxRumsey.PluginUpdater;
using MaxRumsey.PluginUpdater.Integrity;
using Microsoft.Extensions.Logging;
using vatsys;
using vatsys.Plugin;

namespace MaxRumsey.OzStripsPlugin.GUI;

/// <summary>
/// Keeps OzStrips up to date using MaxRumsey.PluginUpdater, hot-swapping the plugin without restarting vatSys
/// where possible.
/// </summary>
/// <remarks>
/// Currently runs with development settings: the update is taken from a local folder
/// (<see cref="DevelopmentFolder"/>) that is assumed to hold <see cref="DevelopmentVersion"/>. The folder must be
/// signed (build with <c>-p:SignUpdate=true</c>): it is only installed if its manifest verifies against
/// <see cref="UpdatePublicKey"/>.
/// </remarks>
internal sealed class PluginUpdateService : IDisposable
{
    /// <summary>
    /// The name the plugin is registered under with the updater.
    /// </summary>
    internal const string UpdaterName = "OzStrips";

    /// <summary>
    /// The ECDSA P-256 public key (base64 X||Y) that updates must be signed with.
    /// TEST KEY: its private half is keys/private.pem on a dev machine. Regenerate before production
    /// (<c>plugin-sign keygen --out keys</c>) and paste the new keys/public.txt here.
    /// </summary>
    internal const string UpdatePublicKey = "Q79DqOJWTJQmQItcLd2hcDe7JJ5vAPZ0s4+EP0/5bE/Wz++o/UXUNI3FHGY1/EqOPRowV2m8GPImEqecVUZ9tg==";

    /// <summary>
    /// The version the development folder is assumed to contain.
    /// </summary>
    internal static readonly Version DevelopmentVersion = new(0, 9, 5, 0);

    // Gives vatSys time to finish loading every plugin before one is swapped out from under it.
    private static readonly TimeSpan _startupDelay = TimeSpan.FromSeconds(10);

    private readonly Updater _updater;
    private readonly Version _currentVersion;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginUpdateService"/> class.
    /// Must be called from the plugin's constructor, on the vatSys UI thread.
    /// </summary>
    /// <param name="plugin">The plugin instance.</param>
    /// <param name="currentVersion">The running plugin version.</param>
    /// <param name="logger">Logger.</param>
    public PluginUpdateService(IPlugin plugin, Version currentVersion, ILogger logger)
    {
        _currentVersion = currentVersion;
        _logger = logger;
        _updater = Updater.Initialise(plugin, UpdaterName, Updater.GetInstalledLocation(typeof(PluginUpdateService).Assembly));
    }

    /// <summary>
    /// Gets the folder development builds are pulled from.
    /// </summary>
    internal static string DevelopmentFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ozstripstest");

    /// <summary>
    /// Checks for and applies an update in the background. Never throws.
    /// </summary>
    public void Start() => _ = RunAsync(_cts.Token);

    /// <inheritdoc/>
    public void Dispose()
    {
        // Stops a pending check, but never a swap that is already changing files (the updater ignores it then).
        _cts.Cancel();
        _cts.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_updater.IsRecursiveUpdate)
            {
                // This instance was loaded by a hot-swap; don't chain another one.
                _logger.LogInformation("OzStrips {Version} was loaded by a hot-swap; skipping the update check.", _currentVersion);
                return;
            }

            await Task.Delay(_startupDelay, cancellationToken).ConfigureAwait(false);

            if (!StageDevelopmentUpdate())
            {
                return;
            }

            if (!await VerifyStagedUpdateAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var result = await _updater.TryHotswapAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("OzStrips hot-swap result: {Result}", result);

            if (result.Status == HotswapStatus.RestartRequired && !result.InstalledForRestart)
            {
                result = await _updater.InstallForRestartAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("OzStrips install-for-restart result: {Result}", result);
            }

            Report(result);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Util.LogError(ex);
        }
    }

    /// <summary>
    /// Stages the development folder, if it exists and is newer than the running build.
    /// </summary>
    private bool StageDevelopmentUpdate()
    {
        if (DevelopmentVersion <= _currentVersion)
        {
            _logger.LogInformation("OzStrips {Current} is up to date (development source offers {Remote}).", _currentVersion, DevelopmentVersion);
            return false;
        }

        var folder = DevelopmentFolder;
        if (!Directory.Exists(folder))
        {
            _logger.LogInformation("No OzStrips development update found at {Folder}.", folder);
            return false;
        }

        _logger.LogInformation("Staging OzStrips {Remote} from {Folder}.", DevelopmentVersion, folder);
        _updater.RegisterFolder(folder);
        return true;
    }

    /// <summary>
    /// Checks the staged update's signed manifest. On failure the update is discarded and the user is told.
    /// </summary>
    private async Task<bool> VerifyStagedUpdateAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _updater.VerifyIntegrityAsync(UpdatePublicKey, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (IntegrityException ex)
        {
            _logger.LogError(ex, "OzStrips update rejected by integrity check ({Failure}).", ex.Failure);
            _updater.DiscardStaged();
            Errors.Add(new($"OzStrips update rejected: integrity check failed ({ex.Failure})."), "OzStrips");
            return false;
        }
    }

    private static void Report(HotswapResult result)
    {
        switch (result.Status)
        {
            case HotswapStatus.Success:
                Errors.Add(new($"OzStrips was updated to {DevelopmentVersion}."), "OzStrips");
                break;
            case HotswapStatus.RestartRequired when result.InstalledForRestart:
                Errors.Add(new($"OzStrips {DevelopmentVersion} was installed. Restart vatSys to use it."), "OzStrips");
                break;
            case HotswapStatus.RolledBack:
            case HotswapStatus.Failed:
                Errors.Add(new($"OzStrips could not be updated: {result.Message}"), "OzStrips");
                break;
            default:
                // Refused / Busy / RestartRequired without install: logged only.
                break;
        }
    }
}
