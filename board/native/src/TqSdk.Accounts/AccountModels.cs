using System.Text.Json.Serialization;

namespace TqSdk.Accounts;

public enum AccountType
{
    Ctp = 0,
    Tq = 1,
}

/// <summary>
/// 账户元数据。这里绝不保存明文密码、auth code 或 TQ 密码；密文在
/// <see cref="AccountRecord.SecretCiphertext"/> 中。可以安全写日志。
/// </summary>
public sealed class AccountRecord
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public AccountType Type { get; set; }
    public string Group { get; set; } = "默认";
    public bool Enabled { get; set; } = true;
    public bool AllowTransfer { get; set; }

    public string BrokerId { get; set; } = "";
    public string BrokerName { get; set; } = "";
    public string UserId { get; set; } = "";
    public string AppId { get; set; } = "";
    public string TdFront { get; set; } = "";
    public string MdFront { get; set; } = "";
    public string TqAuthUrl { get; set; } = "https://auth.shinnytech.com";

    public string SecretNonce { get; set; } = "";
    public string SecretCiphertext { get; set; } = "";
    public string SecretTag { get; set; } = "";
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }

    public override string ToString() =>
        $"{Label} ({Id}, {Type}, {(Enabled ? "enabled" : "disabled")})";

    public AccountRecord Clone() => new()
    {
        Id = Id,
        Label = Label,
        Type = Type,
        Group = Group,
        Enabled = Enabled,
        AllowTransfer = AllowTransfer,
        BrokerId = BrokerId,
        BrokerName = BrokerName,
        UserId = UserId,
        AppId = AppId,
        TdFront = TdFront,
        MdFront = MdFront,
        TqAuthUrl = TqAuthUrl,
        SecretNonce = SecretNonce,
        SecretCiphertext = SecretCiphertext,
        SecretTag = SecretTag,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
    };
}

/// <summary>
/// 只有在启动 gateway 或编辑表单时短暂存在的明文凭据。
/// ToString 刻意脱敏，避免日志/异常信息意外带出。
/// </summary>
public sealed class AccountSecret
{
    public string Password { get; set; } = "";
    public string AuthCode { get; set; } = "";
    public string TqAuthUserName { get; set; } = "";
    public string TqAuthPassword { get; set; } = "";
    /// <summary>本地敏感操作授权码的 PBKDF2 摘要；与凭据一起 AES-GCM 加密。</summary>
    public string LocalAuthCodeHash { get; set; } = "";
    public string LocalAuthCodeSalt { get; set; } = "";
    public int LocalAuthCodeIterations { get; set; }

    public override string ToString() => "AccountSecret(***)";
}

/// <summary>新增/编辑账户的输入；Secret 字段留空时保留已有密文（编辑场景）。</summary>
public sealed class AccountInput
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public AccountType Type { get; set; }
    public string Group { get; set; } = "默认";
    public bool Enabled { get; set; } = true;
    public bool AllowTransfer { get; set; }

    public string BrokerId { get; set; } = "";
    public string BrokerName { get; set; } = "";
    public string UserId { get; set; } = "";
    public string AppId { get; set; } = "";
    public string TdFront { get; set; } = "";
    public string MdFront { get; set; } = "";
    public string TqAuthUrl { get; set; } = "https://auth.shinnytech.com";

    public string Password { get; set; } = "";
    public string AuthCode { get; set; } = "";
    public string TqAuthUserName { get; set; } = "";
    public string TqAuthPassword { get; set; } = "";
    /// <summary>留空保持已保存授权码；与账户密码独立。</summary>
    public string LocalAuthCode { get; set; } = "";
    public bool ClearAuthorizationCode { get; set; }

    public override string ToString() =>
        $"{Label} ({Id}, {Type}, {(Enabled ? "enabled" : "disabled")})";
}

public sealed class AccountVaultDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<AccountRecord> Accounts { get; set; } = [];
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AccountVaultDocument))]
[JsonSerializable(typeof(AccountSecret))]
internal partial class AccountJsonContext : JsonSerializerContext;
