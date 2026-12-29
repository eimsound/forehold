using System.Globalization;
using System.Text;

namespace Forehold.Desktop;

// Stored values are stable. No path, URI, markup or encoded source image.
internal enum AvatarIcon : byte { Auto, Server, Cloud, Box, Database, Globe, Terminal, Shield, Rocket, Branch, Apps }

internal sealed record Avatar(AvatarIcon Icon = AvatarIcon.Auto, byte[]? Pixels = null)
{
    internal static readonly Avatar Automatic = new();
    internal int Side => (int)Math.Sqrt((Pixels?.Length ?? 0) / 4);

    internal static string Initials(string name)
    {
        static bool Separator(char c) => char.IsWhiteSpace(c) || c is '.' or '_' or '/' or '-';
        int i = 0;
        while (i < name.Length && Separator(name[i])) i++;
        if (i == name.Length) return "?";
        var first = StringInfo.GetNextTextElement(name, i);
        var code = first.EnumerateRunes().First().Value;
        if (code is >= 0x3400 and <= 0x4dbf or >= 0x4e00 and <= 0x9fff or >= 0xf900 and <= 0xfaff
            or >= 0x20000 and <= 0x2fa1f or >= 0x30000 and <= 0x3347f or 0x3005 or 0x3007) return first;
        i += first.Length;
        int second = i;
        while (i < name.Length && !Separator(name[i])) i++;
        var end = i;
        while (i < name.Length && Separator(name[i])) i++;
        if (i == name.Length) i = second < end ? second : name.Length;
        return (first + (i < name.Length ? StringInfo.GetNextTextElement(name, i) : "")).ToUpperInvariant();
    }
}

internal sealed class AvatarLimitException : Exception;

internal sealed partial class Avatars
{
    internal const int Budget = 8 * 1024 * 1024;
    readonly Dictionary<Guid, Avatar> entries = [];
    int bytes;

    internal Avatar this[Guid id] => entries.GetValueOrDefault(id, Avatar.Automatic);

    internal void Put(Guid id, Avatar value)
    {
        if (id == Guid.Empty || !Enum.IsDefined(value.Icon) || value.Pixels is { } pixels &&
            (value.Icon != AvatarIcon.Auto || value.Side is < 1 or > AvatarImage.Edge ||
             pixels.Length != value.Side * value.Side * 4)) throw new InvalidDataException();
        int size = bytes - (this[id].Pixels?.Length ?? 0) + (value.Pixels?.Length ?? 0);
        if (size > Budget || entries.Count >= DesktopFiles.MaxProfiles && !entries.ContainsKey(id) && value != Avatar.Automatic)
            throw new AvatarLimitException();
        if (value == Avatar.Automatic) entries.Remove(id);
        else entries[id] = value;
        bytes = size;
    }
}
