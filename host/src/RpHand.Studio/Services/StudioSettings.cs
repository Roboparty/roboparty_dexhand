using System.Text.Json;
using RpHand.Core.Constants;
using RpHand.Core.Models;

namespace RpHand.Studio.Services;

public sealed class StudioSettings
{
    public string Theme { get; set; } = "modern_blue"; // "modern_blue" | "modern_light" | "modern_dark"
    public string Language { get; set; } = "zh_CN";    // "zh_CN" | "en"
    public string Backend { get; set; } = "dryrun";
    public string HandModel { get; set; } = "DH116S";
    public string Interface { get; set; } = "can0";
    public string Serial { get; set; } = string.Empty;
    public int Channel { get; set; } = 0;
    public int NodeId { get; set; } = 1;
    public int Bitrate { get; set; } = 1_000_000;
    public int DataBitrate { get; set; } = 5_000_000;
    public string SamplePointPreset { get; set; } = "1M 80% + 5M 75% (默认)";
    public int FeedbackDivider { get; set; } = 20;
    public string DryRunDirection { get; set; } = "Right";
    public string ExpectedDirection { get; set; } = "Any";
    public bool EnforceIdentityCheck { get; set; } = false;
    public bool AngleConversion { get; set; } = true;
    public bool SafeCurrentEnable { get; set; } = true;
    public bool FrameLogEnabled { get; set; } = true;
    public int DefaultSpeed { get; set; } = HandConstants.DefaultSpeed;
    public int DefaultCurrentLimit { get; set; } = HandConstants.DefaultCurrentLimit;

    public bool LeftPanelVisible { get; set; } = true;
    public bool RightPanelVisible { get; set; } = false;
    public bool BottomPanelVisible { get; set; } = true;
    public double LeftPanelWidth { get; set; } = 350;
    public double RightPanelWidth { get; set; } = 420;
    public double BottomPanelHeight { get; set; } = 230;
    public double WindowWidth { get; set; } = 1480;
    public double WindowHeight { get; set; } = 920;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static string GetSettingsPath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, HandConstants.OrgName, HandConstants.AppName, "settings.json");
    }

    public static StudioSettings Load()
    {
        try
        {
            var path = GetSettingsPath();
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<StudioSettings>(text, JsonOpts);
                if (loaded is not null)
                    return loaded;
            }
        }
        catch
        {
            // Fallback to clean defaults on corrupt settings file
        }
        return new StudioSettings();
    }

    public void Save()
    {
        try
        {
            var path = GetSettingsPath();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Ignore settings write failures on read-only paths
        }
    }

    public ConnectionConfig ToConnectionConfig() => new()
    {
        Backend = Backend,
        HandModel = HandModel,
        Interface = Interface,
        Serial = Serial,
        Channel = Channel,
        NodeId = NodeId,
        Bitrate = Bitrate,
        DataBitrate = DataBitrate,
        SamplePointPreset = SamplePointPreset,
        FeedbackDivider = FeedbackDivider,
        DryRunDirection = DryRunDirection,
        ExpectedDirection = ExpectedDirection,
        EnforceIdentityCheck = EnforceIdentityCheck,
    };

    public void ApplyFrom(ConnectionConfig cfg)
    {
        Backend = cfg.Backend;
        HandModel = cfg.HandModel;
        Interface = cfg.Interface;
        Serial = cfg.Serial;
        Channel = cfg.Channel;
        NodeId = cfg.NodeId;
        Bitrate = cfg.Bitrate;
        DataBitrate = cfg.DataBitrate;
        SamplePointPreset = cfg.SamplePointPreset;
        FeedbackDivider = cfg.FeedbackDivider;
        DryRunDirection = cfg.DryRunDirection;
        ExpectedDirection = cfg.ExpectedDirection;
        EnforceIdentityCheck = cfg.EnforceIdentityCheck;
    }
}
