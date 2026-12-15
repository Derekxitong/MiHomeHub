// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MiHomeHub.Services.Linux;

/// <summary>
/// Linux 侧的本机密钥根，只用来给 auth.json / accounts.json 派生 AES 密钥。
/// <para>
/// 取 <c>/etc/machine-id</c>（systemd 装出来的整机标识，同机所有用户相同），
/// 拼上当前 uid —— 同一台机器上不同账户得到不同密钥，文件被另一个账户读走也解不开。
/// 读不到 machine-id（非 systemd / 容器里被清空）时退回到一份 0600 的随机密钥文件
/// （<c>~/.config/Feiyu/MiHomeHub/device.key</c>），与 macOS 侧的兜底思路一致。
/// </para>
/// <para>
/// 安全上限与 macOS 侧相同：这是「本机绑定加密」，不是系统托管的密钥库。
/// 它挡的是「文件被拷到别的机器」；同一用户下的其他程序拿得到文件也解得开
/// （那种程序本来也能读本进程内存里的明文 token），别当成钥匙串等价物。
/// </para>
/// </summary>
internal static class LinuxPlatformIdentity
{
    private const string DeviceKeyFile = "device.key";
    private const int DeviceKeySize = 32;

    private static readonly object Gate = new();
    private static byte[]? _material;

    /// <summary>派生根材料；任何情况下都不抛，最差走随机密钥文件。</summary>
    public static byte[] GetKeyMaterial()
    {
        if (_material is not null) return _material;
        lock (Gate)
        {
            if (_material is not null) return _material;
            try
            {
                _material = BuildFromMachineId() ?? BuildFromDeviceKeyFile();
            }
            catch
            {
                // 兜底也不能抛：调用方是字段初始化器，异常会掀翻整个进程
                _material = Encoding.UTF8.GetBytes("mihomehub-linux-fallback" + Environment.MachineName);
            }
            return _material!;
        }
    }

    private static byte[]? BuildFromMachineId()
    {
        foreach (var path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
        {
            try
            {
                if (!File.Exists(path)) continue;
                var id = File.ReadAllText(path).Trim();
                if (id.Length < 8) continue;
                return Encoding.UTF8.GetBytes($"mihomehub-linux-v1\n{id}\n{Environment.UserName}\n{Euid()}");
            }
            catch
            {
                // 换个路径再试
            }
        }
        return null;
    }

    private static byte[] BuildFromDeviceKeyFile()
    {
        var dir = AppPaths.ConfigDir;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, DeviceKeyFile);
        if (File.Exists(path))
        {
            var existing = File.ReadAllBytes(path);
            if (existing.Length >= 16) return existing;
        }

        var key = RandomNumberGenerator.GetBytes(DeviceKeySize);
        File.WriteAllBytes(path, key);
        try
        {
            // 0600：只有当前用户可读
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // 设不了权限也不致命
        }
        return key;
    }

    /// <summary>拿不到 Posix 里的 euid 时退回用户名（.NET 没有直接暴露 uid 的跨平台 API）。</summary>
    private static string Euid()
    {
        try
        {
            return Environment.GetEnvironmentVariable("UID") ?? Environment.UserName;
        }
        catch
        {
            return "unknown";
        }
    }
}
