using MyLink;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

internal static partial class Program
{
    private static void SafetyClick(ButtonBase button)
    {
        Window.GetWindow(button)?.UpdateLayout();
        Expect(button.IsVisible && button.IsEnabled, "Unavailable " + button.Name);
        if (button is CheckBox check) check.IsChecked = check.IsChecked != true;
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static void LocalSecurityTest()
    {
        var dir = Directory.CreateTempSubdirectory("MyLink-Security-");
        var store = new ProfileStore(Path.Combine(dir.FullName, "profile"));
        var v = new MainWindow(store, _ => throw new Exception("Unexpected service"))
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -21000, Top = -21000, Opacity = 0, LocalNetworks = () => []
        };
        try
        {
            const string id = "123456789";
            var identity = v.QuickIdentity;
            identity.Features.Save(new(false, true, null));
            var recents = identity.Recents;
            recents.Connected(id, true, [1,2]);
            recents.Connected("192.168.12.35:21120", true, [3,4], new string('A',64));
            recents.Organize(id, new(true), identity.Groups);
            var s = v.Security;
            Expect(s.Policy.Screen && s.Policy.Flags == 31 && !s.Policy.TrustedOnly, "Old settings");
            var day = DateTimeOffset.Now.Date.AddHours(9);
            s.Record(new(Guid.NewGuid(), day, "辦公室", false, "管理模式", 1484, "正常結束"));
            s.Record(new(Guid.NewGuid(), day.AddMinutes(51), "192.168.12.35", true, "IP 直連", 154, "網路中斷"));
            s.Record(new(Guid.NewGuid(), day.AddHours(1), "123 456 789", false, "ID 連線", -1, "已拒絕"));
            v.Show();
            v.StartHome(null);
            SafetyClick(v.FeatureButton);
            SafetyClick(v.OpenSafety);
            SafetyClick(v.ShareExport);
            SafetyClick(v.ShareAudio);
            Preview(v, "security-permissions");
            Expect(!s.Policy.Export && s.Policy.Import && !s.Policy.Audio, "Permission mix");
            SafetyClick(v.ShareScreen);
            Expect(!s.Policy.Screen && !v.ShareInput.IsEnabled, "Screen master switch");
            SafetyClick(v.ShareScreen);
            SafetyClick(v.TrustTab);
            SafetyClick(v.TrustedOnly);
            Expect(!s.Policy.AcceptId(id), "Empty allowlist");
            v.TrustId.Text = "123 456 789";
            SafetyClick(v.TrustAdd);
            Preview(v, "security-trust");
            Expect(s.Policy.AcceptId(id) && !s.Policy.AcceptId("234567898"), "Allowlist");
            SafetyClick(v.TrustRemove);
            Expect(!s.Policy.AcceptId(id), "Remove did not revoke");
            SafetyClick(v.ForgetAll);
            Expect(recents.Items.All(i => i.Remembered), "Unconfirmed erase");
            SafetyClick(v.ConfirmSecurity);
            Expect(store.Companion.Recents.Items is { Count:2 } items && items.All(i => !i.Remembered)
                && items.Any(i => i.Favorite && i.Number == id), "Forget all damaged metadata");
            SafetyClick(v.HistoryTab);
            Preview(v, "security-history");
            v.DirectionFilter.SelectedIndex = 1;
            Expect(v.HistoryRows.Items.Count == 2 && store.Companion.Security.History.Count == 3, "Filtering");
            var reopened = store.Companion.Security;
            Expect(reopened.Policy is { Export:false, Audio:false, Import:true, TrustedOnly:true } &&
                reopened.History.Last().Duration == "00:24:44", "Restart");
            SafetyClick(v.EraseLog);
            SafetyClick(v.ConfirmSecurity);
            Expect(store.Companion.Security.History.Count == 0 && recents.Items.Count == 2, "Log erase affected cards");
            var file = Directory.GetFiles(dir.FullName, "*.security").Single();
            for (int i = 0; i < 301; i++)
                s.Record(new(Guid.NewGuid(), day.AddMinutes(i), $"裝置 {i}", false, "管理模式", -1, "未正常結束"));
            var latest = s.History.First();
            var closed = latest with { Seconds = 40, Result = "正常結束" };
            s.Record(closed);
            var reloaded = store.Companion.Security;
            Expect(reloaded.History.Count == 300 && reloaded.History.First() == closed
                && reloaded.History.Last().Peer == "裝置 1" && reloaded.History.Count(x => x.Key == latest.Key) == 1,
                "Incorrect log rotation or duplicate visit on close");
            File.WriteAllText(file + ".log", "damaged");
            var damagedLog = store.Companion.Security;
            Expect(damagedLog.History.Count == 0 && damagedLog.HistoryError && !damagedLog.Policy.Export &&
                !damagedLog.Policy.AcceptId(id), "Log damage reset host restrictions");
            damagedLog.Clear();
            damagedLog.Record(latest);
            Expect(store.Companion.Security.History.Single() == latest, "Explicit erase did not restore history");
            Console.WriteLine("PASS latest 300 visits, replace on close, damaged log leaves restrictions intact, explicit recovery");
            File.WriteAllText(file,"damaged");
            var failed = store.Companion.Security;
            Expect(!failed.Policy.Screen && failed.PolicyError, "Unreadable policy opened access");
            Console.WriteLine("PASS independent sharing restrictions, trusted list, history filtering and erase, bulk forgetting, restart and damaged policy");
        }
        finally { v.Close(); dir.Delete(true); }
    }
}
