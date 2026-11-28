using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Kolechko;

internal sealed class LinuxRingBackend : IRingBackend
{
    private readonly object gate = new();
    private readonly Dictionary<string, string> bindings = new()
    {
        ["left"] = "previous", ["right"] = "next", ["center"] = "none", ["round"] = "none",
        ["wheelUp"] = "previous", ["wheelDown"] = "next"
    };
    private sealed record Endpoint(string Device, string Path);
    private readonly List<HidrawReader> readers = [];
    private int generation;
    private string? failure;
    private bool active;
    private IntPtr display;
    private static bool X11 => OperatingSystem.IsLinux() &&
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
        !string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
    public bool Supported => X11;
    public bool Running { get { lock (gate) return active; } }
    public string? PermissionHint => !Supported ? "Для переназначения на Linux выберите сеанс X11. Wayland пока не поддерживается." : null;

    private static List<Endpoint> Endpoints()
    {
        var result = new List<Endpoint>();
        if (Directory.Exists("/sys/class/hidraw"))
        {
            foreach (var path in Directory.EnumerateDirectories("/sys/class/hidraw"))
            {
                try
                {
                    var props = File.ReadAllLines(Path.Combine(path, "device", "uevent"));
                    if (!props.Contains("HID_NAME=JX-11") ||
                        !props.Any(p => p.StartsWith("HID_ID=0005:", StringComparison.OrdinalIgnoreCase))) continue;
                    var address = props.FirstOrDefault(p => p.StartsWith("HID_UNIQ="))?["HID_UNIQ=".Length..];
                    result.Add(new(string.IsNullOrWhiteSpace(address) ? path : address,
                        Path.Combine("/dev", Path.GetFileName(path))));
                }
                catch (FileNotFoundException) { } // Unplugged during enumeration.
                catch (DirectoryNotFoundException) { }
            }
        }
        return result;
    }

    public int ConnectedCount()
    {
        try { return Endpoints().Select(e => e.Device).Distinct(StringComparer.OrdinalIgnoreCase).Count(); }
        catch (Exception ex) { lock (gate) failure = ex.Message; return -1; }
    }

