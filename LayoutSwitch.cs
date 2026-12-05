using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Forms;

internal static class Desktop
{
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        public int size, flags;
        public IntPtr active, focus, capture, menuOwner, moveSize, caret;
        public int left, top, right, bottom;
    }

    [DllImport("user32")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32")] internal static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32")] internal static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[] layouts);
    [DllImport("user32", SetLastError = true)]
    internal static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    internal static IntPtr Focus()
    {
        IntPtr active = GetForegroundWindow();
        if (active == IntPtr.Zero) return active;
        uint process;
        uint thread = GetWindowThreadProcessId(active, out process);
        GuiInfo info = new GuiInfo { size = Marshal.SizeOf(typeof(GuiInfo)) };
        return thread != 0 && GetGUIThreadInfo(thread, ref info) && info.focus != IntPtr.Zero ? info.focus : active;
    }

    internal static int Language(IntPtr layout) { return (int)(layout.ToInt64() & 0x3ff); }

    internal static int CurrentLanguage(IntPtr window)
    {
        uint process;
        uint thread = GetWindowThreadProcessId(window, out process);
        return thread == 0 ? 0 : Language(GetKeyboardLayout(thread));
    }

    internal static int Side(Point point)
    {
        IntPtr monitor = MonitorFromPoint(point, 2);
        uint x, y;
        // Raw DPI uses the monitor's physical dimensions when its driver supplies them.
        if (GetDpiForMonitor(monitor, 2, out x, out y) != 0 || x == 0)
            if (GetDpiForMonitor(monitor, 0, out x, out y) != 0 || x == 0) x = 96;
        return Math.Max(1, (int)Math.Round(2.0 * x / 2.54));
    }

    [DllImport("kernel32")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint id);
    [DllImport("kernel32")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32")] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32")] private static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr data, int size, out int used);
    [DllImport("advapi32")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

    private static int Integrity(IntPtr process)
    {
        IntPtr token;
        if (!OpenProcessToken(process, 8, out token)) return -1;
        IntPtr data = Marshal.AllocHGlobal(128);
        try
        {
            int used;
            if (!GetTokenInformation(token, 25, data, 128, out used)) return -1;
            return Marshal.ReadInt32(GetSidSubAuthority(Marshal.ReadIntPtr(data), 0));
        }
        finally { Marshal.FreeHGlobal(data); CloseHandle(token); }
    }

    private static readonly int ownIntegrity = Integrity(GetCurrentProcess());
    private static uint lastProcess;
    private static bool canReplay;

    internal static bool CanReplay(IntPtr window)
    {
        uint process;
        if (GetWindowThreadProcessId(window, out process) == 0) return false;
        if (process != lastProcess)
        {
            lastProcess = process;
            IntPtr handle = OpenProcess(0x1000, false, process);
            canReplay = false;
            if (handle != IntPtr.Zero)
            {
                try
                {
                    int target = Integrity(handle);
                    canReplay = target >= 0 && target <= ownIntegrity;
                }
                finally { CloseHandle(handle); }
            }
        }
        return canReplay;
    }
}

