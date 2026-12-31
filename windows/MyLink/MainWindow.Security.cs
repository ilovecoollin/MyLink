using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MyLink;

public partial class MainWindow
{
    internal LocalSecurity Security => QuickIdentity.Security;
    private HostPolicy Policy => Security.Policy;
    private bool SafetyOpen => SecurityPanel.Visibility == Visibility.Visible;
    private bool generatingCode;
    private Button? pendingClear;
    private AccessVerifier? oneTime;
    private long codeExpires;
    private readonly DispatcherTimer codeClock = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool CodeValid => oneTime != null && Environment.TickCount64 < codeExpires;
    private bool CanGenerate => CanAssist && assist!.SupportsAccess && !QuickIdentity.Paused &&
        !QuickIdentity.Locked && Policy.Screen && OnHome && (!Policy.TrustedOnly || Policy.Trusted.Length != 0);

    private void OpenSecurity(object sender, RoutedEventArgs e)
    {
        if (call != null || invitation != null || ipDial != null || ipChecking || savingIp || busy ||
            IpSetup.IsVisible || !MenuOpen) { FeatureStatus.Text = "請先完成目前的連線或設定。"; return; }
        FeatureMenu.Visibility = Visibility.Collapsed;
        SecurityPanel.Visibility = Visibility.Visible;
        SecurityTab(PolicyTab, e);
        ExitSecurity.Focus();
    }

