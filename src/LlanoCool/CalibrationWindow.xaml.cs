using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using LlanoCool.Control;
using LlanoCool.UI;
using Microsoft.Win32;

namespace LlanoCool;

public partial class CalibrationWindow : Window
{
    private readonly App _app;
    private CalibrationRunner? _runner;
    private CancellationTokenSource? _cts;
    private System.Collections.Generic.List<CalSample> _data = new();
    private ComponentResult? _cpu, _gpu;
    private int _stress;
    private static readonly int[] StressLevels = [0, 25, 50, 100];

    public CalibrationWindow(App app)
    {
        _app = app;
        InitializeComponent();

        TempChart.AddSeries("CPU", Theme.Cpu);
        TempChart.AddSeries("GPU", Theme.Gpu);
        PowerChart.AddSeries("CPU", Theme.Cpu);
        PowerChart.AddSeries("GPU", Theme.Gpu);
        PowerChart.Unit = " W";
        PowerChart.Max = 160;
        FanChart.AddSeries("Обдув", Theme.Fan);
        FanChart.Unit = "%";

        foreach (int s in StressLevels)
        {
            int level = s;
            var rb = new RadioButton
            {
                GroupName = "stress", Style = (Style)FindResource("Chip"), Padding = new Thickness(10, 3, 10, 3),
                Content = s == 0 ? "нет" : $"{s}% ядер", IsChecked = s == 0,
            };
            rb.Checked += (_, _) => _stress = level;
            StressPanel.Children.Add(rb);
        }

        DwellSlider.ValueChanged += (_, _) => UpdateLabels();
        LevelsBox.TextChanged += (_, _) => UpdateLabels();
        CpuTarget.ValueChanged += (_, _) => { UpdateLabels(); Reanalyze(); };
        GpuTarget.ValueChanged += (_, _) => { UpdateLabels(); Reanalyze(); };
        FloorSlider.ValueChanged += (_, _) => { UpdateLabels(); Reanalyze(); };
        UpdateLabels();

        BtnStart.Click += async (_, _) => await StartAsync();
        BtnStop.Click += (_, _) => _cts?.Cancel();
        BtnFolder.Click += (_, _) =>
        {
            System.IO.Directory.CreateDirectory(AppSettings.Dir);
            Process.Start(new ProcessStartInfo("explorer.exe", AppSettings.Dir) { UseShellExecute = true });
        };
        BtnLoad.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { InitialDirectory = AppSettings.Dir, Filter = "CSV калибровки|calibration-*.csv|CSV|*.csv" };
            if (dlg.ShowDialog(this) != true) return;
            _data = CalSample.LoadCsv(dlg.FileName);
            StatusText.Text = $"Загружено {_data.Count} замеров из {System.IO.Path.GetFileName(dlg.FileName)}";
            ShowRecorded(_data);
            Reanalyze();
        };
        BtnSave.Click += (_, _) => SaveProfile();
    }

    private int[] ParseLevels() =>
        LevelsBox.Text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s, out int v) ? Math.Clamp(v, 0, 100) : -1)
            .Where(v => v >= 0).ToArray();

    private void UpdateLabels()
    {
        if (DwellValue == null) return;
        DwellValue.Text = $"{DwellSlider.Value:0} мин";
        CpuTargetValue.Text = $"{CpuTarget.Value:0}°C";
        GpuTargetValue.Text = $"{GpuTarget.Value:0}°C";
        FloorValue.Text = $"{FloorSlider.Value:0}%";
        int n = ParseLevels().Length;
        Duration.Text = $"Длительность: {n} × {DwellSlider.Value:0} мин ≈ {n * DwellSlider.Value:0} мин (первая половина каждого шага — на установление)";
    }

    private async System.Threading.Tasks.Task StartAsync()
    {
        var levels = ParseLevels();
        if (levels.Length < 2) { MessageBox.Show(this, "Нужно минимум 2 уровня обдува.", "LlanoCool"); return; }
        int dwell = (int)DwellSlider.Value * 60;
        var cfg = new CalibrationConfig(levels, dwell, dwell / 2, _stress);

        TempChart.Capacity = PowerChart.Capacity = FanChart.Capacity = levels.Length * dwell + 30;
        TempChart.Clear(); PowerChart.Clear(); FanChart.Clear();
        _runner = new CalibrationRunner(_app.Controller);
        _runner.Progress += p => Dispatcher.BeginInvoke(() => OnProgress(p));
        _cts = new CancellationTokenSource();
        BtnStart.IsEnabled = false; BtnLoad.IsEnabled = false; BtnStop.IsEnabled = true; BtnSave.IsEnabled = false;
        StatusText.Text = "Запуск…";
        bool cancelled = false;
        try { await _runner.RunAsync(cfg, _cts.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        finally
        {
            BtnStart.IsEnabled = true; BtnLoad.IsEnabled = true; BtnStop.IsEnabled = false;
        }
        _data = _runner.Samples;
        StatusText.Text = (cancelled ? "Остановлено. " : "Готово. ") + $"Замеров: {_data.Count}. Данные: {_runner.CsvPath}";
        Progress.Value = cancelled ? Progress.Value : 1;
        Reanalyze();
    }

    private void OnProgress(CalProgress p)
    {
        var s = p.Last;
        Progress.Value = (p.Step + Math.Min(1, p.StepElapsed / p.StepTotal)) / p.Steps;
        string phase = p.StepElapsed < p.StepTotal / 2 ? "установление" : "замер";
        StatusText.Text = $"Шаг {p.Step + 1}/{p.Steps} · обдув {p.Fan}% · {phase} · осталось {p.Remaining:mm\\:ss}" +
                          (s == null ? "" : $"   |   CPU {s.CpuT:0}°C {s.CpuP:0} W · GPU {s.GpuT:0}°C {s.GpuP:0} W");
        if (s == null) return;
        TempChart.Push(s.Time, s.CpuT, s.GpuT);
        PowerChart.Push(s.Time, s.CpuP, s.GpuP);
        FanChart.Push(s.Time, p.Fan);
    }

    private void ShowRecorded(System.Collections.Generic.IReadOnlyList<CalSample> data)
    {
        TempChart.Capacity = PowerChart.Capacity = FanChart.Capacity = Math.Max(2, data.Count);
        TempChart.Clear(); PowerChart.Clear(); FanChart.Clear();
        foreach (var s in data)
        {
            TempChart.Push(s.Time, s.CpuT, s.GpuT);
            PowerChart.Push(s.Time, s.CpuP, s.GpuP);
            FanChart.Push(s.Time, s.Fan);
        }
        Progress.Value = data.Count > 0 ? 1 : 0;
    }

    private void Reanalyze()
    {
        if (_data.Count == 0 || CpuSummary == null) return;
        int floor = (int)FloorSlider.Value;
        _cpu = CalibrationAnalysis.Analyze("CPU", _data, s => s.CpuT, s => s.CpuP, s => s.CpuThr, CpuTarget.Value, floor, s => s.CpuFanRpm);
        _gpu = CalibrationAnalysis.Analyze("GPU", _data, s => s.GpuT, s => s.GpuP, s => s.GpuThr, GpuTarget.Value, floor, s => s.GpuFanRpm);
        EffectView.SetData((_cpu, Theme.Cpu), (_gpu, Theme.Gpu));
        CpuSummary.Text = "CPU: " + _cpu.Summary;
        GpuSummary.Text = "GPU: " + _gpu.Summary;

        var sb = new StringBuilder();
        sb.AppendLine("Обдув   N   CPU °C   CPU W  троттл  вент.RPM │  GPU °C   GPU W  троттл  вент.RPM");
        var fans = _cpu.Levels.Select(l => l.Fan).Union(_gpu.Levels.Select(l => l.Fan)).OrderBy(f => f);
        foreach (int f in fans)
        {
            var c = _cpu.Levels.FirstOrDefault(l => l.Fan == f);
            var g = _gpu.Levels.FirstOrDefault(l => l.Fan == f);
            string Cell(double? v, string fmt, int w) => (v.HasValue ? v.Value.ToString(fmt, CultureInfo.CurrentCulture) : "—").PadLeft(w);
            sb.AppendLine($"{f,4}% {(c?.N ?? g?.N ?? 0),4} {Cell(c?.TMedian, "0.0", 8)} {Cell(c?.PMedian, "0.0", 7)} {Cell(c?.ThrottlePct, "0'%'", 7)} {Cell(c?.LaptopFanRpm, "0", 9)} │ " +
                          $"{Cell(g?.TMedian, "0.0", 7)} {Cell(g?.PMedian, "0.0", 7)} {Cell(g?.ThrottlePct, "0'%'", 7)} {Cell(g?.LaptopFanRpm, "0", 9)}");
        }
        var excluded = _cpu.Excluded;
        foreach (var e in excluded)
            sb.AppendLine($"{e.Fan,4}%    — исключён (шаг {e.Step + 1}): нагрузка CPU+GPU {e.TotalPower:0} W при типичных {e.RefPower:0} W");
        ModelText.Text = $"Типичная нагрузка: {_cpu.RefLabel}. Ошибка модели: CPU ±{_cpu.Rmse:0.0}°C, GPU ±{_gpu.Rmse:0.0}°C. Эффект обдува: " +
                         string.Join(", ", _gpu.Offset.Keys.Select(f => $"{f}%: CPU {_cpu.OffsetAt(f):+0.0;-0.0;0}°C / GPU {_gpu.OffsetAt(f):+0.0;-0.0;0}°C")) + ".";

        bool anyExcluded = excluded.Count > 0;
        ExcludedIcon.Visibility = ExcludedText.Visibility = anyExcluded ? Visibility.Visible : Visibility.Collapsed;
        if (anyExcluded)
        {
            var levelsLeft = _cpu.Levels.Select(l => l.Fan).Union(_gpu.Levels.Select(l => l.Fan)).ToHashSet();
            var lost = excluded.Select(e => e.Fan).Where(f => !levelsLeft.Contains(f)).Distinct().OrderBy(f => f).ToList();
            ExcludedText.Text =
                $"Исключено шагов: {excluded.Count} ({string.Join(", ", excluded.Select(e => $"{e.Fan}%"))}) — на них нагрузка упала ниже " +
                $"{CalibrationAnalysis.MinLoadShare:0%} от типичной ({excluded[0].RefPower:0} W), и температура там не показательна. " +
                (lost.Count > 0
                    ? $"Уровни {string.Join(", ", lost.Select(f => $"{f}%"))} остались без данных — модель интерполирует их по соседним. Чтобы измерить их, повторите калибровку, когда нагрузка будет стабильной (можно короче: например, уровни 0, {string.Join(", ", lost)}, 100)."
                    : "У этих уровней остались другие замеры, модель строится по ним.");
        }
        TableText.Text = sb.ToString();
        BtnSave.IsEnabled = _cpu.HasData || _gpu.HasData;
    }

    private void SaveProfile()
    {
        if (_cpu == null || _gpu == null) return;
        var s = _app.Settings;
        var p = s.Profiles.FirstOrDefault(x => x.Name == "Auto");
        if (p == null) { p = new FanProfile { Name = "Auto" }; s.Profiles.Add(p); }
        p.Cpu = new FanCurve { Enabled = true, Points = _cpu.Curve.Select(c => c.Clone()).ToList() };
        p.Gpu = new FanCurve { Enabled = true, Points = _gpu.Curve.Select(c => c.Clone()).ToList() };
        s.ActiveProfile = "Auto";
        s.ManualMode = false;
        s.Save();
        _app.RefreshMain();
        MessageBox.Show(this, "Профиль «Auto» сохранён и включён. Его кривые можно доработать в главном окне.", "LlanoCool");
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_cts != null && BtnStop.IsEnabled)
        {
            if (MessageBox.Show(this, "Калибровка идёт. Остановить?", "LlanoCool", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _cts.Cancel();
        }
        base.OnClosing(e);
    }
}
