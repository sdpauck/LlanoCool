using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using LlanoCool.Control;
using LlanoCool.Device;
using LlanoCool.Sensors;
using Forms = System.Windows.Forms;

namespace LlanoCool;

public partial class App : System.Windows.Application
{
    private const string ShowEventName = @"Local\LlanoCool.Show";
    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private Forms.NotifyIcon? _tray;
    private IntPtr _trayIconHandle;
    private int _trayShown = -2;
    private bool _trayConnected;

    public AppSettings Settings { get; private set; } = null!;
    public CoolerHub Device { get; private set; } = null!;
    public SensorHub Sensors { get; private set; } = null!;
    public FanController Controller { get; private set; } = null!;
    private MainWindow? _window;

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        int ai = Array.IndexOf(e.Args, "--analyze");
        if (ai >= 0 && ai + 1 < e.Args.Length)
        {
            AnalyzeToFile(e.Args[ai + 1]);
            Shutdown();
            return;
        }
        _mutex = new Mutex(true, @"Local\LlanoCool.SingleInstance", out bool first);
        if (!first)
        {
            ShowRunningInstance();
            Shutdown();
            return;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        Settings = AppSettings.Load();
        Device = new CoolerHub();
        Sensors = new SensorHub();
        Controller = new FanController(Device, Sensors, Settings);

        _window = new MainWindow(this);
        CreateTray();
        Controller.Updated += s => Dispatcher.BeginInvoke(() =>
        {
            _window.OnStatus(s);
            UpdateTray(s);
        });
        Controller.Start();
        ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => Dispatcher.BeginInvoke(ShowMain), null, Timeout.Infinite, false);

