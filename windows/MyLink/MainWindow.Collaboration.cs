using System.Windows;
using System.Windows.Threading;

namespace MyLink;

public partial class MainWindow
{
    private readonly DispatcherTimer collabTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Collaboration? meeting;
    private PersonalService? coordinator;
    private Profile? hostLogin;
    private Guid meetingInstance;
    private string? claim, ticket;
    private int generation, ticks;
    private bool checking, invitedFromWelcome;

    private void ResetCollaboration()
    {
        generation++;
        collabTimer.Stop();
        collabTimer.Tick -= CollaborationTick;
        meeting = null;
        coordinator = null;
        hostLogin = null;
        claim = ticket = null;
        checking = false;
        ticks = 0;
        InviteBox.Clear();
        AliasBox.Clear();
        ShareLink.Clear();
        InviteParties.Text = InviteStatus.Text = CheckDigits.Text = InviteAddress.Text = "";
        CollabInfo.Visibility = MatchButton.Visibility = ShareInvitation.Visibility = EndButton.Visibility = Visibility.Collapsed;
        ReturnButton.Visibility = Visibility.Visible;
    }

    private void StartCollaboration(object sender, RoutedEventArgs e) => NavigateAway("開啟同事協作", OpenCollaboration);

    private void OpenCollaboration()
    {
        invitedFromWelcome = WelcomePage.Visibility == Visibility.Visible;
        HidePair();
        SecretBox.Clear();
        Page(CollabPage);
        (directory == null ? ReceiveOption : SendOption).IsChecked = true;
        FilePurpose.IsChecked = true;
        ConfigureInvite();
        if (invitedFromWelcome)
        {
            Section.Text = "同事協作";
            SideTitle.Text = "核對同事邀請";
            SideNote.Text = "請向同事確認邀請來源。收到邀請的電腦不需要建立 Cloudflare 服務。";
        }
    }

    private void ConfigureInvite()
    {
        ResetCollaboration();
        var receiving = ReceiveOption.IsChecked == true;
        CollabModes.Visibility = VisibleIf(directory != null);
        NewInvite.Visibility = AliasForm.Visibility = VisibleIf(!receiving);
        ReceivedInvite.Visibility = VisibleIf(receiving);
        SendButton.Content = receiving ? "接受並核對" : "產生一次性邀請";
    }

    private void CollabModeChanged(object sender, RoutedEventArgs e) => ConfigureInvite();

    private void ReturnFromCollaboration(object sender, RoutedEventArgs e)
    {
        ResetCollaboration();
        if (directory != null) Page(DevicesPage);
        else if (invitedFromWelcome) Welcome();
        else Settings();
    }

