// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MiHomeHub.Models;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Services;

/// <summary>
/// 给 KDE plasmoid（桌面卡片）用的本机 HTTP 接口。
/// <para>
/// 为什么要有它：Windows 版把卡片窗口嵌进壁纸层（WorkerW），KDE 没有这套东西，
/// 对应物是 Plasma applet。applet 是 QML，拿不到应用内存里的设备状态，所以由应用
/// 暴露一个**只监听回环地址**的小接口：
/// </para>
/// <list type="bullet">
///   <item><c>GET /state</c> —— 全部设备的精简状态（plasmoid 用它在配置界面里挑设备）</item>
///   <item><c>GET /state?did=xxx</c> —— 单台设备</item>
///   <item><c>POST /device/{did}/toggle</c> —— 切换开关（和设备卡片上的按钮同一条命令）</item>
/// </list>
/// <para>
/// 安全取舍：只绑 <c>127.0.0.1</c>，不监听局域网；不带任何鉴权——同机同用户的进程本来
/// 就能读应用的配置文件，加 token 只是自我安慰。真要跨机就用反向代理加认证。
/// </para>
/// </summary>
public static class LocalApi
{
    public const int Port = 8787;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static HttpListener? _listener;
    private static CancellationTokenSource? _cts;
    private static Task? _loop;

    public static bool IsRunning => _listener?.IsListening == true;

