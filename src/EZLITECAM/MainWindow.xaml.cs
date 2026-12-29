using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NAudio.CoreAudioApi;

namespace EzLiteCam;

public sealed record RecentItem(string Path, string Name, string Info, string Icon);

public partial class MainWindow : Window
{
    private enum State { Idle, Countdown, Starting, Recording, Finishing }

    private static readonly CultureInfo Ru = new("ru-RU");
    private static readonly string[] QualityNames =
        { "Низкое — компактный файл", "Среднее", "Высокое (рекомендуется)", "Максимальное", "Своё (ползунок ниже)" };
    private static readonly double[] QualityBpp = { 0.04, 0.07, 0.11, 0.18 };
    private static readonly int[] FpsValues = { 10, 15, 20, 24, 25, 30, 50, 60 };
    private static readonly int[] AudioRates = { 96, 128, 160, 192, 256, 320 };

    private readonly AppSettings _s;
    private bool _loading = true;
    private List<MonitorInfo> _monitors = new();
    private RegionFrameWindow? _frame;
    private RecorderBase? _rec;
    private RecordingToolbar? _toolbar;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private Dictionary<VideoEncoder, bool>? _hw;
    private State _state = State.Idle;
    private bool _busy;
    private bool _countdownCancel;
    private bool _closeAfterStop;
    private int _tick;
    private long _lastBytes;
    private LevelMonitor? _micTest;
    private LevelMonitor? _pvMic, _pvSys;   // показ уровней до записи
    private readonly DispatcherTimer _levelTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private double _micLv, _sysLv;
    private ClickHighlighter? _clicks;
    private readonly DispatcherTimer _micTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private double _micShown, _micHold;
    private DateTime _micHoldUntil;

    public MainWindow()
    {
        InitializeComponent();
        _s = AppSettings.Load();
        _timer.Tick += OnTick;
        _micTimer.Tick += OnMicTick;
        _levelTimer.Tick += OnLevelTick;
        MicTestMeter.SizeChanged += (_, _) => PlaceMicMarks();
        HkStart.Changed += OnHotkeyChanged;
        HkStop.Changed += OnHotkeyChanged;
        HkPause.Changed += OnHotkeyChanged;
        foreach (var hb in new[] { HkStart, HkStop, HkPause })
        {
            // пока вводится сочетание, глобальные клавиши отключены, иначе их «перехватит» Windows
            hb.GotKeyboardFocus += (_, _) =>
            {
                var h = new WindowInteropHelper(this).Handle;
                for (int i = 1; i <= 3; i++) Native.UnregisterHotKey(h, i);
            };
            hb.LostKeyboardFocus += (_, _) => RegisterHotkeys();
        }
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnClosing;
        StateChanged += (_, _) => { if (WindowState != WindowState.Minimized) Native.SetExcludeFromCapture(this, _s.HideAppFromCapture); };
    }

    // ================== Инициализация ==================

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _monitors = Native.GetMonitors();
        FillLists();
        LoadSettingsToUi();
        _loading = false;
        ApplyMode();
        Recalc();
        RefreshRecent();
        Tabs.SelectedIndex = 0;
        if (TabStrip.Children[0] is RadioButton first) first.IsChecked = true;
        _ = DetectEncodersAsync();