    private async void PreviewInvitation(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var link = InvitationLink.Parse(InviteBox.Text);
        coordinator = open(link.Address);
        hostLogin = null;
        meetingInstance = link.Instance;
        claim = link.Secret;
        await Advance("preview", new { invite = claim });
    }, "正在檢查邀請來源…");

    private async void SubmitInvitation(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        string name = PersonalService.Label(AliasBox.Text);
        if (ReceiveOption.IsChecked == true)
        {
            if (meeting == null || claim == null) return;
            await Advance("accept", new { name, invite = claim, purpose = meeting.Purpose });
        }
        else
        {
            if (!synced || directory == null || target == null)
                throw new ClientError("請等待即時同步後再邀請。");
            coordinator = service;
            hostLogin = target;
            meetingInstance = target.Instance;
            await Advance("create", new { name, purpose = FilePurpose.IsChecked == true ? "file" : "assist" });
        }
    });

    private object Identity() => new { id = meeting!.Id, ticket, code = meeting.Code, purpose = meeting.Purpose };

    private async void Match(object sender, RoutedEventArgs e)
    {
        if (meeting != null) await Run(() => Advance("confirm", Identity()));
    }

    private async void EndCollaboration(object sender, RoutedEventArgs e)
    {
        if (meeting == null) return;
        bool decline = hostLogin == null && ticket == null;
        await Run(() => decline ? Advance("decline", new { invite = claim }) : Advance("stop", Identity()));
    }

    private void CopyInvitation(object sender, RoutedEventArgs e) => Copy(ShareLink.Text);

    private async Task Advance(string action, object payload)
    {
        var client = coordinator!;
        bool poll = action == "status";
        int version = poll ? generation : ++generation;
        checking = true;
        try
        {
            var next = await client.Collaborate(hostLogin, meetingInstance, action, payload);
            if (version != generation) return;
            if (next == null)
            {
                ConfigureInvite();
                Notice(action == "decline" ? "已拒絕邀請。" : "本次協作已結束。");
                return;
            }
            if (meeting != null && (meeting.Id != next.Id || meeting.Purpose != next.Purpose ||
                meeting.Sender != next.Sender || meeting.Expires != next.Expires ||
                (meeting.Code != null && (meeting.Code != next.Code || meeting.Guest != next.Guest))))
                throw new ClientError("邀請內容已變更，停止核對。");
            if (action == "create") ShareLink.Text = $"{client.Address}/#mli1={meetingInstance:D}.{next.Invite}";
            if (action == "accept") { ticket = next.Ticket; claim = null; }
            meeting = next with { Invite = null, Ticket = null };
            RenderInvitation();
            if (!collabTimer.IsEnabled)
            {
                collabTimer.Tick += CollaborationTick;
                collabTimer.Start();
            }
        }
        catch (Exception ex)
        {
            if (version != generation) return;
            ConfigureInvite();
            Notice(Explain(ex), true);
        }
        finally { if (version == generation) checking = false; }
    }

    private void RenderInvitation()
    {
        var row = meeting!;
        bool preview = hostLogin == null && row.Phase == "open";
        bool sharing = hostLogin != null && row.Phase == "open";
        bool agreed = hostLogin != null ? row.HostConfirmed : row.GuestConfirmed;
        CollabModes.Visibility = NewInvite.Visibility = ReceivedInvite.Visibility = Visibility.Collapsed;
        AliasForm.Visibility = VisibleIf(preview);
        CollabInfo.Visibility = EndButton.Visibility = Visibility.Visible;
        ReturnButton.Visibility = VisibleIf(preview);
        ShareInvitation.Visibility = VisibleIf(sharing);
        InviteBox.Clear();
        if (!sharing) ShareLink.Clear();
        InvitePurpose.Text = row.Purpose == "assist" ? "請求協助  ·  邀請方需要幫忙" : "只傳檔案  ·  邀請方預計傳檔";
        InviteAddress.Text = coordinator!.Address;
        InviteParties.Text = "邀請方  " + row.Sender + (row.Guest == null ? "" : "\n受邀方  " + row.Guest);
        CheckDigits.Visibility = VisibleIf(row.Phase == "checking");
        CheckDigits.Text = row.Code ?? "";
        MatchButton.Visibility = VisibleIf(row.Phase == "checking" && !agreed);
        EndButton.Content = preview ? "拒絕邀請" : sharing ? "撤銷邀請" : "結束協作";
        InviteStatus.Text = row.Phase switch
        {
            "open" when preview => "先核對邀請人、服務網址與用途，再決定是否接受。",
            "open" => "私下傳給一位同事。對方可在 Windows 版貼上連結，或在瀏覽器開啟。",
            "ready" => "雙方已確認，本次協作成立。",
            _ when agreed => "已確認，等候對方核對。",
            _ => "請透過校內電話或當面核對雙方別名、用途與六位數字。資料不符請立即結束。"
        };
        UpdateRemaining();
    }

    private void UpdateRemaining()
    {
        var seconds = (meeting!.Expires - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 999) / 1000;
        if (seconds <= 0)
        {
            ConfigureInvite();
            Notice("邀請已過期，請重新邀請。", true);
            return;
        }
        InviteClock.Text = $"剩餘 {seconds / 60}:{seconds % 60:00}";
    }

    private async void CollaborationTick(object? sender, EventArgs e)
    {
        if (meeting == null) return;
        UpdateRemaining();
        if (meeting == null || busy || checking || ++ticks % 4 != 0 || (hostLogin == null && ticket == null)) return;
        await Advance("status", Identity());
    }
}
