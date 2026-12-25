using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using CoolControl.Cli;
using CoolControl.Core;

namespace CoolControl.UI;

/// <summary>
/// Bottom-right flyout above the tray (G-Helper style). DPI-aware WPF Grid —
/// no hand-drawn window rendering, no absolute hit-test bands.
/// Telemetry polls on a background thread; the LHM handle reopens on resume.
/// </summary>
public partial class MainWindow : Window
{
    private readonly IAsusBackend _atk;
    private readonly TelemetrySource _tel;
    private readonly PolicyEngine _engine;
    private readonly CoolControlConfig _cfg;
    private readonly DashboardViewModel _vm = new();
    private readonly NotifyIcon _tray;
    private readonly System.Threading.Timer _telTimer;
    private readonly System.Threading.Timer _ensureTimer;
    private readonly System.Threading.Timer _healthTimer;
    private System.Threading.Timer? _resumeEarly;
    private System.Threading.Timer? _resumeLate;
    private bool _sliderInit;
    private bool _hidden;
    private bool _quitting;
    private bool _shutdownDone;

    // Win32 window-state truth: WPF IsVisible lies for a window that was
    // hidden when its state changed (the hwnd can resurface iconic).
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    private const int SW_RESTORE = 9;
    private IntPtr CurrentHwnd => new System.Windows.Interop.WindowInteropHelper(this).Handle;

    public MainWindow(IAsusBackend atk, TelemetrySource tel, PolicyEngine engine, CoolControlConfig cfg)
    {
        _atk = atk;
        _tel = tel;
        _engine = engine;
        _cfg = cfg;
        DataContext = _vm;
        InitializeComponent();
        // SizeToContent means Height is NaN until layout runs, so anchoring has
        // to happen after the first measure (and again whenever the content
        // grows, e.g. a profile note appearing).
        Loaded += (_, _) =>
        {
            UpdateLayout();
            AnchorBottomRight();
            RefreshWindowsPlan();
        };
        SizeChanged += (_, _) => { if (WindowState == WindowState.Normal) AnchorBottomRight(); };
        Closing += OnWindowClosing;

        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerMode;
        // Marker rows for the thermal recorder: the user sees a sub-second black
        // flash + Explorer click freeze, so display/session changes are logged
        // next to the temperature to see whether they line up with the heat.
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;

        _tray = new NotifyIcon
        {
            Visible = true,
            Text = "CoolControl — FA506IV",
        };
        _tray.Click += (_, e) =>
        {
            if (e is System.Windows.Forms.MouseEventArgs me && me.Button == MouseButtons.Left) ToggleVisible();
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => ShowFlyout());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());
        _tray.ContextMenuStrip = menu;
        UpdateTrayIcon();

