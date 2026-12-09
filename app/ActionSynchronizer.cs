using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace KZManager;

/// <summary>
/// 18. 多窗口操作同步器 (Action Synchronizer v2)。
/// 双通道同步：
///   1) Win32 低级鼠标/键盘钩子 (WH_MOUSE_LL / WH_KEYBOARD_LL) 捕获主控窗口的点击、滚轮、按键，
///      按相对坐标比例 + 随机微抖动/延迟通过 PostMessage 镜像到从属 Chrome 窗口；
///   2) CDP WebSocket 监听主窗口 Page.frameNavigated 导航事件并广播到从属窗口。
/// 支持实时暂停/恢复、动态排除与重新加入从属窗口。
/// </summary>
public static class ActionSynchronizer
{
    static CancellationTokenSource? _syncCts;
    static readonly ConcurrentDictionary<string, ClientWebSocket> _slaveSockets = new();
    static readonly ConcurrentDictionary<string, IntPtr> _slaveHwnds = new();
    static readonly ConcurrentDictionary<string, bool> _excludedSlaves = new();
    static ClientWebSocket? _masterSocket;
    static IntPtr _masterHwnd = IntPtr.Zero;

    static Thread? _hookThread;
    static uint _hookThreadId;
    static IntPtr _mouseHook = IntPtr.Zero;
    static IntPtr _keyHook = IntPtr.Zero;
    static LowLevelHookProc? _mouseProc;
    static LowLevelHookProc? _keyProc;

    public static bool IsRunning => _syncCts is not null && !_syncCts.IsCancellationRequested;
    public static string MasterInstance { get; private set; } = "";
    public static List<string> ActiveSlaves =>
        _slaveHwnds.Keys.Union(_slaveSockets.Keys)
            .Where(k => !_excludedSlaves.ContainsKey(k)).Distinct().ToList();
    public static bool IsPaused { get; set; } = false;
    public static bool RandomizeJitter { get; set; } = true;

    /// <summary>启动主从窗口同步（自动查找主/从 Chrome 窗口句柄与 CDP 端口）。</summary>
    public static async Task<(bool ok, string error)> StartSyncAsync(
        string masterName, int masterPort,
        Dictionary<string, int> slavePorts)
    {
        StopSync();

        MasterInstance = masterName;
        _syncCts = new CancellationTokenSource();
        var ct = _syncCts.Token;

        try
        {
            // 1. 解析主/从窗口的真实 HWND（按标题前缀 "[实例名] " 匹配 Chrome_WidgetWin_1）
            var hwnds = FindChromeWindowsByInstance();
            hwnds.TryGetValue(masterName, out _masterHwnd);

            foreach (var (slaveName, _) in slavePorts)
            {
                if (slaveName == masterName) continue;
                if (hwnds.TryGetValue(slaveName, out var sh) && sh != IntPtr.Zero)
                    _slaveHwnds[slaveName] = sh;
            }

            // 2. 尝试连接 CDP（导航同步通道，失败不阻断 Win32 键鼠同步）
            try
            {
                var masterWsUrl = await GetPageWsUrlAsync(masterPort);
                if (!string.IsNullOrEmpty(masterWsUrl))
                {
                    _masterSocket = new ClientWebSocket();
                    await _masterSocket.ConnectAsync(new Uri(masterWsUrl), ct);
                    await SendCdpAsync(_masterSocket, 1, "Page.enable", null, ct);
                    foreach (var (slaveName, port) in slavePorts)
                    {
                        if (slaveName == masterName) continue;
                        try
                        {
                            var wsUrl = await GetPageWsUrlAsync(port);
                            if (string.IsNullOrEmpty(wsUrl)) continue;
                            var ws = new ClientWebSocket();
                            await ws.ConnectAsync(new Uri(wsUrl), ct);
                            _slaveSockets[slaveName] = ws;
                        }
                        catch { }
                    }
                    if (_slaveSockets.Count > 0)
                        _ = Task.Run(() => MasterEventLoopAsync(_masterSocket, ct));
                }
            }
            catch { }

            if (_masterHwnd == IntPtr.Zero && _masterSocket is null)
            {
                StopSync();
                return (false, $"未找到正在运行的主控窗口「{masterName}」，请先启动该实例。");
            }
            if (_slaveHwnds.Count == 0 && _slaveSockets.Count == 0)
            {
                StopSync();
                return (false, "未能定位到任何已启动的从属窗口，请先启动要同步的从属实例。");
            }

            // 3. 启动 Win32 键鼠同步钩子线程
            if (_masterHwnd != IntPtr.Zero && _slaveHwnds.Count > 0)
                StartWin32Hooks();

            var modeDesc = (_slaveHwnds.Count > 0 ? $"键鼠窗口 {_slaveHwnds.Count} 个" : "") +
                           (_slaveHwnds.Count > 0 && _slaveSockets.Count > 0 ? " + " : "") +
                           (_slaveSockets.Count > 0 ? $"CDP导航 {_slaveSockets.Count} 个" : "");
            return (true, $"已启动同步: 主控 [{masterName}] -> {modeDesc}");
        }
        catch (Exception e)
        {
            StopSync();
            return (false, "同步启动失败: " + e.Message);
        }
    }

