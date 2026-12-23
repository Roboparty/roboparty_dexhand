using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;
using RpHand.Native;

namespace RpHand.Studio.Views.Dialogs;

public partial class AboutDialog : Window
{
    private const string DefaultNoticesText = """
        THIRD-PARTY OPEN-SOURCE SOFTWARE NOTICES
        ========================================

        RP Hand Studio is built strictly on permissive open-source licenses
        (MIT / Apache-2.0 / BSD-3-Clause) with ZERO Qt / LGPL / Avalonia Accelerate dependencies.

        1. Avalonia UI (11.x Core, Desktop, Themes.Fluent, Fonts.Inter, Controls.DataGrid)
           License: MIT License
           Copyright (c) AvaloniaUI OÜ and contributors
           https://github.com/AvaloniaUI/Avalonia

        2. Silk.NET (OpenGL / OpenGLES bindings)
           License: MIT License
           Copyright (c) .NET Foundation and Contributors
           https://github.com/dotnet/Silk.NET

        3. ScottPlot / ScottPlot.Avalonia
           License: MIT License
           Copyright (c) Scott Harden and Contributors
           https://github.com/ScottPlot/ScottPlot

        4. YamlDotNet
           License: MIT License
           Copyright (c) Antoine Aubry and contributors
           https://github.com/aaubry/YamlDotNet

        5. CommunityToolkit.Mvvm
           License: MIT License
           Copyright (c) .NET Foundation and Contributors
           https://github.com/CommunityToolkit/dotnet

        6. .NET 10 Runtime & Base Class Libraries
           License: MIT License
           Copyright (c) .NET Foundation and Contributors
           https://github.com/dotnet/runtime
        """;

    public AboutDialog() : this(null)
    {
    }

    public AboutDialog(DeviceIdentity? identity)
    {
        InitializeComponent();

        var i18n = LocalizationService.Instance;
        bool isEn = i18n.CurrentLanguage == "en";
        var buildInfo = NativeHandClient.GetSdkBuildInfo();
        string liveSdkVer = !string.IsNullOrWhiteSpace(buildInfo?.SdkVersion)
            ? buildInfo.SdkVersion
            : NativeHandClient.GetSdkVersion();
        string sdkText = string.IsNullOrWhiteSpace(liveSdkVer)
            ? $"rphand v{HandConstants.SdkVersion} (ABI v{NativeMethods.ExpectedAbiVersion})"
            : $"rphand v{liveSdkVer} (ABI v{NativeMethods.ExpectedAbiVersion}, baseline v{HandConstants.SdkVersion})";
        string buildInfoText;
        if (buildInfo is not null)
        {
            string commit = string.IsNullOrWhiteSpace(buildInfo.GitCommit) ? "unknown" : buildInfo.GitCommit;
            string dirty = buildInfo.GitDirty ? "-dirty" : string.Empty;
            string target = string.Join("/", new[] { buildInfo.TargetOs, buildInfo.TargetArch }.Where(s => !string.IsNullOrWhiteSpace(s)));
            string lic = string.IsNullOrWhiteSpace(buildInfo.License) ? "GPL-3.0" : buildInfo.License;
            buildInfoText = $"commit {commit}{dirty} | {target} | {lic}";
        }
        else
        {
            buildInfoText = isEn
                ? "Native rphand_c library not loaded (DryRun / offline mode)"
                : "未加载原生 rphand_c 动态库（DryRun / 离线模式）";
        }
        string protoVersion = !string.IsNullOrWhiteSpace(buildInfo?.ProtocolVersion)
            ? buildInfo.ProtocolVersion
            : HandConstants.ProtocolVersion;

        Title = i18n.Tr("dlg.about.title", ("app", HandConstants.AppTitle));
        LblAppTitle.Text = HandConstants.AppTitle;
        LblHostVersion.Text = $"host-v{HandConstants.HostVersion}";
        LblSdkVersion.Text = sdkText;
        LblSdkBuildInfo.Text = buildInfoText;
        LblProtocolVersion.Text = $"CAN-FD {protoVersion} (rphand_c ABI v{NativeMethods.ExpectedAbiVersion})";
        LblCompatRange.Text = "SDK >=0.8.0,<1.0.0 | FW DH116S V1.22+ (OTA > V1.20)";
        LblDeviceFw.Text = identity is { Connected: true } && !string.IsNullOrWhiteSpace(identity.FirmwareVersion)
            ? $"{identity.HandModel} · {identity.Direction} · {identity.FirmwareVersion}"
            : (isEn ? "Not connected" : "未连接");
        LblDeviceSn.Text = identity is { Connected: true } && !string.IsNullOrWhiteSpace(identity.SerialNumber)
            ? identity.SerialNumber
            : "--";
        LblRuntime.Text = $".NET 10 LTS ({RuntimeInformation.FrameworkDescription}) + Avalonia UI 11.x (MIT Core)";
        BtnClose.Content = i18n.Tr("dlg.about.ok");

        TxtLicenses.Text = LoadThirdPartyNotices();
    }

    private static string LoadThirdPartyNotices()
    {
        try
        {
            string? dir = AppContext.BaseDirectory;
            for (int depth = 0; depth < 4 && !string.IsNullOrEmpty(dir); depth++)
            {
                string candidate = Path.Combine(dir, "THIRD_PARTY_NOTICES.txt");
                if (File.Exists(candidate))
                {
                    string text = File.ReadAllText(candidate);
                    if (!string.IsNullOrWhiteSpace(text))
                        return text;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        catch
        {
            // Fall back to embedded curated license summary
        }

        return DefaultNoticesText;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}