        _telTimer = new System.Threading.Timer(_ => PollOnce(), null,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        _ensureTimer = new System.Threading.Timer(_ =>
        {
            _engine.Reassert(ReassertReason.Periodic, WantedProfile());
            _engine.ApplyBattery();
            Dispatcher.Invoke(() =>
            {
                UpdateTrayIcon();
                RefreshWindowsPlan();
                SyncCpuBoost(); // a tick-applied profile change is reflected immediately
            });
        }, null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
        // Battery health is a slow-changing metric with the product policy
        // "calculate once at startup, hold for the session, refresh on next
        // restart" — a 30-minute recalc adds nothing but a transient WMI
        // failure can flip a good reading to "Unavailable". One-shot timer.
        _healthTimer = new System.Threading.Timer(_ =>
        {
            string h = BatteryHealth.Read();
            Dispatcher.Invoke(() => _vm.BatteryHealth = h);
        }, null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);

        SyncControls();
    }

    private bool Plugged =>
        SystemInformation.PowerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;

    private int WantedProfile()
    {
        return _engine.PolicyProfile(Plugged, _cfg.ProfileOnAC, _cfg.ProfileOnBattery);
    }

    /// <summary>Fills the ACTIVE profile tab and leaves the other two recessed.
    /// Background/border/text are local values, so the hover veil in the tab
    /// template stays independent of the selection state.</summary>
    private void UpdateProfileButtons()
    {
        try
        {
            var brand = (System.Windows.Media.Brush)FindResource("BrandHoverBrush");
            var raised = (System.Windows.Media.Brush)FindResource("RaisedBrush");
            var hair = (System.Windows.Media.Brush)FindResource("HairBrush");
            var mist = (System.Windows.Media.Brush)FindResource("MistBrush");
            var paper = (System.Windows.Media.Brush)FindResource("PaperBrush");
            Apply(BtnSilent, SilentActive, _cfg.CurrentProfile == (int)Profile.Silent);
            Apply(BtnBalanced, BalancedActive, _cfg.CurrentProfile == (int)Profile.Balanced);
            Apply(BtnTurbo, TurboActive, _cfg.CurrentProfile == (int)Profile.Turbo);

            void Apply(System.Windows.Controls.Button b, System.Windows.Controls.TextBlock label, bool active)
            {
                b.Background = active ? brand : raised;
                b.BorderBrush = active ? brand : hair;
                b.Foreground = active ? paper : mist;
                label.FontWeight = active ? FontWeights.Bold : FontWeights.Regular;
            }
        }
        catch { }
    }

    private void RefreshWindowsPlan()
    {
        try
        {
            // Immediate refreshes must be authoritative: CoolControl has just
            // applied a policy change, so a cached label may be stale. The
            // caches are dropped and re-resolved on every call; the 5-minute
            // timer remains only a background consistency refresh.
            PowerPlanService.InvalidateNameCaches();
            // The Win11 Settings "Power mode" control is an overlay scheme,
            // separate from the legacy power plan this machine keeps parked on
            // "Balanced". Report the effective overlay when one is active and
            // fall back to the legacy plan name (final-audit fix).
            string mode = PowerPlanService.EffectivePowerModeName();
            if (mode.Length == 0) mode = PowerPlanService.ActiveSchemeName();
            _vm.WindowsPlan = "Windows: " + (mode.Length > 0 ? mode : "--");
        }
        catch { }
    }

    private void PollOnce()
    {
        try
        {
            TelemetrySnapshot s = _tel.Poll();
            ThermalRecorder.Observe(s, Plugged, _cfg.CurrentProfile); // read-only idle-heat recorder
            int pct = (int)(SystemInformation.PowerStatus.BatteryLifePercent * 100);
            int lifeSec = BatteryRemaining.LifeTimeSeconds();
            bool maxChanged = FanMax.Observe(_cfg, s.CpuFanRpm, s.GpuFanRpm);
            if (maxChanged) ConfigStore.Save(_cfg);
            Dispatcher.Invoke(() =>
            {
                _vm.ApplySnapshot(s, _cfg.CurrentProfile, pct, Plugged, _cfg.FanMaxCpu, _cfg.FanMaxGpu);
                _vm.ChargeLimitLabel = _cfg.BatteryLimit + "%";
                UpdateProfileButtons();
                SyncCpuBoost(); // the echo follows the EFFECTIVE state on every path (tick, transitions)
                _vm.BatteryRemaining = BatteryRemaining.Label(lifeSec, Plugged); // prompt on %, telemetry and AC/DC changes
            });
        }
        catch { }
    }

    private void OnDisplayChanged(object? sender, EventArgs e) =>
        ThermalRecorder.Mark("display", ScreenSummary());

    private void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e) =>
        ThermalRecorder.Mark("session", e.Reason.ToString());

    private static string ScreenSummary()
    {
        try { return Screen.AllScreens.Length + " screen(s)"; } catch { return ""; }
    }

