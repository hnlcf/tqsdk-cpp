using TqSdk.Contracts;

namespace TqSdk.Desktop.Tests;

public sealed class AccountSelectionTests
{
    [Fact]
    public void KeepsCurrentAccountWhenStillPresent()
    {
        var accounts = Accounts("alpha", "beta");

        Assert.Equal("beta", AccountSelection.Resolve(accounts, "beta"));
    }

    [Fact]
    public void FallsBackToDefaultWhenCurrentIsMissing()
    {
        var accounts = new AccountsResponseDto
        {
            Default = "beta",
            Accounts =
            [
                new AccountInfoDto { AccountId = "alpha", Ready = true },
                new AccountInfoDto { AccountId = "beta", Ready = true },
            ],
        };

        Assert.Equal("beta", AccountSelection.Resolve(accounts, "gone"));
        Assert.Equal("beta", AccountSelection.Resolve(accounts, null));
    }

    [Fact]
    public void FallsBackToFirstAccountWhenDefaultIsBlank()
    {
        var accounts = new AccountsResponseDto
        {
            Default = "",
            Accounts =
            [
                new AccountInfoDto { AccountId = "first", Ready = true },
                new AccountInfoDto { AccountId = "second", Ready = true },
            ],
        };

        Assert.Equal("first", AccountSelection.Resolve(accounts, null));
    }

    [Fact]
    public void ReturnsNullWhenThereAreNoAccounts()
    {
        Assert.Null(AccountSelection.Resolve(new AccountsResponseDto(), null));
        Assert.Empty(AccountSelection.Ids(new AccountsResponseDto()));
    }

    [Fact]
    public void IgnoresBlankAndDuplicateIds()
    {
        var accounts = new AccountsResponseDto
        {
            Default = "alpha",
            Accounts =
            [
                new AccountInfoDto { AccountId = "alpha" },
                new AccountInfoDto { AccountId = "alpha" },
                new AccountInfoDto { AccountId = "" },
                new AccountInfoDto { AccountId = "beta" },
            ],
        };

        Assert.Equal(["alpha", "beta"], AccountSelection.Ids(accounts));
    }

    [Fact]
    public void ShowsPickerOnlyForMultipleAccounts()
    {
        Assert.False(AccountSelection.ShouldShowPicker(Accounts("alpha")));
        Assert.True(AccountSelection.ShouldShowPicker(Accounts("alpha", "beta")));
    }

    private static AccountsResponseDto Accounts(params string[] ids) => new()
    {
        Default = ids.FirstOrDefault() ?? "",
        Accounts = ids.Select(id => new AccountInfoDto { AccountId = id, Ready = true }).ToArray(),
    };
}
