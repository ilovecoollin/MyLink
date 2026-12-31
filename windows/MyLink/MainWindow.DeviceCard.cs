using System.ComponentModel;

namespace MyLink;

public partial class MainWindow
{
    private static readonly string[] TileColors = ["#7455B0", "#127D79", "#5166AE", "#A54E76", "#937048", "#386D9B", "#82569A"];
    internal static string CardColor(string id)
    {
        uint hash = 0;
        foreach (char ch in id) hash = unchecked(hash * 31 + ch);
        return TileColors[hash % TileColors.Length];
    }

    internal sealed class DeviceCard(Device device, bool local, bool owner, bool synced, string? pending, string? nickname,
        CardTag? tag = null, string? groupTitle = null)
        : INotifyPropertyChanged
    {
        public Device Device { get; private set; } = device;
        public bool Local => local;
        public CardTag? Tag => tag;
        public bool Favorite => Tag?.Favorite == true;
        public string? GroupTitle => groupTitle;
        public bool CanManage => local || owner;
        public string Original { get; private set; } = local ? pending ?? device.Name : device.Name;
        public string? Nickname { get; private set; } = nickname;
        public string Title => Nickname ?? Original;
        public string Marker => local ? "本機" : "";
        public string Subtitle => Nickname != null ? Original :
            (Device.Owner ? "管理者" : Device.Kind == "laptop" ? "筆記型電腦" : "桌上型電腦");
        private string quality = Quality(device, synced);
        public string Detail => $"{Original}  ·  {Number}\n{quality}" + (CanConnect ? "  ·  雙擊連線" : "");
        public string Color { get; private set; } = Lamp(device, synced);
        public string Number => AssistIdentity.Valid(Device.AssistId)
            ? "ID " + AssistIdentity.Format(Device.AssistId!) : "ID 等待同步";
        public string Label => Number;
        public string Tile => local ? "#365CCA" : CardColor(Device.AssistId ?? Device.Id.ToString("N"));
        public bool CanConnect { get; private set; } = !local && synced && device.Online;

        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Update(Device next, bool connected, string? pendingName, string? alias)
        {
            var original = local ? pendingName ?? next.Name : next.Name;
            var detail = Quality(next, connected);
            var color = Lamp(next, connected);
            if (Device == next && Original == original && quality == detail && Color == color && Nickname == alias) return;
            Device = next;
            CanConnect = !local && connected && next.Online;
            Original = original;
            Nickname = alias;
            quality = detail;
            Color = color;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }
}
