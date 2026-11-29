using TqSdk.Accounts;

namespace TqSdk.Accounts.Tests;

public sealed class AccountVaultTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "tqsdk-accounts-" + Guid.NewGuid().ToString("N"));

    public AccountVaultTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    private string VaultPath => Path.Combine(_directory, "accounts.json");
    private string KeyPath => Path.Combine(_directory, "accounts.key");

    [Fact]
    public void UpsertEncryptsSecretsAndRoundTrips()
    {
        var vault = new AccountVault(VaultPath, KeyPath);
        var record = vault.Upsert(new AccountInput
        {
            Id = "ctp-a",
            Label = "期货公司 A",
            Type = AccountType.Ctp,
            Group = "黑色",
            Enabled = true,
            AllowTransfer = true,
            BrokerId = "9999",
            UserId = "123456",
            AppId = "SHINNY_TQ_1.0",
            TdFront = "tcp://127.0.0.1:30001",
            MdFront = "tcp://127.0.0.1:30012",
            Password = "s3cret-password",
            AuthCode = "auth-code-xyz",
        });

        Assert.Equal("ctp-a", record.Id);
        Assert.Equal("期货公司 A", record.Label);
        Assert.True(record.AllowTransfer);
        var json = File.ReadAllText(VaultPath);
        Assert.DoesNotContain("s3cret-password", json, StringComparison.Ordinal);
        Assert.DoesNotContain("auth-code-xyz", json, StringComparison.Ordinal);
        Assert.Contains("secretCiphertext", json, StringComparison.Ordinal);

        var reloaded = new AccountVault(VaultPath, KeyPath);
        var secret = reloaded.GetSecret("ctp-a");
        Assert.Equal("s3cret-password", secret.Password);
        Assert.Equal("auth-code-xyz", secret.AuthCode);
        Assert.DoesNotContain("s3cret", secret.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void EditWithBlankSecretsPreservesExistingCredentials()
    {
        var vault = new AccountVault(VaultPath, KeyPath);
        vault.Upsert(new AccountInput
        {
            Id = "ctp-a",
            Label = "A",
            Type = AccountType.Ctp,
            BrokerId = "9999",
            UserId = "123",
            Password = "old-password",
            AuthCode = "old-code",
        });

        vault.Upsert(new AccountInput
        {
            Id = "ctp-a",
            Label = "A2",
            Type = AccountType.Ctp,
            BrokerId = "9999",
            UserId = "123",
            Password = "",
            AuthCode = "",
        });

        var secret = new AccountVault(VaultPath, KeyPath).GetSecret("ctp-a");
        Assert.Equal("old-password", secret.Password);
        Assert.Equal("old-code", secret.AuthCode);
        Assert.Equal("A2", vault.Find("ctp-a")?.Label);
    }

    [Fact]
    public void EditWithNewPasswordReplacesOnlyProvidedSecret()
    {
        var vault = new AccountVault(VaultPath, KeyPath);
        vault.Upsert(new AccountInput
        {
            Id = "tq-a",
            Label = "TQ",
            Type = AccountType.Tq,
            BrokerName = "simnow",
            UserId = "tq-user",
            Password = "old-password",
            TqAuthUserName = "auth-user",
            TqAuthPassword = "old-tq-auth",
        });

        vault.Upsert(new AccountInput
        {
            Id = "tq-a",
            Label = "TQ",
            Type = AccountType.Tq,
            BrokerName = "simnow",
            UserId = "tq-user",
            Password = "new-password",
        });

        var secret = new AccountVault(VaultPath, KeyPath).GetSecret("tq-a");
        Assert.Equal("new-password", secret.Password);
        Assert.Equal("auth-user", secret.TqAuthUserName);
        Assert.Equal("old-tq-auth", secret.TqAuthPassword);
    }

    [Fact]
    public void RemoveDeletesMetadataAndSecret()
    {
        var vault = new AccountVault(VaultPath, KeyPath);
        vault.Upsert(new AccountInput
        {
            Id = "ctp-a",
            Label = "A",
            Type = AccountType.Ctp,
            BrokerId = "9999",
            UserId = "123",
            Password = "password",
        });
        Assert.True(vault.Remove("ctp-a"));
        Assert.Empty(vault.Load());
        Assert.Null(vault.Find("ctp-a"));
        Assert.Throws<KeyNotFoundException>(() => vault.GetSecret("ctp-a"));
    }

    [Fact]
    public void RejectsUnsafeAccountIds()
    {
        Assert.Throws<ArgumentException>(() => AccountVault.NormalizeId("../etc/passwd"));
        Assert.Throws<ArgumentException>(() => AccountVault.NormalizeId(""));
        Assert.Throws<ArgumentException>(() => AccountVault.NormalizeId("账户"));
        Assert.Equal("ctp-a_1.2", AccountVault.NormalizeId(" ctp-a_1.2 "));
    }

    [Fact]
    public void KeyFileUsesPrivatePermissionsOnUnix()
    {
        var vault = new AccountVault(VaultPath, KeyPath);
        vault.Upsert(new AccountInput
        {
            Id = "ctp-a",
            Label = "A",
            Type = AccountType.Ctp,
            BrokerId = "9999",
            UserId = "1",
            Password = "x",
        });
        if (OperatingSystem.IsWindows()) return;
        var mode = File.GetUnixFileMode(KeyPath);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        var vaultMode = File.GetUnixFileMode(VaultPath);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, vaultMode);
    }

    [Fact]
    public void LocalAuthorizationCodeIsHashedAndVerified()
    {
        var vault = new AccountVault(VaultPath, KeyPath);
        vault.Upsert(new AccountInput
        {
            Id = "ctp-a",
            Label = "A",
            Type = AccountType.Ctp,
            BrokerId = "9999",
            UserId = "1",
            Password = "x",
            LocalAuthCode = "246810",
        });
        Assert.True(vault.HasAuthorizationCode("ctp-a"));
        Assert.True(vault.VerifyAuthorizationCode("ctp-a", "246810"));
        Assert.False(vault.VerifyAuthorizationCode("ctp-a", "000000"));
        var secret = vault.GetSecret("ctp-a");
        Assert.False(string.IsNullOrWhiteSpace(secret.LocalAuthCodeHash));
        Assert.DoesNotContain("246810", secret.LocalAuthCodeHash);

        vault.SetAuthorizationCode("ctp-a", "135790");
        Assert.True(vault.VerifyAuthorizationCode("ctp-a", "135790"));
        Assert.False(vault.VerifyAuthorizationCode("ctp-a", "246810"));
        vault.SetAuthorizationCode("ctp-a", null);
        Assert.False(vault.HasAuthorizationCode("ctp-a"));
        Assert.True(vault.VerifyAuthorizationCode("ctp-a", "anything"));
    }

    [Fact]
    public void CorruptCiphertextFailsClosed()
    {
        var vault = new AccountVault(VaultPath, KeyPath);
        vault.Upsert(new AccountInput
        {
            Id = "ctp-a",
            Label = "A",
            Type = AccountType.Ctp,
            BrokerId = "9999",
            UserId = "1",
            Password = "x",
        });
        var json = File.ReadAllText(VaultPath);
        const string marker = "\"secretCiphertext\": \"";
        var start = json.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0);
        start += marker.Length;
        var chars = json.ToCharArray();
        chars[start] = chars[start] == 'A' ? 'B' : 'A';
        File.WriteAllText(VaultPath, new string(chars));

        var vault2 = new AccountVault(VaultPath, KeyPath);
        Assert.NotNull(vault2.Find("ctp-a"));
        Assert.Throws<InvalidDataException>(() => vault2.GetSecret("ctp-a"));
    }
}
