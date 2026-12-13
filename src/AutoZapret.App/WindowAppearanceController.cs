using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AutoZapret.App;

public sealed class WindowAppearanceController : IDisposable
{
    private readonly Window _window;
    private HwndSource? _source;
    private SystemAppearance _appearance;
    private bool _refreshQueued;
    private bool _disposed;

    public bool IsBackdropEnabled { get; private set; }

    public WindowAppearanceController(Window window, SystemAppearance appearance)
    {
        _window = window;
        _appearance = appearance;
        _window.SourceInitialized += OnSourceInitialized;
        _window.Closed += OnClosed;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
    }

    public void Refresh()
    {
        if (_disposed) return;
        var appearance = SystemAppearance.Read();
        var changed = appearance != _appearance;
        _appearance = appearance;
        SystemAppearancePalette.Apply(Application.Current.Resources, _appearance);
        if (changed) ApplyBackdrop();
        else SystemAppearancePalette.SetBackdrop(Application.Current.Resources, IsBackdropEnabled);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(_window).Handle;
        _source = HwndSource.FromHwnd(handle);
        _source?.AddHook(WindowProc);
        ApplyBackdrop();
    }

    private void ApplyBackdrop()
    {
        if (_source?.CompositionTarget is not { } target) return;
        IsBackdropEnabled = NativeWindowBackdrop.Apply(_source.Handle, _appearance);
        target.BackgroundColor = IsBackdropEnabled
            ? Colors.Transparent
            : ((SolidColorBrush)Application.Current.Resources["WindowFallback"]).Color;
        SystemAppearancePalette.SetBackdrop(Application.Current.Resources, IsBackdropEnabled);
    }

    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message is 0x001A or 0x031A or 0x0320)
            QueueRefresh();
        else if (message == 0x031E)
            ApplyBackdrop();
        return IntPtr.Zero;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) => QueueRefresh();

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e) => QueueRefresh();

    private void QueueRefresh()
    {
        if (_disposed || _window.Dispatcher.HasShutdownStarted) return;
        _window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_disposed || _refreshQueued) return;
            _refreshQueued = true;
            _window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _refreshQueued = false;
                Refresh();
            }));
        }));
    }

    private void OnClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        _window.SourceInitialized -= OnSourceInitialized;
        _window.Closed -= OnClosed;
        _source?.RemoveHook(WindowProc);
        _source = null;
    }
}

internal static class NativeWindowBackdrop
{
    private static readonly Lazy<SetCompositionAttribute?> CompositionAttribute = new(LoadCompositionAttribute);

    public static bool Apply(IntPtr handle, SystemAppearance appearance)
    {
        var dark = appearance.IsDark && !appearance.IsHighContrast ? 1 : 0;
        if (DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int)) < 0)
            DwmSetWindowAttribute(handle, 19, ref dark, sizeof(int));

        if (appearance.IsWindows11)
        {
            var corners = 2;
            DwmSetWindowAttribute(handle, 33, ref corners, sizeof(int));
        }

        var useSystemBackdrop = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);
        if (!appearance.IsWindows11 || !appearance.TransparencyEnabled || appearance.IsHighContrast ||
            DwmIsCompositionEnabled(out var composed) < 0 || !composed)
        {
            if (useSystemBackdrop) SetSystemBackdrop(handle, 1);
            SetAccent(handle, 0, appearance.IsDark);
            ExtendFrame(handle, false);
            return false;
        }

        ExtendFrame(handle, true);
        if (useSystemBackdrop && SetSystemBackdrop(handle, 3))
            return true;

        if (SetAccent(handle, 4, appearance.IsDark))
            return true;

        ExtendFrame(handle, false);
        return false;
    }

    private static bool SetSystemBackdrop(IntPtr handle, int backdrop) =>
        DwmSetWindowAttribute(handle, 38, ref backdrop, sizeof(int)) >= 0;

    private static void ExtendFrame(IntPtr handle, bool enabled)
    {
        var margin = enabled ? -1 : 0;
        var margins = new Margins { Left = margin, Right = margin, Top = margin, Bottom = margin };
        DwmExtendFrameIntoClientArea(handle, ref margins);
    }

    private static bool SetAccent(IntPtr handle, int state, bool dark)
    {
        var setAttribute = CompositionAttribute.Value;
        if (setAttribute is null) return false;
        var policy = new AccentPolicy
        {
            State = state,
            GradientColor = dark ? 0xCC202020u : 0xBBF2F2F2u
        };
        var memory = Marshal.AllocHGlobal(Marshal.SizeOf<AccentPolicy>());
        try
        {
            Marshal.StructureToPtr(policy, memory, false);
            var data = new CompositionAttributeData
            {
                Attribute = 19,
                Data = memory,
                Size = (nuint)Marshal.SizeOf<AccentPolicy>()
            };
            return setAttribute(handle, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    private static SetCompositionAttribute? LoadCompositionAttribute()
    {
        var module = GetModuleHandle("user32.dll");
        if (module == IntPtr.Zero) return null;
        var address = GetProcAddress(module, "SetWindowCompositionAttribute");
        return address == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<SetCompositionAttribute>(address);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int State;
        public int Flags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public nuint Size;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool SetCompositionAttribute(IntPtr handle, ref CompositionAttributeData data);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr handle, ref Margins margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmIsCompositionEnabled([MarshalAs(UnmanagedType.Bool)] out bool enabled);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
}
