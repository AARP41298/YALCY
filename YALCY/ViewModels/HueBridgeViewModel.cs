using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using ReactiveUI;
using YALCY.Integrations.Hue;

namespace YALCY.ViewModels;

/// <summary>One non-entertainment light in a bridge card, with its role.</summary>
public sealed class HueExtraLightViewModel : ReactiveObject
{
    private readonly Action _onChanged;
    private string _selectedRole;

    internal HueExtraLightViewModel(HueExtraLightSetting setting, Action onChanged, bool isAlternateRow)
    {
        LightId = setting.LightId;
        Name = string.IsNullOrWhiteSpace(setting.Name) ? "Unnamed light" : setting.Name;
        SupportsColor = setting.SupportsColor;
        _selectedRole = HueExtraLightRoles.Normalize(setting.Role);
        _onChanged = onChanged;
    }

    public string LightId { get; }
    public string Name { get; }
    public bool SupportsColor { get; }
    public string Capability => SupportsColor ? "colour" : "white only";
    public IReadOnlyList<string> AvailableRoles => HueExtraLightRoles.AllOptions;

    public string SelectedRole
    {
        get => _selectedRole;
        set
        {
            var normalized = HueExtraLightRoles.Normalize(value);
            if (_selectedRole == normalized)
            {
                return;
            }

            this.RaiseAndSetIfChanged(ref _selectedRole, normalized);
            _onChanged();
        }
    }

    internal HueExtraLightSetting ToSetting()
    {
        return new HueExtraLightSetting
        {
            LightId = LightId,
            Name = Name,
            SupportsColor = SupportsColor,
            Role = _selectedRole
        };
    }
}

/// <summary>A bridge found by the network scan, not necessarily added yet.</summary>
public sealed class HueDiscoveredBridgeViewModel : ReactiveObject
{
    private bool _isAdded;

    internal HueDiscoveredBridgeViewModel(MainWindowViewModel owner, string ip, string? bridgeId)
    {
        Ip = ip;
        BridgeId = string.IsNullOrWhiteSpace(bridgeId) ? "unknown id" : bridgeId.Trim();
        AddCommand = ReactiveCommand.Create(() => owner.AddDiscoveredHueBridge(this));
    }

    public string Ip { get; }
    public string BridgeId { get; }
    public ICommand AddCommand { get; }

    public bool IsAdded
    {
        get => _isAdded;
        set
        {
            this.RaiseAndSetIfChanged(ref _isAdded, value);
            this.RaisePropertyChanged(nameof(CanAdd));
        }
    }

    public bool CanAdd => !_isAdded;
}

/// <summary>
/// One paired Hue bridge in the Hue tab: address, pairing, status lines and the lamps of its "YARG" area.
/// </summary>
public sealed class HueBridgeViewModel : ReactiveObject
{
    private readonly MainWindowViewModel _owner;
    private string _name;
    private string? _ip;
    private string _username;
    private string _streamingClientKey;
    private bool _isEnabled;
    private string _ipStatus = string.Empty;
    private string _registerStatus = "Registering Status: Currently doing nothing.";
    private string _streamingClientStatus = "Streaming Client Status: Currently doing nothing.";
    private string _entertainmentGroupStatus = "Entertainment Group Status: Currently doing nothing.";
    private string _streamingActiveStatus = "Streaming Active Status: Currently doing nothing.";
    private string _lampStatus = "Lamps: press \"Discover lamps\" to read the entertainment area.";
    private string _message = string.Empty;
    private HueEntertainmentAreaOption? _selectedEntertainmentArea;
    private string _extraLightStatus = "Other lights: press \"Find Other Lights\" to list lights outside the entertainment area.";
    private string _areaStatus = "Area: press \"Refresh areas\" to list the entertainment areas of this bridge.";

