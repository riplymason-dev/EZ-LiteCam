using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace EzLiteCam;

/// <summary>Выбор области: затемнённый слой на каждом мониторе, выделение мышью.</summary>
public static class RegionSelector
{
    public static Task<PixelRect?> SelectAsync()
    {
        var tcs = new TaskCompletionSource<PixelRect?>();
        var windows = new List<SelectorWindow>();
        void Finish(PixelRect? r)
        {
            if (tcs.Task.IsCompleted) return;
            foreach (var w in windows) { try { w.Close(); } catch { } }
            tcs.TrySetResult(r);
        }
        foreach (var m in Native.GetMonitors())
        {
            var w = new SelectorWindow(m, Finish);
            windows.Add(w);
            w.Show();
        }
        windows.FirstOrDefault(w => w.Monitor.IsPrimary)?.Activate();
        return tcs.Task;
    }

    private sealed class SelectorWindow : Window
    {
        public MonitorInfo Monitor { get; }
        private readonly Action<PixelRect?> _done;
        private readonly Canvas _canvas = new();
        private readonly Path _shade;
        private readonly Rectangle _sel;
        private readonly Border _label;
        private readonly TextBlock _labelText = new() { Foreground = Brushes.White, FontSize = 13 };
        private Point? _start;

        public SelectorWindow(MonitorInfo m, Action<PixelRect?> done)
        {
            Monitor = m;
            _done = done;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            Topmost = true;
            ShowInTaskbar = false;
            Cursor = Cursors.Cross;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000; Top = -32000; Width = 10; Height = 10;

            _shade = new Path { Fill = new SolidColorBrush(Color.FromArgb(110, 0, 0, 0)), IsHitTestVisible = false };
            _sel = new Rectangle
            {
                Stroke = (Brush)Application.Current.Resources["Accent"],
                StrokeThickness = 2,
                StrokeDashArray = new DoubleCollection { 4, 2 },
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            _label = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(220, 15, 18, 26)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 4, 8, 4),
                Child = _labelText,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            var hint = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(230, 15, 18, 26)),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16, 10, 16, 10),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Foreground = Brushes.White,
                    FontSize = 15,
                    Text = "Выделите мышью область для записи  •  Esc — отмена",
                },
            };
            _canvas.Children.Add(_shade);
            _canvas.Children.Add(_sel);
            _canvas.Children.Add(_label);
            var root = new Grid();
            root.Children.Add(_canvas);
            if (m.IsPrimary)
            {
                hint.HorizontalAlignment = HorizontalAlignment.Center;
                hint.VerticalAlignment = VerticalAlignment.Top;
                hint.Margin = new Thickness(0, 40, 0, 0);
                root.Children.Add(hint);
            }
            Content = root;

            SourceInitialized += (_, _) => Place();
            Loaded += (_, _) => { Place(); UpdateShade(null); };
            DpiChanged += (_, _) => Dispatcher.BeginInvoke(Place);
            KeyDown += (_, e) => { if (e.Key == Key.Escape) _done(null); };
            MouseLeftButtonDown += OnDown;
            MouseMove += OnMove;
            MouseLeftButtonUp += OnUp;
            MouseRightButtonUp += (_, _) => _done(null);
        }

        private void Place() => Native.PlaceWindow(this, Monitor.Bounds);

        private double Scale => VisualTreeHelper.GetDpi(this).DpiScaleX;

        private void OnDown(object s, MouseButtonEventArgs e)
        {
            _start = e.GetPosition(_canvas);
            CaptureMouse();
        }

        private void OnMove(object s, MouseEventArgs e)
        {
            if (_start == null) return;
            var r = new Rect(_start.Value, e.GetPosition(_canvas));
            UpdateShade(r);
            _sel.Visibility = Visibility.Visible;
            Canvas.SetLeft(_sel, r.X); Canvas.SetTop(_sel, r.Y);
            _sel.Width = r.Width; _sel.Height = r.Height;
            var px = ToPixels(r);
            _labelText.Text = $"{px.Width} × {px.Height}";
            _label.Visibility = Visibility.Visible;
            Canvas.SetLeft(_label, r.X);
            Canvas.SetTop(_label, r.Y > 32 ? r.Y - 30 : r.Bottom + 6);
        }

        private void OnUp(object s, MouseButtonEventArgs e)
        {
            if (_start == null) return;
            ReleaseMouseCapture();
            var r = new Rect(_start.Value, e.GetPosition(_canvas));
            _start = null;
            var px = ToPixels(r).MakeEven();
            if (px.Width < 32 || px.Height < 32)
            {
                _sel.Visibility = Visibility.Collapsed;
                _label.Visibility = Visibility.Collapsed;
                UpdateShade(null);
                return;
            }
            _done(px);
        }

        private PixelRect ToPixels(Rect r)
        {
            double k = Scale;
            int x = Monitor.Bounds.X + (int)Math.Round(r.X * k);
            int y = Monitor.Bounds.Y + (int)Math.Round(r.Y * k);
            int w = (int)Math.Round(r.Width * k), h = (int)Math.Round(r.Height * k);
            // не выходим за пределы монитора
            w = Math.Min(w, Monitor.Bounds.Right - x);
            h = Math.Min(h, Monitor.Bounds.Bottom - y);
            return new PixelRect(x, y, w, h);
        }

        private void UpdateShade(Rect? hole)
        {
            var full = new RectangleGeometry(new Rect(0, 0, Math.Max(ActualWidth, 1), Math.Max(ActualHeight, 1)));
            _shade.Data = hole == null
                ? full
                : new CombinedGeometry(GeometryCombineMode.Exclude, full, new RectangleGeometry(hole.Value));
        }
    }
}

/// <summary>Рамка вокруг области записи (не попадает в запись, пропускает клики мыши).</summary>
public sealed class RegionFrameWindow : Window
{
    private const int Pad = 4; // толщина рамки в пикселях, рамка снаружи области
    private readonly Border _border;
    private PixelRect _region;

    public RegionFrameWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Left = -32000; Top = -32000; Width = 10; Height = 10;
        _border = new Border { BorderBrush = (Brush)Application.Current.Resources["Accent"] };
        Content = _border;
        SourceInitialized += (_, _) =>
        {
            Native.MakeClickThrough(this);
            Native.SetExcludeFromCapture(this, true);
            Apply();
        };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(Apply);
    }

    public void SetRegion(PixelRect r)
    {
        _region = r;
        if (IsLoaded || new System.Windows.Interop.WindowInteropHelper(this).Handle != IntPtr.Zero) Apply();
    }

    public void SetRecording(bool rec)
    {
        _border.BorderBrush = (Brush)Application.Current.Resources[rec ? "Rec" : "Accent"];
    }

    private void Apply()
    {
        Native.PlaceWindow(this, new PixelRect(_region.X - Pad, _region.Y - Pad, _region.Width + 2 * Pad, _region.Height + 2 * Pad));
        double k = VisualTreeHelper.GetDpi(this).DpiScaleX;
        _border.BorderThickness = new Thickness(Pad / k);
    }
}
