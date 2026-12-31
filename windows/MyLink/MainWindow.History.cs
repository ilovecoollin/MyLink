using System.Windows.Forms;

namespace MyLink;

public partial class MainWindow
{
    private const string NormalEnd = "正常結束", LostLink = "網路中斷", IdleEnd = "閒置逾時",
        NotAccepted = "未建立連線", Denied = "已拒絕", BadPassword = "驗證失敗";
    private static string IdMethod(bool password, bool once) => once ? "ID 一次性密碼" :
        password ? "ID 無人值守" : "ID 連線";

    private void LogAttempt(string peer, bool outgoing, string method, string result)
    {
        Security.Record(new Visit(Guid.NewGuid(), DateTimeOffset.Now, peer, outgoing, method, -1, result));
    }

    private void LogInvitation(Invitation pending, string result) =>
        LogAttempt(AssistIdentity.Format(pending.Peer), pending.Viewer, IdMethod(pending.Password, pending.Once), result);

    private void LogCall(Call c, string? result = null)
    {
        string method = c.Ip != null ? "IP 直連" : c.Quick ? IdMethod(c.PasswordAccess, c.Once) : "管理模式";
        if (c.Ready && result == null)
        {
            c.Started = DateTimeOffset.Now;
            c.StartTick = Environment.TickCount64;
        }
        // An unclosed start record is not evidence of a clean disconnect.
        Security.Record(new Visit(c.VisitId, c.Started, c.Peer.Name, c.Viewer, method,
            !c.Ready || result == null ? -1 : Math.Max(0, Environment.TickCount64 - c.StartTick) / 1000,
            result ?? "未正常結束"));
        if (result == null && !c.Viewer && registerNumber && tray != null)
        {
            try
            {
                tray.ShowBalloonTip(5000, c.ViewOnly ? "MyLink 正在分享畫面" : "MyLink 遠端控制已開始",
                    $"{c.Peer.Name} · {method}。可從通知區隨時停止分享。", ToolTipIcon.Info);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* The red tray indicator stays visible. */ }
        }
    }
}
