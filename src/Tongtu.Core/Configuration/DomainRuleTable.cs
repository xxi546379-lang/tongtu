namespace Tongtu.Core.Configuration;

/// <summary>
/// 按特异性排序的域名规则表。
/// </summary>
public sealed class DomainRuleTable
{
    private readonly SortedDictionary<HostGlob, RouteRule> rules = new();

    public DomainRuleTable(IReadOnlyDictionary<string, RouteRule> configs)
    {
        foreach (var (pattern, config) in configs)
        {
            rules[new HostGlob(pattern)] = config;
        }
    }

    public IReadOnlyCollection<string> Patterns => rules.Keys.Select(item => item.ToString()).ToArray();

    public bool TryGet(string domain, out RouteRule? config)
    {
        foreach (var (pattern, value) in rules)
        {
            if (pattern.Matches(domain))
            {
                config = value;
                return true;
            }
        }

        config = null;
        return false;
    }
}
