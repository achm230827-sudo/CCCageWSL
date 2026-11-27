using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace CCCageWSL.Host;

internal static class WslTestImage
{
    public const string Version = "3.24.4";
    public const string ArchiveName = "alpine-minirootfs-3.24.4-x86_64.tar.gz";
    public const string ArchiveSha256 = "CDAA38CB8DE3537967EE5B6C9B6CD00CC962DA2B018E6EEA48696BB274923012";
    public const string LinuxUser = "cccage-load";
    public const int LinuxUid = 20001;
    public const int LinuxGid = 20001;
    private const string Home = "home/cccage-load";
    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Readable = OwnerReadWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode DirectoryMode = Readable
        | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    public static string Build(string sourcePath, string destinationPath, Guid resourceId)
    {
        using var source = File.OpenRead(sourcePath);
        if (Convert.ToHexString(SHA256.HashData(source)) != ArchiveSha256)
        {
            throw new InvalidDataException("The Alpine input did not match the pinned SHA-256.");
        }
        source.Position = 0;

        using var compressed = new GZipStream(source, CompressionMode.Decompress);
        using var input = new TarReader(compressed);
        using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using (var archive = new TarWriter(output, leaveOpen: true))
        {
            var accounts = new HashSet<string>(StringComparer.Ordinal);
            bool homeExists = false;
            while (input.GetNextEntry(copyData: true) is { } entry)
            {
                string name = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
                switch (name.TrimEnd('/'))
                {
                    case "etc/passwd":
                        AppendAccount(archive, entry, name, accounts,
                            $"{LinuxUser}:x:{LinuxUid}:{LinuxGid}:CCCageWSL test workload:/{Home}:/sbin/nologin", Readable);
                        break;
                    case "etc/group":
                        AppendAccount(archive, entry, name, accounts, $"{LinuxUser}:x:{LinuxGid}:", Readable);
                        break;
                    case "etc/shadow":
                        AppendAccount(archive, entry, name, accounts, $"{LinuxUser}:!:0:0:99999:7:::", OwnerReadWrite);
                        break;
                    case "etc/wsl.conf":
                    case "etc/hosts":
                    case "etc/resolv.conf":
                    case "etc/cccagewsl-fixture-id":
                        break;
                    case Home:
                        throw new InvalidDataException("The Alpine image already contains the workload home.");
                    default:
                        homeExists |= name.TrimEnd('/') == "home";
                        archive.WriteEntry(entry);
                        break;
                }
            }

            if (accounts.Count != 3)
            {
                throw new InvalidDataException("The Alpine image lacks the expected account files.");
            }
            if (!homeExists)
            {
                WriteDirectory(archive, "home", DirectoryMode, 0, 0);
            }
            WriteDirectory(archive, Home, OwnerReadWrite | UnixFileMode.UserExecute, LinuxUid, LinuxGid);
            WriteText(archive, "etc/wsl.conf",
                "[automount]\nenabled=false\nmountFsTab=false\n"
                + "[interop]\nenabled=false\nappendWindowsPath=false\n"
                + "[network]\ngenerateHosts=false\ngenerateResolvConf=false\nhostname=cccage-p1-test\n"
                + $"[boot]\nsystemd=false\n[user]\ndefault={LinuxUser}\n", Readable);
            WriteText(archive, "etc/hosts", "127.0.0.1 localhost cccage-p1-test\n::1 localhost\n", Readable);
            WriteText(archive, "etc/resolv.conf", "# Prototype DNS is configured by the trusted launcher.\n", Readable);
            WriteText(archive, "etc/cccagewsl-fixture-id", $"{resourceId:D}\n", Readable);
        }

        output.Position = 0;
        return Convert.ToHexString(SHA256.HashData(output));
    }

    private static void AppendAccount(
        TarWriter archive, TarEntry entry, string name, HashSet<string> accounts, string account, UnixFileMode mode)
    {
        if (!accounts.Add(name) || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            || entry.DataStream is null)
        {
            throw new InvalidDataException($"Unexpected account file {name} in the pinned image.");
        }

        using var original = new StreamReader(entry.DataStream, leaveOpen: true);
        string text = original.ReadToEnd().TrimEnd('\n');
        foreach (string line in text.Split('\n'))
        {
            string[] fields = line.Split(':');
            if (fields[0] == LinuxUser || (name != "etc/shadow" && fields.Length > 2 && fields[2] == LinuxUid.ToString()))
            {
                throw new InvalidDataException("The Linux workload identity is already in use.");
            }
        }
        WriteText(archive, name, $"{text}\n{account}\n", mode);
    }

    private static void WriteText(TarWriter archive, string path, string text, UnixFileMode mode)
    {
        using var data = new MemoryStream(Encoding.UTF8.GetBytes(text));
        archive.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, $"./{path}")
        {
            DataStream = data,
            Mode = mode,
            ModificationTime = DateTimeOffset.UnixEpoch
        });
    }

    private static void WriteDirectory(TarWriter archive, string path, UnixFileMode mode, int uid, int gid)
    {
        archive.WriteEntry(new UstarTarEntry(TarEntryType.Directory, $"./{path}/")
        {
            Uid = uid,
            Gid = gid,
            Mode = mode,
            ModificationTime = DateTimeOffset.UnixEpoch
        });
    }
}
