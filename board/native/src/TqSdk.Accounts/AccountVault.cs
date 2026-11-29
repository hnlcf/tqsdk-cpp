using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TqSdk.Accounts;

/// <summary>
/// 本地账户保险箱：元数据写 JSON，密码/auth code/TQ 密码用 AES-256-GCM 加密。
///
/// 密钥优先由环境变量 TQSDK_ACCOUNT_KEY_PATH 指向的文件保存；未配置时保存在
/// vault 同目录的 .key 文件。Unix 上 key 必须 0600、目录 0700。当前没有内置
/// Secret Service/DPAPI 依赖，因此首版使用权限受控的随机密钥文件；后续可在不改
/// 密文格式的情况下替换为 OS keyring。
/// </summary>
public sealed class AccountVault
{
    private const int SchemaVersion = 1;
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int AuthHashBytes = 32;
    private const int AuthIterations = 120_000;

    private readonly object _gate = new();
    private List<AccountRecord>? _records;
    private byte[]? _key;

    public AccountVault(string? vaultPath = null, string? keyPath = null)
    {
        VaultPath = vaultPath
                    ?? Environment.GetEnvironmentVariable("TQSDK_ACCOUNT_VAULT_PATH")
                    ?? Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "tqsdk", "board", "accounts.json");
        KeyPath = keyPath
                  ?? Environment.GetEnvironmentVariable("TQSDK_ACCOUNT_KEY_PATH")
                  ?? VaultPath + ".key";
    }

    public string VaultPath { get; }
    public string KeyPath { get; }

    public IReadOnlyList<AccountRecord> Load()
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            return _records!
                .OrderBy(record => record.Group, StringComparer.Ordinal)
                .ThenBy(record => record.Label, StringComparer.Ordinal)
                .Select(record => record.Clone())
                .ToArray();
        }
    }

    public void Reload()
    {
        lock (_gate)
        {
            _records = null;
        }
    }

    public AccountRecord? Find(string id)
    {
        var normalized = NormalizeId(id);
        lock (_gate)
        {
            EnsureLoadedLocked();
            return _records!
                .FirstOrDefault(record => string.Equals(record.Id, normalized, StringComparison.Ordinal))
                ?.Clone();
        }
    }

    public AccountSecret GetSecret(string id)
    {
        var normalized = NormalizeId(id);
        lock (_gate)
        {
            EnsureLoadedLocked();
            var record = _records!.FirstOrDefault(
                item => string.Equals(item.Id, normalized, StringComparison.Ordinal))
                ?? throw new KeyNotFoundException($"account {normalized} not found");
            return DecryptLocked(record);
        }
    }

    /// <summary>
    /// 新增或更新账户。编辑时密码字段留空表示保留原密文；新账户留空则保存空值。
    /// 返回脱敏后的账户元数据副本。
    /// </summary>
    public AccountRecord Upsert(AccountInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var id = NormalizeId(input.Id);
        var label = (input.Label ?? "").Trim();
        if (label.Length == 0) label = id;
        if (label.Length > 80) throw new ArgumentException("账户名称最多 80 个字符", nameof(input));
        var group = (input.Group ?? "").Trim();
        if (group.Length == 0) group = "默认";
        if (group.Length > 40) throw new ArgumentException("分组最多 40 个字符", nameof(input));

        lock (_gate)
        {
            EnsureLoadedLocked();
            var existingIndex = _records!.FindIndex(
                record => string.Equals(record.Id, id, StringComparison.Ordinal));
            AccountRecord? existing = existingIndex >= 0 ? _records[existingIndex] : null;
            var existingSecret = existing is null ? new AccountSecret() : DecryptLocked(existing);
            var secret = new AccountSecret
            {
                Password = string.IsNullOrEmpty(input.Password)
                    ? existingSecret.Password
                    : input.Password,
                AuthCode = string.IsNullOrEmpty(input.AuthCode)
                    ? existingSecret.AuthCode
                    : input.AuthCode,
                TqAuthUserName = string.IsNullOrEmpty(input.TqAuthUserName)
                    ? existingSecret.TqAuthUserName
                    : input.TqAuthUserName,
                TqAuthPassword = string.IsNullOrEmpty(input.TqAuthPassword)
                    ? existingSecret.TqAuthPassword
                    : input.TqAuthPassword,
                LocalAuthCodeHash = existingSecret.LocalAuthCodeHash,
                LocalAuthCodeSalt = existingSecret.LocalAuthCodeSalt,
                LocalAuthCodeIterations = existingSecret.LocalAuthCodeIterations,
            };
            if (input.ClearAuthorizationCode)
            {
                secret.LocalAuthCodeHash = "";
                secret.LocalAuthCodeSalt = "";
                secret.LocalAuthCodeIterations = 0;
            }
            else if (!string.IsNullOrEmpty(input.LocalAuthCode))
            {
                SetAuthHash(secret, input.LocalAuthCode);
            }
            var (nonce, ciphertext, tag) = EncryptLocked(id, secret);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var record = new AccountRecord
            {
                Id = id,
                Label = label,
                Type = input.Type,
                Group = group,
                Enabled = input.Enabled,
                AllowTransfer = input.AllowTransfer,
                BrokerId = (input.BrokerId ?? "").Trim(),
                BrokerName = (input.BrokerName ?? "").Trim(),
                UserId = (input.UserId ?? "").Trim(),
                AppId = (input.AppId ?? "").Trim(),
                TdFront = (input.TdFront ?? "").Trim(),
                MdFront = (input.MdFront ?? "").Trim(),
                TqAuthUrl = string.IsNullOrWhiteSpace(input.TqAuthUrl)
                    ? "https://auth.shinnytech.com"
                    : input.TqAuthUrl.Trim(),
                SecretNonce = nonce,
                SecretCiphertext = ciphertext,
                SecretTag = tag,
                CreatedAt = existing?.CreatedAt ?? now,
                UpdatedAt = now,
            };
            if (existingIndex >= 0) _records[existingIndex] = record;
            else _records.Add(record);
            SaveLocked();
            return record.Clone();
        }
    }

    public bool Remove(string id)
    {
        var normalized = NormalizeId(id);
        lock (_gate)
        {
            EnsureLoadedLocked();
            var removed = _records!.RemoveAll(
                record => string.Equals(record.Id, normalized, StringComparison.Ordinal)) > 0;
            if (removed) SaveLocked();
            return removed;
        }
    }

    public bool HasAuthorizationCode(string id)
    {
        var normalized = NormalizeId(id);
        lock (_gate)
        {
            EnsureLoadedLocked();
            var record = _records!.FirstOrDefault(
                item => string.Equals(item.Id, normalized, StringComparison.Ordinal))
                ?? throw new KeyNotFoundException($"account {normalized} not found");
            var secret = DecryptLocked(record);
            return !string.IsNullOrWhiteSpace(secret.LocalAuthCodeHash);
        }
    }

    public bool VerifyAuthorizationCode(string id, string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        var normalized = NormalizeId(id);
        lock (_gate)
        {
            EnsureLoadedLocked();
            var record = _records!.FirstOrDefault(
                item => string.Equals(item.Id, normalized, StringComparison.Ordinal))
                ?? throw new KeyNotFoundException($"account {normalized} not found");
            var secret = DecryptLocked(record);
            if (string.IsNullOrWhiteSpace(secret.LocalAuthCodeHash)
                || string.IsNullOrWhiteSpace(secret.LocalAuthCodeSalt))
            {
                return true;
            }
            var salt = Convert.FromBase64String(secret.LocalAuthCodeSalt);
            var expected = Convert.FromBase64String(secret.LocalAuthCodeHash);
            var iterations = secret.LocalAuthCodeIterations > 0
                ? secret.LocalAuthCodeIterations
                : AuthIterations;
            var actual = Rfc2898DeriveBytes.Pbkdf2(
                code, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
    }

    public void SetAuthorizationCode(string id, string? code)
    {
        var normalized = NormalizeId(id);
        lock (_gate)
        {
            EnsureLoadedLocked();
            var record = _records!.FirstOrDefault(
                item => string.Equals(item.Id, normalized, StringComparison.Ordinal))
                ?? throw new KeyNotFoundException($"account {normalized} not found");
            var secret = DecryptLocked(record);
            if (string.IsNullOrWhiteSpace(code))
            {
                secret.LocalAuthCodeHash = "";
                secret.LocalAuthCodeSalt = "";
                secret.LocalAuthCodeIterations = 0;
            }
            else
            {
                SetAuthHash(secret, code);
            }
            var (nonce, ciphertext, tag) = EncryptLocked(normalized, secret);
            record.SecretNonce = nonce;
            record.SecretCiphertext = ciphertext;
            record.SecretTag = tag;
            record.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveLocked();
        }
    }

    private static void SetAuthHash(AccountSecret secret, string code)
    {
        var normalized = code.Trim();
        if (normalized.Length is < 4 or > 32)
        {
            throw new ArgumentException("本地授权码必须为 4-32 个字符", nameof(code));
        }
        var salt = new byte[16];
        RandomNumberGenerator.Fill(salt);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            normalized, salt, AuthIterations, HashAlgorithmName.SHA256, AuthHashBytes);
        secret.LocalAuthCodeSalt = Convert.ToBase64String(salt);
        secret.LocalAuthCodeHash = Convert.ToBase64String(hash);
        secret.LocalAuthCodeIterations = AuthIterations;
    }

    public bool SetEnabled(string id, bool enabled)
    {
        var normalized = NormalizeId(id);
        lock (_gate)
        {
            EnsureLoadedLocked();
            var record = _records!.FirstOrDefault(
                item => string.Equals(item.Id, normalized, StringComparison.Ordinal));
            if (record is null || record.Enabled == enabled) return false;
            record.Enabled = enabled;
            record.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveLocked();
            return true;
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            SaveLocked();
        }
    }

    public static string NormalizeId(string? id)
    {
        var normalized = (id ?? "").Trim();
        if (normalized.Length is < 1 or > 64)
        {
            throw new ArgumentException("账户 ID 必须为 1-64 个字符", nameof(id));
        }
        foreach (var ch in normalized)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-'))
            {
                throw new ArgumentException("账户 ID 只能包含字母、数字、点、下划线和短横线", nameof(id));
            }
        }
        return normalized;
    }

    private void EnsureLoadedLocked()
    {
        if (_records is not null) return;
        var document = new AccountVaultDocument();
        if (File.Exists(VaultPath))
        {
            try
            {
                var bytes = File.ReadAllBytes(VaultPath);
                document = JsonSerializer.Deserialize(bytes, AccountJsonContext.Default.AccountVaultDocument)
                           ?? new AccountVaultDocument();
            }
            catch (Exception exception) when (exception is IOException or JsonException)
            {
                throw new InvalidDataException($"账户保险箱读取失败: {VaultPath}", exception);
            }
        }
        if (document.SchemaVersion > SchemaVersion)
        {
            throw new InvalidDataException($"账户保险箱版本 {document.SchemaVersion} 高于当前程序支持版本");
        }
        _records = document.Accounts ?? [];
        foreach (var record in _records)
        {
            record.Id = NormalizeId(record.Id);
            if (string.IsNullOrWhiteSpace(record.Label)) record.Label = record.Id;
            if (string.IsNullOrWhiteSpace(record.Group)) record.Group = "默认";
        }
    }

    private void SaveLocked()
    {
        var directory = Path.GetDirectoryName(VaultPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
            RestrictDirectory(directory);
        }
        var document = new AccountVaultDocument
        {
            SchemaVersion = SchemaVersion,
            Accounts = _records!,
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(document, AccountJsonContext.Default.AccountVaultDocument);
        var temporary = VaultPath + ".tmp";
        File.WriteAllBytes(temporary, json);
        RestrictFile(temporary);
        File.Move(temporary, VaultPath, overwrite: true);
        RestrictFile(VaultPath);
    }

    private AccountSecret DecryptLocked(AccountRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.SecretNonce)
            || string.IsNullOrWhiteSpace(record.SecretCiphertext)
            || string.IsNullOrWhiteSpace(record.SecretTag))
        {
            return new AccountSecret();
        }
        try
        {
            var key = GetOrCreateKeyLocked();
            var nonce = Convert.FromBase64String(record.SecretNonce);
            var ciphertext = Convert.FromBase64String(record.SecretCiphertext);
            var tag = Convert.FromBase64String(record.SecretTag);
            if (nonce.Length != NonceBytes || tag.Length != TagBytes)
            {
                throw new InvalidDataException("账户密文 nonce/tag 长度无效");
            }
            var plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, Aad(record.Id));
            return JsonSerializer.Deserialize(plaintext, AccountJsonContext.Default.AccountSecret)
                   ?? new AccountSecret();
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or JsonException)
        {
            throw new InvalidDataException($"账户 {record.Id} 凭据解密失败", exception);
        }
    }

    private (string Nonce, string Ciphertext, string Tag) EncryptLocked(
        string id,
        AccountSecret secret)
    {
        var key = GetOrCreateKeyLocked();
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(secret, AccountJsonContext.Default.AccountSecret);
        var nonce = new byte[NonceBytes];
        RandomNumberGenerator.Fill(nonce);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagBytes];
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, Aad(id));
        CryptographicOperations.ZeroMemory(plaintext);
        return (Convert.ToBase64String(nonce),
                Convert.ToBase64String(ciphertext),
                Convert.ToBase64String(tag));
    }

    private byte[] GetOrCreateKeyLocked()
    {
        if (_key is not null) return _key;
        var directory = Path.GetDirectoryName(KeyPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
            RestrictDirectory(directory);
        }
        if (File.Exists(KeyPath))
        {
            _key = KeyProtection.Unprotect(File.ReadAllBytes(KeyPath));
            if (_key.Length != KeyBytes)
            {
                throw new InvalidDataException($"账户密钥长度必须为 {KeyBytes} 字节: {KeyPath}");
            }
            RestrictFile(KeyPath);
            return _key;
        }
        var key = RandomNumberGenerator.GetBytes(KeyBytes);
        var temporary = KeyPath + ".tmp";
        File.WriteAllBytes(temporary, KeyProtection.Protect(key));
        RestrictFile(temporary);
        File.Move(temporary, KeyPath);
        RestrictFile(KeyPath);
        _key = key;
        return _key;
    }

    private static byte[] Aad(string id) =>
        Encoding.UTF8.GetBytes($"tqsdk-account-v1|{id}");

    private static void RestrictDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 权限收紧是纵深防御；失败不阻止保险箱使用，但文件内容仍为密文。
        }
    }

    private static void RestrictFile(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 同上：调用方已在私有目录内写文件。
        }
    }
}
