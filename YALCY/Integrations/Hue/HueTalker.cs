using YALCY.Lighting;
using YALCY.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HueApi;
using HueApi.BridgeLocator;
using HueApi.ColorConverters;
using HueApi.Entertainment;
using HueApi.Entertainment.Extensions;
using HueApi.Entertainment.Models;
using HueApi.Models;
using HueApi.Models.Exceptions;
using YALCY.Integrations;
using YALCY.Udp;
using YALCY.ViewModels;
using YALCY.Views.Components;

namespace YALCY.Integrations.Hue;

/// <summary>
/// Streams the Stage Kit state to one or more Hue bridges. Every bridge streams its own chosen
/// entertainment area; the lamps of all bridges together form one rig (Auto lamps share the
/// 8 Stage Kit positions across bridges, strobe lamps flash on every bridge).
/// </summary>
public class HueTalker : IDisposable
{
    private const string FooterName = "Hue";

    /// <summary>Streaming state of one connected bridge.</summary>
    private sealed class BridgeSession
    {
        public BridgeSession(string bridgeId, string displayName, string ip)
        {
            BridgeId = bridgeId;
            DisplayName = displayName;
            Ip = ip;
        }

        public string BridgeId { get; }
        public string DisplayName { get; }
        public string Ip { get; }
        public StreamingHueClient? Client { get; set; }
        public StreamingGroup? StreamingGroup { get; set; }
        public EntertainmentLayer? BaseLayer { get; set; }
        public EntertainmentLayer? EffectLayer { get; set; }
        public CancellationTokenSource? Cancellation { get; set; }
        public bool EntertainmentActive { get; set; }
        public HueExtraLightSender? ExtraLights { get; set; }

        public void Stop()
        {
            try
            {
                Cancellation?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            Cancellation?.Dispose();
            Client?.Dispose();
            Cancellation = null;
            Client = null;
        }
    }

    // Copy-on-write so the render paths can read it without locking.
    private volatile BridgeSession[] _sessions = Array.Empty<BridgeSession>();
    private readonly Dictionary<string, string> _bridgeErrors = new();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private MainWindowViewModel? _mainViewModel;
    private volatile bool _hueEnabled;
    private bool _commandsSubscribed;
    private readonly ManualStrobeFlasher _manualStrobeFlasher = new(ex => AppLog.Write(LogLevel.Error, "Hue", $"Hue manual strobe error: {ex.Message}"));