    public bool Start(out string message)
    {
        if (Running) { message = "Управление включено."; return true; }

        Stop();
        lock (gate)
        {
            if (failure is not null)
            {
                message = failure;
                failure = null;
                return false;
            }
        }
        if (!Supported) { message = PermissionHint!; return false; }
        try
        {
            var endpoints = Endpoints();
            var count = endpoints.Select(e => e.Device).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (count != 1)
            {
                message = count == 0 ? "Подключите JX-11 по Bluetooth." : "Оставьте подключённым одно кольцо JX-11.";
                return false;
            }
            display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero || XTestQueryExtension(display, out _, out _, out _, out _) == 0)
                throw new IOException("Сеанс X11 не предоставляет расширение XTEST.");

            var skipped = 0;
            foreach (var endpoint in endpoints)
            {
                try
                {
                    readers.Add(new HidrawReader(endpoint.Path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
            }
            if (readers.Count == 0)
                throw new IOException("Нет доступа для чтения /dev/hidraw кольца JX-11. Проверьте права устройства.");
            int session;
            lock (gate)
            {
                active = true;
                failure = null;
                session = generation;
            }
            foreach (var reader in readers) Task.Run(() => ReadReports(reader, session));
            message = "Управление включено. Исходные сигналы кольца также могут поступать в приложение.";
            if (skipped > 0) message += $" Недоступных HID-интерфейсов: {skipped}.";
            return true;
        }
        catch (Exception ex)
        {
            Stop();
            message = $"Не удалось включить управление. {ex.Message}";
            return false;
        }
    }

    private void ReadReports(HidrawReader reader, int session)
    {
        var buffer = new byte[4096];
        var decoder = new RingReports();
        try
        {
            while (true)
            {
                lock (gate) if (!active || generation != session) return;
                int length;
                try { length = reader.Read(buffer); }
                catch (TimeoutException) { continue; }
                if (length == 0) throw new IOException("Кольцо отключено.");
                string? button = decoder.Decode(buffer.AsSpan(0, length), Environment.TickCount64);
                if (button is null) continue;
                lock (gate)
                {
                    if (!active || generation != session) return;
                    if (bindings[button] != "none") SendKey(bindings[button]);
                }
            }
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                if (!active || generation != session) return;
                active = false;
                failure = $"Чтение JX-11 остановлено. {ex.Message}";
            }
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            active = false;
            generation++;
            if (display != IntPtr.Zero)
            {
                XCloseDisplay(display);
                display = IntPtr.Zero;
            }
        }
        foreach (var reader in readers) reader.Dispose();
        readers.Clear();
    }

    public void SetBinding(string button, string action)
    {
        lock (gate)
        {
            if (!bindings.ContainsKey(button) || action is not ("previous" or "next" or "start" or "end" or "none"))
                throw new ArgumentOutOfRangeException(nameof(action));
            bindings[button] = action;
        }
    }

    public void Dispose() => Stop();
    public void RequestPermissions() => OpenBluetooth();
    public void OpenBluetooth()
    {
        foreach (var (cmd, arg) in new[] { ("blueman-manager", ""), ("gnome-control-center", "bluetooth"), ("kcmshell6", "kcm_bluetooth"), ("bluedevil-wizard", "") })
        {
            try { Process.Start(new ProcessStartInfo(cmd, arg) { UseShellExecute = false }); return; }
            catch (Win32Exception) { }
        }
        throw new IOException("Откройте настройки Bluetooth вашего рабочего стола и выберите JX-11.");
    }

    private void SendKey(string action)
    {
        uint symbol = action switch { "previous" => 0xff51, "next" => 0xff53, "start" => 0xff50, "end" => 0xff57, _ => throw new InvalidOperationException() };
        var code = XKeysymToKeycode(display, symbol);
        if (code == 0 || XTestFakeKeyEvent(display, code, 1, 0) == 0 || XTestFakeKeyEvent(display, code, 0, 0) == 0)
            throw new IOException("Не удалось отправить клавишу через XTEST.");
        XFlush(display);
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XFlush(IntPtr display);
    [DllImport("libX11.so.6")] private static extern byte XKeysymToKeycode(IntPtr display, nuint symbol);
    [DllImport("libXtst.so.6")] private static extern int XTestQueryExtension(IntPtr display, out int @event, out int error, out int major, out int minor);
    [DllImport("libXtst.so.6")] private static extern int XTestFakeKeyEvent(IntPtr display, uint code, int down, nuint delay);

    // Use poll with bounded waits and a SafeFileHandle. Unplug, disable and
    // close all end the reader without a permanently blocked thread.
    private sealed class HidrawReader : IDisposable
    {
        private readonly Microsoft.Win32.SafeHandles.SafeFileHandle file;
        public HidrawReader(string path)
        {
            var fd = open(path, 0x800 | 0x80000); // O_RDONLY | O_NONBLOCK | O_CLOEXEC
            if (fd < 0) throw new IOException($"Не удалось открыть {path} (errno {Marshal.GetLastPInvokeError()}).");
            file = new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)fd, true);
        }
        public int Read(byte[] buffer)
        {
            bool held = false;
            try
            {
                file.DangerousAddRef(ref held);
                var p = new PollFd { Fd = file.DangerousGetHandle().ToInt32(), Events = 1 };
                int ready = poll(ref p, 1, 300);
                if (ready == 0 || (ready < 0 && Marshal.GetLastPInvokeError() == 4)) throw new TimeoutException();
                if (ready < 0 || (p.Revents & (8 | 16 | 32)) != 0) throw new IOException("HID-интерфейс отключён.");
                int n = (int)read(p.Fd, buffer, (nuint)buffer.Length);
                if (n < 0 && Marshal.GetLastPInvokeError() is 11 or 4) throw new TimeoutException();
                if (n <= 0) throw new IOException("Не удалось прочитать HID-отчёт.");
                return n;
            }
            finally { if (held) file.DangerousRelease(); }
        }
        public void Dispose() => file.Dispose();
        [StructLayout(LayoutKind.Sequential)] private struct PollFd { public int Fd; public short Events, Revents; }
        [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
        [DllImport("libc", SetLastError = true)] private static extern int poll(ref PollFd p, nuint count, int timeout);
        [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, [Out] byte[] data, nuint count);
    }
}
