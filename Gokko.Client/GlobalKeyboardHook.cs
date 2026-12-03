using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Gokko.Client;

/// <summary>
/// システム全体のキー入力を拾う低レベルキーボードフック（ConductorApp から WinForms 用に移したもの）。
/// 車掌用操作盤が前面でなくても（ゲームを操作していても）キーで扱えるようにする。キーはゲームにもそのまま渡す。
/// 通知はフックを入れたスレッド（UI のスレッド）で届く。
/// ・押したのは、ゲームの窓が前面のときだけ知らせる（<see cref="GameWindow.IsForeground"/>。チャットやこのソフトの入力欄に打った字で扱わないように）。
///   離したのは、押したのを知らせたキーだけ知らせる（押している間に窓を切り替えても、押しっぱなしにならないように）
/// ・左右の Shift・Ctrl・Alt は、キーの設定の画面で決めたもの（左右を区別しない ShiftKey・ControlKey・Menu）に合わせて知らせる
/// </summary>
public sealed class GlobalKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    private readonly LowLevelKeyboardProc _proc;
    private readonly HashSet<Keys> _pressed = new(); // 押しているキー（フックが届けたままの、左右を区別したもの）
    private readonly HashSet<Keys> _raised = new();  // 押したのを知らせたキー（左右をまとめたもの）
    private IntPtr _hookId = IntPtr.Zero;

    /// <summary>押した（キーリピートは除く）。</summary>
    public event Action<Keys>? KeyDown;

    /// <summary>離した。</summary>
    public event Action<Keys>? KeyUp;

    public GlobalKeyboardHook()
    {
        _proc = HookCallback;
    }

    public void Start()
    {
        if (_hookId != IntPtr.Zero) return;
        using var process = Process.GetCurrentProcess();
        using var module = process.MainModule!;
        _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(module.ModuleName), 0);
    }

    public void Stop()
    {
        if (_hookId == IntPtr.Zero) return;
        UnhookWindowsHookEx(_hookId);
        _hookId = IntPtr.Zero;
        _pressed.Clear();
        _raised.Clear();
    }

    /// <summary>左右の Shift・Ctrl・Alt を、左右を区別しないキーにする（キーの設定の画面が決めるのはこちら）。</summary>
    public static Keys Normalize(Keys key) => key switch
    {
        Keys.LShiftKey or Keys.RShiftKey => Keys.ShiftKey,
        Keys.LControlKey or Keys.RControlKey => Keys.ControlKey,
        Keys.LMenu or Keys.RMenu => Keys.Menu,
        _ => key
    };

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var raw = (Keys)Marshal.ReadInt32(lParam);
            var key = Normalize(raw);
            var msg = (int)wParam;
            try
            {
                if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
                {
                    // 左右の同じキー（左右の Shift など）は、どちらかを押したときに1回だけ
                    if (_pressed.Add(raw) && !_raised.Contains(key) && GameWindow.IsForeground())
                    {
                        _raised.Add(key);
                        KeyDown?.Invoke(key);
                    }
                }
                else if (msg is WM_KEYUP or WM_SYSKEYUP)
                {
                    _pressed.Remove(raw);
                    // 左右の同じキーは、両方離したときに
                    if (!_pressed.Any(k => Normalize(k) == key) && _raised.Remove(key)) KeyUp?.Invoke(key);
                }
            }
            catch
            {
                // フックの中で例外を出すと、キー入力全体が止まるので握りつぶす
            }
        }

        // ゲームにもキーを渡す
        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public void Dispose() => Stop();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);
}

/// <summary>
/// ゲーム（TRAIN CREW）の窓が前面か。キーのフックが、ほかの窓に打った字で扱わないようにするのに使う。
/// ・前面がこのソフトの窓なら、前面ではない（列番の入力欄などに打った字）
/// ・前面の窓のプロセス名か題名が TRAIN CREW なら、前面
/// ・TRAIN CREW らしいプロセスが動いていれば、前面ではない（ほかの窓が前面）
/// ・どちらとも分からない（ゲームのプロセスが見つからない）ときは、今までどおり前面と見なす（キーが効かなくならないように）
/// </summary>
internal static class GameWindow
{
    private static readonly int OwnPid = Environment.ProcessId;
    private static long _gameCheckedMs;
    private static bool _gameRunning;

    public static bool IsForeground()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return true;
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == OwnPid) return false;

        if (IsGameName(WindowTitle(hwnd))) return true;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            if (IsGameName(p.ProcessName)) return true;
        }
        catch
        {
            // 終わったプロセスなど
        }

        return !GameRunning();
    }

    /// <summary>TRAIN CREW らしいプロセスが動いているか（調べるのは5秒に1回）。</summary>
    private static bool GameRunning()
    {
        var now = Environment.TickCount64;
        if (now - _gameCheckedMs < 5000) return _gameRunning;
        _gameCheckedMs = now;
        var found = false;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (!found && IsGameName(p.ProcessName)) found = true;
            }
            catch
            {
                // 読めないプロセスは飛ばす
            }
            finally
            {
                p.Dispose();
            }
        }

        return _gameRunning = found;
    }

    private static bool IsGameName(string name) =>
        name.Replace(" ", "").Replace("_", "").Contains("TRAINCREW", StringComparison.OrdinalIgnoreCase);

    private static string WindowTitle(IntPtr hwnd)
    {
        var buf = new System.Text.StringBuilder(256);
        return GetWindowText(hwnd, buf, buf.Capacity) > 0 ? buf.ToString() : "";
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int count);
}