    internal HueBridgeViewModel(MainWindowViewModel owner, HueBridgeSetting setting)
    {
        _owner = owner;
        Id = setting.Id;
        _name = setting.Name;
        _ip = setting.Ip;
        _username = setting.Username ?? string.Empty;
        _streamingClientKey = setting.StreamingClientKey ?? string.Empty;
        _isEnabled = setting.Enabled;

        if (!string.IsNullOrWhiteSpace(setting.EntertainmentAreaId))
        {
            // Show the saved choice right away; the full list comes from the bridge on refresh.
            _selectedEntertainmentArea = new HueEntertainmentAreaOption(
                setting.EntertainmentAreaId, setting.EntertainmentAreaName ?? "Saved area", null);
            EntertainmentAreas.Add(_selectedEntertainmentArea);
            _areaStatus = $"Area: using \"{_selectedEntertainmentArea.Name}\".";
        }
        else
        {
            _areaStatus = "Area: none chosen, the area named \"YARG\" is used. Press \"Refresh areas\" to pick another.";
        }

        var ordered = setting.LampAssignments.OrderBy(a => a.ChannelId).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var assignment = ordered[i];
            Lamps.Add(new HueLampViewModel(
                new HueLampModel(assignment.ChannelId, assignment.Name, double.NaN, double.NaN),
                assignment.Role,
                OnLampAssignmentChanged,
                i % 2 == 1));
        }

        if (!IsRegistered)
        {
            _areaStatus = NotPairedAreaStatus;
        }

        var extraLights = setting.ExtraLights ?? new List<HueExtraLightSetting>();
        for (var i = 0; i < extraLights.Count; i++)
        {
            ExtraLights.Add(new HueExtraLightViewModel(extraLights[i], OnExtraLightChanged, i % 2 == 1));
        }

        if (ExtraLights.Count > 0)
        {
            _extraLightStatus = $"Other lights: {ExtraLights.Count} saved. Press \"Find Other Lights\" after adding or removing lights.";
        }

        if (Lamps.Count > 0)
        {
            _lampStatus = $"Lamps: {Lamps.Count} saved. Press \"Discover lamps\" after changing the area in the Hue app.";
        }

