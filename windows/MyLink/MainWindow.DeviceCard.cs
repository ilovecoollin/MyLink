using System.ComponentModel;
using System.Windows;

namespace MyLink;

public partial class MainWindow
{
    internal sealed class DeviceCard(Device device, bool local, bool owner, bool synced, string? pending)
        : INotifyPropertyChanged
    {
        public Device Device { get; private set; } = device;
        public string Title { get; private set; } = local ? pending ?? device.Name : device.Name;
        public string Detail { get; private set; } = Quality(device, synced);
        public string Color { get; private set; } = Lamp(device, synced);
        public string Icon => Device.Kind == "laptop" ? "\uE7F8" : "\uE7F4";
        public string Number => AssistIdentity.Valid(Device.AssistId)
            ? "ID " + AssistIdentity.Format(Device.AssistId!) : "ID 等待同步";
        public string Tile => local ? "#355BCD" : !Device.Online ? "#7B8AA6" :
            Device.Kind == "laptop" ? "#087D79" : "#7652B2";
        public string Badge => (local ? "本機  ·  " : "") +
            (Device.Owner ? "管理者" : Device.Kind == "laptop" ? "筆記型電腦" : "桌上型電腦");
        public string Command => local ? "重新命名" : "移除";
        public Visibility Action => VisibleIf(local || owner);
        public bool CanConnect { get; private set; } = !local && synced && device.Online;

        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Update(Device next, bool connected, string? pendingName)
        {
            var title = local ? pendingName ?? next.Name : next.Name;
            var detail = Quality(next, connected);
            var color = Lamp(next, connected);
            if (Device == next && Title == title && Detail == detail && Color == color) return;
            Device = next;
            CanConnect = !local && connected && next.Online;
            Title = title;
            Detail = detail;
            Color = color;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }
}
