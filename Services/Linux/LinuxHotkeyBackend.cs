// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MiHomeHub.Models;
using Tmds.DBus.Protocol;

namespace MiHomeHub.Services.Linux;

/// <summary>
/// Linux 全局快捷键：走 KDE 的 <c>KGlobalAccel</c>（D-Bus），不是 portal 也不是 XGrabKey。
/// <para>
/// 为什么不走 <c>org.freedesktop.portal.GlobalShortcuts</c>：xdg-desktop-portal 1.22 要求调用者有
/// app id（由 .desktop 启动才有），从终端/开发环境启动一律 <c>NotAllowed: An app id is required</c>，
/// 行为依赖启动方式，没法调。
/// </para>
/// <para>
/// 为什么不用 <c>XGrabKey</c>：应用跑在 XWayland 上，键盘事件先由 Wayland 合成器分发，
/// XWayland 侧的抓取只在 X 窗口有焦点时有效 → 抓不到真正的全局热键。
/// </para>
/// <para>
/// KGlobalAccel 的语义：先在 <c>/kglobalaccel</c> 上 <c>doRegister(actionId)</c> 声明动作、
/// <c>setShortcut(actionId, keys, flags)</c> 写入默认键，然后桌面环境按键时广播
/// <c>/component/&lt;component&gt;</c> 上的 <c>globalShortcutPressed(component, shortcut, timestamp)</c>。
/// <b>component 必须由一个常驻进程持有</b>（注册连接不能断），否则 KGlobalAccel 认为这个组件无人处理，
/// 按键不会派发——这就是为什么纯用 gdbus 注册后按键没反应。
/// </para>
/// <para>
/// 代价：这是 KDE 专属实现（GNOME 需要另做 portal + app id）。快捷键会出现在
/// 「系统设置 → 快捷键 → MiHomeHub」里，用户可以自己改键。
/// </para>
/// </summary>
internal sealed class LinuxHotkeyBackend : IHotkeyBackend
{
    private const string ComponentUnique = "mihomehub";
    private const string ComponentFriendly = "MiHomeHub";
    private const string Service = "org.kde.kglobalaccel";
    private const string RootPath = "/kglobalaccel";
    private const string RootInterface = "org.kde.KGlobalAccel";
    private const string ComponentPath = "/component/" + ComponentUnique;
    private const string ComponentInterface = "org.kde.kglobalaccel.Component";

    // KGlobalAccel::SetShortcutFlags
    private const uint FlagSetPresent = 1;
    private const uint FlagNoAutoloading = 2;
    private const uint FlagIsDefault = 4;

    // Qt 修饰键位（见 qnamespace.h）
    private const uint QtShift = 0x02000000;
    private const uint QtControl = 0x04000000;
    private const uint QtAlt = 0x08000000;
    private const uint QtMeta = 0x10000000;

    private readonly object _gate = new();
    private readonly List<HotkeyBinding> _bindings = new();
    private Connection? _connection;
    private IDisposable? _match;
    private bool _registered;
    private volatile bool _installing;
    private bool _enabled;

    public event Action<HotkeyBinding>? Triggered;
    public event Action<HotkeyCombo>? Captured;

    /// <summary>录制在窗口内完成（Avalonia 的 KeyDown），没有"全局录制"这回事。</summary>
    public event Action<HotkeyModifier>? CaptureProgress { add { } remove { } }

    public event Action? CaptureCancelled { add { } remove { } }

    public bool Available => _connection is not null;

    public string? LastRegistrationError { get; private set; }

    public bool Capturing => false;

    public void Initialize(bool enabled, IEnumerable<HotkeyBinding> bindings)
    {
        lock (_gate)
        {
            _enabled = enabled;
            _bindings.Clear();
            _bindings.AddRange(bindings ?? Enumerable.Empty<HotkeyBinding>());
        }
        TryInstall();
    }

    public void InstallHook() => TryInstall();

    public void SetBindings(bool enabled, IEnumerable<HotkeyBinding> bindings)
    {
        lock (_gate)
        {
            _enabled = enabled;
            _bindings.Clear();
            _bindings.AddRange(bindings ?? Enumerable.Empty<HotkeyBinding>());
        }
        ApplyAllInBackground();
    }

    public void SetEnabled(bool enabled)
    {
        lock (_gate) _enabled = enabled;
        ApplyAllInBackground();
    }

    public void BeginCapture() { }

    public void EndCapture() { }

    /// <summary>录制不需要全局钩子：窗口内按键捕获就够。</summary>
    public bool EnsureCaptureReady() => true;

    // ===== 内部 =====