        if (!FFmpeg.Exists)
            MessageBox.Show("Не найден компонент ffmpeg.exe рядом с программой. Переустановите EZ Lite Cam.",
                "EZ Lite Cam", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void FillLists()
    {
        MonitorBox.Items.Clear();
        foreach (var m in _monitors) MonitorBox.Items.Add(m.DisplayName);
        if (_monitors.Count > 1)
        {
            var v = Native.VirtualScreen(_monitors);
            MonitorBox.Items.Add($"Все мониторы — {v.Width}×{v.Height}");
        }

        RegionPresetBox.Items.Clear();
        foreach (var p in new[] { "Выбрать размер…", "640 × 480", "854 × 480", "1280 × 720 (HD)", "1600 × 900", "1920 × 1080 (Full HD)", "1080 × 1920 (вертикальное)" })
            RegionPresetBox.Items.Add(p);
        RegionPresetBox.SelectedIndex = 0;

        QualityBox.Items.Clear();
        foreach (var q in QualityNames) QualityBox.Items.Add(q);

        FpsBox.Items.Clear();
        foreach (var f in FpsValues) FpsBox.Items.Add(f + " кадров/с");

        ResBox.Items.Clear();
        foreach (var r in new[] { "Исходное (как на экране)", "2160p (4K)", "1440p", "1080p (Full HD)", "720p (HD)", "480p" })
            ResBox.Items.Add(r);

        SpeedBox.Items.Clear();
        SpeedBox.Items.Add("Быстрее — меньше нагрузка");
        SpeedBox.Items.Add("Баланс (рекомендуется)");
        SpeedBox.Items.Add("Компактнее — лучше сжатие");

        FillEncoderBox();

        AacBox.Items.Clear(); Mp3Box.Items.Clear();
        foreach (var a in AudioRates) { AacBox.Items.Add(a + " кбит/с"); Mp3Box.Items.Add(a + " кбит/с"); }

        NoiseBox.Items.Clear();
        foreach (var n in new[] { "Выключено", "Слабое", "Среднее (рекомендуется)", "Сильное" }) NoiseBox.Items.Add(n);

        FillDevices();
    }

    private void FillEncoderBox()
    {
        var sel = _s.Encoder;
        EncoderBox.Items.Clear();
        foreach (var e in Enum.GetValues<VideoEncoder>())
        {
            string text = e switch
            {
                VideoEncoder.Auto => _hw == null ? "Авто (проверка…)" : $"Авто — {FFmpeg.EncoderName(FFmpeg.ResolveAuto(_hw))}",
                VideoEncoder.Cpu => "Процессор (x264) — работает везде",
                VideoEncoder.Nvidia => "Видеокарта NVIDIA (NVENC)",
                VideoEncoder.Intel => "Графика Intel (Quick Sync)",
                VideoEncoder.Amd => "Видеокарта AMD (AMF)",
                _ => e.ToString(),
            };
            bool ok = true;
            if (_hw != null && e is VideoEncoder.Nvidia or VideoEncoder.Intel or VideoEncoder.Amd)
            {
                ok = _hw.TryGetValue(e, out var a) && a;
                if (!ok) text += " — недоступно";
            }
            EncoderBox.Items.Add(new ComboBoxItem { Content = text, Tag = e, IsEnabled = ok });
        }
        if (_hw != null && sel is VideoEncoder.Nvidia or VideoEncoder.Intel or VideoEncoder.Amd && !(_hw.TryGetValue(sel, out var av) && av))
            sel = VideoEncoder.Auto;
        EncoderBox.SelectedIndex = (int)sel;
    }

    private void FillDevices()
    {
        var wasLoading = _loading;
        _loading = true;
        MicBox.Items.Clear();
        foreach (var d in AudioDevices.List(DataFlow.Capture)) MicBox.Items.Add(d);
        SysBox.Items.Clear();
        foreach (var d in AudioDevices.List(DataFlow.Render)) SysBox.Items.Add(d);
        SelectDevice(MicBox, _s.MicDeviceId);
        SelectDevice(SysBox, _s.SystemDeviceId);
        _loading = wasLoading;
    }

    private static void SelectDevice(ComboBox box, string? id)
    {
        int idx = 0;
        for (int i = 0; i < box.Items.Count; i++)
            if (box.Items[i] is AudioDeviceItem d && d.Id == id) { idx = i; break; }
        box.SelectedIndex = idx;
    }

    private void LoadSettingsToUi()
    {
        ModeScreen.IsChecked = _s.Mode == CaptureMode.FullScreen;
        ModeRegion.IsChecked = _s.Mode == CaptureMode.Region;
        ModeAudio.IsChecked = _s.Mode == CaptureMode.AudioOnly;

        int mi = _s.MonitorIndex < 0 ? _monitors.Count : _s.MonitorIndex;
        MonitorBox.SelectedIndex = Math.Clamp(mi, 0, MonitorBox.Items.Count - 1);

        QualityBox.SelectedIndex = Math.Clamp(_s.QualityPreset, 0, 4);
        BitrateSlider.Value = Math.Clamp(_s.VideoBitrateMbps, 0.5, 60);
        FpsBox.SelectedIndex = Math.Max(0, Array.IndexOf(FpsValues, _s.Fps) is var f && f >= 0 ? f : 5);
        ResBox.SelectedIndex = _s.OutputHeight switch { 2160 => 1, 1440 => 2, 1080 => 3, 720 => 4, 480 => 5, _ => 0 };
        SpeedBox.SelectedIndex = Math.Clamp(_s.CpuSpeed, 0, 2);
        CursorCheck.IsChecked = _s.DrawCursor;
        ClicksCheck.IsChecked = _s.ShowClicks;

        MicCheck.IsChecked = _s.RecordMic;
        SysCheck.IsChecked = _s.RecordSystem;
        MicVol.Value = VolScale.ToPos(_s.MicVolume);
        NoiseBox.SelectedIndex = Math.Clamp(_s.MicNoiseSuppression, 0, 3);
        AutoGainCheck.IsChecked = _s.MicAutoGain;
        SysVol.Value = VolScale.ToPos(_s.SystemVolume);
        FollowVolCheck.IsChecked = _s.FollowWindowsVolume;
        DuckCheck.IsChecked = _s.DuckSystemAudio;
        EchoCheck.IsChecked = _s.EchoCancel;
        SyncQuickPanel();
        AacBox.SelectedIndex = Math.Max(0, Array.IndexOf(AudioRates, _s.AudioBitrateKbps) is var a && a >= 0 ? a : 3);
        Mp3Box.SelectedIndex = Math.Max(0, Array.IndexOf(AudioRates, _s.Mp3BitrateKbps) is var b && b >= 0 ? b : 3);

        FolderText.Text = _s.OutputFolder;
        OpenAfterCheck.IsChecked = _s.OpenFolderAfter;
        HideAppCheck.IsChecked = _s.HideAppFromCapture;
        MinimizeCheck.IsChecked = _s.HideOnRecord;
        CountdownCheck.IsChecked = _s.CountdownEnabled;
        FrameCheck.IsChecked = _s.ShowRecordingFrame;
        PlannedText.Text = _s.PlannedMinutes.ToString();
        HkStart.SetValue(Hotkey.Parse(_s.HotkeyStart));
        HkStop.SetValue(Hotkey.Parse(_s.HotkeyStop));
        HkPause.SetValue(Hotkey.Parse(_s.HotkeyPause));
        UpdateVolTexts();
    }

    private void ReadUiToSettings()
    {
        _s.Mode = ModeRegion.IsChecked == true ? CaptureMode.Region : ModeAudio.IsChecked == true ? CaptureMode.AudioOnly : CaptureMode.FullScreen;
        _s.MonitorIndex = MonitorBox.SelectedIndex >= _monitors.Count ? -1 : Math.Max(0, MonitorBox.SelectedIndex);
        _s.QualityPreset = Math.Max(0, QualityBox.SelectedIndex);
        _s.VideoBitrateMbps = BitrateSlider.Value;
        _s.Fps = FpsValues[Math.Max(0, FpsBox.SelectedIndex)];
        _s.OutputHeight = ResBox.SelectedIndex switch { 1 => 2160, 2 => 1440, 3 => 1080, 4 => 720, 5 => 480, _ => 0 };
        _s.CpuSpeed = Math.Max(0, SpeedBox.SelectedIndex);
        _s.DrawCursor = CursorCheck.IsChecked == true;
        _s.ShowClicks = ClicksCheck.IsChecked == true;
        if (EncoderBox.SelectedItem is ComboBoxItem ci && ci.Tag is VideoEncoder ve) _s.Encoder = ve;

        _s.RecordMic = MicCheck.IsChecked == true;
        _s.RecordSystem = SysCheck.IsChecked == true;
        _s.MicDeviceId = (MicBox.SelectedItem as AudioDeviceItem)?.Id;
        _s.SystemDeviceId = (SysBox.SelectedItem as AudioDeviceItem)?.Id;
        _s.MicVolume = Math.Round(MicGain, 4);
        _s.MicNoiseSuppression = Math.Max(0, NoiseBox.SelectedIndex);
        _s.MicAutoGain = AutoGainCheck.IsChecked == true;
        _s.SystemVolume = Math.Round(SysGain, 4);
        _s.FollowWindowsVolume = FollowVolCheck.IsChecked == true;
        _s.DuckSystemAudio = DuckCheck.IsChecked == true;
        _s.EchoCancel = EchoCheck.IsChecked == true;
        _s.AudioBitrateKbps = AudioRates[Math.Max(0, AacBox.SelectedIndex)];
        _s.Mp3BitrateKbps = AudioRates[Math.Max(0, Mp3Box.SelectedIndex)];

        _s.OpenFolderAfter = OpenAfterCheck.IsChecked == true;
        _s.HideAppFromCapture = HideAppCheck.IsChecked == true;
        _s.HideOnRecord = MinimizeCheck.IsChecked == true;
        _s.CountdownEnabled = CountdownCheck.IsChecked == true;
        _s.ShowRecordingFrame = FrameCheck.IsChecked == true;
        if (int.TryParse(PlannedText.Text, out var pm) && pm > 0) _s.PlannedMinutes = Math.Min(pm, 100000);
    }

    private async Task DetectEncodersAsync()
    {
        if (!FFmpeg.Exists) { _hw = new() { [VideoEncoder.Cpu] = true }; }
        else _hw = await FFmpeg.DetectEncodersAsync();
        _loading = true;
        FillEncoderBox();
        _loading = false;
        Recalc();
    }

    // ================== Горячие клавиши, заголовок ==================

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var h = new WindowInteropHelper(this).Handle;
        try { int dark = 1; DwmSetWindowAttribute(h, 20, ref dark, 4); } catch { }
        Native.SetExcludeFromCapture(this, _s.HideAppFromCapture);
        HwndSource.FromHwnd(h)?.AddHook(WndProc);
        RegisterHotkeys();
    }

