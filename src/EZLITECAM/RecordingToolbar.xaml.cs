using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace EzLiteCam;

public partial class RecordingToolbar : Window
{
    public event Action? PauseClicked;
    public event Action? StopClicked;
    /// <summary>Громкость микрофона и звука компьютера изменена ползунками на панели.</summary>
    public event Action<double, double>? VolumeChanged;
    private bool _setting;

    public RecordingToolbar()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            Native.MakeToolWindow(this);
            Native.SetExcludeFromCapture(this, true);
        };
        Loaded += (_, _) =>
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Left + (wa.Width - ActualWidth) / 2;
            Top = wa.Top + 10;
        };
    }

    public void Update(TimeSpan t, string size, bool paused)
    {
        TimeText.Text = t.ToString(@"hh\:mm\:ss");
        SizeText.Text = size;
        Dot.Opacity = paused ? 0.3 : (DateTime.Now.Millisecond < 500 ? 1 : 0.35);
        PauseIcon.Data = Geometry.Parse(paused ? "M0,0 L10,6 L0,12 Z" : "M0,0 H3 V12 H0 Z M7,0 H10 V12 H7 Z");
    }

    /// <summary>Какие источники пишутся и их текущая громкость.</summary>
    public void SetVolumes(bool hasMic, bool hasSys, double mic, double sys)
    {
        _setting = true;
        MicVol.Value = mic;
        SysVol.Value = sys;
        _setting = false;
        MicVol.IsEnabled = hasMic;
        SysVol.IsEnabled = hasSys;
        MicLabel.Opacity = MicText.Opacity = hasMic ? 1 : 0.4;
        SysLabel.Opacity = SysText.Opacity = hasSys ? 1 : 0.4;
        UpdateTexts();
    }

    public void SetLevels(double mic, double sys)
    {
        if (VolPanel.Visibility != Visibility.Visible) return;
        MicMeter.Value = mic;
        SysMeter.Value = sys;
    }

    private void UpdateTexts()
    {
        MicText.Text = MicVol.IsEnabled ? $"{Math.Round(MicVol.Value * 100)}%" : "выкл";
        SysText.Text = SysVol.IsEnabled ? $"{Math.Round(SysVol.Value * 100)}%" : "выкл";
    }

    private void OnVol(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MicText == null || SysText == null) return;
        UpdateTexts();
        if (!_setting) VolumeChanged?.Invoke(MicVol.Value, SysVol.Value);
    }

    private void OnVolToggle(object sender, RoutedEventArgs e)
    {
        VolPanel.Visibility = VolPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : null)
            if (d is System.Windows.Controls.Slider) return; // ползунок, а не перетаскивание панели
        if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch { } }
    }

    private void OnPause(object sender, RoutedEventArgs e) => PauseClicked?.Invoke();
    private void OnStop(object sender, RoutedEventArgs e) => StopClicked?.Invoke();
}
