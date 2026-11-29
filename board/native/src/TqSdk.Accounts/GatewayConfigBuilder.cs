using System.Globalization;
using System.Text;

namespace TqSdk.Accounts;

/// <summary>
/// 为一个账户生成独立的 tqsdk-gw 配置。配置含明文凭据，调用方必须以 0600
/// 权限写入私有目录，并在 gateway 停止时删除。
/// </summary>
public static class GatewayConfigBuilder
{
    public static string Build(
        AccountRecord account,
        AccountSecret secret,
        int tcpPort,
        string flowDirectory)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(secret);
        if (tcpPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(tcpPort));
        if (string.IsNullOrWhiteSpace(account.Id))
        {
            throw new ArgumentException("account id is required", nameof(account));
        }
        var ipcName = "dyn-" + account.Id;
        var builder = new StringBuilder(1024);
        builder.AppendLine("[gateway]");
        builder.Append("ipc = ").AppendLine(Quote(ipcName));
        builder.AppendLine();
        builder.Append('[').Append("ipc.").Append(ipcName).AppendLine("]");
        builder.Append("name = ").AppendLine(Quote(ipcName));
        builder.AppendLine("transport = \"tcp\"");
        builder.AppendLine("tcp_host = \"127.0.0.1\"");
        builder.Append("tcp_port = ").AppendLine(tcpPort.ToString(CultureInfo.InvariantCulture));
        builder.AppendLine("encoding = \"msgpack\"");
        builder.AppendLine("handshake_timeout_ms = 5000");
        builder.AppendLine("heartbeat_interval_ms = 5000");
        builder.AppendLine("heartbeat_timeout_ms = 15000");
        builder.AppendLine();

        if (account.Type == AccountType.Ctp)
        {
            AppendCtp(builder, account, secret, flowDirectory);
        }
        else
        {
            AppendTq(builder, account, secret);
        }
        builder.AppendLine();
        builder.AppendLine("[runtime]");
        builder.AppendLine("threads = 1");
        return builder.ToString();
    }

    private static void AppendCtp(
        StringBuilder builder,
        AccountRecord account,
        AccountSecret secret,
        string flowDirectory)
    {
        if (string.IsNullOrWhiteSpace(account.TdFront))
        {
            throw new ArgumentException("CTP 账户缺少交易前置 td_front", nameof(account));
        }
        if (string.IsNullOrWhiteSpace(account.BrokerId))
        {
            throw new ArgumentException("CTP 账户缺少 broker_id", nameof(account));
        }
        if (string.IsNullOrWhiteSpace(account.UserId))
        {
            throw new ArgumentException("CTP 账户缺少资金账号", nameof(account));
        }
        builder.AppendLine("[md]");
        if (string.IsNullOrWhiteSpace(account.MdFront))
        {
            // CTP 没有行情前置时仍用公共 TQ 行情，保证该账户的 K 线/报价可用。
            builder.AppendLine("kind = \"tq\"");
        }
        else
        {
            builder.AppendLine("kind = \"ctp\"");
        }
        builder.AppendLine();
        builder.AppendLine("[td]");
        builder.AppendLine("kind = \"ctp\"");
        builder.AppendLine();
        builder.AppendLine("[ctp]");
        AppendString(builder, "broker_id", account.BrokerId);
        AppendString(builder, "user_id", account.UserId);
        AppendString(builder, "password", secret.Password);
        AppendString(builder, "auth_code", secret.AuthCode);
        AppendString(builder, "app_id", string.IsNullOrWhiteSpace(account.AppId)
            ? "SHINNY_TQ_1.0"
            : account.AppId);
        AppendString(builder, "td_front", account.TdFront);
        AppendString(builder, "md_front", account.MdFront);
        AppendString(builder, "flow_path", flowDirectory);
        builder.AppendLine("order_interval_ms = 100");
        builder.AppendLine("front_timeout_ms = 30000");
    }

    private static void AppendTq(
        StringBuilder builder,
        AccountRecord account,
        AccountSecret secret)
    {
        if (string.IsNullOrWhiteSpace(account.BrokerName))
        {
            throw new ArgumentException("TQ 账户缺少 broker_name", nameof(account));
        }
        if (string.IsNullOrWhiteSpace(account.UserId))
        {
            throw new ArgumentException("TQ 账户缺少登录账号", nameof(account));
        }
        builder.AppendLine("[md]");
        builder.AppendLine("kind = \"tq\"");
        builder.AppendLine();
        builder.AppendLine("[td]");
        builder.AppendLine("kind = \"tq\"");
        builder.AppendLine();
        builder.AppendLine("[td.tq]");
        AppendString(builder, "broker_name", account.BrokerName);
        AppendString(builder, "account_id", account.UserId);
        AppendString(builder, "password", secret.Password);
        AppendString(builder, "broker_id", account.BrokerId);
        AppendString(builder, "front_url", account.TdFront);
        builder.AppendLine();
        builder.AppendLine("[tq_auth]");
        builder.AppendLine(string.IsNullOrWhiteSpace(secret.TqAuthUserName)
            ? "enabled = false"
            : "enabled = true");
        AppendString(builder, "user_name", secret.TqAuthUserName);
        AppendString(builder, "password", secret.TqAuthPassword);
        AppendString(builder, "auth_url", string.IsNullOrWhiteSpace(account.TqAuthUrl)
            ? "https://auth.shinnytech.com"
            : account.TqAuthUrl);
        builder.AppendLine("request_timeout_sec = 30");
        builder.AppendLine("allow_catalog_token = false");
        builder.AppendLine("broker_url_prefix = \"https://files.shinnytech.com\"");
    }

    private static void AppendString(StringBuilder builder, string key, string value) =>
        builder.Append(key).Append(" = ").AppendLine(Quote(value));

    private static string Quote(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    builder.Append(ch);
                    break;
            }
        }
        builder.Append('"');
        return builder.ToString();
    }
}