    private void TryInstall()
    {
        if (_connection is not null || _installing) return;
        _installing = true;
        // 必须在后台线程初始化：调用点在 UI 线程（App.OnFrameworkInitializationCompleted），
        // 而 AddMatchAsync 会捕获 SynchronizationContext —— 在 UI 线程 GetResult() 会直接死锁，
        // 表现就是「进程活着但没有窗口」。
        _ = Task.Run(async () =>
        {
        try
        {
            var address = Address.Session;
            DesktopLog.Write($"[hotkey/linux] address={(address ?? "(null)")}");
            var connection = new Connection(address!);
            await connection.ConnectAsync();
            DesktopLog.Write($"[hotkey/linux] connected unique={connection.UniqueName ?? "(null)"}");
            DesktopLog.Write($"[hotkey/linux] probe#1 {await ProbeAsync(connection)}");

            // 订阅 /component/<component> 上的 globalShortcutPressed(component, shortcut, timestamp)
            var rule = new MatchRule
            {
                Type = MessageType.Signal,
                Interface = ComponentInterface,
                Member = "globalShortcutPressed",
                Path = ComponentPath,
            };
            _match = await connection.AddMatchAsync(
                rule,
                static (Message message, object? _) =>
                {
                    var reader = message.GetBodyReader();
                    _ = reader.ReadString();          // component unique，固定是 mihomehub
                    return reader.ReadString();       // action unique
                },
                (exception, shortcut, _, _) =>
                {
                    if (exception is not null) return;
                    OnPressed(shortcut);
                },
                null,
                null,
                emitOnCapturedContext: false,
                subscribe: true);

            DesktopLog.Write($"[hotkey/linux] probe#2 {await ProbeAsync(connection)}");

            _connection = connection;
            _registered = true;
            await ApplyAllAsync();
        }
        catch (Exception ex)
        {
            LastRegistrationError = $"连接 KGlobalAccel 失败：{ex.Message}";
            DesktopLog.Write($"[hotkey/linux] {LastRegistrationError}");
            _connection = null;
        }
        finally
        {
            _installing = false;
        }
        });
    }

