using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace YALCY.Integrations.Hue;

/// <summary>
/// One channel of the "YARG" entertainment area, as discovered from the bridge.
/// </summary>
public sealed class HueLampModel
{
    public HueLampModel(int channelId, string name, double x, double y)
    {
        ChannelId = channelId;
        Name = name;
        X = x;
        Y = y;
    }

    public int ChannelId { get; }
    public string Name { get; }
    public double X { get; }
    public double Y { get; }
}

public sealed class HueLampAssignmentSetting
{
    public int ChannelId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Role { get; set; } = HueLampRoles.Auto;
}

/// <summary>
/// One paired Hue bridge. Each bridge streams its own "YARG" entertainment area; channel ids are per bridge,
/// so the lamp roles are stored with the bridge they belong to.
/// </summary>
public sealed class HueBridgeSetting
{
    public string Id { get; set; } = NewId();
    public string Name { get; set; } = string.Empty;
    public string? Ip { get; set; }
    public string? Username { get; set; }
    public string? StreamingClientKey { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>Id of the entertainment area to stream. Empty means "the area named YARG" (older settings).</summary>
    public string? EntertainmentAreaId { get; set; }

    /// <summary>Name of the chosen area, shown before the areas were fetched from the bridge.</summary>
    public string? EntertainmentAreaName { get; set; }

    public List<HueLampAssignmentSetting> LampAssignments { get; set; } = new();

    public static string NewId() => Guid.NewGuid().ToString("N");

    public HueBridgeSetting Clone()
    {
        return new HueBridgeSetting
        {
            Id = string.IsNullOrWhiteSpace(Id) ? NewId() : Id,
            Name = Name ?? string.Empty,
            Ip = Ip?.Trim(),
            Username = Username ?? string.Empty,
            StreamingClientKey = StreamingClientKey ?? string.Empty,
            Enabled = Enabled,
            EntertainmentAreaId = string.IsNullOrWhiteSpace(EntertainmentAreaId) ? null : EntertainmentAreaId.Trim(),
            EntertainmentAreaName = EntertainmentAreaName,
            LampAssignments = (LampAssignments ?? new List<HueLampAssignmentSetting>())
                .Where(a => a != null)
                .Select(a => new HueLampAssignmentSetting
                {
                    ChannelId = a.ChannelId,
                    Name = a.Name ?? string.Empty,
                    Role = HueLampRoles.Normalize(a.Role)
                })
                .ToList()
        };
    }
}

/// <summary>An entertainment area of a bridge, as offered in the area picker.</summary>
public sealed class HueEntertainmentAreaOption
{
    public HueEntertainmentAreaOption(string id, string name, int? channelCount)
    {
        Id = id;
        Name = string.IsNullOrWhiteSpace(name) ? "Unnamed area" : name;
        ChannelCount = channelCount;
    }

    public string Id { get; }
    public string Name { get; }
    public int? ChannelCount { get; }

    public string DisplayName => ChannelCount is { } count
        ? $"{Name} ({count} channel{(count == 1 ? "" : "s")})"
        : Name;

    public override string ToString() => DisplayName;
}

/// <summary>The lamp roles of one bridge, in the bridge order shown in the Hue tab.</summary>
public sealed record HueBridgeLampSettings(string BridgeId, IReadOnlyList<HueLampAssignmentSetting> Assignments);

/// <summary>
/// What a lamp does:
/// Auto      – shares the 8 Stage Kit positions with all other "Auto" lamps (folded in channel order)
/// Light N   – shows exactly Stage Kit position N
/// Lights N+M – shows two opposite positions (handy with 4 pattern lamps)
/// Strobe    – only flashes on strobe cues, otherwise shows the idle colour/brightness
/// Strobe+Auto – behaves like Auto, and flashes with the strobe while a strobe cue runs
/// Off       – not used by YALCY
/// </summary>
public static class HueLampRoles
{
    public const string Auto = "Auto";
    public const string Strobe = "Strobe";
    public const string StrobeAuto = "Strobe+Auto";
    public const string Off = "Off";

    /// <summary>Lamps that flash on strobe cues (Strobe and Strobe+Auto).</summary>
    public static bool FlashesOnStrobe(string role) => role == Strobe || role == StrobeAuto;

    /// <summary>Lamps that share the 8 Stage Kit positions (Auto and Strobe+Auto).</summary>
    public static bool SharesAutoPositions(string role) => role == Auto || role == StrobeAuto;

    private static readonly IReadOnlyList<string> AllOptionsInternal = BuildAllOptions();

    public static IReadOnlyList<string> AllOptions => AllOptionsInternal;

    public static string Normalize(string? role)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            return Auto;
        }

        return AllOptionsInternal.FirstOrDefault(option =>
            string.Equals(option, role.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Auto;
    }

    /// <summary>
    /// Returns the Stage Kit position bitmask for fixed roles ("Light 3", "Lights 1+5").
    /// Returns false for Auto, Strobe and Off.
    /// </summary>
    public static bool TryGetFixedPositions(string? role, out byte positions)
    {
        positions = 0;
        var normalized = Normalize(role);

        for (var i = 0; i < 8; i++)
        {
            if (normalized == $"Light {i + 1}")
            {
                positions = (byte)(1 << i);
                return true;
            }
        }

        for (var i = 0; i < 4; i++)
        {
            if (normalized == $"Lights {i + 1}+{i + 5}")
            {
                positions = (byte)((1 << i) | (1 << (i + 4)));
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> BuildAllOptions()
    {
        var options = new List<string> { Auto };
        for (var i = 1; i <= 8; i++)
        {
            options.Add($"Light {i}");
        }

        for (var i = 1; i <= 4; i++)
        {
            options.Add($"Lights {i}+{i + 4}");
        }

        options.Add(Strobe);
        options.Add(StrobeAuto);
        options.Add(Off);
        return options;
    }
}

public static class HueColorHelper
{
    private static readonly Regex HexPattern = new("^#?[0-9A-Fa-f]{6}$", RegexOptions.Compiled);

    public const string DefaultStrobeIdleColor = "FFFFFF";
    public const int DefaultStrobeIdleBrightness = 0;

    /// <summary>
    /// Returns a clean "RRGGBB" string, or null if the input isn't a valid 6-digit hex colour.
    /// </summary>
    public static string? NormalizeHex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return HexPattern.IsMatch(trimmed) ? trimmed.TrimStart('#').ToUpperInvariant() : null;
    }
}
