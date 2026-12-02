using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SpotLite.Services;

/// <summary>
/// Registers Windows global media keys (Play/Pause, Next, Previous, Stop)
/// with zero polling and zero CPU overhead.
/// </summary>
public sealed class GlobalMediaKeys : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModNone = 0x0000;

    private const int IdPlayPause = 9001;
    private const int IdNext = 9002;
    private const int IdPrev = 9003;
    private const int IdStop = 9004;

    private const uint VkMediaNextTrack = 0xB0;
    private const uint VkMediaPrevTrack = 0xB1;
    private const uint VkMediaStop = 0xB2;
    private const uint VkMediaPlayPause = 0xB3;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _source;
    private IntPtr _hwnd;

    public event Action? PlayPausePressed;
    public event Action? NextPressed;
    public event Action? PreviousPressed;
    public event Action? StopPressed;

    public void Attach(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _hwnd = helper.Handle;
        if (_hwnd == IntPtr.Zero) return;

        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        RegisterHotKey(_hwnd, IdPlayPause, ModNone, VkMediaPlayPause);
        RegisterHotKey(_hwnd, IdNext, ModNone, VkMediaNextTrack);
        RegisterHotKey(_hwnd, IdPrev, ModNone, VkMediaPrevTrack);
        RegisterHotKey(_hwnd, IdStop, ModNone, VkMediaStop);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            int id = wParam.ToInt32();
            switch (id)
            {
                case IdPlayPause: PlayPausePressed?.Invoke(); handled = true; break;
                case IdNext: NextPressed?.Invoke(); handled = true; break;
                case IdPrev: PreviousPressed?.Invoke(); handled = true; break;
                case IdStop: StopPressed?.Invoke(); handled = true; break;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero)
        {
            try
            {
                UnregisterHotKey(_hwnd, IdPlayPause);
                UnregisterHotKey(_hwnd, IdNext);
                UnregisterHotKey(_hwnd, IdPrev);
                UnregisterHotKey(_hwnd, IdStop);
            }
            catch { }
        }
        _source?.RemoveHook(WndProc);
        _source = null;
        _hwnd = IntPtr.Zero;
    }
}