    /// <summary>探针：对 bus 自身做一次无害调用，判断连接此刻是否还能用。</summary>
    private static async Task<string> ProbeAsync(Connection connection)
    {
        MessageBuffer message;
        {
            var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetId", null);
            message = writer.CreateMessage();
        }
        try
        {
            await connection.CallMethodAsync(message);
            return "ok";
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    private void ApplyAllInBackground()
        => _ = Task.Run(async () =>
        {
            try { await ApplyAllAsync(); }
            catch (Exception ex) { DesktopLog.Write($"[hotkey/linux] 注册失败：{ex.Message}"); }
        });

    /// <summary>
    /// 串行注册。**不能并发发**：多个线程同时 GetMessageWriter + CallMethodAsync 时
    /// KGlobalAccel 会把连接关掉（实测 Connection closed by peer），串行循环就正常。
    /// </summary>
    private async Task ApplyAllAsync()
    {
        if (_connection is null) return;
        List<HotkeyBinding> snapshot;
        bool enabled;
        lock (_gate)
        {
            snapshot = _bindings.ToList();
            enabled = _enabled;
        }

        foreach (var binding in snapshot)
        {
            var actionId = ActionId(binding);
            if (!enabled || !binding.Enabled || binding.VirtualKey <= 0)
            {
                await SendUnRegisterAsync(actionId);
                continue;
            }

            var qtKey = ToQtKey((HotkeyModifier)binding.Modifiers, binding.VirtualKey);
            if (qtKey == 0)
            {
                LastRegistrationError = $"快捷键 {HotkeyKeyMap.Describe((HotkeyModifier)binding.Modifiers, binding.VirtualKey)} 在这台机器上没有对应键码";
                continue;
            }

            // 先声明动作（幂等），再写默认键；IsDefault 让用户能在系统设置里看到并改
            await SendDoRegisterAsync(actionId);
            await SendSetShortcutAsync(actionId, qtKey);
        }
    }

    private void OnPressed(string shortcutUnique)
    {
        HotkeyBinding? binding;
        lock (_gate)
        {
            if (!_enabled) return;
            binding = _bindings.FirstOrDefault(b => b.Id == shortcutUnique && b.Enabled);
        }
        if (binding is null) return;
        // handler 在 D-Bus 线程上触发，回调必须回到 UI 线程（接口约定）
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Triggered?.Invoke(binding));
    }

    private static string[] ActionId(HotkeyBinding binding)
        => new[]
        {
            ComponentUnique,
            binding.Id,
            ComponentFriendly,
            string.IsNullOrWhiteSpace(binding.Title)
                ? HotkeyKeyMap.Describe((HotkeyModifier)binding.Modifiers, binding.VirtualKey)
                : binding.Title!,
        };

    // 注意：**不能**把「写 body」放进 Action<MessageWriter> 里传给别的函数。
    // MessageWriter 是 ref struct，经委托参数传入时写入会落在副本上，
    // 结果 header 声明了 "as" 但 body 是空的 —— D-Bus 守护直接关掉连接
    // （DisconnectedException: Connection closed by peer，用独立程序对比验证过）。
    // 所以每个调用都内联构造消息。

    private async Task SendDoRegisterAsync(string[] actionId)
    {
        var connection = _connection;
        if (connection is null) return;
        MessageBuffer message;
        {
            var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(Service, RootPath, RootInterface, "doRegister", "as");
            writer.WriteArray(actionId);
            message = writer.CreateMessage();
        }
        await CallAsync("doRegister", message);
    }

    private async Task SendUnRegisterAsync(string[] actionId)
    {
        var connection = _connection;
        if (connection is null) return;
        MessageBuffer message;
        {
            var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(Service, RootPath, RootInterface, "unRegister", "as");
            writer.WriteArray(actionId);
            message = writer.CreateMessage();
        }
        await CallAsync("unRegister", message);
    }

    private async Task SendSetShortcutAsync(string[] actionId, int qtKey)
    {
        var connection = _connection;
        if (connection is null) return;
        MessageBuffer message;
        {
            var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(Service, RootPath, RootInterface, "setShortcut", "asaiu");
            writer.WriteArray(actionId);
            writer.WriteArray(new[] { qtKey });
            // flags 必须是 **SetPresent|IsDefault**。实测（gdbus 逐个试 flags）：0/2/3 全部返回旧键、
            // 键不变，只有带 IsDefault(4) 的 4/5/6 才会真正写入新键并返回新值。
            // 别被"IsDefault = 只在没有用户键时生效"的说法骗到——它才是真正设置键位的那一位。
            writer.WriteUInt32(FlagSetPresent | FlagIsDefault);
            message = writer.CreateMessage();
        }
        await CallAsync("setShortcut", message);
    }

    private async Task CallAsync(string member, MessageBuffer message)
    {
        var connection = _connection;
        if (connection is null) return;
        try
        {
            await connection.CallMethodAsync(message);
            DesktopLog.Write($"[hotkey/linux] {member} ok");
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[hotkey/linux] {member} 失败: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ===== 键码转换：Win32 VK → Qt::Key =====

    private static int ToQtKey(HotkeyModifier modifiers, int virtualKey)
    {
        // ⚠️ Ctrl+Alt+F1..F12 是内核的虚拟终端切换（KWin 会转成 logind 的 VT_ACTIVATE）。
        // 注册这类组合不会报错，但用户一按屏幕就切到虚拟终端（黑屏），必须拒绝。
        if ((modifiers & (HotkeyModifier.Ctrl | HotkeyModifier.Alt)) == (HotkeyModifier.Ctrl | HotkeyModifier.Alt)
            && virtualKey is >= 0x70 and <= 0x7B)
        {
            return 0;
        }

        uint value = 0;
        if ((modifiers & HotkeyModifier.Ctrl) != 0) value |= QtControl;
        if ((modifiers & HotkeyModifier.Alt) != 0) value |= QtAlt;
        if ((modifiers & HotkeyModifier.Shift) != 0) value |= QtShift;
        if ((modifiers & HotkeyModifier.Win) != 0) value |= QtMeta;

        var key = VkToQtKey(virtualKey);
        if (key == 0) return 0;
        return (int)(value | (uint)key);
    }

    private static int VkToQtKey(int vk)
    {
        // 字母/数字：Qt 的 Key_A..Key_Z、Key_0..Key_9 与 ASCII 一致
        if (vk is >= 0x30 and <= 0x39) return vk;
        if (vk is >= 0x41 and <= 0x5A) return vk;
        // F1..F24
        if (vk is >= 0x70 and <= 0x87) return 0x01000030 + (vk - 0x70);
        return vk switch
        {
            0x20 => 0x20,           // Space
            0x09 => 0x01000001,     // Tab
            0x0D => 0x01000004,     // Return
            0x1B => 0x01000000,     // Escape
            0x08 => 0x01000003,     // Backspace
            0x2D => 0x01000006,     // Insert
            0x2E => 0x01000007,     // Delete
            0x21 => 0x01000016,     // PageUp
            0x22 => 0x01000017,     // PageDown
            0x24 => 0x01000010,     // Home
            0x23 => 0x01000011,     // End
            0x25 => 0x01000012,     // Left
            0x26 => 0x01000013,     // Up
            0x27 => 0x01000014,     // Right
            0x28 => 0x01000015,     // Down
            _ => 0,
        };
    }
}