    private void OnPowerMode(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        ThermalRecorder.Mark("power", e.Mode + (e.Mode == Microsoft.Win32.PowerModes.StatusChange ? (Plugged ? " AC" : " battery") : ""));
        if (e.Mode == Microsoft.Win32.PowerModes.Resume)
        {
            Log.W("resume: re-apply scheduled");
            _tel.Resume();
            _resumeEarly?.Dispose();
            _resumeLate?.Dispose();
            _resumeEarly = new System.Threading.Timer(_ =>
            {
                _engine.Reassert(ReassertReason.ResumeEarly, WantedProfile());
                _engine.ApplyBattery();
                KeyboardLight.ApplyAll(_atk, _cfg);
                Dispatcher.Invoke(() =>
                {
                    UpdateTrayIcon();
                    RefreshWindowsPlan(); // resume re-applies the policy; the footer follows immediately
                    SyncCpuBoost();
                });
            }, null, TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
            _resumeLate = new System.Threading.Timer(_ =>
            {
                _engine.Reassert(ReassertReason.ResumeLate, WantedProfile());
                _engine.ApplyBattery();
                Dispatcher.Invoke(() =>
                {
                    UpdateTrayIcon();
                    RefreshWindowsPlan(); // resume re-applies the policy; the footer follows immediately
                    SyncCpuBoost();
                });
            }, null, TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan);
        }
        else if (e.Mode == Microsoft.Win32.PowerModes.StatusChange)
        {
            if (!Plugged) Log.W("unplugged: auto-selecting Silent (battery default)");
            else Log.W("power source change: plugged=" + Plugged);
            _engine.Reassert(ReassertReason.PowerSourceChanged, WantedProfile());
            _engine.ApplyBattery();
            Dispatcher.Invoke(() =>
            {
                UpdateTrayIcon();
                RefreshWindowsPlan(); // final-audit fix: unplug changes the effective overlay - refresh now, not at the next 5-min tick
                SyncCpuBoost(); // unplug -> Silent must be visible as boost Off immediately (effective echo)
                _vm.BatteryRemaining = BatteryRemaining.Label(BatteryRemaining.LifeTimeSeconds(), Plugged); // prompt on AC/DC
            });
        }
    }

    /// <summary>
    /// Bottom-right anchoring that adapts to the content height. The window is
    /// SizeToContent="Height", so Height is NaN until layout runs, and on a
    /// short work area the full panel can be taller than the screen — without
    /// MaxHeight the top of the flyout (brand and tabs) hung off the top edge.
    /// </summary>
    private void AnchorBottomRight()
    {
        var wa = SystemParameters.WorkArea;
        double maxH = Math.Max(320, wa.Height - 24);
        if (MaxHeight != maxH) MaxHeight = maxH;
        double w = double.IsNaN(Width) ? 440 : ActualWidth > 0 ? ActualWidth : Width;
        double h = double.IsNaN(Height) ? 600 : ActualHeight > 0 ? ActualHeight : Height;
        Left = wa.Right - w - 12;
        // Clamp instead of trusting the arithmetic: a window 1px taller than
        // the work area would otherwise push its own title bar off-screen.
        Top = Math.Max(wa.Top, wa.Bottom - h - 12);
        if (Left < wa.Left) Left = wa.Left;
    }

    private void ToggleVisible()
    {
        // Route on the REAL Win32 state, not the _hidden flag alone: after a
        // taskbar-minimize the flag is false while the window is invisible
        // (iconic, no taskbar button), and after the iconic-ghost bug IsVisible
        // reported visible while minimized. Hide only when the window is
        // genuinely on-screen; hidden, minimized, or iconic all show.
        bool genuinelyVisible = IsVisible && !_hidden
            && CurrentHwnd != IntPtr.Zero && !IsIconic(CurrentHwnd);
        if (genuinelyVisible) HideToTray();
        else ShowFlyout();
    }

    private void ShowFlyout()
    {
        if (_quitting) return;
        Log.W("tray-restore: requested");
        _hidden = false;
        _tray.Visible = true;
        WindowState = WindowState.Normal;
        UpdateLayout();
        AnchorBottomRight();
        Show();
        Activate();
        // Final-audit fix: WPF does not send a Win32 restore for a window that
        // was hidden when the state change was applied - the hwnd resurfaces
        // ICONIC at -32000,-32000 with ShowInTaskbar=false, invisible to the
        // user while IsVisible reports true. Clear the minimize explicitly.
        IntPtr h = CurrentHwnd;
        if (h != IntPtr.Zero && IsIconic(h))
        {
            ShowWindow(h, SW_RESTORE);
            AnchorBottomRight();
        }
        Log.W("tray-restore: visible=" + IsVisible + " iconic=" + (h != IntPtr.Zero && IsIconic(h)));
    }

    /// <summary>
    /// IPC entry for a second launch (Program.ShowEventName): show + activate
    /// whether the window was visible, taskbar-minimized or tray-hidden.
    /// Activate() from a non-foreground process can be refused by the shell;
    /// the window is already Topmost, so that covers the foreground rule.
    /// </summary>
    public void ShowFromSecondLaunch()
    {
        Dispatcher.Invoke(ShowFlyout);
    }

    private void UpdateTrayIcon()
    {
        // GDI HICON from Icon.FromHandle must be destroyed explicitly —
        // Icon.Dispose alone leaks it (same leak the old app had).
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
        try
        {
            // Brand tile matching CoolControl.ico: rounded brand-blue square,
            // white bold profile letter (S/B/T). Same identity as the exe and
            // taskbar icons; the letter is the live profile state.
            string letter = Profiles.Name(_cfg.CurrentProfile).Substring(0, 1);
            using var bmp = new System.Drawing.Bitmap(32, 32);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                g.Clear(System.Drawing.Color.Transparent);
                using var path = new System.Drawing.Drawing2D.GraphicsPath();
                int r = 9;
                path.AddArc(0, 0, r, r, 180, 90);
                path.AddArc(32 - r, 0, r, r, 270, 90);
                path.AddArc(32 - r, 32 - r, r, r, 0, 90);
                path.AddArc(0, 32 - r, r, r, 90, 90);
                path.CloseFigure();
                using var tile = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0x3B, 0x82, 0xF6));
                g.FillPath(tile, path);
                using var f = new System.Drawing.Font("Segoe UI", 17, System.Drawing.FontStyle.Bold);
                var sz = g.MeasureString(letter, f);
                using var white = new System.Drawing.SolidBrush(System.Drawing.Color.White);
                g.DrawString(letter, f, white, (32 - sz.Width) / 2f, (32 - sz.Height) / 2f + 1);
            }
            IntPtr hIcon = bmp.GetHicon();
            try
            {
                var prev = _tray.Icon;
                IntPtr prevHandle = prev?.Handle ?? IntPtr.Zero;
                _tray.Icon = System.Drawing.Icon.FromHandle(hIcon);
                hIcon = IntPtr.Zero; // owned by the new Icon now
                prev?.Dispose();
                if (prevHandle != IntPtr.Zero) DestroyIcon(prevHandle);
            }
            finally
            {
                if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
            }
        }
        catch { }
    }

    private void SyncControls()
    {
        _sliderInit = false;
        ChargeSlider.Value = _cfg.BatteryLimit;
        _vm.ChargeLimitLabel = _cfg.BatteryLimit + "%";
        UpdateProfileButtons();
        SyncCpuBoost();
        ChkAutostart.IsChecked = Autostart.TaskExists();
        ChkStopAsus.IsChecked = _cfg.StopAsusServices;
        SyncKeyboard();
        _sliderInit = true;
    }

    private void SetProfile(int p, string why)
    {
        var outcome = _engine.Reassert(ReassertReason.User, p);
        _vm.ProfileNote = outcome.Success
            ? ""
            : $"EC rejected {Profiles.Name(p)} ({why}) — kept {Profiles.Name(outcome.Observed)}";
        UpdateTrayIcon();
        RefreshWindowsPlan(); // footer reflects the just-applied policy immediately, not at the next 5-min tick
        SyncCpuBoost();       // the boost echo follows the (possibly changed) profile immediately
        PollOnce();
    }

    private void OnSilent(object s, RoutedEventArgs e) => SetProfile(2, "manual");
    private void OnBalanced(object s, RoutedEventArgs e) => SetProfile(0, "manual");
    private void OnTurbo(object s, RoutedEventArgs e) => SetProfile(1, "manual");

    private void OnChargeChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_sliderInit) return;
        ApplyChargeLimit((int)Math.Round(e.NewValue));
    }

    private void OnChargePanelClick(object s, System.Windows.Input.MouseButtonEventArgs e)
    {
        try
        {
            var pt = e.GetPosition(ChargeSlider);
            double frac = Math.Clamp(pt.X / Math.Max(1.0, ChargeSlider.ActualWidth), 0.0, 1.0);
            int raw = (int)Math.Round(50 + frac * 50.0);
            ChargeSlider.Value = Math.Clamp((int)Math.Round(raw / 10.0) * 10, 50, 100);
            ApplyChargeLimit((int)Math.Round(ChargeSlider.Value));
        }
        catch { }
    }

    private void ApplyChargeLimit(int raw)
    {
        int nl = Math.Clamp((int)Math.Round(raw / 10.0) * 10, 50, 100);
        _vm.ChargeLimitLabel = nl + "%";
        if (nl != _cfg.BatteryLimit)
        {
            _cfg.BatteryLimit = nl;
            ConfigStore.Save(_cfg);
            _engine.ApplyBattery();
        }
    }

    /// <summary>CPU Boost is an Off | On segmented toggle. The filled half is
    /// the EFFECTIVE state (saved choice, forced Off while Silent). In Silent
    /// both halves are disabled with a tooltip, since boost can't be enabled
    /// there; the saved preference returns when Silent ends.</summary>
    private void SyncCpuBoost()
    {
        bool effective = PowerPlanService.EffectiveCpuBoost(_cfg.CpuBoostEnabled, _cfg.CurrentProfile);
        bool silent = _cfg.CurrentProfile == (int)Profile.Silent;
        try
        {
            var brand = (System.Windows.Media.Brush)FindResource("BrandHoverBrush");
            var raised = (System.Windows.Media.Brush)FindResource("RaisedBrush");
            var hair = (System.Windows.Media.Brush)FindResource("HairBrush");
            var mist = (System.Windows.Media.Brush)FindResource("MistBrush");
            var paper = (System.Windows.Media.Brush)FindResource("PaperBrush");
            void Tab(System.Windows.Controls.Button b, bool active)
            {
                b.Background = active ? brand : raised;
                b.BorderBrush = active ? brand : hair;
                b.Foreground = active ? paper : mist;
                b.FontWeight = active ? FontWeights.Bold : FontWeights.Regular;
                b.IsEnabled = !silent;
                b.Opacity = silent ? 0.55 : 1.0;
                b.ToolTip = silent ? "CPU Boost is always off in Silent" : null;
            }
            Tab(BtnBoostOff, !effective);
            Tab(BtnBoostOn, effective);
        }
        catch { }
        _vm.CpuBoostState = DashboardViewModel.CpuBoostDisplay(_cfg.CpuBoostEnabled, _cfg.CurrentProfile);
    }

    private void OnCpuBoostButton(object s, RoutedEventArgs e)
    {
        if (_cfg.CurrentProfile == (int)Profile.Silent) return; // forced off in Silent
        bool on = (s as FrameworkElement)?.Tag as string == "1";
        if (_cfg.CpuBoostEnabled == on) { SyncCpuBoost(); return; }
        _cfg.CpuBoostEnabled = on;
        ConfigStore.Save(_cfg);
        // Single boost writer (G38): same ApplyForProfile path every
        // startup/resume/periodic/profile reassert uses, so nothing else can
        // silently revert it afterwards.
        if (!PowerPlanService.ApplyForProfile(_cfg, _cfg.CurrentProfile))
            _vm.ProfileNote = "CPU Boost change could not be written — check the app log";
        SyncCpuBoost();
    }

    // ---- Keyboard backlight -------------------------------------------------

    private static readonly string[] KbdPresetColors =
        { "#FFFFFF", "#FF0000", "#FF6A00", "#FFD000", "#00FF40", "#00C8FF", "#2040FF", "#C000FF" };

    /// <summary>Title-bar ⌨ toggles between the dashboard and the keyboard
    /// page. The dashboard is Hidden (not Collapsed) so the flyout keeps its
    /// exact height.</summary>
    private void OnKeyboardPage(object s, RoutedEventArgs e) => ShowKeyboardPage(KbdPage.Visibility != Visibility.Visible);

    private void ShowKeyboardPage(bool show)
    {
        KbdPage.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        MainPage.Visibility = show ? Visibility.Hidden : Visibility.Visible;
        BtnKeyboard.Content = show ? "←" : "⌨";
        BtnKeyboard.ToolTip = show ? "Back" : "Keyboard lighting";
        if (show) UpdateKeyboardButtons();
    }

    private void SyncKeyboard()
    {
        try
        {
            if (!_cfg.KbdManaged)
            {
                int live = KeyboardLight.ReadBrightness(_atk);
                if (live >= 0) _cfg.KbdBrightness = live;
            }
            BuildKbdSwatches();
            UpdateKeyboardButtons();
        }
        catch { }
    }

    private void BuildKbdSwatches()
    {
        if (KbdSwatches.Children.Count > 0) return;
        foreach (string hex in KbdPresetColors) KbdSwatches.Children.Add(MakeSwatch(hex, false));
        KbdSwatches.Children.Add(MakeSwatch("", true));
    }

    private System.Windows.Controls.Button MakeSwatch(string hex, bool custom)
    {
        var b = new System.Windows.Controls.Button
        {
            Height = 22,
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Tag = custom ? "custom" : hex,
            ToolTip = custom ? "Custom colour" : hex,
            Focusable = false,
        };
        var border = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.Border));
        border.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(System.Windows.Controls.Border.BorderThicknessProperty, new Thickness(2));
        border.SetBinding(System.Windows.Controls.Border.BackgroundProperty,
            new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(System.Windows.Controls.Border.BorderBrushProperty,
            new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var text = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.ContentPresenter));
        text.SetValue(System.Windows.Controls.ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        text.SetValue(System.Windows.Controls.ContentPresenter.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        border.AppendChild(text);
        b.Template = new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Button)) { VisualTree = border };
        if (custom)
        {
            b.Content = "+";
            b.Foreground = (System.Windows.Media.Brush)FindResource("PaperBrush");
            b.FontWeight = FontWeights.Bold;
        }
        else
        {
            b.Background = HexBrush(hex);
        }
        b.Click += OnKbdSwatch;
        return b;
    }

    private static System.Windows.Media.SolidColorBrush HexBrush(string hex)
    {
        var (r, g, bl) = KeyboardLight.ParseHex(hex);
        return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, bl));
    }

    private void UpdateKeyboardButtons()
    {
        try
        {
            var brand = (System.Windows.Media.Brush)FindResource("BrandHoverBrush");
            var raised = (System.Windows.Media.Brush)FindResource("RaisedBrush");
            var hair = (System.Windows.Media.Brush)FindResource("HairBrush");
            var mist = (System.Windows.Media.Brush)FindResource("MistBrush");
            var paper = (System.Windows.Media.Brush)FindResource("PaperBrush");
            void Tab(System.Windows.Controls.Button b, bool active, bool enabled = true)
            {
                b.Background = active ? brand : raised;
                b.BorderBrush = active ? brand : hair;
                b.Foreground = active ? paper : mist;
                b.FontWeight = active ? FontWeights.Bold : FontWeights.Regular;
                b.IsEnabled = enabled;
                b.Opacity = enabled ? 1.0 : 0.45;
            }
            Tab(BtnKbd0, _cfg.KbdBrightness == 0);
            Tab(BtnKbd1, _cfg.KbdBrightness == 1);
            Tab(BtnKbd2, _cfg.KbdBrightness == 2);
            Tab(BtnKbd3, _cfg.KbdBrightness == 3);
            Tab(BtnMode0, _cfg.KbdMode == 0);
            Tab(BtnMode1, _cfg.KbdMode == 1);
            Tab(BtnMode2, _cfg.KbdMode == 2);
            Tab(BtnMode10, _cfg.KbdMode == 10);
            bool animated = _cfg.KbdMode != 0;   // speed only matters for effects
            Tab(BtnSpeed0, _cfg.KbdSpeed == 0, animated);
            Tab(BtnSpeed1, _cfg.KbdSpeed == 1, animated);
            Tab(BtnSpeed2, _cfg.KbdSpeed == 2, animated);
            bool colourUsed = _cfg.KbdMode != 2;  // Colour Cycle ignores the colour
            bool preset = Array.Exists(KbdPresetColors, c => c.Equals(_cfg.KbdColor, StringComparison.OrdinalIgnoreCase));
            foreach (var child in KbdSwatches.Children)
            {
                if (child is not System.Windows.Controls.Button sw) continue;
                string tag = sw.Tag as string ?? "";
                bool selected = tag == "custom" ? !preset : tag.Equals(_cfg.KbdColor, StringComparison.OrdinalIgnoreCase);
                if (tag == "custom") sw.Background = preset ? raised : HexBrush(_cfg.KbdColor);
                sw.BorderBrush = selected ? paper : hair;
                sw.IsEnabled = colourUsed;
                sw.Opacity = colourUsed ? 1.0 : 0.35;
            }
            KbdStatus.Text = KeyboardLight.BrightnessName(_cfg.KbdBrightness) + " · " + KeyboardLight.ModeName(_cfg.KbdMode);
        }
        catch { }
    }

    private void ShowKbdResult(bool ok)
    {
        UpdateKeyboardButtons();
        if (!ok) KbdStatus.Text = "EC rejected the change";
    }

    private void OnKbdBrightness(object s, RoutedEventArgs e)
    {
        if (s is not System.Windows.Controls.Button b || !int.TryParse(b.Tag as string, out int level)) return;
        _cfg.KbdBrightness = level;
        bool first = !_cfg.KbdManaged;
        _cfg.KbdManaged = true;
        ConfigStore.Save(_cfg);
        // Brightness alone does not need the colour re-sent, except on the very
        // first managed change, where the saved colour/effect/power take over.
        bool ok = first ? KeyboardLight.ApplyAll(_atk, _cfg) : KeyboardLight.SetBrightness(_atk, level) == 1;
        ShowKbdResult(ok);
    }

    private void ApplyKbdRgb()
    {
        bool first = !_cfg.KbdManaged;
        _cfg.KbdManaged = true;
        ConfigStore.Save(_cfg);
        bool ok = first ? KeyboardLight.ApplyAll(_atk, _cfg)
                        : KeyboardLight.SetRgb(_atk, _cfg.KbdMode, _cfg.KbdColor, _cfg.KbdSpeed) == 1;
        ShowKbdResult(ok);
    }

    private void OnKbdMode(object s, RoutedEventArgs e)
    {
        if (s is not System.Windows.Controls.Button b || !int.TryParse(b.Tag as string, out int mode)) return;
        if (!KeyboardLight.IsValidMode(mode)) return;
        _cfg.KbdMode = mode;
        ApplyKbdRgb();
    }

    private void OnKbdSpeed(object s, RoutedEventArgs e)
    {
        if (s is not System.Windows.Controls.Button b || !int.TryParse(b.Tag as string, out int speed)) return;
        _cfg.KbdSpeed = Math.Clamp(speed, 0, 2);
        ApplyKbdRgb();
    }

    private void OnKbdSwatch(object s, RoutedEventArgs e)
    {
        if (s is not System.Windows.Controls.Button b) return;
        string tag = b.Tag as string ?? "";
        if (tag == "custom")
        {
            var (r, g, bl) = KeyboardLight.ParseHex(_cfg.KbdColor);
            using var dlg = new ColorDialog { FullOpen = true, Color = System.Drawing.Color.FromArgb(r, g, bl) };
            if (dlg.ShowDialog(new HwndOwner(CurrentHwnd)) != System.Windows.Forms.DialogResult.OK) return;
            tag = $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}";
        }
        _cfg.KbdColor = tag;
        ApplyKbdRgb();
    }

    /// <summary>Owner for the WinForms colour dialog so it opens above this Topmost flyout.</summary>
    private sealed class HwndOwner : IWin32Window
    {
        public HwndOwner(IntPtr h) { Handle = h; }
        public IntPtr Handle { get; }
    }

    private void OnAutostartChanged(object s, RoutedEventArgs e)
    {
        if (!_sliderInit) return;
        string exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
        Autostart.Set(ChkAutostart.IsChecked == true, exe);
    }

    private void OnStopAsusChanged(object s, RoutedEventArgs e)
    {
        if (!_sliderInit) return;
        bool stop = ChkStopAsus.IsChecked == true;
        _cfg.StopAsusServices = stop;
        ConfigStore.Save(_cfg);
        if (stop) AsusServices.StopAll();
        else AsusServices.StartAll();
    }

    /// <summary>
    /// Minimize means the Windows taskbar here, not the tray: the ✕ already
    /// owns tray-hide, and a hidden ShowInTaskbar=False window would be
    /// unreachable except through the tray icon.
    /// </summary>
    private void OnMinimize(object s, RoutedEventArgs e)
    {
        try
        {
            Log.W("titlebar: minimize to taskbar");
            ShowInTaskbar = true;
            WindowState = WindowState.Minimized;
        }
        catch { }
    }

    private void OnWindowStateChanged(object? s, EventArgs e)
    {
        try
        {
            if (WindowState == WindowState.Normal && !_hidden)
            {
                ShowInTaskbar = false;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    UpdateLayout();
                    AnchorBottomRight();
                }));
            }
        }
        catch { }
    }

    /// <summary>
    /// Title-bar fallback: with WindowStyle=None a corner click can miss the ✕
    /// by a couple of pixels, so the ✕'s own rect swallows the press. It is the
    /// button's rect and not a fixed corner band, so the neighbouring "—" is
    /// never intercepted.
    /// </summary>
    private void OnWindowPreviewMouseLeftButtonDown(object s, System.Windows.Input.MouseButtonEventArgs e)
    {
        try
        {
            System.Windows.Point p = e.GetPosition(this);
            System.Windows.Point origin = BtnClose.TranslatePoint(new System.Windows.Point(0, 0), this);
            var hit = new Rect(origin.X - 2, origin.Y - 2, BtnClose.ActualWidth + 4, BtnClose.ActualHeight + 4);
            if (hit.Contains(p))
            {
                e.Handled = true;
                HideToTray();
            }
        }
        catch { }
    }

    private void OnClose(object s, RoutedEventArgs e)
    {
        HideToTray();
    }

    private void OnWindowClosing(object? s, System.ComponentModel.CancelEventArgs e)
    {
        if (!_quitting)
        {
            e.Cancel = true;
            HideToTray();
        }
    }

    private void HideToTray()
    {
        try { ShowKeyboardPage(false); } catch { }   // reopen on the dashboard
        if (_hidden || _quitting) return;
        Log.W("tray-hide: requested");
        _hidden = true;
        ShowInTaskbar = false;
        _tray.Visible = true;
        Hide();
        Log.W("tray-hide: hidden; process remains alive");
    }

    private void Shutdown()
    {
        if (_shutdownDone) return;
        _shutdownDone = true;
        _quitting = true;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        _telTimer.Dispose();
        _ensureTimer.Dispose();
        _healthTimer.Dispose();
        _resumeEarly?.Dispose();
        _resumeLate?.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _tel.Dispose();
        (_atk as IDisposable)?.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        Log.W("closed: window closed");
    }
}
