using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using ReactiveUI;
using YALCY.Integrations.Hue;

namespace YALCY.ViewModels;

public partial class MainWindowViewModel
{
    private string _hueMessage = string.Empty;

    /// <summary>All configured Hue bridges. Each one streams its own "YARG" entertainment area.</summary>
    public ObservableCollection<HueBridgeViewModel> HueBridges { get; } = new();

    public ICommand AddHueBridgeCommand { get; private set; } = null!;

    /// <summary>Pairs the first bridge that is not paired yet (used by the empty-state and setup shortcuts).</summary>
    public ICommand RegisterHueBridgeCommand { get; set; } = null!;

    public string HueMessage
    {
        get => _hueMessage;
        set => this.RaiseAndSetIfChanged(ref _hueMessage, value);
    }

    private string _hueScanStatus = string.Empty;

    /// <summary>Bridges found by the last network scan.</summary>
    public ObservableCollection<HueDiscoveredBridgeViewModel> HueDiscoveredBridges { get; } = new();

    public ICommand ScanHueBridgesCommand { get; private set; } = null!;

    public string HueScanStatus
    {
        get => _hueScanStatus;
        set => this.RaiseAndSetIfChanged(ref _hueScanStatus, value);
    }

    private async Task ScanHueBridgesAsync()
    {
        HueDiscoveredBridges.Clear();
        var found = await HueTalker.ScanBridgesAsync(status => RunOnUiThread(() => HueScanStatus = status));

        RunOnUiThread(() =>
        {
            HueDiscoveredBridges.Clear();
            foreach (var bridge in found)
            {
                HueDiscoveredBridges.Add(new HueDiscoveredBridgeViewModel(this, bridge.IpAddress.Trim(), bridge.BridgeId));
            }

            RefreshDiscoveredHueBridges();
            HueScanStatus = found.Count switch
            {
                0 => "Scan: no Hue bridge found. Check that the bridge is powered on and on the same network as this PC, or enter its IP manually.",
                1 => "Scan: found 1 bridge.",
                _ => $"Scan: found {found.Count} bridges."
            };
        });
    }

    /// <summary>Adds a scanned bridge, reusing an empty bridge card if there is one.</summary>
    internal void AddDiscoveredHueBridge(HueDiscoveredBridgeViewModel discovered)
    {
        if (IsHueBridgeIpAdded(discovered.Ip))
        {
            RefreshDiscoveredHueBridges();
            return;
        }

        var bridge = HueBridges.FirstOrDefault(b => string.IsNullOrWhiteSpace(b.Ip) && !b.IsRegistered)
                     ?? AddHueBridge();
        bridge.Ip = discovered.Ip;
        bridge.RegisterStatus = "Registering Status: Found by scan. Press the bridge link button, then Register.";
        RefreshDiscoveredHueBridges();
        SaveSettingsNow();
    }

    private bool IsHueBridgeIpAdded(string ip)
    {
        return HueBridges.Any(b => string.Equals(b.Ip?.Trim(), ip, System.StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshDiscoveredHueBridges()
    {
        foreach (var discovered in HueDiscoveredBridges)
        {
            discovered.IsAdded = IsHueBridgeIpAdded(discovered.Ip);
        }
    }

    private void FeedInHueSettings()
    {
        HueBridges.Clear();
        foreach (var setting in SettingsManager.HueBridges)
        {
            HueBridges.Add(new HueBridgeViewModel(this, setting.Clone()));
        }
    }

    private void InitializeHueBridgeCommands()
    {
        AddHueBridgeCommand = ReactiveCommand.Create(AddHueBridge);
        ScanHueBridgesCommand = ReactiveCommand.CreateFromTask(ScanHueBridgesAsync);
        RegisterHueBridgeCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            if (HueBridges.Count == 0)
            {
                AddHueBridge();
                HueMessage = "Enter the IP address of your bridge, press its link button, then press Register.";
                return;
            }

            var bridge = HueBridges.FirstOrDefault(b => !b.IsRegistered) ?? HueBridges[0];
            await HueTalker.RegisterHueBridgeAsync(bridge, this);
        });
    }

    public HueBridgeViewModel AddHueBridge()
    {
        var bridge = new HueBridgeViewModel(this, new HueBridgeSetting
        {
            Name = $"Bridge {HueBridges.Count + 1}",
            Enabled = true
        });
        HueBridges.Add(bridge);
        OnHueBridgeChanged(saveNow: false);
        return bridge;
    }

    internal async Task RemoveHueBridgeAsync(HueBridgeViewModel bridge)
    {
        if (!HueBridges.Remove(bridge))
        {
            return;
        }

        await HueTalker.StopBridgeAsync(bridge.Id);
        OnHueBridgeChanged(saveNow: true);
    }

    public IReadOnlyList<HueBridgeSetting> GetHueBridgeSettings()
    {
        return HueBridges.Select(b => b.ToSetting()).ToList();
    }

    /// <summary>
    /// Called by a bridge after anything persisted changed. Lamp roles and pairing save right away,
    /// so they survive a crash; typing an IP or name only marks the settings as unsaved.
    /// </summary>
    internal void OnHueBridgeChanged(bool saveNow)
    {
        PushHueLampSettings();
        RefreshDiscoveredHueBridges();
        if (saveNow)
        {
            SaveSettingsNow();
        }
        else
        {
            RefreshSettingsSaveStatus();
        }
    }
}