    public async Task EnableHue(bool isEnabled, MainWindowViewModel? viewModel = null)
    {
        AppLog.Write(LogLevel.Debug, "Hue", "EnableHue called.");

        if (viewModel != null)
        {
            _mainViewModel = viewModel;
        }

        if (_mainViewModel == null)
        {
            AppLog.Write(LogLevel.Warning, "Hue", "HueTalker: No ViewModel provided and none cached.");
            return;
        }

        var mainViewModel = _mainViewModel;

        await _sessionGate.WaitAsync();
        try
        {
            if (!isEnabled && _shuttingDown && _safeLightActive)
            {
                await FinishShutdownLightAsync();
            }

            // Always start from a clean slate, so enabling twice never streams twice.
            StopAllSessions();

            if (!isEnabled)
            {
                AppLog.Write(LogLevel.Information, "Hue", "Disabling Hue.");
                _hueEnabled = false;
                _manualStrobeFlasher.Stop(SetManualStrobeStateAsync);
                UnsubscribeCommands();
                StatusFooter.UpdateStatus(FooterName, IntegrationStatus.Off);
                foreach (var bridge in mainViewModel.HueBridges.ToList())
                {
                    bridge.Post(b => b.StreamingActiveStatus = "Streaming Active Status: Streaming is stopped");
                }

                return;
            }

            AppLog.Write(LogLevel.Information, "Hue", "Enabling Hue.");
            _hueEnabled = true;
            SubscribeSafety(mainViewModel);
            StatusFooter.UpdateStatus(FooterName, IntegrationStatus.Connecting);

            var bridges = mainViewModel.HueBridges.ToList();
            if (bridges.Count == 0)
            {
                StatusFooter.UpdateStatus(FooterName, IntegrationStatus.Error,
                    "Cannot enable Hue: no bridge is configured. Add a bridge in the Hue tab, enter its IP and register.");
                return;
            }

            await Task.WhenAll(bridges.Where(b => b.IsEnabled).Select(b => StartBridgeAsync(b, mainViewModel)));
            AfterSessionsChanged(mainViewModel);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>
    /// Restarts (or stops) the stream of one bridge after it was paired, unpaired, enabled or disabled,
    /// leaving the other bridges alone. Does nothing while Hue output is off.
    /// </summary>
    public async Task RefreshBridgeAsync(HueBridgeViewModel bridge)
    {
        var mainViewModel = _mainViewModel;
        if (!_hueEnabled || mainViewModel == null)
        {
            return;
        }

        await _sessionGate.WaitAsync();
        try
        {
            RemoveSession(bridge.Id);
            if (bridge.IsEnabled && mainViewModel.HueBridges.Contains(bridge))
            {
                await StartBridgeAsync(bridge, mainViewModel);
            }
            else
            {
                bridge.Post(b => b.StreamingActiveStatus = "Streaming Active Status: Streaming is stopped");
            }

            AfterSessionsChanged(mainViewModel);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>Stops the stream of a bridge that was removed.</summary>
    public async Task StopBridgeAsync(string bridgeId)
    {
        await _sessionGate.WaitAsync();
        try
        {
            RemoveSession(bridgeId);
            if (_hueEnabled && _mainViewModel != null)
            {
                AfterSessionsChanged(_mainViewModel);
            }
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>Connects one bridge and adds it to the running sessions. Must hold _sessionGate.</summary>
    private async Task<bool> StartBridgeAsync(HueBridgeViewModel bridge, MainWindowViewModel mainViewModel)
    {
        var name = bridge.DisplayName;
        var bridgeIp = bridge.Ip?.Trim();
        lock (_bridgeErrors)
        {
            _bridgeErrors.Remove(bridge.Id);
        }

        var (isValid, statusMessage) = Helpers.IpValidator(bridgeIp);
        bridge.Post(b =>
        {
            b.IpStatus = statusMessage;
            b.Message = string.Empty;
        });

        if (!isValid)
        {
            ReportBridgeError(bridge, $"Cannot start {name}: '{bridgeIp}' is not a valid bridge IP address. Check the bridge address in the Hue tab.");
            return false;
        }

        if (!bridge.IsRegistered)
        {
            bridge.Post(b => b.StreamingClientStatus = "Streaming Client Status: Not paired. Press the bridge link button, then Register.");
            ReportBridgeError(bridge, $"Cannot start {name}: YALCY is not paired with bridge {bridgeIp}. Press its link button and register.");
            return false;
        }

        var client = await CreateStreamingClientAsync(bridge, bridgeIp!);
        if (client == null)
        {
            bridge.Post(b => b.Message = "Failed to create streaming client.");
            return false;
        }

        var session = new BridgeSession(bridge.Id, name, bridgeIp!) { Client = client };

        try
        {
            // Get the chosen entertainment group (or the one named "YARG" if none was chosen)
            var all = await client.LocalHueApi.GetEntertainmentConfigurationsAsync();
            var group = ResolveArea(all.Data, bridge.EntertainmentAreaId);

            // Fill the area picker from the same answer. Only when the choice is already settled,
            // so the picker can't start a restart of this bridge while it is being started.
            if (group != null)
            {
                bridge.SetEntertainmentAreas(all.Data
                    .Select(c => new HueEntertainmentAreaOption(c.Id.ToString(), c.Metadata?.Name ?? string.Empty, c.Channels?.Count))
                    .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList());
            }

            if (group == null)
            {
                var missing = DescribeWantedArea(bridge);
                bridge.Post(b => b.EntertainmentGroupStatus = $"Entertainment Group Status: {missing} not found. Choose an area with \"Refresh areas\" or create one in the Hue app.");
                session.Stop();
                ReportBridgeError(bridge,
                    $"{name} ({bridgeIp}): {missing} was not found. Choose an entertainment area in the Hue tab (Refresh areas), then enable Hue again.");
                return false;
            }

            var groupName = group.Metadata?.Name ?? "Unnamed area";
            bridge.Post(b => b.EntertainmentGroupStatus = $"Entertainment Group Status: Found '{groupName}' entertainment group.");

            session.StreamingGroup = new StreamingGroup(group.Channels);
            await client.ConnectAsync(group.Id);
            session.Cancellation = new CancellationTokenSource();

            var entArea = await client.LocalHueApi.GetEntertainmentConfigurationAsync(group.Id);
            session.EntertainmentActive = entArea.Data.First().Status == EntertainmentConfigurationStatus.active;
            bridge.Post(b => b.StreamingActiveStatus = session.EntertainmentActive
                ? "Streaming Active Status: Streaming is active"
                : "Streaming Active Status: Streaming is not active");

            session.BaseLayer = session.StreamingGroup.GetNewLayer(isBaseLayer: true);
            session.EffectLayer = session.StreamingGroup.GetNewLayer();
            session.BaseLayer.SetState(session.Cancellation.Token, new RGBColor("000000"), 0);

            // Lights outside the entertainment area follow through the normal API, throttled.
            session.ExtraLights = new HueExtraLightSender(client.LocalHueApi, name);
            session.ExtraLights.Start(session.Cancellation.Token);

            lock (_ledStateLock)
            {
                _sessions = _sessions.Append(session).ToArray();
                RenderLeds();
                if (!_strobeRunning)
                {
                    ApplyStrobeIdle();
                }
            }

            // Stream in the background. AutoUpdateAsync only returns when streaming stops; awaiting it here
            // blocked YALCY's startup sequence, so the UDP intake (started after Hue) never came up.
            var streamingGroup = session.StreamingGroup;
            var token = session.Cancellation.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await client.AutoUpdateAsync(streamingGroup, token, 50, onlySendDirtyStates: false);
                }
                catch (OperationCanceledException)
                {
                    // Hue or this bridge was switched off.
                }
                catch (Exception ex)
                {
                    ReportBridgeError(bridge,
                        $"Entertainment streaming to {name} ({bridgeIp}) stopped unexpectedly: {ex.GetType().Name}: {ex.Message} Check bridge connectivity, then disable and re-enable Hue.");
                }
                finally
                {
                    lock (_ledStateLock)
                    {
                        _sessions = _sessions.Where(s => s != session).ToArray();
                    }

                    if (!token.IsCancellationRequested)
                    {
                        bridge.Post(b => b.StreamingActiveStatus = "Streaming Active Status: Streaming stopped");
                    }
                }
            });

            AppLog.Write(LogLevel.Information, "Hue", $"Streaming to {name} ({bridgeIp}) with {group.Channels.Count} channel(s).");
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            session.Stop();
            bridge.Post(b => b.StreamingClientStatus = "Streaming Client Status: Streaming Client not created. Unauthorized access. Remember to push the link button on the bridge before registering!");
            ReportBridgeError(bridge,
                $"{name} ({bridgeIp}) denied access while starting entertainment streaming. Press the bridge link button and register YALCY again.");

            // The stored credentials are invalid; clear them so Register pairs again.
            bridge.ClearCredentials();
        }
        catch (NullReferenceException ex)
        {
            session.Stop();
            bridge.Post(b =>
            {
                b.StreamingClientStatus = "Streaming client status: Initialize streaming client failed: YALCY probably isn't registered with the bridge. Try registering again and remember to push the link button on the bridge first!";
                b.EntertainmentGroupStatus = "Entertainment Group Status: Can't get entertainment group without a streaming client!";
                b.StreamingActiveStatus = "Streaming is not active";
            });
            ReportBridgeError(bridge,
                $"Hue streaming initialization for {name} encountered missing data: {ex.Message} Check bridge registration and entertainment-group configuration; if both are valid, this may be a YALCY bug.");
        }
        catch (HueEntertainmentException ex)
        {
            session.Stop();
            bridge.Post(b => b.EntertainmentGroupStatus = "Entertainment Group Status: Could not start the entertainment area. Check it in your Philips Hue app.");
            ReportBridgeError(bridge,
                $"Could not start Hue entertainment output on {name}: {ex.Message} Check that the chosen entertainment area exists and has lights assigned.");
        }
        catch (Exception ex)
        {
            session.Stop();
            bridge.Post(b => b.Message = $"Error: {ex.Message}");
            ReportBridgeError(bridge,
                $"Could not initialize entertainment streaming on {name} ({bridgeIp}): {ex.GetType().Name}: {ex.Message}");
        }

        return false;
    }

    private double _effectCycleSeconds = HueEffectRoles.DefaultCycleSeconds;
    private int _effectLoopRunning;

    /// <summary>Seconds for one full turn of the colour wheel in the Rainbow and Colour cycle effects.</summary>
    public double EffectCycleSeconds
    {
        get => Volatile.Read(ref _effectCycleSeconds);
        set => Volatile.Write(ref _effectCycleSeconds,
            Math.Clamp(value, HueEffectRoles.MinCycleSeconds, HueEffectRoles.MaxCycleSeconds));
    }

    /// <summary>Starts the colour effect loop if it isn't running. It stops by itself when no bridge streams.</summary>
    private void EnsureEffectLoop()
    {
        if (Interlocked.Exchange(ref _effectLoopRunning, 1) == 1)
        {
            return;
        }

        _ = Task.Run(RunEffectLoopAsync);
    }

    private async Task RunEffectLoopAsync()
    {
        var phase = 0.0;
        var last = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            if (_sessions.Length == 0)
            {
                Interlocked.Exchange(ref _effectLoopRunning, 0);
                // A bridge may have started between the check and the reset; then keep going.
                if (_sessions.Length == 0 || Interlocked.Exchange(ref _effectLoopRunning, 1) == 1)
                {
                    return;
                }
            }

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var elapsed = (now - last) / (double)System.Diagnostics.Stopwatch.Frequency;
            last = now;
            phase = (phase + elapsed / EffectCycleSeconds) % 1.0;

            try
            {
                RenderEffects(phase * 360);
            }
            catch (Exception ex)
            {
                AppLog.Write(LogLevel.Error, "Hue", $"Hue colour effect error: {ex.Message}");
            }

            await Task.Delay(100);
        }
    }

    /// <summary>
    /// Colours the other lights set to Rainbow or Colour cycle. Rainbow lamps of all bridges are spread evenly
    /// over the colour wheel (in bridge order, then list order), starting at red, so no two share a colour;
    /// Colour cycle lamps all show the base colour.
    /// </summary>
    private void RenderEffects(double baseHue)
    {
        if (_safeLightActive)
        {
            return;
        }

        var settings = _lampSettings;
        var on = !LightingOutput.IsOutputSuppressed;
        var rainbow = new List<(HueExtraLightSender Sender, Guid Id, bool SupportsColor)>();
        var cycle = new List<(HueExtraLightSender Sender, Guid Id, bool SupportsColor)>();

        foreach (var session in _sessions.OrderBy(s => settings.OrderOf(s.BridgeId)))
        {
            var sender = session.ExtraLights;
            if (sender == null)
            {
                continue;
            }

            foreach (var light in settings.ExtraLightsFor(session.BridgeId))
            {
                if (!Guid.TryParse(light.LightId, out var lightId))
                {
                    continue;
                }

                if (light.Role == HueEffectRoles.Rainbow)
                {
                    rainbow.Add((sender, lightId, light.SupportsColor));
                }
                else if (light.Role == HueEffectRoles.ColourCycle)
                {
                    cycle.Add((sender, lightId, light.SupportsColor));
                }
            }
        }

        for (var i = 0; i < rainbow.Count; i++)
        {
            var (r, g, b) = HueEffectRoles.HueToRgb(baseHue + i * 360.0 / rainbow.Count);
            rainbow[i].Sender.SetDesired(rainbow[i].Id, rainbow[i].SupportsColor, on, r, g, b, smooth: true);
        }

        var (cr, cg, cb) = HueEffectRoles.HueToRgb(baseHue);
        foreach (var light in cycle)
        {
            light.Sender.SetDesired(light.Id, light.SupportsColor, on, cr, cg, cb, smooth: true);
        }
    }

    /// <summary>Subscribes to lighting commands and updates the footer after sessions started or stopped.</summary>
    private void AfterSessionsChanged(MainWindowViewModel mainViewModel)
    {
        var sessions = _sessions;
        if (sessions.Length > 0)
        {
            EnsureEffectLoop();
        }

        if (sessions.Length > 0 && !_commandsSubscribed)
        {
            LightingOutput.CommandReceived += SendRequest;
            _commandsSubscribed = true;
        }
        else if (sessions.Length == 0)
        {
            _manualStrobeFlasher.Stop(SetManualStrobeStateAsync);
            UnsubscribeCommands();
        }

        UpdateFooter(mainViewModel);

        if (sessions.Length > 0)
        {
            // YALCY only reacts to changes. Re-send the current cue/strobe so Hue doesn't wait for the next cue.
            mainViewModel.UdpIntake.ReplayOutputState();
        }
    }

    private void UpdateFooter(MainWindowViewModel mainViewModel)
    {
        if (!_hueEnabled)
        {
            StatusFooter.UpdateStatus(FooterName, IntegrationStatus.Off);
            return;
        }

        var bridgeIds = mainViewModel.HueBridges.Where(b => b.IsEnabled).Select(b => b.Id).ToHashSet();
        int errorCount;
        lock (_bridgeErrors)
        {
            // Forget errors of bridges that were removed or disabled since.
            foreach (var staleId in _bridgeErrors.Keys.Where(id => !bridgeIds.Contains(id)).ToList())
            {
                _bridgeErrors.Remove(staleId);
            }

            errorCount = _bridgeErrors.Count;
        }

        if (errorCount > 0)
        {
            // The detail of each failure was already logged by ReportBridgeError.
            StatusFooter.UpdateStatus(FooterName, IntegrationStatus.Error);
        }
        else if (_sessions.Length > 0)
        {
            StatusFooter.UpdateStatus(FooterName, IntegrationStatus.Connected);
        }
        else
        {
            StatusFooter.UpdateStatus(FooterName, IntegrationStatus.Error,
                "Hue is on, but no bridge is enabled. Enable a paired bridge in the Hue tab.");
        }
    }

    private void ReportBridgeError(HueBridgeViewModel bridge, string detail)
    {
        lock (_bridgeErrors)
        {
            _bridgeErrors[bridge.Id] = detail;
        }

        StatusFooter.UpdateStatus(FooterName, IntegrationStatus.Error, detail);
    }

    private void RemoveSession(string bridgeId)
    {
        BridgeSession[] removed;
        lock (_ledStateLock)
        {
            removed = _sessions.Where(s => s.BridgeId == bridgeId).ToArray();
            _sessions = _sessions.Where(s => s.BridgeId != bridgeId).ToArray();
        }

        lock (_bridgeErrors)
        {
            _bridgeErrors.Remove(bridgeId);
        }

        foreach (var session in removed)
        {
            session.Stop();
        }
    }

    private void StopAllSessions()
    {
        BridgeSession[] removed;
        lock (_ledStateLock)
        {
            removed = _sessions;
            _sessions = Array.Empty<BridgeSession>();
        }

        lock (_bridgeErrors)
        {
            _bridgeErrors.Clear();
        }

        foreach (var session in removed)
        {
            session.Stop();
        }
    }

    private void UnsubscribeCommands()
    {
        LightingOutput.CommandReceived -= SendRequest;
        _commandsSubscribed = false;
    }

    public async Task RegisterHueBridgeAsync(HueBridgeViewModel bridge, MainWindowViewModel? viewModel = null)
    {
        if (viewModel != null)
        {
            _mainViewModel = viewModel;
        }

        if (_mainViewModel == null)
        {
            AppLog.Write(LogLevel.Warning, "Hue", "HueTalker: No ViewModel provided and none cached.");
            return;
        }

        var mainViewModel = _mainViewModel;
        var bridgeIp = bridge.Ip?.Trim();
        var (isValid, statusMessage) = Helpers.IpValidator(bridgeIp);
        bridge.IpStatus = statusMessage;

        if (!isValid)
        {
            StatusFooter.UpdateStatus(FooterName, IntegrationStatus.Error,
                $"Cannot register {bridge.DisplayName}: '{bridgeIp}' is not a valid bridge IP address. Check the bridge address in the Hue tab.");
            return;
        }

        var duplicate = mainViewModel.HueBridges.FirstOrDefault(b =>
            b != bridge && string.Equals(b.Ip?.Trim(), bridgeIp, StringComparison.OrdinalIgnoreCase));
        if (duplicate != null)
        {
            bridge.RegisterStatus = $"Registering Status: {duplicate.DisplayName} already uses {bridgeIp}. Each bridge can only be added once.";
            return;
        }

        if (!bridge.IsRegistered)
        {
            try
            {
                bridge.RegisterStatus = "Registering Status: Registering with the bridge... (Up to 30 seconds)";
                var result = await LocalHueApi.RegisterAsync(bridgeIp!, "YALCY", "YACLY-DEVICE", true);
                if (result == null || string.IsNullOrWhiteSpace(result.Username) || string.IsNullOrWhiteSpace(result.StreamingClientKey))
                {
                    bridge.RegisterStatus = "Registering Status: The bridge did not return streaming credentials. Check that the bridge supports entertainment streaming.";
                    return;
                }

                bridge.SetCredentials(result.Username, result.StreamingClientKey);
                bridge.RegisterStatus = "Registering Status: Registered with the bridge.";
            }
            catch (LinkButtonNotPressedException ex)
            {
                bridge.RegisterStatus = $"Registering Status: Link button not pressed exception: {ex.Message}";
                StatusFooter.UpdateStatus(FooterName, IntegrationStatus.Error,
                    $"Registration with {bridge.DisplayName} ({bridgeIp}) failed because its link button was not pressed: {ex.Message} Press the physical link button, then register again.");
                return;
            }
            catch (Exception ex)
            {
                bridge.RegisterStatus = $"Registering Status: Probably wrong bridge IP address: {ex.Message}";
                StatusFooter.UpdateStatus(FooterName, IntegrationStatus.Error,
                    $"Could not register with {bridge.DisplayName} ({bridgeIp}): {ex.GetType().Name}: {ex.Message} Check the bridge IP and network connectivity.");
                return;
            }
        }
        else
        {
            bridge.RegisterStatus = "Registering Status: Already registered with the bridge";
        }

        await LoadEntertainmentAreasAsync(bridge);

        await RefreshBridgeAsync(bridge);
    }

    private async Task<StreamingHueClient?> CreateStreamingClientAsync(HueBridgeViewModel bridge, string bridgeIp)
    {
        try
        {
            bridge.Post(b => b.StreamingClientStatus = "Streaming Client Status: Attempting to create streaming client...");

            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25)); // Set timeout
            var client = await Task.Run(() => new StreamingHueClient(bridgeIp, bridge.Username, bridge.StreamingClientKey), cts.Token);

            bridge.Post(b => b.StreamingClientStatus = "Streaming Client Status: Streaming Client created.");
            return client;
        }
        catch (OperationCanceledException)
        {
            bridge.Post(b => b.StreamingClientStatus = "Streaming Client Status: Operation timed out.");
            ReportBridgeError(bridge,
                $"Creating the streaming client for {bridge.DisplayName} ({bridgeIp}) timed out after 25 seconds. Check that the bridge is powered on and reachable.");
            return null;
        }
        catch (Exception e)
        {
            bridge.Post(b => b.StreamingClientStatus = $"Streaming Client Status: Error - {e.Message}");
            ReportBridgeError(bridge,
                $"Could not create the streaming client for {bridge.DisplayName} ({bridgeIp}): {e.GetType().Name}: {e.Message} Check bridge registration and connection settings.");
            return null;
        }
    }

