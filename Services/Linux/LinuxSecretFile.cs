// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Security.Cryptography;
using System.Text;

namespace MiHomeHub.Services.Linux;

/// <summary>
/// Linux 侧凭证保护：AES-256-GCM 自包含加密串，密钥由 <see cref="LinuxPlatformIdentity"/> 的本机材料派生。
/// <para>
/// 与 macOS 侧（<c>MacSecretFile</c>）同构，刻意不走 Secret Service / kwallet：
/// 那类系统钥匙库依赖桌面 keyring 守护在跑，同一台机器上还可能有多套实现（gnome-keyring / kwallet / 纯 headless 无），
/// 一旦不可用就是「每次启动重新扫码」或者调用卡在 D-Bus 上——
/// 与 macOS 放弃钥匙串的理由完全一样。这里用自包含密文，零外部依赖、行为可预测。
/// </para>
/// <para>
/// 格式：<c>mhhenc1:</c> + base64( salt[16] | nonce[12] | ciphertext | tag[16] )。
/// 前缀与 macOS 侧保持一致，将来换算法改前缀即可。
/// </para>
/// </summary>
internal static class LinuxSecretFile
{
    /// <summary>密文标记前缀（与 macOS 侧同格式）。</summary>
    public const string Prefix = "mhhenc1:";

    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;

    /// <summary>HKDF 的 info：把密钥绑定到「这个应用的这份 auth.json」，换用途就是另一把钥匙。</summary>
    private static readonly byte[] Info = Encoding.UTF8.GetBytes("MiHomeHub/auth.json/v1");

    /// <summary>内容是不是本格式的密文。</summary>
    public static bool IsEncrypted(string text)
        => !string.IsNullOrEmpty(text) && text.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>加密；失败返回 null（调用方按「不落盘」处理，绝不回退明文）。</summary>
    public static string? TryProtect(string plain)
    {
        if (plain is null) return null;
        try
        {
            var salt = RandomNumberGenerator.GetBytes(SaltSize);
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var key = DeriveKey(salt);
            var body = Encoding.UTF8.GetBytes(plain);
            var cipher = new byte[body.Length];
            var tag = new byte[TagSize];

            using (var aes = new AesGcm(key, TagSize))
                aes.Encrypt(nonce, body, cipher, tag);

            var blob = new byte[SaltSize + NonceSize + cipher.Length + TagSize];
            Buffer.BlockCopy(salt, 0, blob, 0, SaltSize);
            Buffer.BlockCopy(nonce, 0, blob, SaltSize, NonceSize);
            Buffer.BlockCopy(cipher, 0, blob, SaltSize + NonceSize, cipher.Length);
            Buffer.BlockCopy(tag, 0, blob, SaltSize + NonceSize + cipher.Length, TagSize);

            return Prefix + Convert.ToBase64String(blob);
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[auth] 本机加密失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>解密；换机 / 文件损坏一律返回 null，由调用方按「未登录」处理。</summary>
    public static string? TryUnprotect(string text)
    {
        if (!IsEncrypted(text)) return null;
        try
        {
            var blob = Convert.FromBase64String(text[Prefix.Length..]);
            if (blob.Length < SaltSize + NonceSize + TagSize) return null;

            var salt = blob[..SaltSize];
            var nonce = blob[SaltSize..(SaltSize + NonceSize)];
            var cipherLength = blob.Length - SaltSize - NonceSize - TagSize;
            var cipher = blob[(SaltSize + NonceSize)..(SaltSize + NonceSize + cipherLength)];
            var tag = blob[(SaltSize + NonceSize + cipherLength)..];

            var key = DeriveKey(salt);
            var plain = new byte[cipher.Length];
            using (var aes = new AesGcm(key, TagSize))
                aes.Decrypt(nonce, cipher, tag, plain);

            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex)
        {
            // GCM 校验失败 / 换了本机：都属于「解不开」，日志留一条，界面按未登录走。
            DesktopLog.Write($"[auth] 本机密文解密失败：{ex.Message}");
            return null;
        }
    }

    private static byte[] DeriveKey(byte[] salt)
        => HKDF.DeriveKey(HashAlgorithmName.SHA256, LinuxPlatformIdentity.GetKeyMaterial(), KeySize, salt, Info);
}
