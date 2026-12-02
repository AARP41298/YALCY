using YALCY.Diagnostics;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using Avalonia.Media;
using Avalonia.Threading;
using ReactiveUI;
using YALCY.Integrations.Hue;

namespace YALCY.ViewModels;

public partial class MainWindowViewModel
{
    private string _hueStrobeIdleColor = HueColorHelper.DefaultStrobeIdleColor;
    private double _hueStrobeIdleBrightness = HueColorHelper.DefaultStrobeIdleBrightness;
    private IBrush _hueStrobeIdlePreview = Brushes.White;
    private string _hueLampStatus = string.Empty;
    private double _hueEffectCycleSeconds = HueEffectRoles.DefaultCycleSeconds;
    private string _hueBlackoutMode = HueBlackoutModes.LightsOff;

    public IReadOnlyList<string> HueBlackoutModeOptions => HueBlackoutModes.AllOptions;

    /// <summary>What Hue lights do when YARG stops sending (automatic safety blackout).</summary>
    public string HueBlackoutMode
    {
        get => _hueBlackoutMode;
        set
        {
            var normalized = HueBlackoutModes.Normalize(value);
            this.RaiseAndSetIfChanged(ref _hueBlackoutMode, normalized);
            if (HueTalker != null)
            {
                HueTalker.BlackoutMode = normalized;
            }
        }
    }

    /// <summary>Seconds per full colour-wheel turn for the Rainbow / Colour cycle effects of other lights.</summary>
    public double HueEffectCycleSeconds
    {
        get => _hueEffectCycleSeconds;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), HueEffectRoles.MinCycleSeconds, HueEffectRoles.MaxCycleSeconds);
            if (Math.Abs(_hueEffectCycleSeconds - clamped) < 0.5)
            {
                return;
            }

            this.RaiseAndSetIfChanged(ref _hueEffectCycleSeconds, clamped);
            if (HueTalker != null)
            {
                HueTalker.EffectCycleSeconds = clamped;
            }
        }
    }

    public ICommand TestHueStrobeCommand { get; set; } = null!;

    /// <summary>Strobe test feedback (the strobe test covers all bridges).</summary>
    public string HueLampStatus
    {
        get => _hueLampStatus;
        set => this.RaiseAndSetIfChanged(ref _hueLampStatus, value);
    }

    /// <summary>Colour of dedicated strobe lamps while no strobe is running (hex, e.g. FFFFFF).</summary>
    public string HueStrobeIdleColor
    {
        get => _hueStrobeIdleColor;
        set
        {
            this.RaiseAndSetIfChanged(ref _hueStrobeIdleColor, value);
            var normalized = HueColorHelper.NormalizeHex(value);
            if (normalized == null)
            {
                return;
            }

            HueStrobeIdlePreview = new SolidColorBrush(Color.Parse($"#{normalized}"));
            PushHueLampSettings();
        }
    }

    /// <summary>Brightness (0–100 %) of dedicated strobe lamps while no strobe is running.</summary>
    public double HueStrobeIdleBrightness
    {
        get => _hueStrobeIdleBrightness;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (Math.Abs(_hueStrobeIdleBrightness - clamped) < 0.5)
            {
                return;
            }

            this.RaiseAndSetIfChanged(ref _hueStrobeIdleBrightness, clamped);
            PushHueLampSettings();
        }
    }

    public IBrush HueStrobeIdlePreview
    {
        get => _hueStrobeIdlePreview;
        private set => this.RaiseAndSetIfChanged(ref _hueStrobeIdlePreview, value);
    }

    private void InitializeHueCollections()
    {
        InitializeHueBridgeCommands();
        TestHueStrobeCommand = ReactiveCommand.CreateFromTask(() => HueTalker.TestStrobeAsync(this));

        _hueStrobeIdleColor = HueColorHelper.NormalizeHex(SettingsManager.HueStrobeIdleColor)
                              ?? HueColorHelper.DefaultStrobeIdleColor;
        _hueStrobeIdleBrightness = Math.Clamp(SettingsManager.HueStrobeIdleBrightness, 0, 100);
        _hueStrobeIdlePreview = new SolidColorBrush(Color.Parse($"#{_hueStrobeIdleColor}"));
        _hueEffectCycleSeconds = SettingsManager.HueEffectCycleSeconds;
        HueTalker.EffectCycleSeconds = _hueEffectCycleSeconds;
        _hueBlackoutMode = SettingsManager.HueBlackoutMode;
        HueTalker.BlackoutMode = _hueBlackoutMode;

        PushHueLampSettings();
    }

    public void SetHueLampStatus(string status)
    {
        RunOnUiThread(() => HueLampStatus = status);
    }

    /// <summary>Writes Settings.json right away, so lamp roles survive a crash or a closed console.</summary>
    private void SaveSettingsNow()
    {
        try
        {
            SettingsManager.SaveSettings(this);
        }
        catch (Exception ex)
        {
            AppLog.Write(LogLevel.Error, "Hue", $"Error saving settings: {ex.Message}");
        }
    }

    /// <summary>Hands a thread-safe snapshot of the lamp roles and strobe idle state to the Hue output.</summary>
    private void PushHueLampSettings()
    {
        // HueTalker is created before the settings are fed in, but guard anyway.
        HueTalker?.ApplyLampSettings(
            HueBridges.Select(b => new HueBridgeLampSettings(b.Id, b.GetLampAssignments(), b.GetExtraLights())).ToList(),
            HueColorHelper.NormalizeHex(_hueStrobeIdleColor) ?? HueColorHelper.DefaultStrobeIdleColor,
            _hueStrobeIdleBrightness / 100.0);
    }

    internal static void RunOnUiThread(Action action)
    {
        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                action();
            }
            else
            {
                Dispatcher.UIThread.Post(action);
            }
        }
        catch (InvalidOperationException)
        {
            action();
        }
    }
}

public sealed class HueLampViewModel : ReactiveObject
{
    private static readonly IBrush RowBackgroundBrush = new SolidColorBrush(Color.Parse("#10121A"));
    private static readonly IBrush AlternateRowBackgroundBrush = new SolidColorBrush(Color.Parse("#171B28"));

    private readonly Action? _onAssignmentChanged;
    private string _selectedRole;

    internal HueLampViewModel(HueLampModel lamp, string? role, Action? onAssignmentChanged, bool isAlternateRow)
    {
        ChannelId = lamp.ChannelId;
        Name = string.IsNullOrWhiteSpace(lamp.Name) ? $"Channel {lamp.ChannelId}" : lamp.Name;
        Position = double.IsNaN(lamp.X)
            ? "position unknown"
            : string.Create(CultureInfo.InvariantCulture, $"x {lamp.X:0.00}, y {lamp.Y:0.00}");
        DisplayName = $"#{lamp.ChannelId}  {Name}";
        RowBackground = isAlternateRow ? AlternateRowBackgroundBrush : RowBackgroundBrush;
        _selectedRole = HueLampRoles.Normalize(role);
        _onAssignmentChanged = onAssignmentChanged;
    }

    public int ChannelId { get; }
    public string Name { get; }
    public string Position { get; }
    public string DisplayName { get; }
    public IBrush RowBackground { get; }
    public IReadOnlyList<string> AvailableRoles => HueLampRoles.AllOptions;

    public string SelectedRole
    {
        get => _selectedRole;
        set
        {
            var normalized = HueLampRoles.Normalize(value);
            if (_selectedRole == normalized)
            {
                return;
            }

            this.RaiseAndSetIfChanged(ref _selectedRole, normalized);
            _onAssignmentChanged?.Invoke();
        }
    }
}
