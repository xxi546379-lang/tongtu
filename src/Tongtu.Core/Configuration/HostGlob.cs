using System.Text.RegularExpressions;

namespace Tongtu.Core.Configuration;

/// <summary>
/// 主机名通配表达式：<c>*</c> 匹配 0 到多个字符（含点号，即多级子域）。
/// 排序时精确域名优先于通配域名，段数越多越靠前。
/// v3（2026-12-08）：原先 <c>*</c> 匹配 <c>[^.]*</c>，只能覆盖一级子域，
/// <c>education.github.com</c>、<c>central.github.com</c> 这类两级子域命中不到
/// <c>*.github.com</c> 规则，落回默认规则后被上游默认证书（*.actions.githubusercontent.com）
/// 卡死成 502。改为允许匹配点号。
/// </summary>
public sealed class HostGlob : IComparable<HostGlob>
{
    private readonly Regex matcher;
    private readonly string pattern;

    public HostGlob(string pattern)
    {
        this.pattern = pattern ?? string.Empty;
        var escaped = Regex.Escape(this.pattern).Replace(@"\*", ".*");
        matcher = new Regex($"^{escaped}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }

    /// <summary>判断给定主机名是否命中该通配表达式。</summary>
    public bool Matches(string host) => matcher.IsMatch(host);

    public int CompareTo(HostGlob? other)
    {
        if (other is null)
        {
            return 1;
        }

        var segmentCount = pattern.Split('.').Length;
        var otherSegmentCount = other.pattern.Split('.').Length;
        var lengthOrder = otherSegmentCount - segmentCount;
        if (lengthOrder != 0)
        {
            return lengthOrder;
        }

        var wildcardOrder = WildcardRank(pattern).CompareTo(WildcardRank(other.pattern));
        if (wildcardOrder != 0)
        {
            return wildcardOrder;
        }

        // 段数与通配段数都相同时必须再比模式文本：否则 *.github.com、*.githubusercontent.com
        // 这类同构规则会被 SortedDictionary 判为相等，互相覆盖，最后只剩一条能匹配。
        return string.Compare(pattern, other.pattern, StringComparison.OrdinalIgnoreCase);
    }

    private static int WildcardRank(string pattern)
    {
        // 字面段多的排前面（rank 小），通配段多的排后面。
        return pattern.Split('.').Count(segment => segment.Contains('*'));
    }

    public override string ToString() => pattern;
}