    /// <summary>
    /// 启动接口。<paramref name="vmAccessor"/> 在 UI 线程外被调用，内部自己切 UI 线程读数据。
    /// 端口被占用（多半是上一个实例没退干净）时静默失败——桌面卡片是加分项，不能因此影响主程序。
    /// </summary>
    public static void Start(Func<MainViewModel?> vmAccessor)
    {
        if (_listener is not null) return;
        try
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            listener.Start();
            _listener = listener;
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => LoopAsync(listener, vmAccessor, _cts.Token));
            DesktopLog.Write($"[local-api] 已监听 http://127.0.0.1:{Port}/");
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[local-api] 启动失败（不影响主程序）：{ex.GetType().Name}: {ex.Message}");
            _listener = null;
        }
    }

    public static void Stop()
    {
        try
        {
            _cts?.Cancel();
            _listener?.Stop();
            _listener?.Close();
        }
        catch
        {
            // 退出路径上不再制造新异常
        }
        finally
        {
            _listener = null;
            _cts = null;
            _loop = null;
        }
    }

    private static async Task LoopAsync(HttpListener listener, Func<MainViewModel?> vmAccessor, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch
            {
                break; // listener 被 Stop
            }
            _ = Task.Run(() => HandleSafelyAsync(context, vmAccessor), CancellationToken.None);
        }
    }

    private static async Task HandleSafelyAsync(HttpListenerContext context, Func<MainViewModel?> vmAccessor)
    {
        try
        {
            await HandleAsync(context, vmAccessor);
        }
        catch (Exception ex)
        {
            DesktopLog.Write($"[local-api] 处理请求失败：{ex.GetType().Name}: {ex.Message}");
            try { await WriteAsync(context.Response, 500, "{\"error\":\"internal\"}"); }
            catch { /* 连错误都写不出去就算了 */ }
        }
        finally
        {
            try { context.Response.Close(); } catch { }
        }
    }

    private static async Task HandleAsync(HttpListenerContext context, Func<MainViewModel?> vmAccessor)
    {
        var request = context.Request;
        var response = context.Response;
        var path = request.Url?.AbsolutePath ?? "/";

        if (request.HttpMethod == "GET" && path == "/state")
        {
            var did = request.QueryString["did"];
            var json = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = vmAccessor();
                if (vm is null) return "[]";
                IEnumerable<MijiaDevice> source = string.IsNullOrEmpty(did)
                    ? vm.Devices
                    // 单台设备也返回数组：plasmoid 那边解析逻辑只有一条，少一个分支。
                    : vm.Devices.Where(d => string.Equals(d.Did, did, StringComparison.Ordinal));
                var list = source.Select(ToDto).ToList();
                return JsonSerializer.Serialize(list, JsonOptions);
            });
            await WriteAsync(response, 200, json);
            return;
        }

        // ── 空调面板 ──
        if (request.HttpMethod == "GET" && path == "/ac")
        {
            var json = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = vmAccessor();
                var ac = vm?.DesktopAc;
                if (vm is null || ac is null) return "null";
                return JsonSerializer.Serialize(new
                {
                    did = ac.Did,
                    name = ac.Name,
                    isOnline = ac.IsOnline,
                    isOn = ac.IsOn,
                    mode = ac.AcMode,
                    targetTemp = ac.AcTargetTemp,
                    tempMin = ac.AcSchema?.TempMin ?? 16,
                    tempMax = ac.AcSchema?.TempMax ?? 30,
                    tempStep = ac.AcSchema?.TempStep ?? 1,
                }, JsonOptions);
            });
            await WriteAsync(response, 200, json);
            return;
        }

        if (request.HttpMethod == "POST" && path.StartsWith("/ac/", StringComparison.Ordinal))
        {
            var action = path.Substring("/ac/".Length);
            var ok = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = vmAccessor();
                if (vm?.DesktopAc is null) return false;
                var raw = request.QueryString["value"];
                switch (action)
                {
                    case "power":
                        vm.DesktopAcTogglePowerCommand.Execute(null);
                        return true;
                    case "temp" when double.TryParse(raw, out var temp):
                        vm.DesktopAcSetTempCommand.Execute(temp);
                        return true;
                    case "mode" when int.TryParse(raw, out var mode):
                        vm.DesktopAcSetModeCommand.Execute(mode);
                        return true;
                    case "fan" when int.TryParse(raw, out var fan):
                        vm.DesktopAcSetFanCommand.Execute(fan);
                        return true;
                    default:
                        return false;
                }
            });
            await WriteAsync(response, ok ? 200 : 400,
                ok ? "{\"ok\":true,\"pending\":true}" : "{\"error\":\"bad request or no ac\"}");
            return;
        }

        // ── 场景面板 ──
        if (request.HttpMethod == "GET" && path == "/scenes")
        {
            var json = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = vmAccessor();
                if (vm is null) return "[]";
                var list = vm.SceneItems
                    .Where(s => !s.IsAutomation)
                    .Select(s => new { id = s.Scene.SceneId, name = s.Name })
                    .ToList();
                return JsonSerializer.Serialize(list, JsonOptions);
            });
            await WriteAsync(response, 200, json);
            return;
        }

        if (request.HttpMethod == "POST" && path.StartsWith("/scene/", StringComparison.Ordinal) &&
            path.EndsWith("/run", StringComparison.Ordinal))
        {
            var sceneId = path.Substring("/scene/".Length, path.Length - "/scene/".Length - "/run".Length);
            var ok = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = vmAccessor();
                var item = vm?.SceneItems.FirstOrDefault(s => string.Equals(s.Scene.SceneId, sceneId, StringComparison.Ordinal));
                if (vm is null || item is null) return false;
                vm.RunSceneCommand.Execute(item);
                return true;
            });
            await WriteAsync(response, ok ? 200 : 404,
                ok ? "{\"ok\":true}" : "{\"error\":\"scene not found\"}");
            return;
        }

        // ── 媒体面板 ──
        if (request.HttpMethod == "GET" && path == "/media")
        {
            var json = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = vmAccessor();
                if (vm is null) return "{}";
                var track = vm.MediaTrack;
                return JsonSerializer.Serialize(new
                {
                    title = track.Title ?? "",
                    subtitle = track.Subtitle ?? "",
                    isPlaying = vm.MediaIsPlaying,
                }, JsonOptions);
            });
            await WriteAsync(response, 200, json);
            return;
        }

        if (request.HttpMethod == "POST" && path.StartsWith("/media/", StringComparison.Ordinal))
        {
            var mediaAction = path.Substring("/media/".Length);
            var ok = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = vmAccessor();
                if (vm is null) return false;
                switch (mediaAction)
                {
                    case "toggle":
                        vm.MediaTogglePlayCommand.Execute(null);
                        return true;
                    case "next":
                        vm.MediaNextCommand.Execute(null);
                        return true;
                    case "prev":
                        vm.MediaPreviousCommand.Execute(null);
                        return true;
                    default:
                        return false;
                }
            });
            await WriteAsync(response, ok ? 200 : 400,
                ok ? "{\"ok\":true,\"pending\":true}" : "{\"error\":\"bad media action\"}");
            return;
        }

        // 灯光：亮度 / 色温（值范围由设备自己的 LightSchema 决定，应用侧会夹紧）
        var lightMatch = System.Text.RegularExpressions.Regex.Match(path, "^/device/([^/]+)/(brightness|colortemp)$");
        if (request.HttpMethod == "POST" && lightMatch.Success &&
            int.TryParse(request.QueryString["value"], out var lightValue))
        {
            var lightDid = Uri.UnescapeDataString(lightMatch.Groups[1].Value);
            var isBrightness = lightMatch.Groups[2].Value == "brightness";
            var ok = await Dispatcher.UIThread.InvokeAsync(() =>
                isBrightness
                    ? vmAccessor()?.SetLightBrightnessByDid(lightDid, lightValue) == true
                    : vmAccessor()?.SetLightColorTempByDid(lightDid, lightValue) == true);
            await WriteAsync(response, ok ? 200 : 404,
                ok ? "{\"ok\":true,\"pending\":true}" : "{\"error\":\"light not found or offline\"}");
            return;
        }

        const string prefix = "/device/";
        const string suffix = "/toggle";
        if (request.HttpMethod == "POST" && path.StartsWith(prefix, StringComparison.Ordinal) &&
            path.EndsWith(suffix, StringComparison.Ordinal))
        {
            var did = path.Substring(prefix.Length, path.Length - prefix.Length - suffix.Length);
            if (did.Length == 0)
            {
                await WriteAsync(response, 400, "{\"error\":\"did is required\"}");
                return;
            }

            var result = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = vmAccessor();
                var device = vm?.Devices.FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal));
                if (vm is null || device is null) return (found: false, on: false, online: false);
                if (!device.IsOnline) return (found: true, on: device.IsOn, online: false);
                vm.ToggleDeviceCommand.Execute(device);
                return (found: true, on: device.IsOn, online: true);
            });

            if (!result.found)
            {
                await WriteAsync(response, 404, "{\"error\":\"device not found\"}");
                return;
            }
            if (!result.online)
            {
                await WriteAsync(response, 409, "{\"error\":\"device offline\"}");
                return;
            }

            // 开关是异步下发 + 状态由 MQTT 回填，这里不等最终态：告诉调用方"已下发"，
            // 卡片按自己的轮询周期刷新即可（3 秒一次，和 Windows 版卡片的观感一致）。
            await WriteAsync(response, 200, "{\"ok\":true,\"pending\":true}");
            return;
        }

        await WriteAsync(response, 404, "{\"error\":\"not found\"}");
    }

    private static DeviceDto ToDto(MijiaDevice device) => new(
        device.Did,
        device.Name,
        device.Model,
        device.RoomName,
        device.IsOnline,
        device.IsOn,
        device.Brightness,
        device.ColorTemp);

    private static async Task WriteAsync(HttpListenerResponse response, int status, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        // plasmoid 的 XHR 来自 qml 引擎，回环地址不涉及预检；这里只补一个宽松的 CORS 头备用。
        response.Headers["Access-Control-Allow-Origin"] = "*";
        await response.OutputStream.WriteAsync(bytes);
    }

    private sealed record DeviceDto(
        string did,
        string name,
        string model,
        string roomName,
        bool isOnline,
        bool isOn,
        int brightness,
        int colorTemp);
}
