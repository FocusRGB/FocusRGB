using System.Runtime.InteropServices;
using FocusRgb.Core.Rendering;

namespace FocusRgb.Platform.Windows
{
    public sealed class WindowsScreenCapture : IScreenCapture
    {
        public IReadOnlyList<ScreenMonitor> GetMonitors()
        {
            using var dpi = new PhysicalCoordinates();
            var monitors = new List<ScreenMonitor>();
            Enumerate(info =>
            {
                if (TryGetDevice(info, out var device))
                {
                    monitors.Add(new(device.Id, $"{info.Device} - {device.Name}"));
                }
                return true;
            });
            return monitors;
        }

        public IScreenSession Open(string? monitorId) => new Session(monitorId);

        private static bool TryGetDevice(MonitorInfo info, out DisplayDevice device)
        {
            // EDD_GET_DEVICE_INTERFACE_NAME identifies the monitor even if DISPLAY numbers change.
            device = default;
            var candidate = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            for (var index = 0; EnumDisplayDevices(info.Device, index, ref candidate, 1); index++)
            {
                if (string.IsNullOrEmpty(candidate.Id))
                {
                    continue;
                }
                if ((candidate.Flags & 1) != 0)
                {
                    device = candidate;
                    return true;
                }
                if (string.IsNullOrEmpty(device.Id))
                {
                    device = candidate;
                }
            }
            return !string.IsNullOrEmpty(device.Id);
        }

        private static void Enumerate(Func<MonitorInfo, bool> visit)
        {
            EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                return !GetMonitorInfo(monitor, ref info) || visit(info);
            }, 0);
        }

        private sealed class PhysicalCoordinates : IDisposable
        {
            private readonly nint _previous = SetThreadDpiAwarenessContext(-4); // Per-monitor aware V2
            public void Dispose()
            {
                if (_previous != 0)
                {
                    SetThreadDpiAwarenessContext(_previous);
                }
            }
        }

        private sealed class Session(string? monitorId) : IScreenSession
        {
            private nint _bitmap;
            private nint _bits;
            private int _width;
            private int _height;
            private int[] _pixels = [];

            public ScreenImage? Capture(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var dpi = new PhysicalCoordinates();
                var bounds = default(Rect);
                Enumerate(info =>
                {
                    var selected = monitorId is null
                        ? (info.Flags & 1) != 0
                        : TryGetDevice(info, out var device) && string.Equals(device.Id, monitorId, StringComparison.OrdinalIgnoreCase);
                    if (!selected)
                    {
                        return true;
                    }
                    bounds = info.Bounds;
                    return false;
                });
                var width = bounds.Right - bounds.Left;
                var height = bounds.Bottom - bounds.Top;
                if (width <= 0 || height <= 0 || !InputDesktopAccessible())
                {
                    return null;
                }

                // GetDC and ReleaseDC must run on the same thread, even across timer ticks.
                var screen = GetDC(0);
                if (screen == 0)
                {
                    return null;
                }
                try
                {
                    if (!EnsureBitmap(screen, width, height))
                    {
                        return null;
                    }
                    var dc = CreateCompatibleDC(screen);
                    if (dc == 0)
                    {
                        return null;
                    }
                    nint previous = 0;
                    try
                    {
                        previous = SelectObject(dc, _bitmap);
                        if (previous == 0 ||
                            !BitBlt(dc, 0, 0, width, height, screen, bounds.Left, bounds.Top, 0x00CC0020) ||
                            !GdiFlush())
                        {
                            return null;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        Marshal.Copy(_bits, _pixels, 0, _pixels.Length);
                        return new(width, height, _pixels);
                    }
                    finally
                    {
                        if (previous != 0)
                        {
                            SelectObject(dc, previous);
                        }
                        DeleteDC(dc);
                    }
                }
                finally
                {
                    _ = ReleaseDC(0, screen);
                }
            }

            private static bool InputDesktopAccessible()
            {
                var desktop = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
                return desktop != 0 && CloseDesktop(desktop);
            }

            private bool EnsureBitmap(nint screen, int width, int height)
            {
                if (_bitmap != 0 && width == _width && height == _height)
                {
                    return true;
                }
                Dispose();
                var header = new BitmapHeader
                {
                    Size = Marshal.SizeOf<BitmapHeader>(), Width = width, Height = -height, Planes = 1, BitCount = 32
                };
                _bitmap = CreateDIBSection(screen, ref header, 0, out _bits, 0, 0);
                if (_bitmap == 0)
                {
                    return false;
                }
                _width = width;
                _height = height;
                _pixels = new int[checked(width * height)];
                return true;
            }

            public void Dispose()
            {
                if (_bitmap != 0)
                {
                    DeleteObject(_bitmap);
                    _bitmap = 0;
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MonitorInfo
        {
            public int Size;
            public Rect Bounds, Work;
            public int Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DisplayDevice
        {
            public int Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
            public int Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
        }

        [StructLayout(LayoutKind.Sequential, Size = 40)]
        private struct BitmapHeader
        {
            public int Size, Width, Height;
            public short Planes, BitCount;
        }

        private delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool EnumDisplayDevices(string adapter, int index, ref DisplayDevice device, int flags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint SetThreadDpiAwarenessContext(nint context);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint OpenInputDesktop(int flags, bool inherit, int access);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool CloseDesktop(nint desktop);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint GetDC(nint window);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int ReleaseDC(nint window, nint dc);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint CreateCompatibleDC(nint screen);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool DeleteDC(nint dc);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint CreateDIBSection(nint dc, ref BitmapHeader header, int usage, out nint bits, nint section, int offset);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint SelectObject(nint dc, nint bitmap);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool DeleteObject(nint bitmap);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool BitBlt(nint dc, int x, int y, int width, int height, nint source, int left, int top, int operation);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GdiFlush();
    }
}