        if (!e.Args.Contains("--minimized")) ShowMain();
    }

    private static void ShowRunningInstance()
    {
        if (EventWaitHandle.TryOpenExisting(ShowEventName, out var show))
        {
            // Windows lets only the program the user has just started bring a window to the front, so pass that right on
            const int ASFW_ANY = -1;
            AllowSetForegroundWindow(ASFW_ANY);
            using (show) show.Set();
        }
        else // a version without this event is running
            System.Windows.MessageBox.Show("Уже запущена другая версия LlanoCool. Закройте её через значок в трее и запустите программу снова.", "LlanoCool");
    }

    public void RefreshMain() => _window?.RefreshProfiles();

    /// <summary>Headless analysis of a calibration CSV: writes &lt;csv&gt;.report.txt (for checking the model offline).</summary>
    private static void AnalyzeToFile(string csv)
    {
        var data = CalSample.LoadCsv(csv);
        var sb = new System.Text.StringBuilder();
        foreach (var (name, t, p, thr, target, rpm) in new (string, Func<CalSample, double?>, Func<CalSample, double?>, Func<CalSample, bool>, double, Func<CalSample, double?>)[]
                 {
                     ("CPU", s => s.CpuT, s => s.CpuP, s => s.CpuThr, 95, s => s.CpuFanRpm),
                     ("GPU", s => s.GpuT, s => s.GpuP, s => s.GpuThr, 75, s => s.GpuFanRpm),
                 })
        {
            var r = CalibrationAnalysis.Analyze(name, data, t, p, thr, target, 0, rpm);
            sb.AppendLine($"== {name}: a={r.Intercept:0.00} kCpu={r.KCpu:0.000} kGpu={r.KGpu:0.000} ref={r.RefLabel} rmse={r.Rmse:0.00} benefit={r.Benefit:0.00} knee={r.Knee}");
            foreach (var e in r.Excluded) sb.AppendLine($"   EXCLUDED step {e.Step} fan {e.Fan}%: load {e.TotalPower:0} W < {CalibrationAnalysis.MinLoadShare:0%} of {e.RefPower:0} W");
            foreach (var kv in r.Offset) sb.AppendLine($"   offset({kv.Key}%)={kv.Value:0.00}");
            foreach (var l in r.Levels) sb.AppendLine($"   fan {l.Fan,3}% n={l.N} Tmed={l.TMedian:0.0} Pmed={l.PMedian:0.0} thr={l.ThrottlePct:0}% model={l.ModelT:0.0} laptopFan={l.LaptopFanRpm:0}");
            sb.AppendLine("   curve: " + string.Join(" ", r.Curve.Select(c => $"({c.T:0},{c.S:0})")));
            sb.AppendLine("   " + r.Summary);
        }
        System.IO.File.WriteAllText(csv + ".report.txt", sb.ToString());
    }

    public void ShowMain()
    {
        if (_window == null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void CreateTray()
    {
        _tray = new Forms.NotifyIcon { Text = "LlanoCool", Visible = true };
        _tray.DoubleClick += (_, _) => ShowMain();
        _tray.MouseClick += (_, a) => { if (a.Button == Forms.MouseButtons.Left) ShowMain(); };
        _tray.ContextMenuStrip = new Forms.ContextMenuStrip();
        _tray.ContextMenuStrip.Opening += (_, _) => BuildTrayMenu();
        BuildTrayMenu();
        SetTrayIcon(-1, false);
    }

    private void BuildTrayMenu()
    {
        var m = _tray!.ContextMenuStrip!;
        m.Items.Clear();
        m.Items.Add("Открыть", null, (_, _) => ShowMain());
        m.Items.Add(new Forms.ToolStripSeparator());
        foreach (var p in Settings.Profiles)
        {
            var name = p.Name;
            var item = new Forms.ToolStripMenuItem(name) { Checked = !Settings.ManualMode && Settings.ActiveProfile == name };
            item.Click += (_, _) => { Settings.ManualMode = false; Settings.ActiveProfile = name; Settings.Save(); _window?.RefreshProfiles(); };
            m.Items.Add(item);
        }
        var manual = new Forms.ToolStripMenuItem($"Ручной ({Settings.ManualSpeed}%)") { Checked = Settings.ManualMode };
        manual.Click += (_, _) => { Settings.ManualMode = true; Settings.Save(); _window?.RefreshProfiles(); };
        m.Items.Add(manual);
        m.Items.Add(new Forms.ToolStripSeparator());
        m.Items.Add("Выход", null, (_, _) => ExitApp());
    }

    private void UpdateTray(ControllerStatus s)
    {
        if (_tray == null) return;
        int shown = s.Connected ? s.Applied : -1;
        if (shown != _trayShown || s.Connected != _trayConnected) SetTrayIcon(shown, s.Connected);
        string mode = s.Manual ? "ручной" : s.ProfileName;
        string text = s.Connected
            ? $"LlanoCool: {s.Applied}% ({mode})\nCPU {s.Sensors.CpuTemp:0}°C  GPU {s.Sensors.GpuTemp:0}°C"
            : "LlanoCool: подставка не найдена";
        _tray.Text = text.Length > 127 ? text[..127] : text;
    }

    private void SetTrayIcon(int speed, bool connected)
    {
        _trayShown = speed;
        _trayConnected = connected;
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            if (!connected || speed < 0)
            {
                // Нет подставки: оригинальная иконка приложения в сером.
                using var gray = new System.Drawing.Imaging.ImageAttributes();
                gray.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix(new[]
                {
                    new[] { .30f, .30f, .30f, 0, 0 },
                    new[] { .59f, .59f, .59f, 0, 0 },
                    new[] { .11f, .11f, .11f, 0, 0 },
                    new[] { 0f, 0, 0, 1, 0 },
                    new[] { 0f, 0, 0, 0, 1 },
                }));
                using var src = AppIcon32();
                g.DrawImage(src, new Rectangle(0, 0, 32, 32), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, gray);
            }
            else
            {
                // Стиль оригинальной иконки: тёмно-синий фон, обводка лайм → синий → фиолетовый.
                using var path = RoundedRect(new RectangleF(1.5f, 1.5f, 29, 29), 7);
                using (var bg = new System.Drawing.Drawing2D.LinearGradientBrush(new PointF(0, 0), new PointF(0, 32),
                           Color.FromArgb(0x1E, 0x31, 0x56), Color.FromArgb(0x11, 0x21, 0x46)))
                    g.FillPath(bg, path);
                using (var rim = new System.Drawing.Drawing2D.LinearGradientBrush(new PointF(0, 0), new PointF(32, 32),
                           Color.FromArgb(0xC1, 0xFB, 0x6A), Color.FromArgb(0x8A, 0x5C, 0xFF)))
                {
                    rim.InterpolationColors = new System.Drawing.Drawing2D.ColorBlend
                    {
                        Colors = new[] { Color.FromArgb(0xC1, 0xFB, 0x6A), Color.FromArgb(0x47, 0xA8, 0xF5), Color.FromArgb(0x8A, 0x5C, 0xFF) },
                        Positions = new[] { 0f, .5f, 1f },
                    };
                    using var pen = new Pen(rim, 2.4f);
                    g.DrawPath(pen, path);
                }
                string txt = speed >= 100 ? "MX" : speed.ToString();
                using var font = new Font("Segoe UI", txt.Length > 1 ? 15f : 18f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
                var size = g.MeasureString(txt, font);
                g.DrawString(txt, font, Brushes.White, (32 - size.Width) / 2 + 0.5f, (32 - size.Height) / 2 + 0.5f);
            }
        }
        IntPtr h = bmp.GetHicon();
        _tray!.Icon = Icon.FromHandle(h);
        if (_trayIconHandle != IntPtr.Zero) DestroyIcon(_trayIconHandle);
        _trayIconHandle = h;
    }

    private static Bitmap AppIcon32()
    {
        try
        {
            using var ico = new Icon(Icon.ExtractAssociatedIcon(Environment.ProcessPath!)!, 32, 32);
            return ico.ToBitmap();
        }
        catch
        {
            return SystemIcons.Application.ToBitmap();
        }
    }

    private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2;
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void ExitApp()
    {
        Settings.Save();
        Controller.Dispose();
        Device.Dispose();
        Sensors.Dispose();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        if (_trayIconHandle != IntPtr.Zero) DestroyIcon(_trayIconHandle);
        _window?.AllowClose();
        Shutdown();
    }
}
