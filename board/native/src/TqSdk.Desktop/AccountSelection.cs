using TqSdk.Contracts;

namespace TqSdk.Desktop;

/// <summary>
/// 多账户选择规则：当前账户仍存在时保持不变，否则回退到服务端默认账户，
/// 再回退到账户列表中的第一个有效 id。纯函数，便于单元测试。
/// </summary>
internal static class AccountSelection
{
    public static string[] Ids(AccountsResponseDto accounts) =>
        accounts.Accounts
            .Select(account => account.AccountId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public static string? Resolve(AccountsResponseDto accounts, string? current)
    {
        var ids = Ids(accounts);
        if (!string.IsNullOrWhiteSpace(current)
            && ids.Contains(current, StringComparer.Ordinal))
        {
            return current;
        }
        if (!string.IsNullOrWhiteSpace(accounts.Default)) return accounts.Default;
        return ids.FirstOrDefault();
    }

    public static bool ShouldShowPicker(AccountsResponseDto accounts) => Ids(accounts).Length > 1;
}