        RegisterCommand = ReactiveCommand.CreateFromTask(() => _owner.HueTalker.RegisterHueBridgeAsync(this, _owner));
        DiscoverLampsCommand = ReactiveCommand.CreateFromTask(() => _owner.HueTalker.DiscoverLampsAsync(this, _owner));
        UnpairCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            Username = string.Empty;
            StreamingClientKey = string.Empty;
            RegisterStatus = "Registering Status: Pairing removed. Press the bridge link button, then Register.";
            _owner.OnHueBridgeChanged(saveNow: true);
            await _owner.HueTalker.RefreshBridgeAsync(this);
        });
        RemoveCommand = ReactiveCommand.CreateFromTask(() => _owner.RemoveHueBridgeAsync(this));
        RefreshAreasCommand = ReactiveCommand.CreateFromTask(() => _owner.HueTalker.LoadEntertainmentAreasAsync(this));
        FindExtraLightsCommand = ReactiveCommand.CreateFromTask(() => _owner.HueTalker.DiscoverExtraLightsAsync(this));
    }

    public string Id { get; }
    public ObservableCollection<HueLampViewModel> Lamps { get; } = new();

    public ICommand RegisterCommand { get; }
    public ICommand DiscoverLampsCommand { get; }
    public ICommand UnpairCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand RefreshAreasCommand { get; }
    public ICommand FindExtraLightsCommand { get; }

    /// <summary>Lights of this bridge outside the entertainment area, driven through the normal API.</summary>
    public ObservableCollection<HueExtraLightViewModel> ExtraLights { get; } = new();

    public string ExtraLightStatus
    {
        get => _extraLightStatus;
        set => this.RaiseAndSetIfChanged(ref _extraLightStatus, value);
    }

    /// <summary>Called after "Find Other Lights". Keeps the roles of lights that are still there.</summary>
    internal void SetExtraLights(IReadOnlyList<HueExtraLightSetting> lights)
    {
        Post(b =>
        {
            var currentRoles = b.ExtraLights
                .GroupBy(l => l.LightId)
                .ToDictionary(g => g.Key, g => g.First().SelectedRole, StringComparer.OrdinalIgnoreCase);

            b.ExtraLights.Clear();
            for (var i = 0; i < lights.Count; i++)
            {
                var light = lights[i];
                if (currentRoles.TryGetValue(light.LightId, out var role))
                {
                    light.Role = role;
                }

                b.ExtraLights.Add(new HueExtraLightViewModel(light, b.OnExtraLightChanged, i % 2 == 1));
            }

            b.ExtraLightStatus = lights.Count == 0
                ? "Other lights: every light of this bridge is already in the entertainment area."
                : $"Other lights: found {lights.Count}. They follow colours with a short delay (about 8 updates per second shared), not strobes.";
            b._owner.OnHueBridgeChanged(saveNow: true);
        });
    }

    internal IReadOnlyList<HueExtraLightSetting> GetExtraLights()
    {
        return ExtraLights.Select(l => l.ToSetting()).ToList();
    }

    private void OnExtraLightChanged()
    {
        _owner.OnHueBridgeChanged(saveNow: true);
    }

    /// <summary>Entertainment areas of this bridge, filled by "Refresh areas".</summary>
    public ObservableCollection<HueEntertainmentAreaOption> EntertainmentAreas { get; } = new();

    public string AreaStatus
    {
        get => _areaStatus;
        set => this.RaiseAndSetIfChanged(ref _areaStatus, value);
    }

    /// <summary>Id of the chosen area, or null to fall back to the area named "YARG".</summary>
    public string? EntertainmentAreaId => _selectedEntertainmentArea?.Id;

    /// <summary>
    /// The area this bridge streams. Choosing another area clears the lamp list (channel ids belong
    /// to one area), restarts the stream and discovers the lamps of the new area.
    /// </summary>
    public HueEntertainmentAreaOption? SelectedEntertainmentArea
    {
        get => _selectedEntertainmentArea;
        set
        {
            // ComboBox clears the selection while its list is rebuilt; keep the choice.
            if (value == null || ReferenceEquals(value, _selectedEntertainmentArea))
            {
                return;
            }

            var areaChanged = !string.Equals(value.Id, _selectedEntertainmentArea?.Id, StringComparison.OrdinalIgnoreCase);
            this.RaiseAndSetIfChanged(ref _selectedEntertainmentArea, value);
            this.RaisePropertyChanged(nameof(EntertainmentAreaId));
            if (!areaChanged)
            {
                return;
            }

            AreaStatus = $"Area: using \"{value.Name}\".";
            Lamps.Clear();
            LampStatus = "Lamps: reading the new area...";
            _owner.OnHueBridgeChanged(saveNow: true);
            _ = OnAreaChangedAsync();
        }
    }

    private async System.Threading.Tasks.Task OnAreaChangedAsync()
    {
        await _owner.HueTalker.RefreshBridgeAsync(this);
        await _owner.HueTalker.DiscoverLampsAsync(this, _owner);
    }

    /// <summary>Replaces the area list after a fetch. Keeps the current choice when it still exists.</summary>
    internal void SetEntertainmentAreas(IReadOnlyList<HueEntertainmentAreaOption> areas)
    {
        Post(b =>
        {
            var currentId = b._selectedEntertainmentArea?.Id;
            var match = areas.FirstOrDefault(a => string.Equals(a.Id, currentId, StringComparison.OrdinalIgnoreCase));

            b.EntertainmentAreas.Clear();
            foreach (var area in areas)
            {
                b.EntertainmentAreas.Add(area);
            }

            if (match != null)
            {
                // Same area, fresh name/channel count: no restart needed.
                b._selectedEntertainmentArea = match;
                b.RaisePropertyChanged(nameof(SelectedEntertainmentArea));
                b.AreaStatus = $"Area: using \"{match.Name}\". {areas.Count} area(s) on this bridge.";
                b._owner.OnHueBridgeChanged(saveNow: false);
                return;
            }

            if (currentId != null)
            {
                b._selectedEntertainmentArea = null;
                b.RaisePropertyChanged(nameof(SelectedEntertainmentArea));
                b.RaisePropertyChanged(nameof(EntertainmentAreaId));
                b.AreaStatus = "Area: the saved area no longer exists on this bridge. Choose one.";
                return;
            }

            // Nothing chosen yet: "YARG" is what was already in use, so select it without
            // clearing the lamp roles or restarting the stream.
            var yarg = areas.FirstOrDefault(a => string.Equals(a.Name, "yarg", StringComparison.OrdinalIgnoreCase));
            if (yarg != null)
            {
                b._selectedEntertainmentArea = yarg;
                b.RaisePropertyChanged(nameof(SelectedEntertainmentArea));
                b.RaisePropertyChanged(nameof(EntertainmentAreaId));
                b.AreaStatus = $"Area: using \"{yarg.Name}\". {areas.Count} area(s) on this bridge.";
                b._owner.OnHueBridgeChanged(saveNow: true);
            }
            else if (areas.Count == 1)
            {
                b.SelectedEntertainmentArea = areas[0];
            }
            else
            {
                b.AreaStatus = areas.Count == 0
                    ? "Area: this bridge has no entertainment area. Create one in the Hue app, then refresh."
                    : $"Area: {areas.Count} area(s) found. Choose the one YALCY should use.";
            }
        });
    }

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            this.RaiseAndSetIfChanged(ref _name, value);
            this.RaisePropertyChanged(nameof(DisplayName));
            _owner.OnHueBridgeChanged(saveNow: false);
        }
    }

    /// <summary>Name shown in the card header and in error messages.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(_name)
        ? string.IsNullOrWhiteSpace(_ip) ? "Hue bridge" : $"Bridge {_ip}"
        : _name.Trim();

    public string? Ip
    {
        get => _ip;
        set
        {
            if (_ip == value) return;
            this.RaiseAndSetIfChanged(ref _ip, value);
            this.RaisePropertyChanged(nameof(DisplayName));
            _owner.OnHueBridgeChanged(saveNow: false);
        }
    }

    public string Username
    {
        get => _username;
        set
        {
            if (_username == value) return;
            this.RaiseAndSetIfChanged(ref _username, value ?? string.Empty);
            OnPairingChanged();
        }
    }

    public string StreamingClientKey
    {
        get => _streamingClientKey;
        set
        {
            if (_streamingClientKey == value) return;
            this.RaiseAndSetIfChanged(ref _streamingClientKey, value ?? string.Empty);
            OnPairingChanged();
        }
    }

    private const string NotPairedAreaStatus = "Area: register this bridge first, then choose its entertainment area.";

    /// <summary>The area picker stays locked until the bridge is paired; tell the user why.</summary>
    public string AreaPlaceholder => IsRegistered ? "Choose an area (default: YARG)" : "Register the bridge first";

    private void OnPairingChanged()
    {
        this.RaisePropertyChanged(nameof(IsRegistered));
        this.RaisePropertyChanged(nameof(PairingState));
        this.RaisePropertyChanged(nameof(AreaPlaceholder));
        if (!IsRegistered)
        {
            AreaStatus = NotPairedAreaStatus;
        }
    }

    public bool IsRegistered => !string.IsNullOrWhiteSpace(_username) && !string.IsNullOrWhiteSpace(_streamingClientKey);

    public string PairingState => IsRegistered ? "Paired" : "Not paired";

    /// <summary>Whether this bridge streams while Hue output is on.</summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            this.RaiseAndSetIfChanged(ref _isEnabled, value);
            _owner.OnHueBridgeChanged(saveNow: true);
            _ = _owner.HueTalker.RefreshBridgeAsync(this);
        }
    }

    public string IpStatus
    {
        get => _ipStatus;
        set => this.RaiseAndSetIfChanged(ref _ipStatus, value);
    }

    public string RegisterStatus
    {
        get => _registerStatus;
        set => this.RaiseAndSetIfChanged(ref _registerStatus, value);
    }

    public string StreamingClientStatus
    {
        get => _streamingClientStatus;
        set => this.RaiseAndSetIfChanged(ref _streamingClientStatus, value);
    }

    public string EntertainmentGroupStatus
    {
        get => _entertainmentGroupStatus;
        set => this.RaiseAndSetIfChanged(ref _entertainmentGroupStatus, value);
    }

    public string StreamingActiveStatus
    {
        get => _streamingActiveStatus;
        set => this.RaiseAndSetIfChanged(ref _streamingActiveStatus, value);
    }

    public string LampStatus
    {
        get => _lampStatus;
        set => this.RaiseAndSetIfChanged(ref _lampStatus, value);
    }

    public string Message
    {
        get => _message;
        set => this.RaiseAndSetIfChanged(ref _message, value);
    }

    /// <summary>Applies a UI change from any thread.</summary>
    internal void Post(Action<HueBridgeViewModel> update)
    {
        MainWindowViewModel.RunOnUiThread(() => update(this));
    }

    /// <summary>Stores the credentials returned by a successful bridge registration.</summary>
    internal void SetCredentials(string username, string streamingClientKey)
    {
        Username = username;
        StreamingClientKey = streamingClientKey;
        _owner.OnHueBridgeChanged(saveNow: true);
    }

    /// <summary>Clears credentials the bridge rejected, so the next Register pairs again.</summary>
    internal void ClearCredentials()
    {
        Post(b =>
        {
            b.Username = string.Empty;
            b.StreamingClientKey = string.Empty;
            b._owner.OnHueBridgeChanged(saveNow: true);
        });
    }

    /// <summary>Called after discovery. Keeps existing roles for channels that still exist.</summary>
    internal void SetLamps(IReadOnlyList<HueLampModel> lamps)
    {
        Post(b =>
        {
            var currentRoles = b.Lamps
                .GroupBy(l => l.ChannelId)
                .ToDictionary(g => g.Key, g => g.First().SelectedRole);

            b.Lamps.Clear();
            var ordered = lamps.OrderBy(l => l.ChannelId).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                currentRoles.TryGetValue(ordered[i].ChannelId, out var role);
                b.Lamps.Add(new HueLampViewModel(ordered[i], role, b.OnLampAssignmentChanged, i % 2 == 1));
            }

            b.LampStatus = $"Lamps: found {b.Lamps.Count} channel(s) in the entertainment area.";
            b._owner.OnHueBridgeChanged(saveNow: true);
        });
    }

    internal HueBridgeSetting ToSetting()
    {
        return new HueBridgeSetting
        {
            Id = Id,
            Name = _name ?? string.Empty,
            Ip = _ip?.Trim(),
            Username = _username,
            StreamingClientKey = _streamingClientKey,
            Enabled = _isEnabled,
            EntertainmentAreaId = _selectedEntertainmentArea?.Id,
            EntertainmentAreaName = _selectedEntertainmentArea?.Name,
            LampAssignments = GetLampAssignments().ToList(),
            ExtraLights = GetExtraLights().ToList()
        };
    }

    internal IReadOnlyList<HueLampAssignmentSetting> GetLampAssignments()
    {
        return Lamps
            .Select(l => new HueLampAssignmentSetting
            {
                ChannelId = l.ChannelId,
                Name = l.Name,
                Role = HueLampRoles.Normalize(l.SelectedRole)
            })
            .ToList();
    }

    private void OnLampAssignmentChanged()
    {
        _owner.OnHueBridgeChanged(saveNow: true);
    }
}
