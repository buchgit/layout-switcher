// Build with build.ps1 -Smoke. Pass the release EXE path, optionally with --microphone to check the running instance.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Smoke
{
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32")] private static extern uint MapVirtualKey(uint key, uint kind);
    [DllImport("user32")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out RectangleEdges rect);
    [DllImport("user32")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("oleacc")] private static extern int AccessibleObjectFromWindow(IntPtr window, uint kind, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out Accessibility.IAccessible accessible);
    [StructLayout(LayoutKind.Sequential)] private struct RectangleEdges { public int left, top, right, bottom; }

    private static Form target;
    private static TextBox field;
    private static Process app;
    private static IntPtr tile;

    private static void Pump(int milliseconds)
    {
        Stopwatch timer = Stopwatch.StartNew();
        do { Application.DoEvents(); Thread.Sleep(5); } while (timer.ElapsedMilliseconds < milliseconds);
    }

    private static void Until(Func<bool> done, string reason)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (!done() && timer.ElapsedMilliseconds < 3000) Pump(10);
        if (!done()) throw new Exception(reason);
    }

    private static void Key(char key, bool down, bool wait = true)
    {
        if (Desktop.Focus() != field.Handle) throw new Exception("Test field lost focus");
        keybd_event((byte)key, (byte)MapVirtualKey(key, 0), down ? 0u : 2u, UIntPtr.Zero);
        if (wait) Pump(12);
    }

    private static int Language() { return Desktop.CurrentLanguage(field.Handle); }

    private static void CheckText(string expected)
    {
        Pump(30);
        if (field.Text != expected) throw new Exception("Text: expected [" + expected + "], got [" + field.Text + "]");
    }

    private static void CheckSpeech()
    {
        Task<VoiceCommands> loading = Task.Run(() => new VoiceCommands());
        while (!loading.IsCompleted) Pump(20);
        using (VoiceCommands decoder = loading.Result)
        using (SpeechSynthesizer speaker = new SpeechSynthesizer())
        {
            string[] phrases = { "English", "русский", "русский", "английский", "Russian", "English",
                "русский язык", "английский язык", "rushing", "проверка связи",
                "один два три четыре пять шесть семь восемь девять десять", "сорок два", "сто", "twenty three", "я изучаю английский язык" };
            int[] languages = { 9, 25, 25, 9, 25, 9, 25, 9, 0, 0, 0, 0, 0, 0, 0 };
            field.Clear();
            for (int i = 0; i < phrases.Length; i++)
            {
                string text = phrases[i];
                CultureInfo culture = CultureInfo.GetCultureInfo(text[0] > 127 ? "ru-RU" : "en-US");
                speaker.SelectVoiceByHints(VoiceGender.NotSet, VoiceAge.NotSet, 0, culture);
                PromptBuilder prompt = new PromptBuilder(culture);
                prompt.AppendBreak(TimeSpan.FromMilliseconds(300));
                prompt.AppendText(text);
                prompt.AppendBreak(TimeSpan.FromSeconds(2));
                int expected = languages[i] == 0 ? Language() : languages[i];
                int heard = 0, commands = 0;
                using (MemoryStream pcm = new MemoryStream())
                {
                    speaker.SetOutputToAudioStream(pcm, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                    speaker.Speak(prompt);
                    speaker.SetOutputToNull();
                    pcm.Position = 0;
                    byte[] buffer = new byte[3200];
                    int count;
                    while ((count = pcm.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        string result = decoder.Accept(buffer, count);
                        Application.DoEvents();
                        if (result == null) continue;
                        commands++;
                        heard = VoiceCommands.Language(result);
                        if (app.HasExited) throw new Exception("Indicator exited: " + app.ExitCode);
                        if (Desktop.Focus() != field.Handle) throw new Exception("Test field lost focus during audio test");
                        if (!Desktop.PostMessage(tile, Indicator.Toggle, new IntPtr(heard), field.Handle))
                            throw new Exception("Could not deliver voice command: " + Marshal.GetLastWin32Error());
                    }
                }
                Console.WriteLine("{0} -> {1}", text, heard);
                if (heard != languages[i] || commands != (heard == 0 ? 0 : 1)) throw new Exception("Unexpected recognition: " + text);
                Until(delegate { return Language() == expected; }, "Layout after: " + text);
                CheckText("");
            }
            Console.WriteLine("PASS: Russian/English audio, repeated command, counting and unrelated speech");
        }
    }

    private static void CheckTile(bool russian)
    {
        const int noActivateAndTopmost = 0x08000008;
        if ((GetWindowLong(tile, -20) & noActivateAndTopmost) != noActivateAndTopmost)
            throw new Exception("Missing topmost/no-activate style");
        RectangleEdges r;
        GetWindowRect(tile, out r);
        int side = Desktop.Side(new Point(r.left + 1, r.top + 1));
        if (r.right - r.left != side || r.bottom - r.top != side) throw new Exception("Wrong square size");
        using (Bitmap shot = new Bitmap(side, side))
        using (Graphics g = Graphics.FromImage(shot))
        {
            Pump(200);
            IntPtr dc = g.GetHdc();
            try { if (!PrintWindow(tile, dc, 0)) throw new Exception("PrintWindow failed"); }
            finally { g.ReleaseHdc(dc); }
            Color bg = shot.GetPixel(2, 2);
            if (!SystemInformation.HighContrast && (bg.R > bg.B) != russian)
                throw new Exception("Incorrect language color");
            int left = side, top = side, right = -1, bottom = -1;
            for (int x = 0; x < side; x++)
            for (int y = 0; y < side; y++)
            {
                if (shot.GetPixel(x, y).ToArgb() == bg.ToArgb()) continue;
                left = Math.Min(x, left); right = Math.Max(x, right);
                top = Math.Min(y, top); bottom = Math.Max(y, bottom);
            }
            if (right <= left || Math.Abs(left + right - side + 1) > 2 || Math.Abs(top + bottom - side + 1) > 2)
                throw new Exception("Letter is empty or off center");
            shot.Save(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, russian ? "R.png" : "E.png"));
            Console.WriteLine("{0}: {1} x {1} px, centered", russian ? "R" : "E", side);
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += VoiceFiles.Resolve;
        IntPtr previous = Desktop.GetForegroundWindow();
        IntPtr initial = IntPtr.Zero;
        try
        {
            if (args.Length == 2 && args[1] == "--microphone")
            {
                IntPtr window = FindWindow(null, "Переключатель языка");
                uint pid;
                if (window == IntPtr.Zero || Desktop.GetWindowThreadProcessId(window, out pid) == 0)
                    throw new Exception("No running indicator");
                using (Process running = Process.GetProcessById((int)pid))
                    if (!String.Equals(running.MainModule.FileName, Path.GetFullPath(args[0]), StringComparison.OrdinalIgnoreCase))
                        throw new Exception("Running indicator has a different path");
                Guid iid = typeof(Accessibility.IAccessible).GUID;
                Accessibility.IAccessible accessible;
                Marshal.ThrowExceptionForHR(AccessibleObjectFromWindow(window, 0xfffffffc, ref iid, out accessible));
                try
                {
                    string status = accessible.get_accDescription(0) ?? "";
                    Console.WriteLine(status);
                    return status.StartsWith("Микрофон работает", StringComparison.Ordinal) ? 0 : 1;
                }
                finally { Marshal.ReleaseComObject(accessible); }
            }
            target = new Form { Text = "Проверка переключателя", StartPosition = FormStartPosition.CenterScreen };
            field = new TextBox { Dock = DockStyle.Fill, Multiline = true };
            target.Controls.Add(field);
            target.Show(); target.Activate(); SetForegroundWindow(target.Handle); field.Focus();
            Until(delegate { return Desktop.Focus() == field.Handle; }, "Could not focus isolated test field");
            uint owner;
            initial = Desktop.GetKeyboardLayout(Desktop.GetWindowThreadProcessId(field.Handle, out owner));
            IntPtr[] layouts = new IntPtr[Desktop.GetKeyboardLayoutList(0, null)];
            Desktop.GetKeyboardLayoutList(layouts.Length, layouts);
            IntPtr en = Array.Find(layouts, h => Desktop.Language(h) == 9);
            IntPtr ru = Array.Find(layouts, h => Desktop.Language(h) == 25);
            if (en == IntPtr.Zero || ru == IntPtr.Zero) throw new Exception("English and Russian layouts required");
            Desktop.PostMessage(field.Handle, 0x50, IntPtr.Zero, en);
            Until(delegate { return Language() == 9; }, "Initial English layout");
            app = Process.Start(new ProcessStartInfo(args[0]) { UseShellExecute = false });
            Until(delegate {
                app.Refresh();
                if (app.HasExited) throw new Exception("Indicator already running or could not start");
                tile = app.MainWindowHandle;
                // Tool windows are excluded from Process.MainWindowHandle.
                if (tile == IntPtr.Zero) tile = FindWindow(null, "Переключатель языка");
                uint pid;
                return tile != IntPtr.Zero && Desktop.GetWindowThreadProcessId(tile, out pid) != 0 && pid == app.Id;
            }, "No indicator window");
            CheckTile(false);
            using (Process duplicate = Process.Start(new ProcessStartInfo(args[0]) { UseShellExecute = false }))
                if (!duplicate.WaitForExit(2000) || duplicate.ExitCode != 0) throw new Exception("Duplicate instance");
            Key('F', true); Key('J', true); Key('J', true); Key('F', false); Key('J', false);
            Until(delegate { return Language() == 25; }, "F+J did not switch to Russian");
            CheckText(""); CheckTile(true);
            Key('F', true); Key('F', false); Key('J', true); Key('J', false);
            CheckText("ао");
            Key('J', true); Key('F', true); Key('J', false); Key('F', false);
            Until(delegate { return Language() == 9; }, "J+F did not switch to English");
            CheckText("ао"); field.Clear();
            Key('F', true); Key('F', false); Key('J', true); Key('J', false);
            Key('F', true); Key('A', true); Key('F', false); Key('A', false);
            Key('J', true); Key('J', true); Key('J', false);
            CheckText("fjfajj");
            Key((char)0x10, true); Key('F', true); Key('F', false); Key((char)0x10, false);
            CheckText("fjfajjF");
            field.Clear();
            foreach (char key in "FASTJFKFJ") { Key(key, true, false); Key(key, false, false); }
            CheckText("fastjfkfj");
            Desktop.PostMessage(field.Handle, 0x50, IntPtr.Zero, ru);
            Until(delegate { return Language() == 25; }, "External layout switch");
            CheckTile(true);
            CheckSpeech();
            Console.WriteLine("PASS: both chord orders, no stray text, ordinary input, rollover, repeat, Shift, external change");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
        finally
        {
            if (app != null && !app.HasExited)
            {
                uint pid;
                if (tile != IntPtr.Zero && Desktop.GetWindowThreadProcessId(tile, out pid) != 0 && pid == app.Id)
                    Desktop.PostMessage(tile, 0x10, IntPtr.Zero, IntPtr.Zero);
                if (!app.WaitForExit(1500)) app.Kill();
            }
            if (initial != IntPtr.Zero) { Desktop.PostMessage(field.Handle, 0x50, IntPtr.Zero, initial); Pump(80); }
            if (target != null) target.Dispose();
            if (target != null && previous != IntPtr.Zero) SetForegroundWindow(previous);
        }
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string type, string title);
}
