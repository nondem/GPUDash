using System.Globalization;

namespace GPUDash;

internal enum WattProfile
{
    Unknown,
    Max,
    Medium,
    Low,
    Capped
}

internal sealed record PowerStateSample(
    WattProfile WattProfile,
    double? ActivePowerLimitW,
    double? DefaultPowerLimitW,
    bool UndervoltActive,
    int? CoreClkOffsetMhz,
    bool CustomVfCurve,
    int? AfterburnerPowerLimitPercent,
    string? Note);

internal static class PowerStateTelemetry
{
    private const double ProfileToleranceW = 10;
    private const double MaxProfileW = 390;
    private const double MediumProfileW = 200;
    private const double LowProfileW = 125;

    public static WattProfile ClassifyWattProfile(double? activeLimitW, double? defaultLimitW)
    {
        if (activeLimitW is null)
        {
            return WattProfile.Unknown;
        }

        if (defaultLimitW is not null && activeLimitW >= defaultLimitW - ProfileToleranceW)
        {
            return WattProfile.Max;
        }
        if (Math.Abs(activeLimitW.Value - MediumProfileW) <= ProfileToleranceW)
        {
            return WattProfile.Medium;
        }
        if (Math.Abs(activeLimitW.Value - LowProfileW) <= ProfileToleranceW)
        {
            return WattProfile.Low;
        }
        return WattProfile.Capped;
    }

    public static PowerStateSample Build(GpuSample gpu, string? afterburnerConfig)
    {
        var profile = ClassifyWattProfile(gpu.PowerLimitW, gpu.DefaultPowerLimitW);
        var notes = new List<string>();
        if (gpu.PowerLimitW is null)
        {
            notes.Add("watt limit unavailable");
        }

        if (afterburnerConfig is null)
        {
            return new PowerStateSample(profile, gpu.PowerLimitW, gpu.DefaultPowerLimitW,
                false, null, false, null, notes.Count > 0 ? string.Join("; ", notes) : null);
        }

        var startup = ParseSection(afterburnerConfig, "Startup");
        var defaults = ParseSection(afterburnerConfig, "Defaults");
        var coreClk = IntValue(startup, "CoreClkBoost");
        var defaultCoreClk = IntValue(defaults, "CoreClkBoost");
        var undervolt = coreClk is < 0 || (coreClk is 0 && defaultCoreClk is > 0);
        var customCurve = startup.TryGetValue("VFCurve", out var curve) &&
            defaults.TryGetValue("VFCurve", out var defaultCurve) &&
            !string.Equals(curve, defaultCurve, StringComparison.Ordinal);
        var abPower = IntValue(startup, "PowerLimit");
        var defaultAbPower = IntValue(defaults, "PowerLimit");
        var abActive = abPower is not null && defaultAbPower is not null && abPower != defaultAbPower;
        if (abActive)
        {
            notes.Add($"Afterburner power limit {abPower}%");
        }
        if (undervolt)
        {
            notes.Add($"core clock {coreClk / 1000} MHz offset");
        }
        if (customCurve)
        {
            notes.Add("custom voltage-frequency curve");
        }

        return new PowerStateSample(profile, gpu.PowerLimitW, gpu.DefaultPowerLimitW,
            undervolt, coreClk is not null ? coreClk.Value / 1000 : null, customCurve,
            abActive ? abPower : null, notes.Count > 0 ? string.Join("; ", notes) : null);
    }

    public static string? FindProfileConfig(string profilesDirectory, string? preferredDeviceId)
    {
        if (!Directory.Exists(profilesDirectory))
        {
            return null;
        }

        var configs = Directory.EnumerateFiles(profilesDirectory, "*.cfg")
            .Where(path => path.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (configs.Count == 0)
        {
            return null;
        }

        if (preferredDeviceId is not null)
        {
            var match = configs.FirstOrDefault(path =>
                path.Contains(preferredDeviceId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }
        return configs.Count == 1 ? configs[0] : null;
    }

    internal static Dictionary<string, string> ParseSection(string config, string sectionName)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inSection = false;
        foreach (var rawLine in config.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                inSection = string.Equals(line[1..^1].Trim(), sectionName, StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inSection || !line.Contains('='))
            {
                continue;
            }
            var separator = line.IndexOf('=');
            values[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }
        return values;
    }

    private static int? IntValue(Dictionary<string, string> section, string key) =>
        section.TryGetValue(key, out var raw) &&
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : null;
}
