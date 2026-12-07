using System.Net;

namespace Tongtu.Core.Configuration;

/// <summary>
/// 上游 TLS 的 SNI 取值规则：描述一次握手时要放到 ClientHello 里的主机名。
/// 关闭时输出空串；按主机名发送时默认使用请求主机；自定义表达式可嵌入占位符：
/// <c>{host}</c> 请求主机、<c>{ip}</c> 连通地址、<c>{rand}</c> 进程启动以来的计时值。
/// </summary>
public readonly struct SniExpression
{
    private readonly string expression;

    private SniExpression(string? expression)
    {
        this.expression = expression ?? string.Empty;
    }

    /// <summary>不发送 SNI（输出空串）。</summary>
    public static SniExpression Off { get; } = new(string.Empty);

    /// <summary>按请求主机名发送 SNI。</summary>
    public static SniExpression HostOnly { get; } = new("{host}");

    /// <summary>从原始表达式创建；空值视为关闭。</summary>
    public static SniExpression Parse(string? expression) => new(expression);

    /// <summary>按当前请求把占位符替换成实际值，得到最终 SNI 字符串。</summary>
    public string Render(string host, IPAddress? address = null)
    {
        if (expression.Length == 0)
        {
            return string.Empty;
        }

        return expression
            .Replace("{host}", host, StringComparison.OrdinalIgnoreCase)
            .Replace("{ip}", address?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{rand}", Environment.TickCount64.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public override string ToString() => expression;
}
