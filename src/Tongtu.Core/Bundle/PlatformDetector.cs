using System.Runtime.InteropServices;
using System.IO;

namespace Tongtu.Core.Bundle;

/// <summary>
/// 识别当前运行时 RID（如 win-x64 / linux-arm64 / osx-arm64），
/// 通用包据此判断哪一份原生载荷是本机需要保留的。
/// </summary>
public static class PlatformDetector
{
    /// <summary>当前进程的 RID 标识，与发布命令 -r 的取值一致。</summary>
    public static string CurrentRuntimeId => $"{OsName()}-{ArchName()}";

    private static string OsName()
    {
        if (OperatingSystem.IsWindows()) return "win";
        if (OperatingSystem.IsMacOS()) return "osx";
        if (OperatingSystem.IsLinux()) return IsMusl() ? "linux-musl" : "linux";
        return "unix";
    }

    /// <summary>
    /// 判断 Linux 是否为 musl 体系（Alpine 等）：优先看 musl 动态链接器，再看 /etc/os-release。
    /// </summary>
    private static bool IsMusl()
    {
        try
        {
            if (File.Exists("/lib/ld-musl-x86_64.so.1") || File.Exists("/lib/ld-musl-aarch64.so.1")) return true;
            var release = "/etc/os-release";
            if (File.Exists(release))
            {
                foreach (var line in File.ReadLines(release))
                {
                    if (line.StartsWith("ID=", StringComparison.OrdinalIgnoreCase) &&
                        line["ID=".Length..].Trim('"', '\'').Equals("alpine", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // 识别失败按 glibc 处理，不影响主流程。
        }
        return false;
    }

    private static string ArchName() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        Architecture.Arm => "arm",
        Architecture.X86 => "x86",
        _ => "x64",
    };
}