    private Hotkey HkStartV => Hotkey.Parse(_s.HotkeyStart);
    private Hotkey HkStopV => Hotkey.Parse(_s.HotkeyStop);
    private Hotkey HkPauseV => Hotkey.Parse(_s.HotkeyPause);
    private bool HkToggle => !HkStartV.IsEmpty && HkStartV == HkStopV;

    private void RegisterHotkeys()
    {
        var h = new WindowInteropHelper(this).Handle;
        if (h == IntPtr.Zero) return;
        for (int i = 1; i <= 3; i++) Native.UnregisterHotKey(h, i);
        var failed = new List<string>();
        void Reg(int id, Hotkey k)
        {
            if (k.IsEmpty) return;
            if (!Native.RegisterHotKey(h, id, k.NativeMods | Native.MOD_NOREPEAT, k.Vk)) failed.Add(k.ToString());
        }
        Reg(1, HkStartV);
        if (!HkToggle) Reg(2, HkStopV);
        if (HkPauseV != HkStartV && HkPauseV != HkStopV) Reg(3, HkPauseV);
        else if (!HkPauseV.IsEmpty) failed.Add(HkPauseV + " (совпадает с записью)");
        HotkeyWarn.Text = failed.Count > 0
            ? "Не удалось назначить: " + string.Join(", ", failed) + ". Сочетание занято другой программой или Windows — выберите другое."
            : "";
        HotkeyWarn.Visibility = failed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        string Fmt(Hotkey k) => k.IsEmpty ? "—" : k.ToString();
        HotkeyHint.Text = HkToggle
            ? $"{Fmt(HkStartV)} — запись / стоп     {Fmt(HkPauseV)} — пауза"
            : $"{Fmt(HkStartV)} — запись   {Fmt(HkStopV)} — стоп   {Fmt(HkPauseV)} — пауза";
        UpdateButtonTips();
    }

    private void UpdateButtonTips()
    {
        string K(Hotkey k) => k.IsEmpty ? "" : $" ({k})";
        RecBtn.ToolTip = _state switch
        {
            State.Countdown => "Отменить запуск" + K(HkStartV),
            State.Recording => "Остановить и сохранить" + K(HkStopV),
            _ => "Начать запись" + K(HkStartV),
        };
        PauseBtn.ToolTip = "Пауза / продолжить" + K(HkPauseV);
    }

    private void OnHotkeyChanged()
    {
        _s.HotkeyStart = HkStart.Value.ToString();
        _s.HotkeyStop = HkStop.Value.ToString();
        _s.HotkeyPause = HkPause.Value.ToString();
        _s.Save();
        RegisterHotkeys();
    }

