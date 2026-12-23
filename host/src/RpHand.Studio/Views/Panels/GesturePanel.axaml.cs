using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;

namespace RpHand.Studio.Views.Panels;

public partial class GesturePanel : UserControl
{
    private readonly HandController? _controller;
    private readonly LocalizationService _i18n = LocalizationService.Instance;
    private readonly List<PresetGesture> _gestures;
    private readonly Dictionary<int, Button> _buttons = new();
    private bool _connected;
    private bool _running;

    public GesturePanel() : this(null!)
    {
    }

    public GesturePanel(HandController controller)
    {
        _controller = controller;
        _gestures = ResourceLoader.LoadPresetGestures();
        InitializeComponent();
        BuildGestureCards();
        Retranslate();
        SetConnected(_controller?.IsConnected ?? false);
    }

    private void BuildGestureCards()
    {
        GestureGrid.Children.Clear();
        _buttons.Clear();

        foreach (var gesture in _gestures)
        {
            bool isDisabled = HandConstants.DisabledGestureIds.Contains(gesture.GestureId);
            bool isCaution = HandConstants.CautionGestures.Contains(gesture.GestureId);

            var contentStack = new StackPanel
            {
                Spacing = 2,
                HorizontalAlignment = HorizontalAlignment.Center,
            };

            var titleText = new TextBlock
            {
                Text = $"#{gesture.GestureId:D2} {gesture.Name}",
                FontWeight = FontWeight.SemiBold,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            contentStack.Children.Add(titleText);

            if (isDisabled)
            {
                contentStack.Children.Add(new TextBlock
                {
                    Text = "[已禁用：碰撞风险]",
                    FontSize = 10.5,
                    Foreground = SolidColorBrush.Parse("#EF4444"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
            }
            else if (isCaution)
            {
                var subRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                subRow.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(46, 217, 119, 6)),
                    BorderBrush = SolidColorBrush.Parse("#D97706"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 0),
                    Child = new TextBlock
                    {
                        Text = "注意",
                        FontSize = 10,
                        FontWeight = FontWeight.Bold,
                        Foreground = SolidColorBrush.Parse("#D97706"),
                    },
                });
                subRow.Children.Add(new TextBlock
                {
                    Text = $"({gesture.Actions.Count} 步)",
                    FontSize = 10.5,
                    Foreground = SolidColorBrush.Parse("#64748B"),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                contentStack.Children.Add(subRow);
            }
            else
            {
                contentStack.Children.Add(new TextBlock
                {
                    Text = $"({gesture.Actions.Count} 步)",
                    FontSize = 10.5,
                    Foreground = SolidColorBrush.Parse("#64748B"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
            }

            var btn = new Button
            {
                Content = contentStack,
                MinHeight = 56,
                Margin = new Thickness(3),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(6, 6),
            };

            var tipLines = new List<string> { gesture.Description };
            if (isDisabled && HandConstants.DisabledGestureReasons.TryGetValue(gesture.GestureId, out var reason))
            {
                tipLines.Add($"【已禁用】{reason}");
                btn.IsEnabled = false;
                btn.Opacity = 0.62;
                btn.BorderBrush = new SolidColorBrush(Color.FromArgb(145, 239, 68, 68));
                btn.BorderThickness = new Thickness(1.5);
            }
            else
            {
                if (isCaution && HandConstants.CautionGestureNotes.TryGetValue(gesture.GestureId, out var note))
                {
                    tipLines.Add(note);
                    btn.BorderBrush = new SolidColorBrush(Color.FromArgb(160, 217, 119, 6));
                    btn.BorderThickness = new Thickness(1.2);
                }
                var captured = gesture;
                btn.Click += (_, _) => ExecuteGesture(captured);
            }

            for (int i = 0; i < gesture.Actions.Count; i++)
                tipLines.Add($"步骤 {i + 1}: pos=[{string.Join(", ", gesture.Actions[i].Positions)}]");

            ToolTip.SetTip(btn, string.Join('\n', tipLines));
            ToolTip.SetShowOnDisabled(btn, true);

            _buttons[gesture.GestureId] = btn;
            GestureGrid.Children.Add(btn);
        }
    }

    private void ExecuteGesture(PresetGesture gesture)
    {
        if (_controller is null) return;
        bool loop = ChkLoop.IsChecked == true;
        _controller.ExecuteGesture(gesture, loop);
    }

    private void OnStopClick(object? sender, RoutedEventArgs e)
    {
        _controller?.StopGesture();
    }

    public void SetConnected(bool connected)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetConnected(connected));
            return;
        }

        _connected = connected;
        BtnStop.IsEnabled = connected;
        foreach (var (gid, btn) in _buttons)
        {
            btn.IsEnabled = connected && !HandConstants.DisabledGestureIds.Contains(gid);
        }
    }

    public void UpdateGestureState(bool running, string description)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => UpdateGestureState(running, description));
            return;
        }

        _running = running;
        LblStatus.Text = string.IsNullOrWhiteSpace(description)
            ? (_i18n.CurrentLanguage == "en" ? "Ready: click any gesture card to run" : "就绪：点击任意手势卡片执行多步联动动作")
            : description;

        if (running)
        {
            StatusBanner.Background = new SolidColorBrush(Color.FromArgb(36, 5, 150, 105));
            LblStatus.Foreground = SolidColorBrush.Parse("#059669");
            LblStatus.FontWeight = FontWeight.Bold;
        }
        else
        {
            StatusBanner.Background = new SolidColorBrush(Color.FromArgb(26, 37, 99, 235));
            LblStatus.Foreground = SolidColorBrush.Parse("#2563EB");
            LblStatus.FontWeight = FontWeight.SemiBold;
        }
    }

    public void Retranslate()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Retranslate);
            return;
        }

        LblTitle.Text = _i18n.Tr("gest.title");
        ChkLoop.Content = _i18n.Tr("gest.loop");
        BtnStop.Content = _i18n.Tr("gest.stop");
        if (!_running)
        {
            LblStatus.Text = _i18n.CurrentLanguage == "en"
                ? "Ready: click any preset gesture card to execute"
                : "就绪：点击任意手势卡片执行多步联动动作";
        }
    }
}