internal sealed class Chord : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Key
    {
        public uint vk, scan, flags, time;
        public UIntPtr extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort vk, scan;
        public uint flags, time;
        public UIntPtr extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int x, y;
        public uint data, flags, time;
        public UIntPtr extra;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput keyboard;
        [FieldOffset(0)] public MouseInput mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint type; public InputData data; }

    private delegate IntPtr Proc(int code, IntPtr message, IntPtr data);
    [DllImport("user32", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int type, Proc proc, IntPtr module, uint thread);
    [DllImport("user32")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string module);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern uint SendInput(uint count, Input[] events, int size);

    private static readonly UIntPtr replayTag = new UIntPtr(0x52454C47u);
    private static readonly int inputSize = Marshal.SizeOf(typeof(Input));
    private readonly Proc callback;
    private readonly IntPtr hook;
    private readonly IntPtr indicator;
    private Key first;
    private IntPtr firstWindow;
    private int pending, held, swallowed;

    internal Chord(IntPtr indicator)
    {
        this.indicator = indicator;
        for (int i = 0; i < 2; i++)
            if (GetAsyncKeyState(i == 0 ? 'F' : 'J') < 0) held |= 1 << i;
        callback = Hook;
        hook = SetWindowsHookEx(13, callback, GetModuleHandle(null), 0);
        if (hook == IntPtr.Zero) throw new Win32Exception();
    }

    private static Input AsInput(Key key)
    {
        KeyboardInput input = new KeyboardInput { vk = (ushort)key.vk, scan = (ushort)key.scan, extra = replayTag };
        if ((key.flags & 1) != 0) input.flags |= 1;
        if ((key.flags & 0x80) != 0) input.flags |= 2;
        if (key.vk == 0xe7) { input.flags |= 4; input.vk = 0; }
        else if (key.scan != 0) input.flags |= 8;
        return new Input { type = 1, data = new InputData { keyboard = input } };
    }

    private static int Button(Key key)
    {
        if (key.vk == 0xe7 || (key.flags & 1) != 0) return 0;
        if (key.scan == 0x21 || (key.scan == 0 && key.vk == 'F')) return 1;
        if (key.scan == 0x24 || (key.scan == 0 && key.vk == 'J')) return 2;
        return 0;
    }

    private static bool Modified()
    {
        return GetAsyncKeyState(0x10) < 0 || GetAsyncKeyState(0x11) < 0 || GetAsyncKeyState(0x12) < 0
            || GetAsyncKeyState(0x5b) < 0 || GetAsyncKeyState(0x5c) < 0;
    }

    private IntPtr Hook(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0)
        {
            Key key = (Key)Marshal.PtrToStructure(data, typeof(Key));
            if (key.extra != replayTag && Handle(key)) return new IntPtr(1);
        }
        return CallNextHookEx(hook, code, message, data);
    }

    private bool Handle(Key key)
    {
        int button = Button(key);
        bool down = (key.flags & 0x80) == 0;
        int previous = held;
        if (down) held |= button; else held &= ~button;

        if ((swallowed & button) != 0)
        {
            if (!down) swallowed &= ~button;
            return true;
        }

        if (pending != 0)
        {
            int waiting = pending;
            pending = 0;
            if (Desktop.Focus() != firstWindow)
            {
                // Never replay a delayed letter into a newly focused field.
                if ((held & waiting) != 0) swallowed |= waiting;
                if (button == waiting) return true;
            }
            else if (down && button != 0 && button != waiting && (previous & button) == 0 && !Modified())
            {
                swallowed = waiting | button;
                Desktop.PostMessage(indicator, Indicator.Toggle, IntPtr.Zero, firstWindow);
                return true;
            }
            else
            {
                // Deliver overlapping ordinary keys in their original order, including autorepeat.
                return SendInput(2, new Input[] { AsInput(first), AsInput(key) }, inputSize) == 2;
            }
        }

        if (!down || button == 0 || previous != 0 || Modified()) return false;
        firstWindow = Desktop.Focus();
        if (firstWindow == IntPtr.Zero || !Desktop.CanReplay(firstWindow)) return false;
        first = key;
        pending = button;
        return true;
    }

    public void Dispose()
    {
        UnhookWindowsHookEx(hook);
        if (pending != 0 && Desktop.Focus() == firstWindow)
            SendInput(1, new Input[] { AsInput(first) }, inputSize);
    }
}

internal sealed class Indicator : Form
{
    internal const uint Toggle = 0x8001;
    private readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer { Interval = 120 };
    private readonly ContextMenuStrip menu = new ContextMenuStrip();
    private readonly ToolStripMenuItem voiceItem = new ToolStripMenuItem("Голосовые команды");
    private readonly ToolStripMenuItem voiceError = new ToolStripMenuItem { Enabled = false, Visible = false };
    private Microphone voice;
    private Chord chord;
    private Point dragOffset;
    private string letter = "";

