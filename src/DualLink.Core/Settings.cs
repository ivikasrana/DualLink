using System.Text.Json;
using System.Text.Json.Serialization;

namespace DualLink.Core;

public sealed class Settings
{
    public int ListenPort { get; set; } = 7890;
    public BalanceMode Mode { get; set; } = BalanceMode.Balance;

    public string PhoneHost { get; set; } = "";
    public int PhoneSocksPort { get; set; } = 1080;
    public int PhoneHttpPort { get; set; } = PhoneDiscovery.DefaultHttpPort;
    public string PhoneKey { get; set; } = "";

    /// <summary>Old single-adapter setting; moved into <see cref="LanAdapters"/> on load.</summary>
    public string DirectAdapterId { get; set; } = "";

    /// <summary>
    /// Adapters merged as Direct links (wired LAN, Wi-Fi, a USB-tether adapter used as plain internet...).
    /// Empty = one Direct link on the automatically picked adapter, weighted by <see cref="DirectWeight"/>.
    /// </summary>
    public List<LanAdapterChoice> LanAdapters { get; set; } = [];

    /// <summary>
    /// PC adapter that reaches the phone (its Wi-Fi hotspot or USB tethering). Empty = the adapter whose
    /// network contains the phone's address.
    /// </summary>
    public string PhoneAdapterId { get; set; } = "";

    /// <summary>Weight of the automatic Direct link (when <see cref="LanAdapters"/> is empty).</summary>
    public double DirectWeight { get; set; } = 1;
    public double PhoneWeight { get; set; } = 1;

    /// <summary>Look for the phone at adapter gateways when it is not reachable.</summary>
    public bool AutoFindPhone { get; set; } = true;

    public bool SystemProxy { get; set; }

    /// <summary>Run the "DualLink" virtual NIC so every app (not just proxy-aware ones) is balanced.</summary>
    public bool VirtualNic { get; set; }
    public bool StartWithWindows { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static Settings Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return (JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json) ?? new Settings()).Migrate();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
        }
        return new Settings();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, ToJson());
        File.Move(temp, path, overwrite: true);
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>
    /// A setup is "working" once every link that is meant to carry traffic (weight above 0 and allowed by
    /// the mode) is up and has downloaded at least <paramref name="minBytes"/>.
    /// </summary>
    public static bool IsWorking(EngineSnapshot s, long minBytes = 1024 * 1024)
    {
        if (!s.Running) return false;
        var used = s.Links.Where(l => l.Weight > 0 && s.Mode switch
        {
            BalanceMode.DirectOnly => l.Name != Engine.PhoneName,
            BalanceMode.PhoneOnly => l.Name == Engine.PhoneName,
            _ => true,
        }).ToList();
        return used.Count > 0 && used.All(l => l.Available && l.BytesDown >= minBytes);
    }

    /// <summary>Moves the old single <see cref="DirectAdapterId"/> into <see cref="LanAdapters"/>.</summary>
    public Settings Migrate()
    {
        LanAdapters ??= [];
        LanAdapters.RemoveAll(a => a == null || string.IsNullOrWhiteSpace(a.Id));
        if (LanAdapters.Count == 0 && !string.IsNullOrWhiteSpace(DirectAdapterId))
            LanAdapters.Add(new LanAdapterChoice { Id = DirectAdapterId, Weight = DirectWeight });
        DirectAdapterId = "";
        return this;
    }

    public Settings Clone()
    {
        var copy = (Settings)MemberwiseClone();
        copy.LanAdapters = (LanAdapters ?? []).Select(a => a.Clone()).ToList();
        return copy;
    }
}

public sealed class LanAdapterChoice
{
    /// <summary>NetworkInterface.Id (stable across reboots and address changes).</summary>
    public string Id { get; set; } = "";

    /// <summary>Adapter name when it was picked, for display while it is unplugged.</summary>
    public string Name { get; set; } = "";

    public double Weight { get; set; } = 1;

    public LanAdapterChoice Clone() => (LanAdapterChoice)MemberwiseClone();
}
