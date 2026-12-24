using System;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using LlanoCool.Control;
using LlanoCool.Device;
using LlanoCool.UI;
using Microsoft.Win32;

namespace LlanoCool;

public partial class MainWindow : Window
{
    private readonly App _app;
    private AppSettings S => _app.Settings;
    private readonly DispatcherTimer _saveTimer;
    private bool _allowClose;
    private bool _loading;
    private ControllerStatus? _last;
    private CalibrationWindow? _calibration;

    /// <summary>The cooler the lighting card is built for (the last one seen).</summary>
    private ICooler? _cooler;
    private LightingSettings? Light => _cooler?.GetLighting(S);
    private FlydigiOptions? _options;
    private DateTime _optionsHold;

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); S.Save(); };

        TempChart.AddSeries("CPU", Theme.Cpu);
        TempChart.AddSeries("GPU", Theme.Gpu);
        FanChart.AddSeries("Обдув", Theme.Fan);
        FanChart.Unit = "%";

        BtnClaim.Click += (_, _) => _app.Controller.ClaimControl();
        BtnCalibrate.Click += (_, _) =>
        {
            if (_calibration is { IsLoaded: true }) { _calibration.Activate(); return; }
            _calibration = new CalibrationWindow(_app) { Owner = this };
            _calibration.Show();
        };
        WireProfiles();
        WireTuning();
        WireLighting();
        WireOptions();
        RefreshProfiles();
    }

    private void SaveSoon() { _saveTimer.Stop(); _saveTimer.Start(); }

    // ---------------- profiles & curve ----------------

    private FanProfile EditedProfile => S.GetActive();
    private bool EditingGpu => TabGpu.IsChecked == true;

    private void WireProfiles()
    {
        ManualSlider.ValueChanged += (_, e) =>
        {
            ManualValue.Text = $"{(int)e.NewValue}%";
            if (_loading) return;
            S.ManualSpeed = (int)e.NewValue;
            SaveSoon();
        };
        TabCpu.Checked += (_, _) => LoadEditor();
        TabGpu.Checked += (_, _) => LoadEditor();
        CurveEnabled.Click += (_, _) =>
        {
            var p = EditedProfile;
            (EditingGpu ? p.Gpu : p.Cpu).Enabled = CurveEnabled.IsChecked == true;
            Editor.IsCurveEnabled = CurveEnabled.IsChecked == true;
            Editor.InvalidateVisual();
            SaveSoon();
        };
        Editor.PointsChanged += pts =>
        {
            var p = EditedProfile;
            (EditingGpu ? p.Gpu : p.Cpu).Points = pts;
            SaveSoon();
        };

        ProfileName.KeyDown += (_, e) => { if (e.Key == Key.Enter) CommitRename(); };
        ProfileName.LostFocus += (_, _) => CommitRename();

        BtnCopy.Click += (_, _) =>
        {
            var src = EditedProfile;
            string name = UniqueName(src.Name + " копия");
            S.Profiles.Add(src.Clone(name));
            S.ActiveProfile = name;
            S.ManualMode = false;
            S.Save();
            RefreshProfiles();
        };
        BtnReset.Click += (_, _) =>
        {
            var p = EditedProfile;
            if (!AppSettings.IsBuiltIn(p.Name)) return;
            if (MessageBox.Show(this, $"Вернуть кривые профиля «{p.Name}» к исходным?", "LlanoCool", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            var d = AppSettings.DefaultProfile(p.Name);
            p.Cpu = d.Cpu; p.Gpu = d.Gpu;
            S.Save();
            LoadEditor();
        };
        BtnDelete.Click += (_, _) =>
        {
            if (S.Profiles.Count <= 1) return;
            var p = EditedProfile;
            if (MessageBox.Show(this, $"Удалить профиль «{p.Name}»?", "LlanoCool", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            S.Profiles.Remove(p);
            S.ActiveProfile = S.Profiles[0].Name;
            S.Save();
            RefreshProfiles();
        };
    }

    private string UniqueName(string baseName)
    {
        string n = baseName; int i = 2;
        while (S.Profiles.Any(p => p.Name == n)) n = $"{baseName} {i++}";
        return n;
    }

    private void CommitRename()
    {
        var p = EditedProfile;
        string n = ProfileName.Text.Trim();
        if (n.Length == 0 || n == p.Name) { ProfileName.Text = p.Name; return; }
        if (S.Profiles.Any(x => x.Name == n)) { ProfileName.Text = p.Name; return; }
        p.Name = n;
        S.ActiveProfile = n;
        S.Save();
        RefreshProfiles();
    }

    /// <summary>Rebuilds the mode chips (also called from the tray menu).</summary>
    public void RefreshProfiles()
    {
        _loading = true;
        ProfilePanel.Children.Clear();
        foreach (var p in S.Profiles)
        {
            string name = p.Name;
            var rb = new RadioButton
            {
                GroupName = "mode",
                Style = (Style)FindResource("Chip"),
                Content = name,
                IsChecked = !S.ManualMode && S.ActiveProfile == name,
            };
            rb.Checked += (_, _) =>
            {
                if (_loading) return;
                S.ManualMode = false;
                S.ActiveProfile = name;
                S.Save();
                UpdateModeUi();
                LoadEditor();
            };
            ProfilePanel.Children.Add(rb);
        }
        var manual = new RadioButton
        {
            GroupName = "mode",
            Style = (Style)FindResource("Chip"),
            Content = "Ручной",
            IsChecked = S.ManualMode,
        };
        manual.Checked += (_, _) =>
        {
            if (_loading) return;
            S.ManualMode = true;
            S.Save();
            UpdateModeUi();
        };
        ProfilePanel.Children.Add(manual);
        ManualSlider.Value = S.ManualSpeed;
        ManualValue.Text = $"{S.ManualSpeed}%";
        _loading = false;
        UpdateModeUi();
        LoadEditor();
    }

    private void UpdateModeUi()
    {
        ManualPanel.Visibility = S.ManualMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadEditor()
    {
        var p = EditedProfile;
        var curve = EditingGpu ? p.Gpu : p.Cpu;
        ProfileName.Text = p.Name;
        Editor.Accent = EditingGpu ? Theme.Gpu : Theme.Cpu;
        Editor.IsCurveEnabled = curve.Enabled;
        CurveEnabled.IsChecked = curve.Enabled;
        Editor.SetPoints(curve.Points);
        BtnReset.IsEnabled = AppSettings.IsBuiltIn(p.Name);
        BtnDelete.IsEnabled = S.Profiles.Count > 1;
        if (_last != null) Editor.SetMarker(EditingGpu ? _last.GpuTempSmoothed : _last.CpuTempSmoothed);
    }

    // ---------------- tuning ----------------

    private void WireTuning()
    {
        SmoothSlider.Value = S.SmoothingSec;
        DelaySlider.Value = S.DownDelaySec;
        RampSlider.Value = S.RampDownPerSec;
        SmoothValue.Text = $"{S.SmoothingSec:0} с";
        DelayValue.Text = $"{S.DownDelaySec:0} с";
        RampValue.Text = $"{S.RampDownPerSec:0.#} %/с";
        SmoothSlider.ValueChanged += (_, e) => { S.SmoothingSec = e.NewValue; SmoothValue.Text = $"{e.NewValue:0} с"; SaveSoon(); };
        DelaySlider.ValueChanged += (_, e) => { S.DownDelaySec = e.NewValue; DelayValue.Text = $"{e.NewValue:0} с"; SaveSoon(); };
        RampSlider.ValueChanged += (_, e) => { S.RampDownPerSec = e.NewValue; RampValue.Text = $"{e.NewValue:0.#} %/с"; SaveSoon(); };

        using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
            AutoStart.IsChecked = k?.GetValue("LlanoCool") != null;
        AutoStart.Click += (_, _) =>
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (AutoStart.IsChecked == true) k.SetValue("LlanoCool", $"\"{Environment.ProcessPath}\" --minimized");
            else k.DeleteValue("LlanoCool", false);
        };
    }

    // ---------------- lighting ----------------

    private void WireLighting()
    {
        BrightSlider.ValueChanged += (_, e) =>
        {
            BrightValue.Text = $"{(int)e.NewValue}";
            if (_loading || Light is not { } l) return;
            l.Brightness = (byte)e.NewValue;
            SaveSoon();
        };
        LightControl.Click += (_, _) =>
        {
            if (_cooler == null) { LoadLighting(); return; }
            _cooler.SetLighting(S, LightControl.IsChecked == true ? ShownLighting() : null);
            SaveSoon();
            LoadLighting();
        };
        LoadLighting();
    }

    /// <summary>Own settings, else what the cooler reports, else (a cooler that cannot report it) a plain colour.</summary>
    private LightingSettings ShownLighting()
    {
        var l = Light ?? _last?.Device?.Lighting ?? new LightingSettings { Mode = (byte)(_cooler is FlydigiDevice ? 1 : 0), Color = 1, Brightness = 128 };
        return new LightingSettings { Mode = l.Mode, Color = l.Color, Brightness = Math.Max((byte)20, l.Brightness) };
    }

    /// <summary>Rebuilds the mode and colour buttons: every cooler has its own set.</summary>
    private void BuildLighting(ICooler cooler)
    {
        LightModes.Children.Clear();
        LightColors.Children.Clear();
        for (int i = 0; i < cooler.LightModes.Length; i++)
        {
            byte mode = (byte)i;
            var rb = new RadioButton { GroupName = "light", Style = (Style)FindResource("Chip"), Content = cooler.LightModes[i], Padding = new Thickness(10, 4, 10, 4) };
            rb.Checked += (_, _) => { if (_loading || Light is not { } l) return; l.Mode = mode; SaveSoon(); };
            LightModes.Children.Add(rb);
        }
        for (int i = 0; i < cooler.LightColors.Length; i++)
        {
            byte color = (byte)i;
            var (name, rgb) = cooler.LightColors[i];
            var rb = new RadioButton { GroupName = "lightColor", ToolTip = name, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 10, 0) };
            var fill = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            rb.Template = SwatchTemplate(fill);
            rb.Checked += (_, _) => { if (_loading || Light is not { } l) return; l.Color = color; SaveSoon(); };
            LightColors.Children.Add(rb);
        }
    }

    // ---------------- options stored in the cooler (Flydigi) ----------------

    private void WireOptions()
    {
        OptAutoStart.Click += (_, _) => Option(d => d.SetAutoStart(OptAutoStart.IsChecked == true));
        OptGearLight.Click += (_, _) => Option(d => d.SetGearLight(OptGearLight.IsChecked == true));
        void Chips(Panel panel, string group, string[] names, Action<FlydigiDevice, int> set)
        {
            for (int i = 0; i < names.Length; i++)
            {
                int value = i;
                var rb = new RadioButton { GroupName = group, Style = (Style)FindResource("Chip"), Content = names[i], Padding = new Thickness(9, 3, 9, 3) };
                rb.Checked += (_, _) => { if (!_loading) Option(d => set(d, value)); };
                panel.Children.Add(rb);
            }
        }
        Chips(OptSmartStop, "smartStop", ["работать", "стоп сразу", "через минуту"], (d, v) => d.SetSmartStop(v));
        Chips(OptAcceleration, "acceleration", ["1", "2", "3", "4"], (d, v) => d.SetAcceleration(v));
    }

    private void Option(Action<FlydigiDevice> set)
    {
        // the cooler reports the new value a moment later; do not flip the control back meanwhile
        _optionsHold = DateTime.UtcNow.AddSeconds(3);
        _options = null;
        set(_app.Device.Flydigi);
    }

    private void ShowOptions(FlydigiOptions? o)
    {
        OptionsCard.Visibility = o != null ? Visibility.Visible : Visibility.Collapsed;
        if (o == null || o == _options || DateTime.UtcNow < _optionsHold) return;
        _options = o;
        _loading = true;
        OptAutoStart.IsChecked = o.AutoStart;
        OptGearLight.IsChecked = o.GearLight;
        ((RadioButton)OptSmartStop.Children[o.SmartStop]).IsChecked = true;
        ((RadioButton)OptAcceleration.Children[o.Acceleration]).IsChecked = true;
        _loading = false;
    }

    private static ControlTemplate SwatchTemplate(Brush fill)
    {
        var t = new ControlTemplate(typeof(RadioButton));
        var ring = new FrameworkElementFactory(typeof(Ellipse), "ring");
        ring.SetValue(WidthProperty, 26.0);
        ring.SetValue(HeightProperty, 26.0);
        ring.SetValue(Shape.FillProperty, fill);
        ring.SetValue(Shape.StrokeThicknessProperty, 2.0);
        ring.SetValue(Shape.StrokeProperty, Brushes.Transparent);
        t.VisualTree = ring;
        var trig = new Trigger { Property = RadioButton.IsCheckedProperty, Value = true };
        trig.Setters.Add(new Setter(Shape.StrokeProperty, Theme.TextPrimary, "ring"));
        t.Triggers.Add(trig);
        return t;
    }

    private void LoadLighting()
    {
        _loading = true;
        bool managed = Light != null;
        LightControl.IsEnabled = _cooler != null;
        LightControl.IsChecked = managed;
        LightPanel.IsEnabled = managed;
        LightPanel.Opacity = managed ? 1 : 0.45;
        var l = ShownLighting();
        for (int i = 0; i < LightModes.Children.Count; i++) ((RadioButton)LightModes.Children[i]).IsChecked = i == l.Mode;
        for (int i = 0; i < LightColors.Children.Count; i++) ((RadioButton)LightColors.Children[i]).IsChecked = i == l.Color;
        BrightSlider.Value = l.Brightness;
        BrightValue.Text = $"{(int)BrightSlider.Value}";
        _loading = false;
    }

    // ---------------- live status ----------------

    public void OnStatus(ControllerStatus st)
    {
        var d = st.Device;
        bool firstDevice = _last?.Device == null && d != null;
        _last = st;
        var s = st.Sensors;

        bool hw = d?.OwnMode == true;
        DeviceStatus.Text = !st.Connected ? "Не найдена — проверьте USB-кабель"
            : hw ? "⚠ Подставка в собственном режиме (кнопкой на подставке) — программа не управляет скоростью"
            : "Подключена";
        DeviceStatus.Foreground = hw ? Theme.Critical : Theme.TextSecondary;
        BtnClaim.Visibility = hw ? Visibility.Visible : Visibility.Collapsed;
        FanText.Text = d == null ? "—" : d.Rpm.HasValue ? $"{d.FanPercent}% · {d.Rpm} RPM" : $"{d.FanPercent}%";
        DeviceNote.Text = d?.Note ?? "";
        DeviceNote.Visibility = d?.Note != null ? Visibility.Visible : Visibility.Collapsed;
        ShowOptions(d?.Options);
        string mode = st.Manual ? "ручной режим" : $"профиль «{st.ProfileName}»";
        FanSub.Text = st.Manual
            ? mode
            : $"{mode} · запрос CPU {st.CpuDemand:0}% / GPU {st.GpuDemand:0}%" + (Math.Abs(st.Target - st.Applied) >= 1 ? $" · плавно → {st.Target:0}%" : "");

        CpuTemp.Text = s.CpuTemp.HasValue ? $"{s.CpuTemp:0}°C" : "н/д";
        CpuLoad.Text = s.CpuLoad.HasValue ? $"{s.CpuLoad:0}%" : "н/д";
        CpuPower.Text = s.CpuPower.HasValue ? $"{s.CpuPower:0.0} W" : "н/д";
        CpuClock.Text = s.CpuClock.HasValue ? $"{s.CpuClock:0} MHz" : "н/д";
        CpuFan.Text = s.LaptopCpuFanRpm.HasValue ? $"{s.LaptopCpuFanRpm} RPM (ноутбук)" : "н/д";
        GpuFan.Text = s.LaptopGpuFanRpm.HasValue ? $"{s.LaptopGpuFanRpm} RPM (ноутбук)" : "н/д";
        CpuThrottle.Visibility = s.CpuThrottle ? Visibility.Visible : Visibility.Collapsed;

        GpuTitle.Text = s.GpuName ?? "GPU (NVML недоступен)";
        GpuTemp.Text = s.GpuTemp.HasValue ? $"{s.GpuTemp:0}°C" : "н/д";
        GpuLoad.Text = s.GpuLoad.HasValue ? $"{s.GpuLoad:0}%" : "н/д";
        GpuPower.Text = !s.GpuPower.HasValue ? "н/д"
            : s.GpuPowerLimit.HasValue ? $"{s.GpuPower:0.0} W  (лимит {s.GpuPowerLimit:0} из {s.GpuPowerMax:0} W)"
            : $"{s.GpuPower:0.0} W";
        GpuVram.Text = s.VramUsedMb.HasValue ? $"{s.VramUsedMb / 1024:0.0} / {s.VramTotalMb / 1024:0.0} GB" : "н/д";
        GpuClock.Text = s.GpuClock.HasValue ? $"{s.GpuClock:0} MHz" : "н/д";
        GpuThrottle.Visibility = s.GpuThermalThrottle ? Visibility.Visible : Visibility.Collapsed;

        RamText.Text = $"{s.RamUsedMb / 1024:0.0} / {s.RamTotalMb / 1024:0.0} GB ({s.RamUsedMb / Math.Max(1, s.RamTotalMb) * 100:0}%)";

        TempChart.Push(s.Time, s.CpuTemp, s.GpuTemp);
        FanChart.Push(s.Time, st.Connected ? st.Applied : null);
        Editor.SetMarker(EditingGpu ? st.GpuTempSmoothed : st.CpuTempSmoothed);

        if (d != null && d.Cooler != _cooler)
        {
            _cooler = d.Cooler;
            DeviceTitle.Text = "Подставка " + _cooler.Name;
            BuildLighting(_cooler);
            LoadLighting();
        }
        else if (firstDevice && Light == null) LoadLighting();
    }

    // ---------------- window ----------------

    public void AllowClose() { _allowClose = true; Close(); }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            S.Save();
        }
        base.OnClosing(e);
    }
}
