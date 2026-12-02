using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HueApi;
using HueApi.ColorConverters;
using HueApi.ColorConverters.Original.Extensions;
using HueApi.Models.Requests;
using YALCY.Diagnostics;

namespace YALCY.Integrations.Hue;

/// <summary>
/// Drives the lights of one bridge that are not in the entertainment area through the normal API.
/// The bridge only accepts a handful of light commands per second, so this sends at most one command
/// every <see cref="Interval"/>, only for lights whose colour changed, oldest change first.
/// Intermediate states a light missed are skipped; it always jumps to the latest colour.
/// </summary>
internal sealed class HueExtraLightSender
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(125);

    private readonly record struct LightState(bool On, byte R, byte G, byte B, byte Brightness);

    private sealed class LightEntry
    {
        public LightState Desired;
        public LightState? Sent;
        public bool SupportsColor;
        public bool Smooth;
        public long ChangedAt;
        public bool ErrorLogged;
    }

    private readonly LocalHueApi _api;
    private readonly string _bridgeName;
    private readonly object _lock = new();
    private readonly Dictionary<Guid, LightEntry> _lights = new();

    public HueExtraLightSender(LocalHueApi api, string bridgeName)
    {
        _api = api;
        _bridgeName = bridgeName;
    }

    public void Start(CancellationToken cancellationToken)
    {
        _ = Task.Run(() => RunAsync(cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Sets the colour a light should show. Cheap; the send happens on the sender loop.
    /// Smooth lights (colour effects) fade to each new colour over roughly the time until their next update,
    /// so a rotation looks continuous; show lights switch instantly.
    /// </summary>
    public void SetDesired(Guid lightId, bool supportsColor, bool on, byte r, byte g, byte b, bool smooth = false, byte brightness = 100)
    {
        var state = on ? new LightState(true, r, g, b, Math.Min(brightness, (byte)100)) : new LightState(false, 0, 0, 0, 0);
        lock (_lock)
        {
            if (!_lights.TryGetValue(lightId, out var entry))
            {
                entry = new LightEntry { Desired = state, SupportsColor = supportsColor, Smooth = smooth, ChangedAt = Stopwatch.GetTimestamp() };
                _lights[lightId] = entry;
                return;
            }

            entry.SupportsColor = supportsColor;
            entry.Smooth = smooth;
            if (entry.Desired != state)
            {
                // Keep the age of an unsent change, so a light that changes often can't starve the others.
                if (entry.Sent == entry.Desired)
                {
                    entry.ChangedAt = Stopwatch.GetTimestamp();
                }

                entry.Desired = state;
            }
        }
    }

    /// <summary>Waits until every light got its latest colour, or the timeout passes.</summary>
    public async Task WaitUntilSentAsync(TimeSpan timeout)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            lock (_lock)
            {
                if (_lights.Values.All(entry => entry.Sent == entry.Desired))
                {
                    return;
                }
            }

            await Task.Delay(50);
        }
    }

    /// <summary>Stops controlling lights that are no longer configured (removed or set to Off).</summary>
    public void Retain(IReadOnlyCollection<Guid> lightIds)
    {
        lock (_lock)
        {
            foreach (var id in _lights.Keys.Where(id => !lightIds.Contains(id)).ToList())
            {
                _lights.Remove(id);
            }
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Guid lightId;
                LightState state;
                bool supportsColor;
                var fade = TimeSpan.Zero;
                lock (_lock)
                {
                    var next = _lights
                        .Where(pair => pair.Value.Sent != pair.Value.Desired)
                        .OrderBy(pair => pair.Value.ChangedAt)
                        .FirstOrDefault();

                    if (next.Value == null)
                    {
                        lightId = Guid.Empty;
                        state = default;
                        supportsColor = false;
                    }
                    else
                    {
                        lightId = next.Key;
                        state = next.Value.Desired;
                        supportsColor = next.Value.SupportsColor;
                        if (next.Value.Smooth)
                        {
                            // Every waiting light gets one command per round, so that is roughly when this one is next.
                            var waiting = _lights.Count(pair => pair.Value.Sent != pair.Value.Desired);
                            fade = TimeSpan.FromMilliseconds(Math.Clamp(Interval.TotalMilliseconds * waiting, 250, 3000));
                        }
                    }
                }

                if (lightId != Guid.Empty)
                {
                    await SendAsync(lightId, state, supportsColor, fade);
                }

                await Task.Delay(Interval, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Hue or this bridge was switched off.
        }
    }

    private async Task SendAsync(Guid lightId, LightState state, bool supportsColor, TimeSpan fade)
    {
        var command = new UpdateLight();
        if (state.On)
        {
            command = command.TurnOn().SetBrightness(Math.Max(1, (int)state.Brightness));
            if (supportsColor)
            {
                command = command.SetColor(new RGBColor($"{state.R:X2}{state.G:X2}{state.B:X2}"), null!);
            }
        }
        else
        {
            command = command.TurnOff();
        }

        command = command.SetDuration((int)fade.TotalMilliseconds);

        try
        {
            await _api.UpdateLightAsync(lightId, command);
        }
        catch (Exception ex)
        {
            var logIt = false;
            lock (_lock)
            {
                if (_lights.TryGetValue(lightId, out var failed) && !failed.ErrorLogged)
                {
                    failed.ErrorLogged = true;
                    logIt = true;
                }
            }

            if (logIt)
            {
                AppLog.Write(LogLevel.Warning, "Hue",
                    $"Could not update light {lightId} on {_bridgeName}: {ex.GetType().Name}: {ex.Message}. It is retried on the next colour change.");
            }
        }

        // Mark as sent even after a failure, so an unreachable light can't use up the whole command budget.
        lock (_lock)
        {
            if (_lights.TryGetValue(lightId, out var entry))
            {
                entry.Sent = state;
                // If it changed again meanwhile (effects change constantly), queue it behind the others.
                entry.ChangedAt = Stopwatch.GetTimestamp();
            }
        }
    }
}