    /// <summary>停止同步并卸载钩子与 WebSocket。</summary>
    public static void StopSync()
    {
        try
        {
            _syncCts?.Cancel();
            StopWin32Hooks();
            _masterSocket?.Dispose();
            _masterSocket = null;
            _masterHwnd = IntPtr.Zero;
            foreach (var s in _slaveSockets.Values)
            {
                try { s.Dispose(); } catch { }
            }
            _slaveSockets.Clear();
            _slaveHwnds.Clear();
            _excludedSlaves.Clear();
            MasterInstance = "";
            IsPaused = false;
        }
        catch { }
    }

    /// <summary>排除或重新包含指定从属窗口。</summary>
    public static void ToggleExcludeSlave(string slaveName, bool exclude)
    {
        if (exclude) _excludedSlaves[slaveName] = true;
        else _excludedSlaves.TryRemove(slaveName, out _);
    }

    /// <summary>向所有激活的从属窗口广播 CDP 命令。</summary>
    public static async Task BroadcastCommandAsync(string method, object @params)
    {
        if (IsPaused || _slaveSockets.Count == 0) return;
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            id = 8888,
            method,
            @params
        }));

        var tasks = _slaveSockets
            .Where(kv => !_excludedSlaves.ContainsKey(kv.Key) && kv.Value.State == WebSocketState.Open)
            .Select(kv =>
            {
                try
                {
                    return kv.Value.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
                }
                catch
                {
                    return Task.CompletedTask;
                }
            });

        await Task.WhenAll(tasks);
    }

    // ---------------- Win32 鼠标/键盘低级钩子广播 ----------------

    static void StartWin32Hooks()
    {
        _hookThread = new Thread(() =>
        {
            _hookThreadId = GetCurrentThreadId();
            _mouseProc = MouseHookCallback;
            _keyProc = KeyHookCallback;
            using var curProc = Process.GetCurrentProcess();
            using var curMod = curProc.MainModule!;
            var hMod = GetModuleHandle(curMod.ModuleName);
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
            _keyHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyProc, hMod, 0);

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            if (_keyHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyHook); _keyHook = IntPtr.Zero; }
        })
        {
            IsBackground = true,
            Name = "KZ-SyncHook"
        };
        _hookThread.Start();
    }

    static void StopWin32Hooks()
    {
        if (_hookThreadId != 0)
        {
            PostThreadMessage(_hookThreadId, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
            _hookThreadId = 0;
        }
        _hookThread = null;
    }

    static IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !IsPaused && _masterHwnd != IntPtr.Zero)
        {
            int msg = wParam.ToInt32();
            if (msg is WM_LBUTTONDOWN or WM_LBUTTONUP or WM_RBUTTONDOWN or WM_RBUTTONUP or WM_MOUSEWHEEL)
            {
                if (GetForegroundWindow() == _masterHwnd && GetClientRect(_masterHwnd, out var mRect))
                {
                    var hs = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    var pt = hs.pt;
                    if (ScreenToClient(_masterHwnd, ref pt) && mRect.Right > 0 && mRect.Bottom > 0 &&
                        pt.X >= 0 && pt.Y >= 0 && pt.X <= mRect.Right && pt.Y <= mRect.Bottom)
                    {
                        double rx = (double)pt.X / mRect.Right;
                        double ry = (double)pt.Y / mRect.Bottom;
                        uint mouseData = hs.mouseData;
                        BroadcastMouseToSlaves(msg, rx, ry, mouseData);
                    }
                }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    static IntPtr KeyHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !IsPaused && _masterHwnd != IntPtr.Zero)
        {
            int msg = wParam.ToInt32();
            if (msg is WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP)
            {
                if (GetForegroundWindow() == _masterHwnd)
                {
                    var ks = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    int vk = (int)ks.vkCode;
                    BroadcastKeyToSlaves(msg, vk);
                }
            }
        }
        return CallNextHookEx(_keyHook, nCode, wParam, lParam);
    }

    static void BroadcastMouseToSlaves(int msg, double rx, double ry, uint mouseData)
    {
        foreach (var (name, hwnd) in _slaveHwnds)
        {
            if (_excludedSlaves.ContainsKey(name) || !IsWindow(hwnd)) continue;
            var targetHwnd = FindRenderWidgetHwnd(hwnd);
            if (!GetClientRect(targetHwnd, out var sRect) || sRect.Right <= 0 || sRect.Bottom <= 0)
                continue;

            int jitterX = RandomizeJitter ? Random.Shared.Next(-2, 3) : 0;
            int jitterY = RandomizeJitter ? Random.Shared.Next(-2, 3) : 0;
            int sx = Math.Clamp((int)(rx * sRect.Right) + jitterX, 1, sRect.Right - 1);
            int sy = Math.Clamp((int)(ry * sRect.Bottom) + jitterY, 1, sRect.Bottom - 1);
            IntPtr lParam = (IntPtr)((sy << 16) | (sx & 0xFFFF));
            IntPtr wParam = msg == WM_MOUSEWHEEL ? (IntPtr)(mouseData & 0xFFFF0000) : IntPtr.Zero;

            int delay = RandomizeJitter ? Random.Shared.Next(8, 36) : 0;
            if (delay > 0)
                _ = Task.Delay(delay).ContinueWith(_ => PostMessage(targetHwnd, (uint)msg, wParam, lParam));
            else
                PostMessage(targetHwnd, (uint)msg, wParam, lParam);
        }
    }

    static void BroadcastKeyToSlaves(int msg, int vk)
    {
        foreach (var (name, hwnd) in _slaveHwnds)
        {
            if (_excludedSlaves.ContainsKey(name) || !IsWindow(hwnd)) continue;
            var targetHwnd = FindRenderWidgetHwnd(hwnd);
            int delay = RandomizeJitter ? Random.Shared.Next(5, 25) : 0;
            if (delay > 0)
                _ = Task.Delay(delay).ContinueWith(_ => PostMessage(targetHwnd, (uint)msg, (IntPtr)vk, IntPtr.Zero));
            else
                PostMessage(targetHwnd, (uint)msg, (IntPtr)vk, IntPtr.Zero);
        }
    }

    static IntPtr FindRenderWidgetHwnd(IntPtr chromeTopHwnd)
    {
        var child = FindWindowEx(chromeTopHwnd, IntPtr.Zero, "Chrome_RenderWidgetHostHWND", null);
        return child != IntPtr.Zero ? child : chromeTopHwnd;
    }

    static Dictionary<string, IntPtr> FindChromeWindowsByInstance()
    {
        var map = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
        var names = Store.ListInstances();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var cls = new StringBuilder(64);
            GetClassName(hwnd, cls, cls.Capacity);
            if (cls.ToString() != "Chrome_WidgetWin_1") return true;

            var title = new StringBuilder(512);
            GetWindowText(hwnd, title, title.Capacity);
            var t = title.ToString();
            if (t.StartsWith("["))
            {
                int end = t.IndexOf(']');
                if (end > 1)
                {
                    var inst = t.Substring(1, end - 1);
                    if (names.Contains(inst, StringComparer.OrdinalIgnoreCase) && !map.ContainsKey(inst))
                        map[inst] = hwnd;
                }
            }
            return true;
        }, IntPtr.Zero);
        return map;
    }

    // ---------------- CDP 导航同步 ----------------

    static async Task MasterEventLoopAsync(ClientWebSocket master, CancellationToken ct)
    {
        var buf = new byte[65536];
        while (!ct.IsCancellationRequested && master.State == WebSocketState.Open)
        {
            try
            {
                var ms = new MemoryStream();
                while (true)
                {
                    var r = await master.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                    ms.Write(buf, 0, r.Count);
                    if (r.EndOfMessage) break;
                }
                var text = Encoding.UTF8.GetString(ms.ToArray());
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;

                if (root.TryGetProperty("method", out var methProp))
                {
                    var method = methProp.GetString() ?? "";
                    if (method == "Page.frameNavigated" && root.TryGetProperty("params", out var pObj))
                    {
                        if (pObj.TryGetProperty("frame", out var fr) &&
                            !fr.TryGetProperty("parentId", out _) &&
                            fr.TryGetProperty("url", out var u))
                        {
                            var url = u.GetString() ?? "";
                            if (!string.IsNullOrEmpty(url) && !url.StartsWith("chrome://"))
                                await BroadcastCommandAsync("Page.navigate", new { url });
                        }
                    }
                }
            }
            catch
            {
                break;
            }
        }
    }

    static async Task<string?> GetPageWsUrlAsync(int port)
    {
        using var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        var json = await hc.GetStringAsync($"http://127.0.0.1:{port}/json/list");
        using var doc = JsonDocument.Parse(json);
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.TryGetProperty("type", out var ty) && ty.GetString() == "page" &&
                el.TryGetProperty("webSocketDebuggerUrl", out var wsProp))
                return wsProp.GetString();
        }
        return null;
    }

    static async Task SendCdpAsync(ClientWebSocket ws, int id, string method, object? @params, CancellationToken ct)
    {
        var req = JsonSerializer.Serialize(new { id, method, @params });
        var bytes = Encoding.UTF8.GetBytes(req);
        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    // ---------------- Win32 P/Invoke ----------------

    const int WH_MOUSE_LL = 14;
    const int WH_KEYBOARD_LL = 13;
    const int WM_QUIT = 0x0012;
    const int WM_KEYDOWN = 0x0100;
    const int WM_KEYUP = 0x0101;
    const int WM_SYSKEYDOWN = 0x0104;
    const int WM_SYSKEYUP = 0x0105;
    const int WM_LBUTTONDOWN = 0x0201;
    const int WM_LBUTTONUP = 0x0202;
    const int WM_RBUTTONDOWN = 0x0204;
    const int WM_RBUTTONUP = 0x0205;
    const int WM_MOUSEWHEEL = 0x020A;

    delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public UIntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Auto)] static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint idThread, uint Msg, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string? className, string? windowTitle);
}
