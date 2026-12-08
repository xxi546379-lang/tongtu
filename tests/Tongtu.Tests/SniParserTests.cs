using System.Text;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

public sealed class SniParserTests
{
    [Fact]
    public void TryGetHost_ReadsValidSni()
    {
        Assert.True(SniParser.TryGetHost(BuildClientHello("api.github.com"), out var host));
        Assert.Equal("api.github.com", host);
    }

    [Fact]
    public void TryGetHost_TrimsTrailingDot()
    {
        Assert.True(SniParser.TryGetHost(BuildClientHello("github.com."), out var host));
        Assert.Equal("github.com", host);
    }

    [Theory]
    [InlineData("bad host.com")]      // 空格
    [InlineData("bad\tname.com")]     // 控制字符
    [InlineData("bad_name.com")]      // 下划线
    [InlineData("-bad.com")]          // 标签以连字符开头
    [InlineData("bad-.com")]          // 标签以连字符结尾
    [InlineData(".com")]              // 空首标签
    [InlineData("github")]            // 无点
    public void TryGetHost_RejectsMalformedNames(string name)
    {
        Assert.False(SniParser.TryGetHost(BuildClientHello(name), out var host));
        Assert.Equal(string.Empty, host);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x16, 0x03, 0x01, 0x00, 0x10, 0x02 })] // 不是 ClientHello
    [InlineData(new byte[] { 0x17, 0x03, 0x01, 0x00, 0x00 })]        // 不是握手记录
    public void TryGetHost_RejectsBadFrames(byte[] data)
    {
        Assert.False(SniParser.TryGetHost(data, out _));
    }

    [Fact]
    public void TryGetHost_RejectsTruncatedExtension()
    {
        var hello = BuildClientHello("github.com");
        // 砍掉 SNI 扩展尾部，模拟客户端分片发送但 SNI 尚未到达
        Assert.False(SniParser.TryGetHost(hello[..^4], out _));
    }

    [Fact]
    public void IsValidHostName_AcceptsPunycodeAndIpLikeLabels()
    {
        Assert.True(SniParser.IsValidHostName("xn--fiq228c.example"));
        Assert.True(SniParser.IsValidHostName("a-b.c-d.example"));
        Assert.True(SniParser.IsValidHostName("1.2.3.4"));
        Assert.False(SniParser.IsValidHostName(new string('a', 64) + ".com"));
    }

    /// <summary>
    /// 拼一个最小可解析的 TLS1.2 ClientHello：只有 SNI 扩展，其余字段按长度补齐。
    /// 解析器只看结构不看内容，所以 random/cipher 用占位值即可。
    /// </summary>
    private static byte[] BuildClientHello(string serverName)
    {
        var nameBytes = Encoding.ASCII.GetBytes(serverName);

        var sni = new List<byte>();
        var list = new List<byte> { 0x00 };                        // name_type = host_name
        list.Add((byte)(nameBytes.Length >> 8));
        list.Add((byte)nameBytes.Length);
        list.AddRange(nameBytes);

        sni.Add(0x00); sni.Add(0x00);                              // extension type = SNI
        var listLength = list.Count;
        sni.Add((byte)((listLength + 2) >> 8));
        sni.Add((byte)(listLength + 2));
        sni.Add((byte)(listLength >> 8));
        sni.Add((byte)listLength);
        sni.AddRange(list);

        var body = new List<byte> { 0x01, 0x00, 0x00, 0x00, 0x03, 0x03 }; // ClientHello + version
        body.AddRange(new byte[32]);                                      // random
        body.Add(0x00);                                                   // session_id
        body.AddRange([0x00, 0x02, 0x13, 0x01]);                          // cipher_suites
        body.AddRange([0x01, 0x00]);                                      // compression_methods
        body.Add((byte)(sni.Count >> 8));
        body.Add((byte)sni.Count);
        body.AddRange(sni);

        var record = new List<byte> { 0x16, 0x03, 0x01 };
        record.Add((byte)(body.Count >> 8));
        record.Add((byte)body.Count);
        record.AddRange(body);
        return record.ToArray();
    }
}