    private void SendRequest(LightingCommand commandId, byte parameter)
    {
        var sessions = _sessions;
        if (sessions.Length == 0 || !sessions.Any(s => s.EntertainmentActive))
        {
            return;
        }

        switch (commandId)
        {
            case LightingCommand.StrobeSlow:
            case LightingCommand.StrobeMedium:
            case LightingCommand.StrobeFast:
            case LightingCommand.StrobeFastest:
                HandleStrobeCommand(commandId);
                return;

            case LightingCommand.StrobeOff:
                StopStrobe();
                return;
        }

        lock (_ledStateLock)
        {
            // Each Stage Kit colour command only describes ITS colour. Remember the latest mask per colour
            // instead of overwriting the whole rig, so parallel patterns (e.g. red + yellow + blue in Sweep)
            // stay visible together.
            switch (commandId)
            {
                case LightingCommand.BlueLeds:
                    _blueMask = parameter;
                    break;

                case LightingCommand.GreenLeds:
                    _greenMask = parameter;
                    break;

                case LightingCommand.YellowLeds:
                    _yellowMask = parameter;
                    break;

                case LightingCommand.RedLeds:
                    _redMask = parameter;
                    break;

                case LightingCommand.DisableAll:
                    StopStrobe();
                    _blueMask = _greenMask = _yellowMask = _redMask = 0;
                    break;

                default:
                    return;
            }

            RenderLeds();
        }
    }

