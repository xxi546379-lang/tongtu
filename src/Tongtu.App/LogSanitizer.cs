using Tongtu.Core.Diagnostics;

namespace Tongtu.App;

/// <summary>
/// 诊断包打包前的本地脱敏：去掉机器用户名、主机名、代理凭据、内网 IP、本地路径等身份信息。
/// 实现下沉到 <see cref="IdentitySanitizer"/>（Core，可单测）；此处保留 App 公开签名兼容既有调用点。
/// 探测域名与公网地址保留——那是排查链路问题的关键；只抹掉能定位到本机/本人的内容。
/// </summary>
internal static class LogSanitizer
{
    public static string Redact(string? text) => IdentitySanitizer.Redact(text);
}