    private void SecurityKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (pendingClear != null) SecurityTab(HistoryPage.IsVisible ? HistoryTab : TrustTab, e);
        else CloseSecurity(sender, e);
    }

    private void CloseSecurity(object sender, RoutedEventArgs e)
    {
        if (generatingCode) return;
        CodeText.Text = TrustId.Text = "";
        SecurityPanel.Visibility = Visibility.Collapsed;
        Dashboard.IsEnabled = true;
        FeatureButton.Focus();
        RefreshAssist();
    }

    private void InfoSafety(string text, bool error = false)
    {
        pendingClear = null;
        ConfirmSecurity.Visibility = Visibility.Collapsed;
        SafetyStatus.Text = text;
        SafetyStatus.Foreground = error ? Brushes.Firebrick : (Brush)Resources["Quiet"];
    }

    private void SecurityTab(object sender, RoutedEventArgs e)
    {
        foreach (var (button, page) in new (Button, FrameworkElement)[] {
            (PolicyTab, PolicyPage), (CodeTab, CodePage), (TrustTab, TrustPage), (HistoryTab, HistoryPage) })
        {
            bool selected = sender == button;
            page.Visibility = VisibleIf(selected);
            if (selected)
            {
                button.Background = (Brush)Resources["Blue"];
                button.Foreground = Brushes.White;
            }
            else { button.ClearValue(BackgroundProperty); button.ClearValue(ForegroundProperty); }
        }
        InfoSafety("設定與歷程只保存在這台電腦的 Windows 帳戶。分享期間請用通知區停止控制。");
        LoadPolicy();
        if (sender == TrustTab) LoadSaved();
        if (sender == CodeTab) RenderCode();
        if (sender == HistoryTab) FilterLog(sender, e);
    }

    private void LoadPolicy()
    {
        var p = Policy;
        ShareScreen.IsChecked = p.Screen;
        ShareInput.IsChecked = p.Input;
        ShareAudio.IsChecked = p.Audio;
        ShareText.IsChecked = p.Text;
        ShareImport.IsChecked = p.Import;
        ShareExport.IsChecked = p.Export;
        ScreenOptions.IsEnabled = p.Screen;
        ClipboardOptions.IsEnabled = p.Input;
        TrustedOnly.IsChecked = p.TrustedOnly;
        TrustList.ItemsSource = p.Trusted.Select(AssistIdentity.Format).ToArray();
        TrustList.SelectedIndex = p.Trusted.Length == 0 ? -1 : 0;
        TrustRemove.IsEnabled = p.Trusted.Length > 0;
        TrustSummary.Text = $"已信任 {p.Trusted.Length} 個 ID。管理模式請在「我的裝置」移除配對。";
        if (Security.PolicyError) InfoSafety("無法讀取安全設定，已拒絕所有連入。請確認檔案權限後重新設定。", true);
    }

    private void ApplyPolicy(HostPolicy next)
    {
        if (!SafetyOpen || call != null || invitation != null || ipDial != null || generatingCode) { LoadPolicy(); return; }
        try
        {
            Security.Save(next);
            if (!next.Screen) ClearCode();
            InfoSafety("已儲存，下次連入時生效。");
        }
        catch { InfoSafety("儲存失敗，仍使用原設定。如需停止接收，請關閉程式。", true); }
        LoadPolicy();
    }

    private void SetPolicy(object sender, RoutedEventArgs e) => ApplyPolicy(new(
        ShareScreen.IsChecked == true, ShareInput.IsChecked == true, ShareAudio.IsChecked == true,
        ShareText.IsChecked == true, ShareImport.IsChecked == true, ShareExport.IsChecked == true,
        TrustedOnly.IsChecked == true, Policy.Trusted));

    private void TrustChange(object sender, RoutedEventArgs e)
    {
        var id = sender == TrustRemove ? TrustList.SelectedItem as string : TrustId.Text;
        id = id?.Replace(" ", "").Replace("-", "");
        if (!AssistIdentity.Valid(id) || id == QuickIdentity.Number)
        { InfoSafety("請輸入另一台電腦的九位數 ID。", true); return; }
        var list = Policy.Trusted;
        if (sender == TrustAdd && (list.Contains(id) || list.Length >= 200))
        { InfoSafety("這個 ID 已在清單中，或已達 200 筆上限。", true); return; }
        ApplyPolicy(Policy with { Trusted = sender == TrustRemove ?
            list.Where(n => n != id).ToArray() : list.Append(id!).ToArray() });
        TrustId.Clear();
    }

    private void LoadSaved()
    {
        try
        {
            SavedDevices.ItemsSource = QuickIdentity.Recents.Items.Where(x => x.Remembered).ToArray();
            SavedDevices.SelectedIndex = SavedDevices.Items.Count == 0 ? -1 : 0;
        }
        catch { SavedDevices.ItemsSource = null; InfoSafety("無法讀取已記住的密碼。", true); }
        ForgetAll.IsEnabled = ForgetOne.IsEnabled = SavedDevices.Items.Count > 0;
    }

    private void RemovePassword(object sender, RoutedEventArgs e)
    {
        if (!SafetyOpen || call != null || SavedDevices.SelectedItem is not RecentConnections.Entry entry) return;
        try
        {
            QuickIdentity.Recents.Forget(entry.Number);
            InfoSafety("已忘記此裝置的密碼。");
            LoadSaved();
        }
        catch { InfoSafety("無法清除密碼，請確認本機寫入權限。", true); }
    }

    private void AskClear(object sender, RoutedEventArgs e)
    {
        InfoSafety(sender == EraseLog ? "確定清除全部連線歷程？最近連線卡片會保留。按 Esc 取消。" :
            "確定清除全部 ID 和 IP 已記住的密碼？下次需重新輸入。按 Esc 取消。", true);
        pendingClear = (Button)sender;
        ConfirmSecurity.Visibility = Visibility.Visible;
    }

    private void ConfirmClear(object sender, RoutedEventArgs e)
    {
        if (!SafetyOpen || call != null || pendingClear == null) return;
        try
        {
            if (pendingClear == EraseLog)
            {
                Security.Clear();
                FilterLog(sender, e);
                InfoSafety("已清除連線歷程。");
            }
            else
            {
                QuickIdentity.Recents.ForgetAll();
                InfoSafety("已清除所有記住的密碼。");
                LoadSaved();
            }
        }
        catch { InfoSafety("清除失敗，請確認本機寫入權限。", true); }
    }

    private void FilterLog(object sender, RoutedEventArgs e)
    {
        if (HistoryRows == null || !SafetyOpen) return;
        int direction = DirectionFilter.SelectedIndex;
        HistoryRows.ItemsSource = Security.History.Where(x => direction == 0 || x.Outgoing == (direction == 2)).ToArray();
        LogCount.Text = $"顯示 {HistoryRows.Items.Count} 筆   ·   保留最近 {LocalSecurity.Limit} 筆";
        InfoSafety(Security.HistoryError ? "無法讀取或儲存完整歷程，請檢查檔案權限，必要時清除歷程。" :
            "使用本機時間。未正常關閉時可能沒有結束時間。未記錄密碼、操作內容和檔名。", Security.HistoryError);
    }

    private void RenderCode()
    {
        CodeDevice.Text = QuickIdentity.Number is { } n ? "本機 ID   " + AssistIdentity.Format(n) : "本機 ID 尚未就緒";
        CreateCode.IsEnabled = !generatingCode && CanGenerate && !CodeValid;
        RevokeCode.IsEnabled = CodeValid;
        if (!CodeValid) CodeText.Text = "—";
        else if (CodeText.Text == "") CodeText.Text = "已產生";
        CodeNote.Text = CodeValid ? $"剩餘 {(codeExpires - Environment.TickCount64 + 999) / 1000} 秒" :
            generatingCode ? "正在產生…" : CanGenerate ? "尚未產生" : "請確認 ID 已連線、允許接收、信任清單及密碼未鎖定。";
    }

    private async void MakeCode(object sender, RoutedEventArgs e)
    {
        if (!SafetyOpen || !CanGenerate || generatingCode || CodeValid || QuickIdentity.Number is not { } n) return;
        generatingCode = true;
        ExitSecurity.IsEnabled = false;
        RenderCode();
        try
        {
            string value = "ML!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
            var verifier = await Task.Run(() => AssistPassword.Create(n, value));
            if (!SafetyOpen || !CanGenerate || !IsLoaded || QuickIdentity.Number != n) return;
            oneTime = verifier;
            codeExpires = Environment.TickCount64 + 600000;
            CodeText.Text = value;
            codeClock.Tick -= UpdateCode;
            codeClock.Tick += UpdateCode;
            codeClock.Start();
        }
        catch { InfoSafety("無法建立一次性密碼。", true); }
        finally { generatingCode = false; ExitSecurity.IsEnabled = true; RenderCode(); }
    }

    private static unsafe bool IsCode(System.Security.SecureString input)
    {
        if (input.Length != 19) return false;
        var ptr = System.Runtime.InteropServices.Marshal.SecureStringToGlobalAllocUnicode(input);
        try
        {
            var chars = new ReadOnlySpan<char>(ptr.ToPointer(), input.Length);
            if (!chars.StartsWith("ML!")) return false;
            foreach (var c in chars[3..]) if (!char.IsAsciiHexDigitUpper(c)) return false;
            return true;
        }
        finally { System.Runtime.InteropServices.Marshal.ZeroFreeGlobalAllocUnicode(ptr); }
    }

    private void PasswordTyped(object sender, RoutedEventArgs e)
    {
        if (RememberAccess == null) return;
        using var text = AccessPassword.SecurePassword;
        bool temporary = !IpInput && IsCode(text);
        if (temporary) RememberAccess.IsChecked = false;
        RememberAccess.IsEnabled = !temporary;
        RememberAccess.ToolTip = temporary ? "一次性密碼不會被記住。" : null;
    }

    private void CancelCode(object sender, RoutedEventArgs e) => ClearCode();
    private void ClearCode()
    {
        codeClock.Stop();
        oneTime = null;
        CodeText.Text = "";
        if (SafetyOpen) RenderCode();
        RefreshPolicyHint();
    }
    private void UpdateCode(object? sender, EventArgs e)
    {
        if (!CodeValid) ClearCode();
        else if (SafetyOpen) RenderCode();
    }

    private void RefreshPolicyHint()
    {
        PolicyHint.Text = Security.PolicyError ? "安全設定讀取失敗，已停止接受所有連入。" :
            !Policy.Screen ? "已禁止本機畫面分享，所有連入已暫停。" :
            CodeValid ? "一次性密碼生效中，原 ID 密碼暫停。可從齒輪的安全性設定作廢。" :
            Policy.TrustedOnly ? "僅接受已信任的 ID 連入。" : "";
        PolicyHint.Visibility = VisibleIf(PolicyHint.Text.Length > 0);
    }
}