    private readonly object _ledStateLock = new();
    private byte _blueMask;
    private byte _greenMask;
    private byte _yellowMask;
    private byte _redMask;
    private bool _strobeRunning;
    private volatile bool _testStrobeActive;
    private int _testStrobeRunning;

    /// <summary>
    /// Flashes the strobe lamps (or all lamps if none are assigned) on every streaming bridge for 3 seconds
    /// at a fixed 120 BPM, independent of the game and of the strobe mode setting.
    /// </summary>
    public async Task TestStrobeAsync(MainWindowViewModel viewModel)
    {
        if (_sessions.Length == 0)
        {
            viewModel.SetHueLampStatus("Strobe test: no bridge is streaming. Turn Hue on and wait for 'Streaming is active'.");
            return;
        }

        if (Interlocked.Exchange(ref _testStrobeRunning, 1) == 1)
        {
            return;
        }

        try
        {
            viewModel.SetHueLampStatus(HasDedicatedStrobeLamps()
                ? "Strobe test: flashing the strobe lamps for 3 seconds..."
                : "Strobe test: no lamp is set to 'Strobe', flashing all lamps for 3 seconds...");

            _testStrobeActive = true;
            lock (_ledStateLock)
            {
                _strobeRunning = true;
            }

            _manualStrobeFlasher.Start(LightingCommand.StrobeSlow, 120f, SetManualStrobeStateAsync);
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
        finally
        {
            _testStrobeActive = false;
            StopStrobe();
            Interlocked.Exchange(ref _testStrobeRunning, 0);
            viewModel.SetHueLampStatus("Strobe test: done.");
        }
    }

    private sealed class LampSettingsSnapshot
    {
        public static readonly LampSettingsSnapshot Empty =
            new(new Dictionary<(string, int), string>(), new Dictionary<string, int>(),
                new Dictionary<string, IReadOnlyList<HueExtraLightSetting>>(), HueColorHelper.DefaultStrobeIdleColor, 0);

        public LampSettingsSnapshot(
            IReadOnlyDictionary<(string BridgeId, int ChannelId), string> roles,
            IReadOnlyDictionary<string, int> bridgeOrder,
            IReadOnlyDictionary<string, IReadOnlyList<HueExtraLightSetting>> extraLights,
            string idleColor,
            double idleBrightness)
        {
            Roles = roles;
            BridgeOrder = bridgeOrder;
            ExtraLights = extraLights;
            IdleColor = idleColor;
            IdleBrightness = idleBrightness;
        }

        public IReadOnlyDictionary<(string BridgeId, int ChannelId), string> Roles { get; }
        public IReadOnlyDictionary<string, int> BridgeOrder { get; }
        public IReadOnlyDictionary<string, IReadOnlyList<HueExtraLightSetting>> ExtraLights { get; }

        public IReadOnlyList<HueExtraLightSetting> ExtraLightsFor(string bridgeId)
        {
            return ExtraLights.TryGetValue(bridgeId, out var lights) ? lights : Array.Empty<HueExtraLightSetting>();
        }
        public string IdleColor { get; }
        public double IdleBrightness { get; }

        public string RoleFor(string bridgeId, int channelId)
        {
            return Roles.TryGetValue((bridgeId, channelId), out var role) ? role : HueLampRoles.Auto;
        }

        public int OrderOf(string bridgeId)
        {
            return BridgeOrder.TryGetValue(bridgeId, out var order) ? order : int.MaxValue;
        }
    }

    private volatile LampSettingsSnapshot _lampSettings = LampSettingsSnapshot.Empty;

    /// <summary>
    /// Receives lamp roles (per bridge, in display order) and the strobe idle state from the UI.
    /// Safe to call at any time, also while streaming.
    /// </summary>
    public void ApplyLampSettings(IReadOnlyList<HueBridgeLampSettings> bridges, string idleColorHex, double idleBrightness)
    {
        var roles = new Dictionary<(string, int), string>();
        var order = new Dictionary<string, int>();
        var extraLights = new Dictionary<string, IReadOnlyList<HueExtraLightSetting>>();
        for (var i = 0; i < bridges.Count; i++)
        {
            order.TryAdd(bridges[i].BridgeId, i);
            extraLights.TryAdd(bridges[i].BridgeId, bridges[i].ExtraLights.ToList());
            foreach (var assignment in bridges[i].Assignments)
            {
                roles.TryAdd((bridges[i].BridgeId, assignment.ChannelId), HueLampRoles.Normalize(assignment.Role));
            }
        }

        _lampSettings = new LampSettingsSnapshot(
            roles,
            order,
            extraLights,
            HueColorHelper.NormalizeHex(idleColorHex) ?? HueColorHelper.DefaultStrobeIdleColor,
            Math.Clamp(idleBrightness, 0, 1));

        lock (_ledStateLock)
        {
            if (HasDedicatedStrobeLamps())
            {
                // With dedicated strobe lamps the "flash everything" layer must not cover the pattern lamps.
                foreach (var session in _sessions)
                {
                    session.EffectLayer?.SetState(CancellationToken.None, new RGBColor("000000"), 0);
                }
            }

            RenderLeds();
            if (!_strobeRunning)
            {
                ApplyStrobeIdle();
            }
        }
    }

    /// <summary>All lights of all streaming bridges, in bridge display order, then channel order.</summary>
    private IEnumerable<(BridgeSession Session, EntertainmentLight Light)> AllLights()
    {
        var settings = _lampSettings;
        return _sessions
            .Where(s => s.BaseLayer != null)
            .OrderBy(s => settings.OrderOf(s.BridgeId))
            .SelectMany(s => s.BaseLayer!.OrderBy(l => l.Id).Select(l => (s, l)));
    }

    private bool HasDedicatedStrobeLamps()
    {
        var settings = _lampSettings;
        return AllLights().Any(x => HueLampRoles.FlashesOnStrobe(settings.RoleFor(x.Session.BridgeId, x.Light.Id)));
    }

    /// <summary>
    /// Renders the Stage Kit LED state onto all pattern lamps of all bridges.
    /// "Auto" lamps share the 8 positions (folded in bridge order, then channel order, e.g. 4 lamps: 1+5, 2+6, 3+7, 4+8),
    /// "Light N" / "Lights N+M" lamps show exactly those positions, strobe and off lamps are skipped here.
    /// "Strobe+Auto" lamps take part like Auto lamps, but are left to the flasher while a strobe runs.
    /// Must be called while holding _ledStateLock.
    /// </summary>
    private void RenderLeds()
    {
        if (_safeLightActive)
        {
            ApplySafeLight();
            return;
        }

        RenderEntertainmentLights();
        RenderExtraLights();
    }

    private readonly object _safetySubscriptionLock = new();
    private Safety.LightingSafetyController? _safetyController;
    private volatile bool _safeLightActive;
    private volatile string _blackoutMode = HueBlackoutModes.LightsOff;
    private volatile bool _shuttingDown;

    /// <summary>
    /// Called when YALCY closes, before the shutdown blackout. With the warm-white option the lights turn warm
    /// white instead of dark, and stay that way until the bridge takes over again after the stream ends
    /// (like closing the Hue app's own sync).
    /// </summary>
    public void PrepareForShutdown()
    {
        _shuttingDown = true;
        UpdateSafeLight(_safetyController?.State);
    }

    /// <summary>Gives the bridge time to receive the warm-white state before the stream is closed.</summary>
    private async Task FinishShutdownLightAsync()
    {
        var sessions = _sessions;
        var waits = sessions
            .Where(s => s.ExtraLights != null)
            .Select(s => s.ExtraLights!.WaitUntilSentAsync(TimeSpan.FromSeconds(2)))
            .ToList();
        // Entertainment frames go out every 50 ms; a few frames make sure the last state arrived.
        waits.Add(Task.Delay(250));
        await Task.WhenAll(waits);
    }

    /// <summary>What Hue lights do during the automatic safety blackout. Applies right away if one is active.</summary>
    public string BlackoutMode
    {
        get => _blackoutMode;
        set
        {
            _blackoutMode = HueBlackoutModes.Normalize(value);
            UpdateSafeLight(_safetyController?.State);
        }
    }

    private void SubscribeSafety(MainWindowViewModel mainViewModel)
    {
        lock (_safetySubscriptionLock)
        {
            var controller = mainViewModel.SafetyController;
            if (controller == null || ReferenceEquals(controller, _safetyController))
            {
                return;
            }

            if (_safetyController != null)
            {
                _safetyController.StateChanged -= OnSafetyStateChanged;
            }

            _safetyController = controller;
            controller.StateChanged += OnSafetyStateChanged;
        }

        UpdateSafeLight(mainViewModel.SafetyController.State);
    }

    /// <summary>
    /// The automatic blackout (YARG stopped or timed out) can show warm white instead of darkness, so a room
    /// lit only by Hue never goes dark when something breaks. The manual BLACKOUT button always means dark.
    /// </summary>
    private void OnSafetyStateChanged(Safety.LightingSafetyState state) => UpdateSafeLight(state);

    private void UpdateSafeLight(Safety.LightingSafetyState? state)
    {
        var active = _blackoutMode == HueBlackoutModes.WarmWhite &&
                     (state == Safety.LightingSafetyState.TimedOut || _shuttingDown);
        lock (_ledStateLock)
        {
            if (_safeLightActive == active)
            {
                if (active)
                {
                    ApplySafeLight();
                }

                return;
            }

            _safeLightActive = active;
            if (active)
            {
                AppLog.Write(LogLevel.Information, "Hue", "Safety blackout: Hue lights switched to warm white 50%.");
                ApplySafeLight();
            }
            else
            {
                // Back to the show (or to dark for a manual blackout).
                foreach (var session in _sessions)
                {
                    session.EffectLayer?.SetState(CancellationToken.None, new RGBColor("000000"), 0);
                }

                RenderLeds();
                if (!_strobeRunning)
                {
                    ApplyStrobeIdle();
                }
            }
        }
    }

    /// <summary>Every Hue light (entertainment lamps and other lights) warm white at 50%. Must hold _ledStateLock.</summary>
    private void ApplySafeLight()
    {
        var color = new RGBColor(HueBlackoutModes.WarmWhiteHex);
        var (r, g, b) = (Convert.ToByte(HueBlackoutModes.WarmWhiteHex[..2], 16),
            Convert.ToByte(HueBlackoutModes.WarmWhiteHex.Substring(2, 2), 16),
            Convert.ToByte(HueBlackoutModes.WarmWhiteHex.Substring(4, 2), 16));
        var brightness = (byte)Math.Round(HueBlackoutModes.WarmWhiteBrightness * 100);
        var settings = _lampSettings;

        foreach (var session in _sessions)
        {
            session.EffectLayer?.SetState(CancellationToken.None, new RGBColor("000000"), 0);
            session.BaseLayer?.SetState(CancellationToken.None, color, HueBlackoutModes.WarmWhiteBrightness);

            var sender = session.ExtraLights;
            if (sender == null)
            {
                continue;
            }

            var controlled = new List<Guid>();
            foreach (var light in settings.ExtraLightsFor(session.BridgeId))
            {
                if (!Guid.TryParse(light.LightId, out var lightId) || light.Role == HueExtraLightRoles.Off)
                {
                    continue;
                }

                controlled.Add(lightId);
                sender.SetDesired(lightId, light.SupportsColor, true, r, g, b, brightness: brightness);
            }

            sender.Retain(controlled);
        }
    }

    /// <summary>
    /// Hands the Stage Kit state to the lights outside the entertainment area. They show the blend of the colours
    /// at their positions; the throttled sender delivers it. Strobes are not shown on these lights.
    /// Must be called while holding _ledStateLock.
    /// </summary>
    private void RenderExtraLights()
    {
        var settings = _lampSettings;
        foreach (var session in _sessions)
        {
            var sender = session.ExtraLights;
            if (sender == null)
            {
                continue;
            }

            var controlled = new List<Guid>();
            foreach (var light in settings.ExtraLightsFor(session.BridgeId))
            {
                if (!Guid.TryParse(light.LightId, out var lightId))
                {
                    continue;
                }

                if (HueEffectRoles.IsEffect(light.Role))
                {
                    // Coloured by the effect loop, not by the show.
                    controlled.Add(lightId);
                    continue;
                }

                if (!HueExtraLightRoles.TryGetPositions(light.Role, out var positions))
                {
                    continue;
                }

                controlled.Add(lightId);
                var (r, g, b, isActive) = LightingColorBlender.BlendPod(
                    (_blueMask & positions) != 0,
                    (_redMask & positions) != 0,
                    (_greenMask & positions) != 0,
                    (_yellowMask & positions) != 0);
                sender.SetDesired(lightId, light.SupportsColor, isActive, r, g, b);
            }

            sender.Retain(controlled);
        }
    }

    private void RenderEntertainmentLights()
    {
        var settings = _lampSettings;
        var lights = AllLights().ToList();
        if (lights.Count == 0)
        {
            return;
        }

        var autoCount = lights.Count(x => HueLampRoles.SharesAutoPositions(settings.RoleFor(x.Session.BridgeId, x.Light.Id)));
        var autoIndex = 0;

        foreach (var (session, light) in lights)
        {
            var role = settings.RoleFor(session.BridgeId, light.Id);
            if (role == HueLampRoles.Strobe)
            {
                continue;
            }

            if (role == HueLampRoles.Off)
            {
                light.SetState(CancellationToken.None, new RGBColor("000000"), 0);
                continue;
            }

            byte positions;
            if (!HueLampRoles.TryGetFixedPositions(role, out positions))
            {
                positions = 0;
                if (autoCount <= 8)
                {
                    for (var position = autoIndex; position < 8; position += autoCount)
                    {
                        positions |= (byte)(1 << position);
                    }
                }
                else
                {
                    positions = (byte)(1 << (autoIndex % 8));
                }

                autoIndex++;
            }

            // The strobe owns this lamp until it stops; StopStrobe re-renders the pattern.
            if (role == HueLampRoles.StrobeAuto && _strobeRunning)
            {
                continue;
            }

            var (r, g, b, isActive) = LightingColorBlender.BlendPod(
                (_blueMask & positions) != 0,
                (_redMask & positions) != 0,
                (_greenMask & positions) != 0,
                (_yellowMask & positions) != 0);

            light.SetState(CancellationToken.None, new RGBColor($"{r:X2}{g:X2}{b:X2}"), isActive ? 1 : 0);
        }
    }

    /// <summary>
    /// Puts dedicated strobe lamps into their idle colour/brightness. Strobe+Auto lamps have no idle state;
    /// they go back to the pattern via RenderLeds. Must hold _ledStateLock.
    /// </summary>
    private void ApplyStrobeIdle()
    {
        if (_safeLightActive)
        {
            return;
        }

        var settings = _lampSettings;
        foreach (var (session, light) in AllLights())
        {
            if (settings.RoleFor(session.BridgeId, light.Id) == HueLampRoles.Strobe)
            {
                light.SetState(CancellationToken.None, new RGBColor(settings.IdleColor), settings.IdleBrightness);
            }
        }
    }

    private void HandleStrobeCommand(LightingCommand commandId)
    {
        // Dedicated strobe lamps always flash. Without them, only flash everything in "Manual flash" mode.
        if (!HasDedicatedStrobeLamps() && _mainViewModel?.HueStrobeMode != StrobeOutputModes.ManualFlash)
        {
            StopStrobe();
            return;
        }

        lock (_ledStateLock)
        {
            _strobeRunning = true;
        }

        _manualStrobeFlasher.Start(commandId, UdpIntake.BeatsPerMinute.Value, SetManualStrobeStateAsync);
    }

    private void StopStrobe()
    {
        _manualStrobeFlasher.Stop(SetManualStrobeStateAsync);
        lock (_ledStateLock)
        {
            _strobeRunning = false;
            ApplyStrobeIdle();
            // Strobe+Auto lamps return to the current pattern.
            RenderLeds();
        }
    }

    private Task SetManualStrobeStateAsync(bool isOn, CancellationToken cancellationToken)
    {
        // A flash step that races with Stop() must not leave the lamps on.
        if (isOn && cancellationToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        // The safety blackout (no data from YARG) would swallow the test flashes, so the test bypasses it.
        if (LightingOutput.IsOutputSuppressed && !_testStrobeActive)
        {
            isOn = false;
        }

        var color = new RGBColor(isOn ? "FFFFFF" : "000000");
        var brightness = isOn ? 1 : 0;

        lock (_ledStateLock)
        {
            // During the warm-white safety light only the strobe test may flash.
            if (_safeLightActive && !_testStrobeActive)
            {
                ApplySafeLight();
                return Task.CompletedTask;
            }

            if (HasDedicatedStrobeLamps())
            {
                var settings = _lampSettings;
                foreach (var (session, light) in AllLights())
                {
                    if (HueLampRoles.FlashesOnStrobe(settings.RoleFor(session.BridgeId, light.Id)))
                    {
                        light.SetState(CancellationToken.None, color, brightness);
                    }
                }

                return Task.CompletedTask;
            }

            foreach (var session in _sessions)
            {
                var layer = session.EffectLayer ?? session.BaseLayer;
                layer?.SetState(CancellationToken.None, color, brightness);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Picks the entertainment area by its saved id. Without a saved choice, falls back to the area named "YARG"
    /// (what YALCY always used before areas could be chosen).
    /// </summary>
    private static EntertainmentConfiguration? ResolveArea(IEnumerable<EntertainmentConfiguration> areas, string? areaId)
    {
        if (!string.IsNullOrWhiteSpace(areaId))
        {
            return areas.FirstOrDefault(a => string.Equals(a.Id.ToString(), areaId, StringComparison.OrdinalIgnoreCase));
        }

        return areas.FirstOrDefault(a => string.Equals(a.Metadata?.Name, "yarg", StringComparison.OrdinalIgnoreCase));
    }

    private static string DescribeWantedArea(HueBridgeViewModel bridge)
    {
        var selected = bridge.SelectedEntertainmentArea;
        return selected != null ? $"the entertainment area '{selected.Name}'" : "an entertainment area named 'YARG'";
    }

    /// <summary>Lists the entertainment areas of one bridge for the area picker. Does not need streaming.</summary>
    public async Task LoadEntertainmentAreasAsync(HueBridgeViewModel bridge)
    {
        var ip = bridge.Ip?.Trim();
        if (string.IsNullOrWhiteSpace(ip) || !bridge.IsRegistered)
        {
            bridge.Post(b => b.AreaStatus = "Area: register with the bridge first (IP + link button).");
            return;
        }

        try
        {
            bridge.Post(b => b.AreaStatus = "Area: reading entertainment areas from the bridge...");
            var api = new LocalHueApi(ip, bridge.Username);
            var configurations = await api.GetEntertainmentConfigurationsAsync();
            var areas = configurations.Data
                .Select(c => new HueEntertainmentAreaOption(c.Id.ToString(), c.Metadata?.Name ?? string.Empty, c.Channels?.Count))
                .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            bridge.SetEntertainmentAreas(areas);
        }
        catch (Exception ex)
        {
            bridge.Post(b => b.AreaStatus = $"Area: could not read areas: {ex.Message}");
        }
    }

    /// <summary>
    /// Lists the lights of one bridge that are not in its chosen entertainment area, so they can follow the
    /// show through the normal API. Lights in another entertainment area start as "Off" (they probably belong
    /// to a TV or sync setup); all others start as "All colours".
    /// </summary>
    public async Task DiscoverExtraLightsAsync(HueBridgeViewModel bridge)
    {
        var ip = bridge.Ip?.Trim();
        if (string.IsNullOrWhiteSpace(ip) || !bridge.IsRegistered)
        {
            bridge.Post(b => b.ExtraLightStatus = "Other lights: register with the bridge first (IP + link button).");
            return;
        }

        try
        {
            bridge.Post(b => b.ExtraLightStatus = "Other lights: reading lights from the bridge...");
            var api = new LocalHueApi(ip, bridge.Username);
            var areas = (await api.GetEntertainmentConfigurationsAsync()).Data;
            var chosen = ResolveArea(areas, bridge.EntertainmentAreaId);
            var inChosenArea = (chosen?.LightServices ?? new List<ResourceIdentifier>()).Select(r => r.Rid).ToHashSet();
            var inOtherAreas = areas
                .Where(a => a != chosen)
                .SelectMany(a => a.LightServices ?? new List<ResourceIdentifier>())
                .Select(r => r.Rid)
                .ToHashSet();

            var lights = (await api.GetLightsAsync()).Data
                .Where(l => !inChosenArea.Contains(l.Id))
                .OrderBy(l => l.Metadata?.Name ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                .Select(l => new HueExtraLightSetting
                {
                    LightId = l.Id.ToString(),
                    Name = l.Metadata?.Name ?? string.Empty,
                    SupportsColor = l.Color != null,
                    Role = inOtherAreas.Contains(l.Id) ? HueExtraLightRoles.Off : HueExtraLightRoles.AllColours
                })
                .ToList();

            bridge.SetExtraLights(lights);
        }
        catch (Exception ex)
        {
            bridge.Post(b => b.ExtraLightStatus = $"Other lights: could not read lights: {ex.Message}");
        }
    }

    /// <summary>
    /// Reads the channels of the chosen entertainment area of one bridge and resolves a readable name per channel
    /// (entertainment service -> owning device -> device name). Does not need streaming to be active.
    /// </summary>
    public async Task DiscoverLampsAsync(HueBridgeViewModel bridge, MainWindowViewModel viewModel)
    {
        _mainViewModel ??= viewModel;

        var ip = bridge.Ip?.Trim();
        var username = bridge.Username;
        if (string.IsNullOrWhiteSpace(ip) || string.IsNullOrWhiteSpace(username))
        {
            bridge.Post(b => b.LampStatus = "Lamps: register with the bridge first (IP + link button).");
            return;
        }

        try
        {
            bridge.Post(b => b.LampStatus = "Lamps: reading entertainment areas from the bridge...");
            var api = new LocalHueApi(ip, username);

            var configurations = await api.GetEntertainmentConfigurationsAsync();
            var area = ResolveArea(configurations.Data, bridge.EntertainmentAreaId);

            if (area == null)
            {
                var missing = DescribeWantedArea(bridge);
                bridge.Post(b => b.LampStatus = $"Lamps: {missing} not found. Choose an area with \"Refresh areas\" or create one in the Hue app.");
                return;
            }

            var services = (await api.GetEntertainmentServicesAsync()).Data;
            var devices = (await api.GetDevicesAsync()).Data;

            var deviceNames = devices.ToDictionary(d => d.Id, d => d.Metadata?.Name ?? "Unknown device");
            var serviceToDeviceName = services.ToDictionary(
                s => s.Id,
                s => s.Owner != null && deviceNames.TryGetValue(s.Owner.Rid, out var name) ? name : "Unknown device");

            var channelNames = area.Channels
                .OrderBy(c => c.ChannelId)
                .Select(c => new
                {
                    Channel = c,
                    Name = string.Join(" + ", c.Members
                        .Select(m => m.Service != null && serviceToDeviceName.TryGetValue(m.Service.Rid, out var n)
                            ? n
                            : "Unknown device")
                        .Distinct())
                })
                .ToList();

            // Gradient strips and similar devices expose several channels; number their segments.
            var lamps = new List<HueLampModel>();
            foreach (var group in channelNames.GroupBy(c => c.Name))
            {
                var segments = group.ToList();
                for (var i = 0; i < segments.Count; i++)
                {
                    var name = segments.Count > 1 ? $"{segments[i].Name} (segment {i + 1})" : segments[i].Name;
                    var position = segments[i].Channel.Position;
                    lamps.Add(new HueLampModel(segments[i].Channel.ChannelId, name, position.X, position.Y));
                }
            }

            bridge.SetLamps(lamps);
        }
        catch (Exception ex)
        {
            bridge.Post(b => b.LampStatus = $"Lamps: discovery failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Looks for Hue bridges on the local network. Tries mDNS and SSDP first (a few seconds);
    /// only if neither finds anything, probes every address of the local subnet (slower).
    /// Never asks the Philips cloud discovery service.
    /// </summary>
    public async Task<IReadOnlyList<LocatedBridge>> ScanBridgesAsync(Action<string>? progress = null)
    {
        var found = new Dictionary<string, LocatedBridge>(StringComparer.OrdinalIgnoreCase);

        void Collect(IEnumerable<LocatedBridge>? bridges)
        {
            foreach (var bridge in bridges ?? Enumerable.Empty<LocatedBridge>())
            {
                if (!string.IsNullOrWhiteSpace(bridge?.IpAddress))
                {
                    found.TryAdd(bridge.IpAddress.Trim(), bridge);
                }
            }
        }

        async Task<IEnumerable<LocatedBridge>?> Locate(IBridgeLocator locator, TimeSpan timeout, string name)
        {
            try
            {
                return await locator.LocateBridgesAsync(timeout);
            }
            catch (Exception ex)
            {
                AppLog.Write(LogLevel.Warning, "Hue", $"Bridge scan via {name} failed: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        progress?.Invoke("Scanning: asking the network for Hue bridges (mDNS / SSDP)...");
        var fast = await Task.WhenAll(
            Locate(new MdnsBridgeLocator(), TimeSpan.FromSeconds(5), "mDNS"),
            Locate(new SsdpBridgeLocator(), TimeSpan.FromSeconds(5), "SSDP"));
        foreach (var result in fast)
        {
            Collect(result);
        }

        if (found.Count == 0)
        {
            progress?.Invoke("Scanning: no quick answer, probing every address on the local network (up to 30 seconds)...");
            Collect(await Locate(new LocalNetworkScanBridgeLocator(), TimeSpan.FromSeconds(30), "network scan"));
        }

        AppLog.Write(LogLevel.Information, "Hue", $"Bridge scan found {found.Count} bridge(s).");
        return found.Values.OrderBy(b => b.IpAddress).ToList();
    }

    public void Dispose()
    {
        _manualStrobeFlasher.Stop(SetManualStrobeStateAsync);
        UnsubscribeCommands();
        StopAllSessions();
        _sessionGate.Dispose();
    }
}
