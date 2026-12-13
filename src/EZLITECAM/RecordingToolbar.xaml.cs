using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace EzLiteCam;

public partial class RecordingToolbar : Window
{
    public event Action? PauseClicked;
    public event Action? StopClicked;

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

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch { } }
    }

    private void OnPause(object sender, RoutedEventArgs e) => PauseClicked?.Invoke();
    private void OnStop(object sender, RoutedEventArgs e) => StopClicked?.Invoke();
}
