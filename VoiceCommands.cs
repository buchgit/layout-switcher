using System;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using NAudio.CoreAudioApi;
using NAudio.Wave;

internal static class VoiceFiles
{
    internal static Assembly Resolve(object sender, ResolveEventArgs args)
    {
        if (new AssemblyName(args.Name).Name != "NAudio") return null;
        using (Stream stream = typeof(VoiceFiles).Assembly.GetManifestResourceStream("NAudio.dll"))
        using (MemoryStream bytes = new MemoryStream())
        {
            stream.CopyTo(bytes);
            return Assembly.Load(bytes.ToArray());
        }
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);
    internal const string Russian = "vosk-model-small-ru-0.22", English = "vosk-model-small-en-us-0.15";
    private static readonly Lazy<string> root = new Lazy<string>(Prepare);
    internal static string Root { get { return root.Value; } }

    private static string Prepare()
    {
        string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LayoutSwitch", "voice-1");
        string arch = Environment.Is64BitProcess ? "win64" : "win32";
        foreach (string resource in new string[] { "ru.zip", "en.zip", arch + ".zip" })
        using (Stream data = typeof(VoiceFiles).Assembly.GetManifestResourceStream(resource))
        using (ZipArchive archive = new ZipArchive(data, ZipArchiveMode.Read))
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (entry.Name.Length == 0) continue;
                string path = Path.GetFullPath(Path.Combine(cache, entry.FullName));
                if (!path.StartsWith(cache + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Некорректный путь в архиве моделей.");
                FileInfo file = new FileInfo(path);
                if (file.Exists && file.Length == entry.Length) continue;
                Directory.CreateDirectory(file.DirectoryName);
                string temp = path + "." + Guid.NewGuid().ToString("N");
                try
                {
                    using (Stream source = entry.Open())
                    using (FileStream output = File.Create(temp)) source.CopyTo(output);
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else
                    {
                        try { File.Move(temp, path); }
                        catch (IOException) { if (!File.Exists(path) || new FileInfo(path).Length != entry.Length) throw; }
                    }
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
        }
        string dll = Path.Combine(cache, "vosk-" + arch + "-0.3.38", "libvosk.dll");
        if (LoadLibraryEx(dll, IntPtr.Zero, 0x900) == IntPtr.Zero) throw new Win32Exception();
        // Kaldi opens model files through narrow paths. Relative ASCII names also work for Cyrillic Windows profiles.
        Environment.CurrentDirectory = cache;
        return cache;
    }
}

internal sealed class VoiceCommands : IDisposable
{
    private const CallingConvention Call = CallingConvention.Cdecl;
    [DllImport("libvosk", CallingConvention = Call)] private static extern void vosk_set_log_level(int level);
    [DllImport("libvosk", CallingConvention = Call)] private static extern IntPtr vosk_model_new(string path);
    [DllImport("libvosk", CallingConvention = Call)] private static extern void vosk_model_free(IntPtr model);
    [DllImport("libvosk", CallingConvention = Call)] private static extern IntPtr vosk_recognizer_new(IntPtr model, float rate);
    [DllImport("libvosk", CallingConvention = Call)] private static extern void vosk_recognizer_free(IntPtr rec);
    [DllImport("libvosk", CallingConvention = Call)] private static extern int vosk_recognizer_accept_waveform(IntPtr rec, byte[] pcm, int count);
    [DllImport("libvosk", CallingConvention = Call)] private static extern IntPtr vosk_recognizer_result(IntPtr rec);
    [DllImport("libvosk", CallingConvention = Call)] private static extern void vosk_recognizer_set_words(IntPtr rec, int enabled);
    private readonly IntPtr[] recognizers = new IntPtr[2];
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private sealed class Word { public double conf { get; set; } }
    private sealed class Phrase { public string text { get; set; } public Word[] result { get; set; } }

    internal VoiceCommands()
    {
        string cache = VoiceFiles.Root;
        vosk_set_log_level(-1);
        try
        {
            for (int i = 0; i < recognizers.Length; i++)
            {
                string name = i == 0 ? VoiceFiles.Russian : VoiceFiles.English;
                IntPtr model = vosk_model_new(name);
                if (model == IntPtr.Zero) throw new IOException("Не удалось открыть модель " + Path.Combine(cache, name));
                try { recognizers[i] = vosk_recognizer_new(model, 16000); }
                finally { vosk_model_free(model); } // The recognizer holds its own model reference.
                if (recognizers[i] == IntPtr.Zero) throw new InvalidOperationException("Не удалось запустить распознавание.");
                vosk_recognizer_set_words(recognizers[i], 1);
            }
        }
        catch { Dispose(); throw; }
    }

    internal string Accept(byte[] pcm, int count)
    {
        string command = null;
        for (int i = 0; i < recognizers.Length; i++)
        {
            int endpoint = vosk_recognizer_accept_waveform(recognizers[i], pcm, count);
            if (endpoint < 0) throw new InvalidOperationException("Ошибка обработки звука.");
            if (endpoint == 0) continue;
            IntPtr result = vosk_recognizer_result(recognizers[i]);
            int size = 0;
            while (Marshal.ReadByte(result, size) != 0) size++;
            byte[] bytes = new byte[size];
            Marshal.Copy(result, bytes, 0, size);
            Phrase phrase = json.Deserialize<Phrase>(Encoding.UTF8.GetString(bytes));
            if (Language(phrase.text) == 0 || phrase.result == null || Array.Exists(phrase.result, w => w.conf < 0.60)) continue;
            command = phrase.text;
        }
        return command;
    }

    internal static int Language(string text)
    {
        switch (text)
        {
            case "русский": case "русский язык": case "russian": return 25;
            case "английский": case "английский язык": case "english": return 9;
            default: return 0;
        }
    }

    public void Dispose()
    {
        for (int i = 0; i < recognizers.Length; i++)
        {
            if (recognizers[i] != IntPtr.Zero) vosk_recognizer_free(recognizers[i]);
            recognizers[i] = IntPtr.Zero;
        }
    }
}

internal sealed class Microphone
{
    private readonly CancellationTokenSource stop = new CancellationTokenSource();
    private readonly Action<int> command;
    internal volatile string Status = "Подготовка распознавания речи…";
    internal volatile string LastCommand = "";

    internal Microphone(Action<int> command)
    {
        this.command = command;
        Task.Run((Action)Listen);
    }

    internal void Stop() { lock (stop) { if (!finished) stop.Cancel(); } }
    private bool finished;

    private void Listen()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    Capture();
                }
                catch (Exception error)
                {
                    switch ((uint)error.HResult)
                    {
                        case 0x80070005: Status = "Доступ к микрофону запрещён. Разрешите его для этого EXE."; break;
                        case 0x80070490: case 0x88890004: Status = "Микрофон отключён. Ожидаю подключения."; break;
                        case 0x8889000A: Status = "Микрофон занят другим приложением."; break;
                        case 0x88890010: Status = "Ожидаю запуска службы звука Windows."; break;
                        default: Status = "Не удалось слушать: " + error.Message; break;
                    }
                    Status += " Повтор через 5 с.";
                }
                if (stop.Token.WaitHandle.WaitOne(5000)) break;
            }
        }
        finally { lock (stop) { finished = true; stop.Dispose(); } }
    }

    private void Capture()
    {
        using (MMDeviceEnumerator devices = new MMDeviceEnumerator())
        using (MMDevice device = devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia))
        using (AudioClient client = device.AudioClient)
        {
            string name = device.FriendlyName;
            Status = "Открываю микрофон: " + name;
            // WASAPI converts the endpoint mix format to mono PCM16 for the speech models.
            const AudioClientStreamFlags convertPcm = (AudioClientStreamFlags)unchecked((int)0x80000000);
            client.Initialize(AudioClientShareMode.Shared, convertPcm, 5000000, 0, new WaveFormat(16000, 16, 1), Guid.Empty);
            Status = "Микрофон открыт. Загружаю распознавание речи…";
            using (VoiceCommands decoder = new VoiceCommands())
            {
                if (stop.IsCancellationRequested) return;
                AudioCaptureClient input = client.AudioCaptureClient;
                byte[] buffer = new byte[client.BufferSize * 2];
                int lastBuffer = Environment.TickCount;
                client.Start();
                while (!stop.Token.WaitHandle.WaitOne(35))
                {
                    int count = 0;
                    while (input.GetNextPacketSize() > 0 && !stop.IsCancellationRequested)
                    {
                        int frames;
                        AudioClientBufferFlags flags;
                        IntPtr samples = input.GetBuffer(out frames, out flags);
                        try
                        {
                            int bytes = checked(frames * 2);
                            if (count + bytes > buffer.Length) Array.Resize(ref buffer, count + bytes);
                            if ((flags & AudioClientBufferFlags.Silent) != 0) Array.Clear(buffer, count, bytes);
                            else Marshal.Copy(samples, buffer, count, bytes);
                            count += bytes;
                        }
                        finally { input.ReleaseBuffer(frames); }
                        if (count >= 16000) break;
                    }
                    if (count == 0)
                    {
                        if (unchecked(Environment.TickCount - lastBuffer) > 8000)
                            throw new IOException("Windows перестала передавать звук с микрофона.");
                        continue;
                    }
                    lastBuffer = Environment.TickCount;
                    int peak = 0;
                    for (int i = 0; i < count; i += 2)
                        peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(buffer, i)));
                    Status = "Микрофон работает · уровень " + Math.Round(100.0 * peak / 32768) + " % · " + name;
                    string heard = decoder.Accept(buffer, count);
                    if (heard != null && !stop.IsCancellationRequested)
                    {
                        LastCommand = DateTime.Now.ToString("HH:mm:ss") + " · «" + heard + "»";
                        command(VoiceCommands.Language(heard));
                    }
                }
                client.Stop();
            }
        }
    }
}
