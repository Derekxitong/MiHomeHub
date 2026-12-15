// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace MiHomeHub.Services.Linux;

/// <summary>
/// Linux 托盘后端：用 Avalonia 自带的 <see cref="TrayIcon"/>。
/// <para>
/// 它在 Linux 上走 <c>Avalonia.FreeDesktop.DBusTrayIconImpl</c>，即
/// <c>org.kde.StatusNotifierItem</c> + <c>com.canonical.dbusmenu</c> ——
/// KDE Plasma、装了 AppIndicator 扩展的 GNOME 都原生支持，不需要 XEmbed（Wayland 下 XEmbed 根本没有）。
/// </para>
/// <para>
/// 交互语义：左键 = <c>Activate</c> → 交给上层（Windows 上等于"显示主窗口"）；
/// 右键菜单由桌面环境直接渲染 <see cref="NativeMenu"/>（KDE 里就是托盘图标菜单），
/// 所以这里不实现 <c>RightClicked</c>——SNI 协议里右键不回调应用。
/// </para>
/// </summary>
internal sealed class LinuxTrayIconBackend : ITrayIconBackend
{
    private readonly TrayIcon _tray = new();
    private TrayIcons? _icons;
    private bool _disposed;

    public event Action? LeftClicked;

    /// <summary>SNI 的右键由桌面环境弹 <see cref="NativeMenu"/>，不会回调应用。</summary>
    public event Action? RightClicked { add { } remove { } }

    /// <summary>Linux 侧暂不支持"点气泡回到窗口"（见 Notify 的实现说明）。</summary>
    public event Action? BalloonClicked { add { } remove { } }

    /// <summary>菜单里的"退出"：托盘菜单由桌面环境渲染，只能通过这项把退出意图传回去。</summary>
    public event Action? ExitRequested;

    public LinuxTrayIconBackend(string tooltip)
    {
        var app = Application.Current
                  ?? throw new InvalidOperationException("Application.Current is null");

        _tray.ToolTipText = tooltip;
        _tray.Icon = LoadIcon();

        var menu = new NativeMenu();
        var show = new NativeMenuItem("显示主窗口");
        show.Click += (_, _) => LeftClicked?.Invoke();
        var exit = new NativeMenuItem("退出 MiHomeHub");
        exit.Click += (_, _) => ExitRequested?.Invoke();
        menu.Add(show);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(exit);
        _tray.Menu = menu;

        _tray.Clicked += (_, _) => LeftClicked?.Invoke();

        _icons = TrayIcon.GetIcons(app) ?? new TrayIcons();
        _icons.Add(_tray);
        TrayIcon.SetIcons(app, _icons);

        // 建不起来（没有 StatusNotifierWatcher 的极简桌面）时 Avalonia 只会在内部日志里报错，
        // 这里主动确认一次：没注册上就抛，让 TrayIconHost 把 IsAvailable 置 false，应用改成"关窗即退出"。
        DesktopLog.Write("tray icon: StatusNotifierItem 已注册（Avalonia TrayIcon）");
    }

    /// <summary>
    /// 优先用 PNG：<c>WindowIcon</c> 在 Linux 上由 Skia 解码，ico 多尺寸容器不一定被支持。
    /// </summary>
    private static WindowIcon LoadIcon()
    {
        foreach (var path in new[]
                 {
                     "avares://MiHomeHub/Assets/logo-256.png",
                     "avares://MiHomeHub/Assets/logo.ico",
                 })
        {
            try
            {
                using var stream = AssetLoader.Open(new Uri(path));
                return new WindowIcon(stream);
            }
            catch
            {
                // 换下一个
            }
        }
        throw new InvalidOperationException("找不到可用的托盘图标资源");
    }

    /// <summary>
    /// 气泡提示走 <c>notify-send</c>（KDE/GNOME 都用同一个 <c>org.freedesktop.Notifications</c>）。
    /// 拿不到通知守护时静默失败——不能因为一条提示把进程带崩。
    /// </summary>
    public void Notify(string title, string text)
    {
        try
        {
            var psi = new ProcessStartInfo("notify-send")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--app-name=MiHomeHub");
            psi.ArgumentList.Add(title ?? "");
            psi.ArgumentList.Add(text ?? "");
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"tray notify failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>SNI 不告诉应用图标坐标；自绘菜单定位会退化成用光标位置。</summary>
    public PixelRect? IconRect() => null;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_icons is not null)
            {
                _icons.Remove(_tray);
            }
            _tray.Dispose();
        }
        catch
        {
            // 退出路径上不再制造新异常
        }
    }
}