    internal Indicator()
    {
        Text = "Переключатель языка";
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        Rectangle work = Screen.FromPoint(Cursor.Position).WorkingArea;
        int side = Desktop.Side(Cursor.Position);
        Bounds = new Rectangle(work.Right - side - 12, work.Top + 12, side, side);
        voiceItem.ToolTipText = "Скажите «русский», «английский», Russian или English.";
        voiceItem.Click += delegate { if (voice == null) StartVoice(); else StopVoice(); };
        menu.Items.Add(voiceItem);
        menu.Items.Add(voiceError);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, delegate { Close(); });
        ContextMenuStrip = menu;
        refresh.Tick += delegate { UpdateLetter(); UpdateVoiceStatus(); };
        UpdateLetter();
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { CreateParams p = base.CreateParams; p.ExStyle |= 0x08000080; return p; }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try { chord = new Chord(Handle); }
        catch (Win32Exception error)
        {
            MessageBox.Show("Не удалось включить сочетание клавиш. " + error.Message, Text);
            Close();
            return;
        }
        refresh.Start();
        StartVoice();
    }

    private void StartVoice()
    {
        IntPtr window = Handle;
        voice = new Microphone(delegate(int language)
        {
            Desktop.PostMessage(window, Toggle, new IntPtr(language), Desktop.Focus());
        });
        voiceItem.Text = "Голосовые команды";
        voiceItem.Checked = true;
        voiceError.Visible = true;
        UpdateVoiceStatus();
    }

    private void UpdateVoiceStatus()
    {
        if (voice == null) return;
        string status = voice.Status;
        string last = voice.LastCommand;
        if (last.Length != 0) status += "   " + last;
        AccessibleDescription = status;
        if (menu.Visible) voiceError.Text = status;
    }

    private void StopVoice()
    {
        if (voice != null) voice.Stop();
        voice = null;
        voiceItem.Checked = false;
        voiceItem.Text = "Включить голосовые команды";
        voiceError.Visible = false;
        AccessibleDescription = "Микрофон выключен";
    }

    private void UpdateLetter()
    {
        int language = Desktop.CurrentLanguage(Desktop.Focus());
        string next = language == 25 ? "R" : language == 9 ? "E" : "–";
        if (next == letter) return;
        letter = next;
        AccessibleName = language == 25 ? "Русская раскладка" : language == 9 ? "Английская раскладка" : "Другая раскладка";
        BackColor = SystemInformation.HighContrast ? SystemColors.Window :
            language == 25 ? Color.FromArgb(110, 53, 89) : language == 9 ? Color.FromArgb(32, 71, 108) : Color.DimGray;
        Invalidate();
    }

    private void Switch(IntPtr target, int requested)
    {
        if (target == IntPtr.Zero || target != Desktop.Focus()) return;
        int current = Desktop.CurrentLanguage(target);
        if (requested == 0) requested = current == 9 ? 25 : 9;
        if (current == requested || (requested != 9 && requested != 25)) return;
        IntPtr[] layouts = new IntPtr[Desktop.GetKeyboardLayoutList(0, null)];
        int count = Desktop.GetKeyboardLayoutList(layouts.Length, layouts);
        for (int i = 0; i < count; i++)
        {
            if (Desktop.Language(layouts[i]) != requested) continue;
            Desktop.PostMessage(target, 0x0050, IntPtr.Zero, layouts[i]);
            return;
        }
        string name = requested == 25 ? "русскую" : "английскую";
        MessageBox.Show("Добавьте " + name + " раскладку в языковых параметрах Windows.", Text,
            MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Toggle) { Switch(m.LParam, unchecked((int)m.WParam.ToInt64())); return; }
        if (m.Msg == 0x0021) { m.Result = new IntPtr(3); return; } // MA_NOACTIVATE
        base.WndProc(ref m);
        if (m.Msg == 0x02e0 || m.Msg == 0x007e) Fit(Location); // DPI or display change
    }

    private void Fit(Point location)
    {
        Point center = new Point(location.X + Width / 2, location.Y + Height / 2);
        Rectangle work = Screen.FromPoint(center).WorkingArea;
        int side = Desktop.Side(center);
        int x = Math.Max(work.Left, Math.Min(location.X, work.Right - side));
        int y = Math.Max(work.Top, Math.Min(location.Y, work.Bottom - side));
        Bounds = new Rectangle(x, y, side, side);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { dragOffset = e.Location; Capture = true; }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Capture && e.Button == MouseButtons.Left)
            Fit(new Point(Cursor.Position.X - dragOffset.X, Cursor.Position.Y - dragOffset.Y));
    }

    protected override void OnMouseUp(MouseEventArgs e) { Capture = false; base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (letter.Length == 0) return;
        using (GraphicsPath glyph = new GraphicsPath())
        using (FontFamily face = new FontFamily("Segoe UI"))
        using (Matrix move = new Matrix())
        {
            glyph.AddString(letter, face, (int)FontStyle.Bold, ClientSize.Height * 0.74f,
                PointF.Empty, StringFormat.GenericTypographic);
            RectangleF ink = glyph.GetBounds();
            move.Translate((ClientSize.Width - ink.Width) / 2 - ink.X, (ClientSize.Height - ink.Height) / 2 - ink.Y);
            glyph.Transform(move);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.FillPath(SystemInformation.HighContrast ? SystemBrushes.WindowText : Brushes.White, glyph);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (voice != null) StopVoice();
            refresh.Dispose();
            if (chord != null) { chord.Dispose(); chord = null; }
            menu.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        AppDomain.CurrentDomain.AssemblyResolve += VoiceFiles.Resolve;
        Run();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run()
    {
        bool first;
        using (Mutex instance = new Mutex(true, @"Local\LayoutSwitch.FJ.092F41AD", out first))
        {
            if (!first) return;
            Application.EnableVisualStyles();
            using (Indicator indicator = new Indicator()) Application.Run(indicator);
        }
    }
}
