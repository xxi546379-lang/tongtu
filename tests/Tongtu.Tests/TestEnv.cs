using System.Net;
using System.Net.Sockets;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;

namespace Tongtu.Tests;

/// <summary>
/// 全测试项目共用的环境助手。
/// 清理前：NewTempDir 在 20 个测试类里各抄一份、NewResolver 抄 9 份、FreePort 抄 4 份、
/// TryDelete 抄 4 份、FindShippedConfig 抄 2 份 —— 同一件事 39 个副本。
/// 单点实现后补一行 catch（例如少了 UnauthorizedAccessException）不用再改 39 处。
/// </summary>
internal static class TestEnv
{
    /// <summary>唯一临时目录，已创建。调用方负责用 <see cref="TryDelete"/> 收尾。</summary>
    public static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tongtu-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Windows 上目录刚被释放时 Delete 常常还不成功，测试收尾不该因此变红。</summary>
    public static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>系统分配的空闲端口（监听 0 端口再关掉）。</summary>
    public static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>离线解析器：两个上游都为空，一切结果只能来自缓存或 seed。</summary>
    public static DomainResolver NewResolver(string? snapshotPath = null)
        => new(new DohDnsClient(Array.Empty<string>()), new PlainDnsClient(Array.Empty<string>()), new LogBus(), snapshotPath);

    /// <summary>仓库里的 shipped appsettings.json（测试运行目录下找不到就回溯到 config/）。</summary>
    public static string? FindShippedConfig()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "config", "appsettings.json"),
        };

        return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
    }
}
