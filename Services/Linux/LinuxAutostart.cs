// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace MiHomeHub.Services.Linux;

/// <summary>
/// Linux 开机自启 = 当前用户的 <c>~/.config/autostart/mihomehub-native.desktop</c>
/// （XDG Autostart 规范，KDE / GNOME / Xfce 都认）。
/// <para>
/// 和 macOS 的 LaunchAgent 一样，这里只负责"写文件 / 删文件 / 判断在不在"，
/// 抛出的异常都收进 <see cref="LastError"/>——这条路径在启动期会被调用，不能带崩进程。
/// </para>
/// </summary>
internal static class LinuxAutostart
{
    private const string FileName = "mihomehub-native.desktop";

    public static string? LastError { get; private set; }

    public static string FilePath
    {
        get
        {
            var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrWhiteSpace(configHome))
            {
                var home = Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile,
                    Environment.SpecialFolderOption.DoNotVerify);
                configHome = Path.Combine(home, ".config");
            }
            return Path.Combine(configHome, "autostart", FileName);
        }
    }

    /// <summary>文件在且没有 <c>Hidden=true</c> 才算启用（用户可能在桌面环境的自启管理器里关掉它）。</summary>
    public static bool IsEnabled()
    {
        try
        {
            if (!File.Exists(FilePath)) return false;
            foreach (var line in File.ReadAllLines(FilePath))
            {
                var trimmed = line.Trim();
                if (trimmed.Equals("Hidden=true", StringComparison.OrdinalIgnoreCase)) return false;
                if (trimmed.Equals("X-GNOME-Autostart-enabled=false", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    public static bool Apply(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
                LastError = null;
                return true;
            }

            var exec = ExecLine();
            if (exec is null)
            {
                LastError = "取不到可执行文件路径";
                return false;
            }

            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var sb = new StringBuilder();
            sb.AppendLine("[Desktop Entry]");
            sb.AppendLine("Type=Application");
            sb.AppendLine("Name=MiHomeHub");
            sb.AppendLine("Name[zh_CN]=米家控制中心");
            sb.AppendLine("Comment=MiHomeHub 开机自启（常驻托盘）");
            sb.AppendLine($"Exec={exec}");
            sb.AppendLine("Terminal=false");
            sb.AppendLine("X-GNOME-Autostart-enabled=true");
            sb.AppendLine("NoDisplay=false");
            File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));

            LastError = null;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    /// <summary>启动时对齐：路径变了（换构建目录 / 换 dotnet）就重写一次。</summary>
    public static void Sync(bool enabled)
    {
        if (enabled)
        {
            if (!IsEnabled() || !File.Exists(FilePath) || !ContainsCurrentExec()) Apply(true);
        }
        else if (File.Exists(FilePath))
        {
            Apply(false);
        }
    }

    private static bool ContainsCurrentExec()
    {
        try
        {
            var exec = ExecLine();
            if (exec is null) return false;
            foreach (var line in File.ReadAllLines(FilePath))
            {
                if (line.StartsWith("Exec=", StringComparison.Ordinal) &&
                    line.Substring(5).Trim().Equals(exec, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 自启命令行：开发构建是 <c>dotnet /path/MiHomeHub.dll --autostart</c>，
    /// 将来发布成 self-contained 时就是自身可执行文件加参数。
    /// </summary>
    private static string? ExecLine()
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return null;

        var dll = Assembly.GetEntryAssembly()?.Location;
        var isDotnetHost = Path.GetFileNameWithoutExtension(exe)
            .Equals("dotnet", StringComparison.OrdinalIgnoreCase);

        return isDotnetHost && !string.IsNullOrEmpty(dll)
            ? $"{Quote(exe)} {Quote(dll!)} --autostart"
            : $"{Quote(exe)} --autostart";
    }

    private static string Quote(string value)
        => value.Contains(' ') ? $"\"{value}\"" : value;
}
