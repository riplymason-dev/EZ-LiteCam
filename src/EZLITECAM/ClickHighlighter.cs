using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace EzLiteCam;

/// <summary>
/// Подсветка щелчков мыши во время записи: вокруг курсора расходится цветное кольцо.
/// Окна кольца прозрачны для мыши и попадают в видео.
/// </summary>
public sealed class ClickHighlighter : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204, WM_MBUTTONDOWN = 0x0207;
    private const int SizePx = 90;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT { public int X, Y; public uint mouseData, flags, time; public IntPtr extra; }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc fn, IntPtr hMod, uint threadId);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    private readonly HookProc _proc;
    private IntPtr _hook;
    private readonly List<RippleWindow> _pool = new();

    public ClickHighlighter()
    {
        _proc = Callback;
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) Log.Write("Не удалось включить подсветку щелчков: " + Marshal.GetLastWin32Error());
    }

    private IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            int msg = wParam.ToInt32();
            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
            {
                var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                var color = msg == WM_LBUTTONDOWN ? Color.FromRgb(0xFF, 0xD0, 0x1A)
                          : msg == WM_RBUTTONDOWN ? Color.FromRgb(0x3C, 0xC8, 0xF5)
                          : Color.FromRgb(0x5E, 0xE0, 0x7A);
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (_hook == IntPtr.Zero) return; // уже выключено
                    try { Show(info.X, info.Y, color); } catch (Exception ex) { Log.Write("Подсветка щелчка: " + ex.Message); }
                });
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private void Show(int x, int y, Color c)
    {
        var w = _pool.FirstOrDefault(p => !p.Busy);
        if (w == null)
        {
            if (_pool.Count >= 6) return;
            w = new RippleWindow();
            _pool.Add(w);
        }
        w.Play(new PixelRect(x - SizePx / 2, y - SizePx / 2, SizePx, SizePx), c);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
        foreach (var w in _pool) { try { w.BeginAnimation(UIElement.OpacityProperty, null); w.Close(); } catch { } }
        _pool.Clear();
    }

    private sealed class RippleWindow : Window
    {
        private readonly Ellipse _ring = new() { StrokeThickness = 5 };
        private readonly Ellipse _dot = new();
        private readonly ScaleTransform _scale = new(0.3, 0.3);
        public bool Busy { get; private set; }
        private bool _closed;

        protected override void OnClosed(EventArgs e)
        {
            _closed = true;
            base.OnClosed(e);
        }

        public RippleWindow()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            Left = -32000; Top = -32000; Width = 10; Height = 10;
            var g = new Grid { Width = 100, Height = 100 };
            _ring.RenderTransformOrigin = new Point(0.5, 0.5);
            _ring.RenderTransform = _scale;
            _dot.Width = 26; _dot.Height = 26;
            g.Children.Add(_dot);
            g.Children.Add(_ring);
            Content = new Viewbox { Child = g, Stretch = Stretch.Fill };
            SourceInitialized += (_, _) => Native.MakeClickThrough(this);
        }

        public void Play(PixelRect r, Color c)
        {
            if (_closed) return;
            Busy = true;
            _ring.Stroke = new SolidColorBrush(c);
            _dot.Fill = new SolidColorBrush(Color.FromArgb(110, c.R, c.G, c.B));
            if (!IsVisible) Show();
            Native.PlaceWindow(this, r);
            var dur = TimeSpan.FromMilliseconds(500);
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.3, 1, dur) { EasingFunction = ease });
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.3, 1, dur) { EasingFunction = ease });
            var fade = new DoubleAnimation(1, 0, dur) { BeginTime = TimeSpan.FromMilliseconds(80) };
            fade.Completed += (_, _) =>
            {
                Busy = false;
                if (_closed) return;
                try { Native.PlaceWindow(this, new PixelRect(-32000, -32000, 10, 10)); } catch { }
            };
            BeginAnimation(OpacityProperty, fade);
        }
    }
}
