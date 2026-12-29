using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace MyLink;

// Only the local, explicitly approved helper can stage this fixed package.
// Never run a downloaded installer, import a certificate or replace a driver.
internal static class DisplayDriver
{
    private const string Url = "https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/download/26.12.3/VirtualDisplayDriver-x64.Driver.Only.zip";
    private const string Digest = "9238068C6288E05445381E7BFB111D71E1A554D44F5F9293D5156D181C83C066";
    private static readonly Dictionary<string, string> Files = new()
    {
        ["MttVDD.cat"] = "EE3501E3120210E16CF198B57CAC55B23F4AD41A58F597199D99C47D6A5F5AC8",
        ["MttVDD.dll"] = "B0E39E6EA01171F1DCA7B047D09100400F40883CE6A4FE1B37EB80AC095D7828",
        ["MttVDD.inf"] = "2CB2BBF71A3174BC37E5E12BE245EB8B767B6B3AAC0AB2B36DA55CCC61F943B9"
    };

    private static bool Verified(string path)
    {
        foreach (var (name, hash) in Files)
        {
            using var stream = File.OpenRead(Path.Combine(path, name));
            if (Convert.ToHexString(SHA256.HashData(stream)) != hash) return false;
        }
        return true;
    }

    internal static bool Staged()
    {
        string store = Path.Combine(Environment.SystemDirectory, @"DriverStore\FileRepository");
        string[] found = Directory.GetDirectories(store, "mttvdd.inf_amd64_*");
        if (found.Length == 0) return false;
        if (found.Length != 1 || !Verified(found[0])) throw new InvalidDataException();
        return true;
    }

    internal static void Unpack(byte[] bytes, string folder)
    {
        if (Convert.ToHexString(SHA256.HashData(bytes)) != Digest) throw new InvalidDataException();
        using var zip = new ZipArchive(new MemoryStream(bytes));
        foreach (string name in Files.Keys)
            zip.GetEntry(name)!.ExtractToFile(Path.Combine(folder, name));
        if (!Verified(folder)) throw new InvalidDataException();
    }

    internal static async Task Stage(CancellationToken cancel)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(40), MaxResponseContentBufferSize = 512 * 1024 };
        var bytes = await http.GetByteArrayAsync(Url, cancel).ConfigureAwait(false);
        var basePath = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var folder = Directory.CreateDirectory(Path.Combine(basePath, "MyLink-Display-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            Unpack(bytes, folder);
            cancel.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
                ArgumentList = { "/add-driver", Path.Combine(folder, "MttVDD.inf") }
            };
            using var install = Process.Start(start)!;
            await install.WaitForExitAsync().ConfigureAwait(false);
            if (install.ExitCode != 0 || !Staged()) throw new IOException();
        }
        finally
        {
            foreach (var name in Files.Keys) File.Delete(Path.Combine(folder, name));
            Directory.Delete(folder);
        }
    }
}
