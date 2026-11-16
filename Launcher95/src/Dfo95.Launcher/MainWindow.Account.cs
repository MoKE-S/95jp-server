using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Dfo95.Launcher;

public partial class MainWindow
{
    private bool _passwordPage, _revealing, _syncPassword;
    private void SetAccountPage(int page)
    {
        if (_busy) return;
        ShowPage(false);
        _registerPage = page == 1; _passwordPage = page == 2;
        LoginFields.Visibility = page == 0 ? Visibility.Visible : Visibility.Collapsed;
        RegisterFields.Visibility = page == 1 ? Visibility.Visible : Visibility.Collapsed;
        PasswordFields.Visibility = page == 2 ? Visibility.Visible : Visibility.Collapsed;
        LaunchButton.Visibility = LaunchHint.Visibility = page == 0 ? Visibility.Visible : Visibility.Collapsed;
        var tabs = new[] { NavLoginButton, NavRegisterButton, NavPasswordButton };
        for (int i = 0; i < tabs.Length; i++)
        {
            tabs[i].Foreground = Res(i == page ? "GoldBrush" : "MutedBrush");
            tabs[i].BorderBrush = i == page ? Res("GoldBrush") : Brushes.Transparent;
        }
        PasswordInput.Clear(); PasswordVisible.Clear(); RegisterPasswordBox.Clear(); RegisterConfirmBox.Clear();
        ChangeCurrentBox.Clear(); ChangeNewBox.Clear(); ChangeConfirmBox.Clear();
        _revealing = false; PasswordInput.Visibility = Visibility.Visible; PasswordVisible.Visibility = Visibility.Collapsed;
        if (page == 2 && ChangeAccountBox.Text.Length == 0) ChangeAccountBox.Text = AccountBox.Text;
        UpdateButtons();
    }
    private void NavPasswordClick(object sender, RoutedEventArgs e) => SetAccountPage(2);
    private void UpdateAccountButtons(bool locked)
    {
        NavPasswordButton.IsEnabled = !locked;
        PasswordVisible.IsEnabled = RevealPasswordButton.IsEnabled = !locked;
        ChangeAccountBox.IsEnabled = ChangeCurrentBox.IsEnabled = ChangeNewBox.IsEnabled = ChangeConfirmBox.IsEnabled = !locked;
        var check = CheckPasswordChangeInput();
        ChangeHint.Text = check.Hint;
        ChangePasswordButton.IsEnabled = !locked && !_owned && check.Ok;
    }
    private (bool Ok, string Hint) CheckPasswordChangeInput()
    {
        if (!_ready) return (false, "登录器就绪后可以修改密码。");
        if (_owned) return (false, "请先退出游戏，再修改密码。");
        if (string.IsNullOrWhiteSpace(ChangeAccountBox.Text)) return (false, "请输入账号。");
        if (ChangeCurrentBox.Password.Length == 0) return (false, "请输入原密码。");
        if (ChangeNewBox.Password.Length == 0) return (false, "请输入新密码。");
        if (ChangeConfirmBox.Password.Length == 0) return (false, "请再次输入新密码。");
        return ChangeNewBox.Password == ChangeConfirmBox.Password ? (true, "使用原密码核验，修改后请用新密码登录。")
            : (false, "两次新密码不一致。");
    }
    private void OnPasswordChangeInput(object sender, RoutedEventArgs e) { if (IsLoaded) UpdateButtons(); }
    private object PasswordChangePayload() => new
    {
        profile = Profile(), account = ChangeAccountBox.Text.Trim(), currentPassword = ChangeCurrentBox.Password,
        newPassword = ChangeNewBox.Password, confirmation = ChangeConfirmBox.Password
    };
    private async void ChangePasswordClick(object sender, RoutedEventArgs e) => await ChangePasswordAsync();
    private async Task ChangePasswordAsync()
    {
        if (_busy) return;
        var check = CheckPasswordChangeInput();
        if (!check.Ok) { ChangeHint.Text = check.Hint; return; }
        var payload = PasswordChangePayload(); var account = ChangeAccountBox.Text.Trim();
        await Work(async () =>
        {
            ChangeResult.Text = "正在修改密码…";
            try
            {
                var result = await _host.Call("changePassword", payload);
                bool changed = result.TryGetProperty("changed", out var value) && value.ValueKind == JsonValueKind.True;
                ChangeResult.Text = changed ? "密码修改成功，请使用新密码登录。" : "修改结果未确认，可用新密码尝试登录。";
                if (changed) { AccountBox.Text = account; PasswordInput.Clear(); PasswordVisible.Clear(); }
            }
            catch (Exception ex) { ChangeResult.Text = ex.Message; }
            finally { ChangeCurrentBox.Clear(); ChangeNewBox.Clear(); ChangeConfirmBox.Clear(); }
        });
    }
    private void RevealPasswordClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _revealing = !_revealing;
        if (_revealing) PasswordVisible.Text = PasswordInput.Password;
        PasswordVisible.Visibility = _revealing ? Visibility.Visible : Visibility.Collapsed;
        PasswordInput.Visibility = _revealing ? Visibility.Collapsed : Visibility.Visible;
        if (_revealing) { PasswordVisible.Focus(); PasswordVisible.CaretIndex = PasswordVisible.Text.Length; }
        else PasswordInput.Focus();
    }
    private void OnVisiblePasswordChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncPassword || !_revealing) return;
        _syncPassword = true;
        try { PasswordInput.Password = PasswordVisible.Text; }
        finally { _syncPassword = false; }
    }
    private void SyncVisiblePassword()
    {
        if (_syncPassword || PasswordVisible is null) return;
        _syncPassword = true;
        try { PasswordVisible.Text = PasswordInput.Password; }
        finally { _syncPassword = false; }
    }
}
