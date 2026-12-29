using Forehold.Connections;

namespace Forehold.Desktop;

internal sealed partial class Avatars
{
    const int Version = 1;

    internal static Avatars Load(string path, IEnumerable<Profile> profiles)
    {
        var result = new Avatars();
        if (!File.Exists(path)) return result;
        using var file = File.OpenRead(path);
        if (file.Length > Budget + DesktopFiles.MaxProfiles * 18 + 8) throw new InvalidDataException();
        using var reader = new BinaryReader(file);
        if (reader.ReadInt32() != Version) throw new InvalidDataException();
        int count = reader.ReadInt32();
        if (count is < 0 or > DesktopFiles.MaxProfiles) throw new InvalidDataException();
        var live = profiles.Where(p => p.Target is KubeconfigTarget).Select(p => p.Id).ToHashSet();
        for (int i = 0; i < count; i++)
        {
            var id = new Guid(reader.ReadBytes(16));
            var icon = (AvatarIcon)reader.ReadByte();
            int side = reader.ReadByte();
            if (side > AvatarImage.Edge) throw new InvalidDataException();
            int length = side * side * 4;
            var pixels = length == 0 ? null : reader.ReadBytes(length);
            if (pixels != null && pixels.Length != length) throw new InvalidDataException();
            if (live.Remove(id)) result.Put(id, new(icon, pixels));
        }
        if (file.Position != file.Length) throw new InvalidDataException();
        return result;
    }

    internal void Save(string path)
    {
        var temp = path + "." + Guid.NewGuid();
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new BinaryWriter(new FileStream(temp, options)))
            {
                writer.Write(Version);
                writer.Write(entries.Count);
                foreach (var (id, avatar) in entries)
                {
                    writer.Write(id.ToByteArray());
                    writer.Write((byte)avatar.Icon);
                    writer.Write((byte)avatar.Side);
                    if (avatar.Pixels != null) writer.Write(avatar.Pixels);
                }
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
