using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Tongtu.Core.Network;

/// <summary>
/// PAC 里的「兜底去向」。
///
/// 为什么需要：WinINET 一旦有 <c>AutoConfigURL</c>，就会用 PAC 的结果替代 <c>ProxyServer</c>。
/// 用户机器上常见「本来开着别的代理客户端（Clash/V2Ray 之类，ProxyEnable=1、ProxyServer=127.0.0.1:7890）」，
/// 本程序挂上 PAC 后如果一律 <c>DIRECT</c>，那些原本走别的客户端的流量就变成直连——
/// 等于我们一开接管，就把别人正在用的代理悄悄关掉了，这正是「不能影响其他代理软件正常使用」要防的事。
///
/// 所以非目标域名要原样交回用户原来的代理：<c>PROXY 127.0.0.1:7890; DIRECT</c>；
/// 用户没开代理时才返回 <c>DIRECT</c>。
///
/// 只在生成 PAC 时读一次注册表（只读，绝不写）：这与「不修改用户网络配置」并不冲突。
/// </summary>
public static class PacFallback
{
    private const string RegKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    /// <summary>给 PAC 用的兜底串。</summary>
    /// <param name="ownConnectPort">本程序 CONNECT 端口：代理链里指回自己会形成环路，必须排除。</param>
    public static string Directive(int ownConnectPort)
    {
        if (!OperatingSystem.IsWindows())
        {
            return "DIRECT";
        }

        return ReadWindows(ownConnectPort);
    }

    [SupportedOSPlatform("windows")]
    private static string ReadWindows(int ownConnectPort)
    {
        int enable;
        string? server;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegKey);
            if (key is null)
            {
                return "DIRECT";
            }

            enable = Convert.ToInt32(key.GetValue("ProxyEnable") ?? 0);
            server = key.GetValue("ProxyServer") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return "DIRECT";
        }

        return FromProxyServer(enable, server, ownConnectPort);
    }

    /// <summary>
    /// 把注册表里的 <c>ProxyEnable</c>/<c>ProxyServer</c> 翻译成 PAC 兜底串。
    /// 纯函数，单测直接覆盖：<c>ProxyServer</c> 有三种常见写法——裸 <c>host:port</c>、
    /// 带协议的 <c>http=host:port;https=host:port</c>、以及 <c>socks=...</c>（PAC 的 PROXY 指令不吃 socks，跳过）。
    /// </summary>
    internal static string FromProxyServer(int proxyEnable, string? proxyServer, int ownConnectPort)
    {
        if (proxyEnable != 1 || string.IsNullOrWhiteSpace(proxyServer))
        {
            return "DIRECT";
        }

        var entry = PickHttpEntry(proxyServer, ownConnectPort);
        return entry is null ? "DIRECT" : $"PROXY {entry}; DIRECT";
    }

    /// <summary>优先取 https=，其次 http=，最后裸值；跳过 socks=/无效项/指回自己的项。</summary>
    internal static string? PickHttpEntry(string proxyServer, int ownConnectPort)
    {
        string? byScheme = null;
        string? byHttps = null;
        string? bare = null;

        foreach (var raw in proxyServer.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var item = raw;
            var eq = item.IndexOf('=');
            string? scheme = null;
            if (eq > 0)
            {
                scheme = item[..eq].Trim().ToLowerInvariant();
                item = item[(eq + 1)..].Trim();
                if (scheme is not ("http" or "https"))
                {
                    continue;
                }
            }

            var value = item.Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
                .TrimEnd('/');
            var slash = value.IndexOf('/');
            if (slash >= 0)
            {
                value = value[..slash];
            }

            if (value.Length == 0 || !Uri.TryCreate("http://" + value, UriKind.Absolute, out var uri))
            {
                continue;
            }

            var hostPort = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
            if (hostPort.Length == 0 || IsSelf(hostPort, ownConnectPort))
            {
                continue;
            }

            switch (scheme)
            {
                case "https":
                    byHttps ??= hostPort;
                    break;
                case "http":
                    byScheme ??= hostPort;
                    break;
                default:
                    bare ??= hostPort;
                    break;
            }
        }

        return byHttps ?? byScheme ?? bare;
    }

    /// <summary>代理串是否指回本程序自己的入口（环路判断）。</summary>
    private static bool IsSelf(string hostPort, int ownConnectPort)
    {
        var colon = hostPort.LastIndexOf(':');
        if (colon < 0 || !int.TryParse(hostPort[(colon + 1)..], out var port) || port != ownConnectPort)
        {
            return false;
        }

        var host = hostPort[..colon];
        return host == "127.0.0.1"
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host == "::1"
            || host == "[::1]";
    }
}
