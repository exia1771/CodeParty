using System.Globalization;
using HarnessHub.Contracts.Localization;

namespace HarnessHub.Service;

internal static class ServiceText
{
    private static string? cliLanguage;

    public static string[] InitializeCliLanguage(string[] args)
    {
        var remaining = new List<string>(args.Length);
        string? explicitLang = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--lang" && i + 1 < args.Length)
            {
                explicitLang = args[++i];
                continue;
            }
            if (args[i].StartsWith("--lang=", StringComparison.Ordinal))
            {
                explicitLang = args[i]["--lang=".Length..];
                continue;
            }
            remaining.Add(args[i]);
        }
        cliLanguage = ResolveLocale(explicitLang);
        return remaining.ToArray();
    }

    public static string Pick(string zhCn, string en) =>
        HarnessLanguage.IsChinese(cliLanguage ?? ResolveLocale(null)) ? zhCn : en;

    public static string? ResolveLocale(string? explicitValue)
    {
        var explicitNorm = HarnessLanguage.Normalize(explicitValue);
        if (explicitNorm is not null) return explicitNorm;
        if (!string.IsNullOrWhiteSpace(explicitValue) &&
            !string.Equals(explicitValue.Trim(), "auto", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(explicitValue.Trim(), "system", StringComparison.OrdinalIgnoreCase))
        {
            return HarnessLanguage.En;
        }

        foreach (var key in new[] { "HARNESSHUB_LANG", "LC_ALL", "LC_MESSAGES", "LANG" })
        {
            var raw = Environment.GetEnvironmentVariable(key);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var norm = HarnessLanguage.Normalize(raw);
            if (norm is not null) return norm;
            if (!string.Equals(raw.Trim(), "auto", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(raw.Trim(), "system", StringComparison.OrdinalIgnoreCase))
            {
                return HarnessLanguage.En;
            }
        }

        return HarnessLanguage.Normalize(CultureInfo.CurrentUICulture.Name) ?? HarnessLanguage.En;
    }

    public static string LocalizeGatewayMessage(string message, string? requestLanguage)
    {
        if (!HarnessLanguage.IsChinese(requestLanguage)) return message;
        return message switch
        {
            "This device invitation is unavailable." => "设备邀请已失效，请重新添加。",
            "Remove an existing device before pairing another." => "设备已满，请先解绑一台。",
            "Try again shortly." => "请稍后再试。",
            "Invalid device name." => "设备名称无效。",
            "A device name is required." => "请填写设备名称。",
            "Device not found." => "找不到已连接的设备。",
            "The original desktop credential is required." => "需要原桌面端的凭据。",
            "A device claim of at most 4 KiB is required." => "需要提交不超过 4 KiB 的设备申请。",
            "Device access is read-only." => "此设备只能读取会话。",
            "The server has reached its configured tenant capacity." => "服务端已达到配置的租户数量上限。",
            "The enrollment request exceeds 4 KiB." => "注册请求体积超过 4 KiB 限制。",
            "The request body is not valid contract JSON." => "请求体不是有效的契约 JSON。",
            "The request is not valid contract JSON." => "请求体不是有效的契约 JSON。",
            "The request body could not be read." => "无法读取请求内容。",
            "The tenant service is unavailable; retry shortly." => "租户服务当前不可用，请稍后重试。",
            "An enrollment request is required." => "缺少注册请求体。",
            "A stable client ID and a name of 1–80 characters are required." => "需要提供稳定的客户端 ID 以及 1–80 个字符的名称。",
            "A server enrollment credential is required." => "需要提供服务端注册凭据。",
            "A private enrollment key of at least 32 characters is required." => "需要至少 32 个字符的私有注册密钥。",
            "A stable client installation identity is required." => "需要提供稳定的客户端安装标识。",
            "The enrollment header and client identity do not match." => "请求头中的注册信息与客户端身份不一致。",
            "This credential cannot create another client tenant." => "此凭据无权创建更多客户端租户。",
            "The enrollment credential does not authorize this client installation." => "注册凭据未授权此客户端安装实例。",
            "This client installation does not hold the original enrollment proof." => "当前客户端安装实例未持有原始注册凭据。",
            "The tenant worker identity did not match its route." => "租户工作进程身份与路由不匹配。",
            "The credential does not authorize this tenant route." => "当前凭据无权访问此租户路由。",
            "A desktop administration token is required." => "需要桌面端管理令牌。",
            "A bearer credential is required." => "需要提供访问凭据。",
            "The bearer token is not recognized." => "无法识别该访问令牌。",
            "The tenant gateway is stopping." => "租户网关正在停止中。",
            "The tenant service could not start." => "无法启动租户服务。",
            "A tenant credential store is unavailable; retry shortly." => "租户凭据存储当前不可用，请稍后重试。",
            "The request Host or browser Origin is not allowed." => "不允许该请求的 Host 或浏览器 Origin。",
            "The request exceeds the gateway body limit." => "请求体积超过了网关限制。",
            "The requested endpoint does not exist." => "请求的接口端点不存在。",
            _ => message
        };
    }
}
