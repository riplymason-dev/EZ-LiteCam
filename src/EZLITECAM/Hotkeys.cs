using System.Windows.Controls;
using System.Windows.Input;

namespace EzLiteCam;

/// <summary>Горячая клавиша в виде строки «Ctrl+Shift+F9».</summary>
public readonly record struct Hotkey(ModifierKeys Mods, Key Key)
{
    public bool IsEmpty => Key == Key.None;

    public uint NativeMods =>
        (Mods.HasFlag(ModifierKeys.Alt) ? 1u : 0) | (Mods.HasFlag(ModifierKeys.Control) ? 2u : 0) |
        (Mods.HasFlag(ModifierKeys.Shift) ? 4u : 0) | (Mods.HasFlag(ModifierKeys.Windows) ? 8u : 0);

    public uint Vk => (uint)KeyInterop.VirtualKeyFromKey(Key);

    public override string ToString()
    {
        if (IsEmpty) return "";
        var parts = new List<string>();
        if (Mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyName(Key));
        return string.Join("+", parts);
    }

    private static string KeyName(Key k) => k switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(k - Key.D0)).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num" + (int)(k - Key.NumPad0),
        Key.Space => "Пробел",
        Key.PrintScreen => "PrtScr",
        Key.Pause => "Pause",
        Key.Scroll => "ScrollLock",
        _ => k.ToString(),
    };

    public static Hotkey Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return default;
        var mods = ModifierKeys.None;
        Key key = Key.None;
        foreach (var raw in s.Split('+'))
        {
            var p = raw.Trim();
            switch (p.ToLowerInvariant())
            {
                case "ctrl": mods |= ModifierKeys.Control; break;
                case "alt": mods |= ModifierKeys.Alt; break;
                case "shift": mods |= ModifierKeys.Shift; break;
                case "win": mods |= ModifierKeys.Windows; break;
                case "пробел": key = Key.Space; break;
                case "prtscr": key = Key.PrintScreen; break;
                case "scrolllock": key = Key.Scroll; break;
                default:
                    if (p.Length == 1 && char.IsDigit(p[0])) key = Key.D0 + (p[0] - '0');
                    else if (p.StartsWith("Num") && p.Length == 4 && char.IsDigit(p[3])) key = Key.NumPad0 + (p[3] - '0');
                    else if (Enum.TryParse<Key>(p, true, out var k)) key = k;
                    break;
            }
        }
        return new Hotkey(mods, key);
    }
}

/// <summary>Поле, в котором нажимают нужное сочетание клавиш.</summary>
public sealed class HotkeyBox : TextBox
{
    public Hotkey Value { get; private set; }
    public event Action? Changed;

    public HotkeyBox()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        Cursor = Cursors.Hand;
        TextAlignment = System.Windows.TextAlignment.Center;
        ToolTip = "Щёлкните и нажмите нужное сочетание, например F9 или Ctrl+Shift+R. Backspace — убрать клавишу.";
        GotKeyboardFocus += (_, _) => Text = "нажмите клавиши…";
        LostKeyboardFocus += (_, _) => Text = Value.IsEmpty ? "—" : Value.ToString();
    }

    public void SetValue(Hotkey h)
    {
        Value = h;
        Text = h.IsEmpty ? "—" : h.ToString();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.ImeProcessed or Key.DeadCharProcessed)
            return;
        if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None) { MoveFocusAway(); return; }
        if ((key == Key.Back || key == Key.Delete) && Keyboard.Modifiers == ModifierKeys.None)
            Value = default;
        else
        {
            var mods = Keyboard.Modifiers;
            if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin)) mods |= ModifierKeys.Windows;
            Value = new Hotkey(mods, key);
        }
        MoveFocusAway();
        Changed?.Invoke();
    }

    private void MoveFocusAway()
    {
        Keyboard.ClearFocus();
        Text = Value.IsEmpty ? "—" : Value.ToString();
    }
}