    private void OnHotkeysDefault(object sender, RoutedEventArgs e)
    {
        HkStart.SetValue(Hotkey.Parse("F9"));
        HkStop.SetValue(Hotkey.Parse("F9"));
        HkPause.SetValue(Hotkey.Parse("F10"));
        OnHotkeyChanged();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == 1)
            {
                if (HkToggle || _state is State.Idle or State.Countdown) OnRecClick(this, new RoutedEventArgs());
            }
            else if (id == 2)
            {
                if (_state is State.Recording or State.Countdown) OnRecClick(this, new RoutedEventArgs());
            }
            else if (id == 3) OnPauseClick(this, new RoutedEventArgs());
            handled = true;
        }
        return IntPtr.Zero;
    }

    // ================== Режимы и область ==================

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        ReadUiToSettings();
        ApplyMode();
        Recalc();
        _s.Save();
    }

    private void ApplyMode()
    {
        SourceScreen.Visibility = _s.Mode == CaptureMode.FullScreen ? Visibility.Visible : Visibility.Collapsed;
        SourceRegion.Visibility = _s.Mode == CaptureMode.Region ? Visibility.Visible : Visibility.Collapsed;
        SourceAudio.Visibility = _s.Mode == CaptureMode.AudioOnly ? Visibility.Visible : Visibility.Collapsed;
        var mon = MonitorBox.SelectedItem as string ?? "";
        ModeScreenSub.Text = mon.Replace(" (основной)", "");
        var r = RegionRect();
        ModeRegionSub.Text = $"{r.Width}×{r.Height}";
        RegionInfo.Text = $"Сейчас: {r.Width}×{r.Height}, позиция {r.X}, {r.Y}";
        UpdateFrame();
    }

    private PixelRect RegionRect()
    {
        var v = _monitors.Count > 0 ? Native.VirtualScreen(_monitors) : new PixelRect(0, 0, 1920, 1080);
        int w = Math.Clamp(_s.RegionW, 32, v.Width), h = Math.Clamp(_s.RegionH, 32, v.Height);
        int x = Math.Clamp(_s.RegionX, v.X, v.Right - w), y = Math.Clamp(_s.RegionY, v.Y, v.Bottom - h);
        return new PixelRect(x, y, w, h).MakeEven();
    }

    private PixelRect CaptureRect()
    {
        if (_s.Mode == CaptureMode.Region) return RegionRect();
        if (_monitors.Count == 0) _monitors = Native.GetMonitors();
        if (_s.MonitorIndex < 0 || _s.MonitorIndex >= _monitors.Count)
            return _s.MonitorIndex < 0 && _monitors.Count > 1 ? Native.VirtualScreen(_monitors).MakeEven() : _monitors[0].Bounds.MakeEven();
        return _monitors[_s.MonitorIndex].Bounds.MakeEven();
    }

    private void UpdateFrame()
    {
        bool show = _s.Mode == CaptureMode.Region && _s.ShowRecordingFrame;
        if (!show)
        {
            _frame?.Close();
            _frame = null;
            return;
        }
        if (_frame == null)
        {
            _frame = new RegionFrameWindow();
            _frame.SetRegion(RegionRect());
            _frame.Show();
        }
        else _frame.SetRegion(RegionRect());
        _frame.SetRecording(_state is State.Recording or State.Starting or State.Countdown);
    }

    private void OnMonitorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        ReadUiToSettings();
        ApplyMode();
        Recalc();
        _s.Save();
    }

    private async void OnSelectRegion(object sender, RoutedEventArgs e)
    {
        if (_state != State.Idle) return;
        _frame?.Hide();
        var prev = WindowState;
        WindowState = WindowState.Minimized;
        await Task.Delay(250);
        var r = await RegionSelector.SelectAsync();
        WindowState = prev == WindowState.Minimized ? WindowState.Normal : prev;
        Activate();
        if (r != null)
        {
            _s.RegionX = r.Value.X; _s.RegionY = r.Value.Y;
            _s.RegionW = r.Value.Width; _s.RegionH = r.Value.Height;
            _s.Save();
        }
        _frame?.Show();
        ApplyMode();
        Recalc();
    }

    private void OnRegionPreset(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || RegionPresetBox.SelectedIndex <= 0) return;
        var sizes = new (int w, int h)[] { (0, 0), (640, 480), (854, 480), (1280, 720), (1600, 900), (1920, 1080), (1080, 1920) };
        var (w, h) = sizes[RegionPresetBox.SelectedIndex];
        var m = _monitors.FirstOrDefault(x => x.IsPrimary) ?? _monitors.First();
        w = Math.Min(w, m.Bounds.Width); h = Math.Min(h, m.Bounds.Height);
        _s.RegionW = w; _s.RegionH = h;
        _s.RegionX = m.Bounds.X + (m.Bounds.Width - w) / 2;
        _s.RegionY = m.Bounds.Y + (m.Bounds.Height - h) / 2;
        _s.Save();
        RegionPresetBox.SelectedIndex = 0;
        ApplyMode();
        Recalc();
    }

    // ================== Настройки и расчёт размера ==================

    private void OnAnySettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (_micTest != null && (sender == MicBox || sender == MicCheck)) StopMicTest();
        if (sender == MicCheck || sender == SysCheck || sender == EchoCheck) SyncQuickPanel();
        ReadUiToSettings();
        if (_pvMic != null || _pvSys != null)
            if (sender == MicCheck || sender == SysCheck || sender == MicBox || sender == SysBox || sender == FollowVolCheck) StartLevels();
        Recalc();
        _s.Save();
    }

    private void OnQualityChanged(object sender, SelectionChangedEventArgs e) => OnAnySettingChanged(sender, e);

    private void OnBitrateChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BitrateText == null) return;
        BitrateText.Text = FormatMbps(BitrateSlider.Value);
        if (_loading) return;
        // ручное движение ползунка = «своё» качество
        if (BitrateSlider.IsMouseCaptureWithin || BitrateSlider.IsKeyboardFocusWithin)
        {
            _loading = true;
            QualityBox.SelectedIndex = 4;
            _loading = false;
        }
        ReadUiToSettings();
        Recalc();
        _s.Save();
    }

    private double MicGain => VolScale.ToGain(MicVol.Value);
    private double SysGain => VolScale.ToGain(SysVol.Value);

    private void OnVolChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MicVol == null || SysVol == null || MicQuickVol == null || SysQuickVol == null) return;
        MicQuickVol.Value = MicVol.Value;
        SysQuickVol.Value = SysVol.Value;
        UpdateVolTexts();
        if (_micTest != null) _micTest.Gain = MicGain;
        if (_pvMic != null) _pvMic.Gain = MicGain;
        if (_pvSys != null) _pvSys.Gain = SysGain;
        // громкость меняется прямо во время записи
        _rec?.SetGains(MicGain, SysGain);
        if (_toolbar != null && _rec != null) _toolbar.SetVolumes(_rec.HasMic, _rec.HasSys, MicVol.Value, SysVol.Value);
        if (_loading) return;
        ReadUiToSettings();
        _s.Save();
    }

    private void UpdateVolTexts()
    {
        if (MicVolText == null || SysVolText == null) return;
        MicVolText.Text = $"{Math.Round(MicVol.Value)}";
        SysVolText.Text = $"{Math.Round(SysVol.Value)}";
        if (MicQuickText == null || SysQuickText == null) return;
        MicQuickText.Text = MicCheck.IsChecked == true ? MicVolText.Text : "выкл";
        SysQuickText.Text = SysCheck.IsChecked == true ? SysVolText.Text : "выкл";
    }

    // ================== Пульт звука на главном экране ==================

    private void SyncQuickPanel()
    {
        if (MicQuick == null) return;
        MicQuick.IsChecked = MicCheck.IsChecked == true;
        SysQuick.IsChecked = SysCheck.IsChecked == true;
        EchoQuick.IsChecked = EchoCheck.IsChecked == true;
        // эхоподавление имеет смысл, только когда пишутся и микрофон, и звук компьютера
        EchoQuick.Opacity = MicCheck.IsChecked == true && SysCheck.IsChecked == true ? 1 : 0.45;
        MicQuickVol.Value = MicVol.Value;
        SysQuickVol.Value = SysVol.Value;
        MicQuickVol.Opacity = MicCheck.IsChecked == true ? 1 : 0.45;
        SysQuickVol.Opacity = SysCheck.IsChecked == true ? 1 : 0.45;
        UpdateVolTexts();
    }

    private void OnQuickToggle(object sender, RoutedEventArgs e)
    {
        // переключатели справа и на вкладке «Звук» — одно и то же
        if (sender == MicQuick) MicCheck.IsChecked = MicQuick.IsChecked == true;
        else if (sender == SysQuick) SysCheck.IsChecked = SysQuick.IsChecked == true;
        else EchoCheck.IsChecked = EchoQuick.IsChecked == true;
    }

    private void OnQuickVolChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MicVol == null || SysVol == null || MicQuickVol == null || SysQuickVol == null) return;
        if (sender == MicQuickVol) MicVol.Value = MicQuickVol.Value;
        else SysVol.Value = SysQuickVol.Value;
    }

    private void OnLevelsClick(object sender, RoutedEventArgs e)
    {
        if (_pvMic != null || _pvSys != null) { StopLevels(); return; }
        StartLevels();
    }

    /// <summary>Показ уровней до записи: те же источники и громкость, что попадут в запись.</summary>
    private void StartLevels()
    {
        StopLevels();
        ReadUiToSettings();
        var errors = new List<string>();
        if (_s.RecordMic)
        {
            try { _pvMic = new LevelMonitor(_s.MicDeviceId) { Gain = _s.MicVolume }; _pvMic.Start(); }
            catch (Exception ex) { _pvMic?.Dispose(); _pvMic = null; errors.Add("микрофон: " + ex.Message); }
        }
        if (_s.RecordSystem)
        {
            try { _pvSys = new LevelMonitor(_s.SystemDeviceId, loopback: true) { Gain = _s.SystemVolume }; _pvSys.Start(); }
            catch (Exception ex) { _pvSys?.Dispose(); _pvSys = null; errors.Add("звук компьютера: " + ex.Message); }
        }
        if (_pvMic == null && _pvSys == null)
        {
            SizeText.Text = errors.Count > 0 ? "⚠ Не удалось показать уровни" : "Включите микрофон или звук ПК";
            if (errors.Count > 0) SizeText.ToolTip = string.Join("\n", errors);
            return;
        }
        LevelsIcon.Stroke = (Brush)FindResource("Accent");
        LevelsBtn.ToolTip = "Скрыть уровни звука";
        SizeText.Text = "Показ уровней звука";
        _levelTimer.Start();
        Log.Write("Показ уровней до записи включён");
    }

    private void StopLevels()
    {
        bool was = _pvMic != null || _pvSys != null;
        _pvMic?.Dispose(); _pvMic = null;
        _pvSys?.Dispose(); _pvSys = null;
        if (LevelsIcon == null) return;
        LevelsIcon.Stroke = (Brush)FindResource("Text");
        LevelsBtn.ToolTip = "Показать уровни звука до записи: включите музыку и скажите что-нибудь — полоски покажут, как громко это попадёт в запись. Громкость можно подстроить ползунками.";
        if (was && _rec == null)
        {
            _levelTimer.Stop();
            MicMeter.Value = SysMeter.Value = 0;
            _micLv = _sysLv = 0;
            SizeText.Text = "Готов к записи";
        }
    }

    private void OnLevelTick(object? sender, EventArgs e)
    {
        double mic, sys;
        if (_rec != null)
        {
            mic = _rec.HasMic ? _rec.MicLevel : 0;
            sys = _rec.HasSys ? _rec.SysLevel : 0;
        }
        else
        {
            mic = _pvMic?.TakePeak() ?? 0;
            sys = _pvSys?.TakePeak() ?? 0;
        }
        _micLv = Smooth(_micLv, ToMeter(mic));
        _sysLv = Smooth(_sysLv, ToMeter(sys));
        MicMeter.Value = _micLv;
        SysMeter.Value = _sysLv;
        _toolbar?.SetLevels(_micLv, _sysLv);

        static double Smooth(double shown, double v) => v > shown ? v : Math.Max(v, shown - 0.03);
    }

    private void OnPlannedChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        ReadUiToSettings();
        Recalc();
        _s.Save();
    }

    private void OnHideAppChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        ReadUiToSettings();
        Native.SetExcludeFromCapture(this, _s.HideAppFromCapture);
        _s.Save();
    }

    private void OnFrameCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        ReadUiToSettings();
        UpdateFrame();
        _s.Save();
    }

    private VideoEncoder EffectiveEncoder()
    {
        var e = _s.Encoder;
        if (e == VideoEncoder.Auto) return FFmpeg.ResolveAuto(_hw);
        if (_hw != null && e != VideoEncoder.Cpu && !(_hw.TryGetValue(e, out var ok) && ok)) return VideoEncoder.Cpu;
        return e;
    }

    /// <summary>Пересчёт битрейта по пресету и оценка размера файла.</summary>
    private void Recalc()
    {
        if (_loading) return;
        var rect = CaptureRect();
        var (w, h) = FFmpeg.OutputSize(rect, _s.OutputHeight);

        if (_s.QualityPreset is >= 0 and < 4)
        {
            double mbps = w * (double)h * _s.Fps * QualityBpp[_s.QualityPreset] / 1e6;
            mbps = Math.Clamp(Math.Round(mbps * 2) / 2, 0.5, 60);
            _loading = true;
            BitrateSlider.Value = mbps;
            _loading = false;
            _s.VideoBitrateMbps = mbps;
        }
        BitrateText.Text = FormatMbps(_s.VideoBitrateMbps);

        bool audioOnly = _s.Mode == CaptureMode.AudioOnly;
        bool anyAudio = _s.RecordMic || _s.RecordSystem;
        double videoBps = audioOnly ? 0 : _s.VideoBitrateMbps * 1e6;
        double audioBps = !anyAudio ? 0 : (audioOnly ? _s.Mp3BitrateKbps : _s.AudioBitrateKbps) * 1000.0;
        double bytesPerMin = (videoBps + audioBps) / 8 * 60;

        if (audioOnly)
        {
            EstimateMain.Text = anyAudio
                ? $"≈ {FormatBytes(bytesPerMin)} в минуту  ·  {FormatBytes(bytesPerMin * 60)} в час"
                : "Включите микрофон или звук компьютера на вкладке «Звук»";
            EstimateSub.Text = $"MP3 {_s.Mp3BitrateKbps} кбит/с  ·  источники: {SourcesText()}";
        }
        else
        {
            EstimateMain.Text = $"≈ до {FormatBytes(bytesPerMin)} в минуту  ·  {FormatBytes(bytesPerMin * 60)} в час";
            EstimateSub.Text = $"MP4 {w}×{h}  ·  {_s.Fps} к/с  ·  видео {FormatMbps(_s.VideoBitrateMbps)}  ·  " +
                               (anyAudio ? $"звук AAC {_s.AudioBitrateKbps} кбит/с ({SourcesText()})" : "без звука") +
                               $"  ·  {FFmpeg.EncoderName(EffectiveEncoder())}";
        }
        PlannedSize.Text = bytesPerMin > 0 ? FormatBytes(bytesPerMin * _s.PlannedMinutes) : "—";

        EncoderInfo.Text = _hw == null
            ? "Проверяем, какие видеокарты умеют кодировать видео…"
            : $"Будет использоваться: {FFmpeg.EncoderName(EffectiveEncoder())}.";

        UpdateDiskInfo(bytesPerMin);
    }

    private string SourcesText()
    {
        var l = new List<string>();
        if (_s.RecordMic) l.Add("микрофон");
        if (_s.RecordSystem) l.Add("звук ПК");
        return l.Count == 0 ? "нет" : string.Join(" + ", l);
    }

    private void UpdateDiskInfo(double bytesPerMin)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_s.OutputFolder));
            if (string.IsNullOrEmpty(root)) { DiskInfo.Text = ""; return; }
            var di = new DriveInfo(root);
            var free = di.AvailableFreeSpace;
            string hours = bytesPerMin > 0 ? $" — хватит примерно на {FormatDuration(free / bytesPerMin)} записи" : "";
            DiskInfo.Text = $"Свободно на диске {root.TrimEnd('\\')}: {FormatBytes(free)}{hours}";
        }
        catch { DiskInfo.Text = ""; }
    }

    private static string FormatDuration(double minutes)
    {
        if (minutes < 60) return $"{Math.Floor(minutes)} мин";
        double h = minutes / 60;
        return h < 100 ? $"{h.ToString("0.#", Ru)} ч" : $"{Math.Floor(h)} ч";
    }

    public static string FormatBytes(double b)
    {
        if (b < 1024) return $"{b:0} Б";
        if (b < 1024 * 1024) return (b / 1024).ToString("0", Ru) + " КБ";
        if (b < 1024d * 1024 * 1024) return (b / 1024 / 1024).ToString(b < 10 * 1024 * 1024 ? "0.0" : "0", Ru) + " МБ";
        return (b / 1024 / 1024 / 1024).ToString("0.0#", Ru) + " ГБ";
    }

    private static string FormatMbps(double v) => v.ToString("0.#", Ru) + " Мбит/с";

    private void OnRefreshDevices(object sender, RoutedEventArgs e)
    {
        FillDevices();
        ReadUiToSettings();
        _s.Save();
    }

    private void OnTabHeader(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out var i) && Tabs.SelectedIndex != i)
            Tabs.SelectedIndex = i;
    }

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Tabs || TabStrip == null) return;
        int i = Tabs.SelectedIndex;
        if (i >= 0 && i < TabStrip.Children.Count && TabStrip.Children[i] is RadioButton rb && rb.IsChecked != true)
            rb.IsChecked = true;
    }

    private void OnAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    // ================== Проверка микрофона ==================

    private static double ToMeter(double peak)
    {
        // шкала −40…0 дБ: тихий звук выглядит тихим, полоса до середины — уже мало
        if (peak <= 0.0001) return 0;
        double db = 20 * Math.Log10(peak);
        return Math.Clamp((db + 40) / 40, 0, 1);
    }

    private void PlaceMicMarks()
    {
        double w = MicTestMeter.ActualWidth;
        Canvas.SetLeft(MarkGood, w * ToMeter(Math.Pow(10, -12 / 20.0)) - 1);
        Canvas.SetLeft(MarkClip, w * ToMeter(Math.Pow(10, -3 / 20.0)) - 1);
    }

    private void OnMicTest(object sender, RoutedEventArgs e)
    {
        if (_micTest != null) { StopMicTest(); return; }
        try
        {
            ReadUiToSettings();
            _micTest = new LevelMonitor(_s.MicDeviceId) { Gain = _s.MicVolume };
            _micTest.Start();
            MicTestBtn.Content = "■  Остановить проверку";
            MicTestHint.Text = "Говорите обычным голосом. Если полоса редко доходит до белой отметки — прибавьте громкость; если загорается красным — убавьте.";
            _micTimer.Start();
            Log.Write("Проверка микрофона включена");
        }
        catch (Exception ex)
        {
            StopMicTest();
            ShowError("Не удалось включить микрофон для проверки:\n" + ex.Message);
        }
    }

    private void StopMicTest()
    {
        _micTimer.Stop();
        _micTest?.Dispose();
        _micTest = null;
        MicTestBtn.Content = "▶  Проверить микрофон";
        MicTestMeter.Value = 0;
        MicTestDb.Text = "—";
        MicTestDb.Foreground = (Brush)FindResource("Text");
    }

    private void OnMicTick(object? sender, EventArgs e)
    {
        if (_micTest == null) return;
        double peak = _micTest.TakePeak();
        double v = ToMeter(peak);
        _micShown = v > _micShown ? v : Math.Max(v, _micShown - 0.04); // плавный спад
        MicTestMeter.Value = _micShown;
        if (peak >= _micHold || DateTime.Now > _micHoldUntil) { _micHold = peak; _micHoldUntil = DateTime.Now.AddSeconds(1.2); }
        double db = _micHold > 0.00001 ? 20 * Math.Log10(_micHold) : -99;
        MicTestDb.Text = db <= -60 ? "тишина" : $"{db:0} дБ";
        MicTestDb.Foreground = new SolidColorBrush(db > -3 ? Color.FromRgb(0xEF, 0x44, 0x44) : db > -24 ? Color.FromRgb(0x3C, 0xC8, 0xF5) : Color.FromRgb(0x8B, 0x93, 0xA7));
    }

    // ================== Папка и записи ==================

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Папка для записей EZ Lite Cam" };
        if (Directory.Exists(_s.OutputFolder)) dlg.InitialDirectory = _s.OutputFolder;
        if (dlg.ShowDialog(this) == true)
        {
            _s.OutputFolder = dlg.FolderName;
            FolderText.Text = dlg.FolderName;
            _s.Save();
            Recalc();
            RefreshRecent();
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_s.OutputFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", Quote(_s.OutputFolder)) { UseShellExecute = true });
        }
        catch (Exception ex) { Error("Не удалось открыть папку: " + ex.Message); }
    }

    private static string Quote(string s) => "\"" + s + "\"";

    private void RefreshRecent()
    {
        var items = new List<RecentItem>();
        try
        {
            if (Directory.Exists(_s.OutputFolder))
            {
                var files = new DirectoryInfo(_s.OutputFolder).EnumerateFiles()
                    .Where(f => f.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => f.LastWriteTime).Take(300);
                foreach (var f in files)
                    items.Add(new RecentItem(f.FullName, f.Name, $"{FormatBytes(f.Length)}   {f.LastWriteTime:dd.MM.yyyy HH:mm}",
                        f.Extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ? "🎵" : "🎬"));
            }
        }
        catch { }
        RecentList.ItemsSource = items;
        RecentEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRefreshRecent(object sender, RoutedEventArgs e) => RefreshRecent();

    private void OnPlayRecent(object sender, RoutedEventArgs e)
    {
        if (RecentList.SelectedItem is not RecentItem it) return;
        try { Process.Start(new ProcessStartInfo(it.Path) { UseShellExecute = true }); }
        catch (Exception ex) { Error("Не удалось открыть файл: " + ex.Message); }
    }

    private void OnShowRecent(object sender, RoutedEventArgs e)
    {
        if (RecentList.SelectedItem is not RecentItem it) return;
        ShowInExplorer(it.Path);
    }

    private static void ShowInExplorer(string path)
    {
        try { Process.Start("explorer.exe", "/select," + Quote(path)); } catch { }
    }

    private void OnDeleteRecent(object sender, RoutedEventArgs e)
    {
        if (RecentList.SelectedItem is not RecentItem it) return;
        if (MessageBox.Show(this, $"Удалить запись «{it.Name}»?", "EZ Lite Cam", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        try { File.Delete(it.Path); }
        catch (Exception ex) { Error("Не удалось удалить: " + ex.Message); }
        RefreshRecent();
    }

    // ================== Запись ==================

    private async void OnRecClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        switch (_state)
        {
            case State.Idle: await StartRecordingAsync(); break;
            case State.Countdown: _countdownCancel = true; break;
            case State.Recording: await StopRecordingAsync(null); break;
        }
    }

    private async void OnPauseClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _state != State.Recording || _rec == null) return;
        _busy = true;
        try
        {
            if (_rec.IsPaused) await _rec.ResumeAsync();
            else await _rec.PauseAsync();
        }
        catch (Exception ex)
        {
            _busy = false;
            await StopRecordingAsync("Не удалось продолжить запись:\n" + ex.Message);
            return;
        }
        finally { _busy = false; }
        UpdateRecordingUi();
    }

    private async Task StartRecordingAsync()
    {
        StopMicTest();
        StopLevels();
        ReadUiToSettings();
        _s.Save();
        bool audioOnly = _s.Mode == CaptureMode.AudioOnly;

        if (!FFmpeg.Exists) { Error("Не найден ffmpeg.exe. Переустановите EZ Lite Cam."); return; }
        if (audioOnly && !_s.RecordMic && !_s.RecordSystem)
        {
            Error("Для записи звука включите «Микрофон» и/или «Звук компьютера» на вкладке «Звук».");
            Tabs.SelectedIndex = 4; // «Звук»
            return;
        }
        try { Directory.CreateDirectory(_s.OutputFolder); }
        catch (Exception ex) { Error("Не удалось создать папку для записей:\n" + ex.Message); return; }

        SetState(State.Countdown);
        if (_s.CountdownEnabled)
        {
            _countdownCancel = false;
            for (int i = 3; i > 0; i--)
            {
                TimerText.Text = $"   {i}…";
                SizeText.Text = "Запись начнётся через " + i + " с";
                for (int k = 0; k < 10 && !_countdownCancel; k++) await Task.Delay(100);
                if (_countdownCancel) { SetState(State.Idle); ResetIdleUi(); return; }
            }
        }

        SetState(State.Starting);
        SizeText.Text = "Запуск…";
        var name = $"EZLiteCam_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}" + (audioOnly ? ".mp3" : ".mp4");
        var path = Path.Combine(_s.OutputFolder, name);
        try
        {
            if (audioOnly) _rec = new AudioRecorder(_s, path);
            else _rec = new VideoRecorder(_s, CaptureRect(), EffectiveEncoder(), (long)(_s.VideoBitrateMbps * 1_000_000), path);
            _rec.Failed += msg => Dispatcher.BeginInvoke(async () =>
            {
                if (_state == State.Recording && !_busy) await StopRecordingAsync(msg);
            });
            await _rec.StartAsync();
        }
        catch (Exception ex)
        {
            if (_rec != null) { try { await _rec.AbortAsync(); } catch { } }
            _rec = null;
            SetState(State.Idle);
            ResetIdleUi();
            Error(ex.Message);
            return;
        }

        SetState(State.Recording);
        _lastBytes = 0;
        if (_s.ShowClicks && !audioOnly) { try { _clicks = new ClickHighlighter(); } catch (Exception ex) { Log.Write("Подсветка щелчков: " + ex.Message); } }
        _timer.Start();
        if (_rec.Warnings.Count > 0) SizeText.Text = "⚠ " + _rec.Warnings[0];

        _toolbar = new RecordingToolbar();
        _toolbar.PauseClicked += () => OnPauseClick(this, new RoutedEventArgs());
        _toolbar.StopClicked += () => OnRecClick(this, new RoutedEventArgs());
        _toolbar.VolumeChanged += (m, sv) => { MicVol.Value = m; SysVol.Value = sv; };
        _toolbar.SetVolumes(_rec.HasMic, _rec.HasSys, MicVol.Value, SysVol.Value);
        _toolbar.Show();
        _levelTimer.Start();
        if (_s.HideOnRecord) WindowState = WindowState.Minimized;
        UpdateRecordingUi();
    }

    private async Task StopRecordingAsync(string? failure)
    {
        if (_rec == null || _state is State.Finishing) return;
        var rec = _rec;
        SetState(State.Finishing);
        _timer.Stop();
        _levelTimer.Stop();
        _clicks?.Dispose();
        _clicks = null;
        _toolbar?.Close();
        _toolbar = null;
        if (WindowState == WindowState.Minimized) { WindowState = WindowState.Normal; Activate(); }

        string? path = null;
        string? error = null;
        try
        {
            var progress = new Progress<string>(s => SizeText.Text = s);
            path = await rec.StopAsync(progress);
        }
        catch (Exception ex) { error = ex.Message; }
        _rec = null;
        SetState(State.Idle);
        ResetIdleUi();
        RefreshRecent();
        Recalc();

        if (path != null)
        {
            long size = 0;
            try { size = new FileInfo(path).Length; } catch { }
            SizeText.Text = $"Сохранено: {Path.GetFileName(path)} ({FormatBytes(size)})";
            SizeText.ToolTip = path;
            var notes = new List<string>();
            if (failure != null) notes.Add(failure);
            notes.AddRange(rec.Warnings);
            if (notes.Count > 0)
                MessageBox.Show(this, "Запись сохранена:\n" + path + "\n\nЗамечания:\n• " + string.Join("\n• ", notes), "EZ Lite Cam",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            if (_s.OpenFolderAfter) ShowInExplorer(path);
        }
        else
        {
            SizeText.Text = "Запись не сохранена";
            Error((failure != null ? failure + "\n\n" : "") + (error ?? "Неизвестная ошибка."));
        }

        if (_closeAfterStop) Close();
    }

    private void SetState(State s)
    {
        _state = s;
        bool idle = s == State.Idle;
        ModeScreen.IsEnabled = ModeRegion.IsEnabled = ModeAudio.IsEnabled = idle;
        SourceScreen.IsEnabled = SourceRegion.IsEnabled = idle;
        foreach (TabItem t in Tabs.Items)
            if (t.Content is UIElement el && Tabs.Items.IndexOf(t) != 1) el.IsEnabled = idle; // «Записи» доступны всегда
        RecBtn.IsEnabled = s is State.Idle or State.Countdown or State.Recording;
        PauseBtn.IsEnabled = s == State.Recording;
        // включить/выключить источник можно только до записи, громкость — всегда
        MicQuick.IsEnabled = SysQuick.IsEnabled = EchoQuick.IsEnabled = LevelsBtn.IsEnabled = idle;
        bool rec = s is State.Recording or State.Starting or State.Finishing;
        RecLabel.Visibility = rec ? Visibility.Collapsed : Visibility.Visible;
        StopIcon.Visibility = rec ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtonTips();
        Title = s == State.Recording ? "● Запись — EZ Lite Cam" : "EZ Lite Cam";
        _frame?.SetRecording(s is State.Recording or State.Starting or State.Countdown);
    }

    private void ResetIdleUi()
    {
        TimerText.Text = "00:00:00";
        SizeText.Text = "Готов к записи";
        SizeText.ToolTip = "Текущий размер записываемых данных.";
        MicMeter.Value = 0;
        SysMeter.Value = 0;
        _micLv = _sysLv = 0;
        PauseIcon.Data = Geometry.Parse("M0,0 H3 V12 H0 Z M7,0 H10 V12 H7 Z");
    }

    private void UpdateRecordingUi()
    {
        if (_rec == null) return;
        bool paused = _rec.IsPaused;
        PauseIcon.Data = Geometry.Parse(paused ? "M0,0 L10,6 L0,12 Z" : "M0,0 H3 V12 H0 Z M7,0 H10 V12 H7 Z");
        Title = paused ? "❚❚ Пауза — EZ Lite Cam" : "● Запись — EZ Lite Cam";
        OnTick(null, EventArgs.Empty);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_rec == null) return;
        _tick++;
        var t = _rec.Elapsed;
        TimerText.Text = t.ToString(@"hh\:mm\:ss");
        if (_tick % 5 == 0 || _lastBytes == 0) _lastBytes = _rec.TempBytes;
        string size = FormatBytes(_lastBytes);
        if (!SizeText.Text.StartsWith("⚠") || _tick > 40)
            SizeText.Text = (_rec.IsPaused ? "Пауза · " : "Записано: ") + size;
        _toolbar?.Update(t, size, _rec.IsPaused);
    }

    // ================== Закрытие ==================

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_state is State.Recording or State.Finishing or State.Starting)
        {
            e.Cancel = true;
            if (_state != State.Recording) { _closeAfterStop = true; return; }
            var r = MessageBox.Show(this, "Идёт запись. Остановить и сохранить её перед выходом?", "EZ Lite Cam",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes)
            {
                _closeAfterStop = true;
                await StopRecordingAsync(null);
            }
            return;
        }
        StopMicTest();
        StopLevels();
        ReadUiToSettings();
        _s.Save();
        var h = new WindowInteropHelper(this).Handle;
        for (int i = 1; i <= 3; i++) Native.UnregisterHotKey(h, i);
        _frame?.Close();
        _toolbar?.Close();
    }

    private void Error(string msg) => ErrorWindow.Show(this, msg);
    private void ShowError(string msg) => ErrorWindow.Show(this, msg);
}
