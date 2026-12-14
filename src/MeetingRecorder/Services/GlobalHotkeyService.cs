using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using MeetingRecorder.Models;

namespace MeetingRecorder.Services;

/// <summary>
/// Ctrl+Alt+1…0 and Ctrl+Alt+Shift+1…6 (or the older Alt+… scheme, chosen in
/// Settings, #54) while any other app has focus — design guide section 09.
/// Each press raises the mini-bar toast and nothing else; focus is never taken.
/// Ctrl+Alt is the default because Alt+digit is commonly taken by other apps
/// and Alt+Shift is Windows' input-language switch. Close and undo are not
/// global (#59): Ctrl+Alt+Space is too often another app's, and a global key
/// takes it from that app for the whole meeting.
///
/// The guide is explicit about the failure mode to avoid: "the app must test
/// each registration at start and mark the ones Windows refused, since a
/// silently unregistered hotkey looks identical to a missed press." So
/// <see cref="Failed"/> is surfaced in the recording header rather than
/// swallowed.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly Dictionary<int, MarkKey> _registered = new();
    private HwndSource? _source;
    private int _nextId = 0xB000;

    /// <summary>Keys Windows refused to give us, usually because another app holds them.</summary>
    public List<MarkKey> Failed { get; } = new();

    public event Action<MarkKey>? Pressed;

    /// <summary>True when Settings chose the pre-v1.5.4 Alt+digit scheme.</summary>
    public static bool AltOnly => AppSettingsStore.Load().HotkeyModifier == "alt";

    /// <summary>"Ctrl+Alt+" or "Alt+", as the current setting names it.</summary>
    public static string Prefix => AltOnly ? "Alt+" : "Ctrl+Alt+";

    /// <summary>The global hotkey for a marking key, e.g. "Ctrl+Alt+Shift+3".</summary>
    public static string LabelFor(MarkKey key) => Prefix + (key.Shift ? "Shift+" : "") + key.Digit;

    /// <summary>Hook the window's message loop. Safe to call from <c>SourceInitialized</c> onwards.</summary>
    public void Attach(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;

        _source = HwndSource.FromHwnd(handle);
        _source?.AddHook(WndProc);
    }

    public void Register(IEnumerable<MarkKey> keys)
    {
        if (_source is null) return;

        var baseModifiers = ModAlt | ModNoRepeat | (AltOnly ? 0u : ModControl);
        foreach (var key in keys)
        {
            if (!key.IsValid) continue;

            var modifiers = baseModifiers | (key.Shift ? ModShift : 0u);
            var virtualKey = (uint)(0x30 + key.Digit);
            var id = _nextId++;

            if (RegisterHotKey(_source.Handle, id, modifiers, virtualKey))
            {
                _registered[id] = key;
            }
            else
            {
                Failed.Add(key);
            }
        }
    }

    /// <summary>Every refused key as a label, for the header notice and Settings.</summary>
    public IEnumerable<string> FailedLabels => Failed.Select(LabelFor);

    /// <summary>Drop every registration, e.g. when the roster's keys are reassigned.</summary>
    public void UnregisterAll()
    {
        if (_source is null) return;
        foreach (var id in _registered.Keys.ToList())
        {
            UnregisterHotKey(_source.Handle, id);
        }
        _registered.Clear();
        Failed.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && _registered.TryGetValue(wParam.ToInt32(), out var key))
        {
            handled = true;
            Pressed?.Invoke(key);
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        UnregisterAll();
        _source?.RemoveHook(WndProc);
        _source = null;
    }
}
