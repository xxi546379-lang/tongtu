using Tongtu.Core.Ui;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 诊断包「只留重要信息」的裁剪：用户要的是故障原因与现场，不是整天的巡检心跳。
/// 裁剪必须保留：所有错误/告警行、错误位置、最近上下文、条数口径；
/// 只允许丢零信息量的常规行。
/// </summary>
public class FeedbackDistillTests
{
    [Fact]
    public void 运行日志保留全部告警与错误行并标注省略条数()
    {
        var lines = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            lines.Add($"10:{i:00}:00.000 [INFO] 巡检：10/10 全部通过");
        }

        lines.Insert(3, "10:03:30.000 [ERROR] 反向代理失败：连接超时");
        lines.Insert(15, "10:15:30.000 [WARN] 上游证书名称不匹配已按配置放行");

        var distilled = FeedbackPackageBuilder.DistillRunLog(string.Join('\n', lines), tailLines: 5);

        Assert.Contains("[ERROR] 反向代理失败：连接超时", distilled);
        Assert.Contains("[WARN] 上游证书名称不匹配已按配置放行", distilled);
        Assert.Contains("略去", distilled);
        Assert.Contains("完整日志在本机数据目录 logs 下", distilled);
        // 尾部 5 行一律保留（其中含 INFO 巡检行），证明上下文没被砍掉
        Assert.Equal(5, distilled.Split('\n').Skip(1).TakeLast(5).Count(line => line.Contains("[INFO]")));
    }

    [Fact]
    public void 全部都是重要行时原样返回()
    {
        var text = "10:00:00.000 [ERROR] A\n10:00:01.000 [WARN] B";

        Assert.Equal(text, FeedbackPackageBuilder.DistillRunLog(text, tailLines: 60));
    }

    [Fact]
    public void 日志很短且都是常规行时仍保留尾部()
    {
        var text = "10:00:00.000 [INFO] A\n10:00:01.000 [INFO] B";

        var distilled = FeedbackPackageBuilder.DistillRunLog(text, tailLines: 60);

        Assert.Equal(text, distilled);
    }

    [Fact]
    public void 尾部裁剪写明总条数与保留条数()
    {
        var text = string.Join('\n', Enumerable.Range(1, 100).Select(i => $"条目 {i}"));

        var distilled = FeedbackPackageBuilder.DistillTailEntries(text, keepEntries: 5, label: "连接失败记录");

        var lines = distilled.Split('\n');
        Assert.Equal(6, lines.Length);
        Assert.Contains("连接失败记录共 100 条，仅保留最近 5 条", lines[0]);
        Assert.Equal("条目 96", lines[1]);
        Assert.Equal("条目 100", lines[5]);
    }

    [Fact]
    public void 未超量的日志也给出总条数口径()
    {
        var text = "a\nb\nc";

        var distilled = FeedbackPackageBuilder.DistillTailEntries(text, keepEntries: 5, label: "故障记录");

        var lines = distilled.Split('\n');
        Assert.Contains("故障记录共 3 条，全部保留", lines[0]);
        Assert.Equal(new[] { "a", "b", "c" }, lines[1..]);
    }

    [Fact]
    public void 末尾换行不被算成一条记录()
    {
        // 实测缺陷：日志文件以换行结尾，按 '\n' 切会多出一条空记录，
        // 头部写「保留最近 5 条」实际只有 4 条有内容。11 条真实记录 + 结尾换行。
        var text = string.Join('\n', Enumerable.Range(1, 11)) + "\n";

        var distilled = FeedbackPackageBuilder.DistillTailEntries(text, keepEntries: 5, label: "故障记录");

        var lines = distilled.Split('\n');
        Assert.Equal("（故障记录共 11 条，仅保留最近 5 条）", lines[0]);
        Assert.Equal(6, lines.Length);
        Assert.Equal("7", lines[1]);
        Assert.Equal("11", lines[5]);
    }

    [Fact]
    public void 配置里的域名清单换成条数其余字段保留()
    {
        var json = """
        {
          "Tongtu": {
            "HttpPort": 80,
            "ConnectProxyPort": 38457,
            "HostsDomains": ["github.com", "api.github.com", "gist.github.com"],
            "ProbeDomains": ["github.com", "api.github.com"],
            "RouteRules": [{ "Host": "github.com", "TlsSni": false }]
          }
        }
        """;

        var distilled = FeedbackPackageBuilder.DistillConfig(json);

        Assert.Contains("\"HttpPort\": 80", distilled);
        Assert.Contains("\"ConnectProxyPort\": 38457", distilled);
        Assert.Contains("\"HostsDomains_Count\": 3", distilled);
        Assert.Contains("\"ProbeDomains_Count\": 2", distilled);
        Assert.DoesNotContain("api.github.com", distilled);
        Assert.Contains("\"Host\": \"github.com\"", distilled);
    }

    [Fact]
    public void 配置不是合法JSON时原样返回()
    {
        const string broken = "{ 这不是 json";

        Assert.Equal(broken, FeedbackPackageBuilder.DistillConfig(broken));
    }

    [Fact]
    public void 按分类路由到对应裁剪策略()
    {
        var many = string.Join('\n', Enumerable.Range(1, 30).Select(i => $"行 {i}"));

        Assert.Contains("仅保留最近 5 条", FeedbackPackageBuilder.DistillLog("故障", many));
        Assert.Contains("仅保留最近 40 条", FeedbackPackageBuilder.DistillLog("连接失败", string.Join('\n', Enumerable.Range(1, 60))));
        Assert.Equal(many, FeedbackPackageBuilder.DistillLog("其它", many));
    }

    [Fact]
    public void 附件说明行带文件名字节数与SHA1()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tongtu-attach-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "通途反馈-20261226-180000.zip");
            File.WriteAllBytes(path, "PK\u0005\u0006diagnostic"u8.ToArray());

            var described = FeedbackPackageBuilder.DescribeAttachment(path);

            Assert.Contains("通途反馈-20261226-180000.zip", described);
            Assert.Contains("字节", described);
            Assert.Contains("SHA1 ", described);
            // 42 字节原文的 SHA1 必须真算出来，不能是占位
            Assert.Contains(
                Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
                described);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void 附件不存在时降级为只报文件名()
    {
        var missing = Path.Combine(Path.GetTempPath(), "tongtu-missing-" + Guid.NewGuid().ToString("N") + ".zip");

        var described = FeedbackPackageBuilder.DescribeAttachment(missing);

        Assert.Contains("文件已不存在", described);
        Assert.DoesNotContain("SHA1", described);
    }
}
