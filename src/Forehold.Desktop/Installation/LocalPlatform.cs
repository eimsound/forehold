using System.Runtime.InteropServices;

namespace Forehold.Desktop.Installation;

internal static class LocalPlatform
{
    internal static LocalSystem Read()
    {
        if (OperatingSystem.IsMacOS()) return new(Platform.Mac, "macOS");
        if (OperatingSystem.IsWindows()) return new(Platform.Windows, "Windows");
        if (!OperatingSystem.IsLinux()) return new(Platform.Unsupported, Words.UnknownSystem);

        using var file = File.OpenRead(File.Exists("/etc/os-release") ? "/etc/os-release" : "/usr/lib/os-release");
        return Linux(file, TrustedBinary, Environment.GetEnvironmentVariable);
    }

    internal static LocalSystem Linux(Stream file, Func<string, bool> trusted, Func<string, string?> environment)
    {
        var unsupported = new LocalSystem(Platform.Unsupported, Words.UnsupportedLinux);
        using var reader = new StreamReader(file);
        var buffer = new char[16385];
        int length = reader.ReadBlock(buffer);
        if (length == buffer.Length) return unsupported;
        Dictionary<string, string> fields = new(StringComparer.Ordinal);
        foreach (string line in new string(buffer, 0, length).Split('\n'))
        {
            var pair = line.Trim().Split('=', 2);
            if (pair[0] is not ("ID" or "VERSION_ID" or "VARIANT_ID")) continue;
            if (pair.Length != 2) return unsupported;
            var value = pair[1];
            if (value.Length >= 2 && value[0] is '\'' or '"' && value[^1] == value[0]) value = value[1..^1];
            if (!fields.TryAdd(pair[0], value)) return unsupported;
        }

        string? version = fields.GetValueOrDefault("VERSION_ID");
        var (platform, name, tool) = (fields.GetValueOrDefault("ID"), version, fields.GetValueOrDefault("VARIANT_ID")) switch
        {
            ("debian", "12" or "13", _) => (Platform.Apt, "Debian", "/usr/bin/apt-get"),
            ("ubuntu", "22.04" or "24.04" or "26.04", _) => (Platform.Apt, "Ubuntu", "/usr/bin/apt-get"),
            ("fedora", "44" or "45", "workstation" or "kde" or "server") => (Platform.Dnf, "Fedora", "/usr/bin/dnf5"),
            _ => (Platform.Unsupported, "", "")
        };
        if (platform == Platform.Unsupported) return unsupported;
        var manual = new LocalSystem(platform, $"{name} {version}");
        if (!trusted(tool)) return manual;
        if (trusted("/usr/bin/pkexec")) return manual with { Tool = tool };

        // Jammy's Konsole predates --builtin-profile. Never inherit a custom command/profile.
        if (version == "22.04" || !trusted("/usr/bin/konsole") || !trusted("/usr/bin/sudo")) return manual;
        var display = LocalDisplay(environment);
        return display is null ? manual : manual with { Tool = tool, Terminal = display };
    }

    // Bind the handoff to the same local desktop at preview and dispatch. Never accept a remote X host.
    private static TerminalDisplay? LocalDisplay(Func<string, string?> get)
    {
        static bool Digits(string value) => value.Length is > 0 and <= 10 && value.All(char.IsAsciiDigit);

        var home = get("HOME");
        if (home?.StartsWith('/') != true) return null;
        var authority = get("XAUTHORITY");
        if (string.IsNullOrEmpty(authority)) authority = null;
        else if (!authority.StartsWith('/')) return null;

        var runtime = get("XDG_RUNTIME_DIR");
        if (runtime?.StartsWith("/run/user/", StringComparison.Ordinal) != true || !Digits(runtime[10..]))
            runtime = null;
        var wayland = get("WAYLAND_DISPLAY");
        if (runtime != null && wayland?.StartsWith("wayland-", StringComparison.Ordinal) == true && Digits(wayland[8..]))
            return new(home, runtime, wayland, null, null);

        var display = get("DISPLAY");
        if (display is not { Length: >= 2 and <= 22 } || display[0] != ':' || !display[1..].Split('.', 2).All(Digits))
            return null;
        return new(home, runtime, null, display, authority);
    }

    // Linux statx with AT_SYMLINK_NOFOLLOW. Every component must be under admin control.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Stat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int fd, string path, int flags, uint mask, out Stat stat);

    private static bool TrustedBinary(string path) =>
        Trusted("/", false) && Trusted("/usr", false) && Trusted("/usr/bin", false) && Trusted(path, true);

    private static bool Trusted(string path, bool binary)
    {
        const uint fields = 0xB; // type, mode, uid
        if (Statx(-100, path, 0x100, fields, out var stat) != 0 || (stat.Mask & fields) != fields) return false;
        return TrustedMode(stat.Uid, stat.Mode, binary);
    }

    internal static bool TrustedMode(uint uid, ushort mode, bool binary) =>
        uid == 0 && (mode & (int)(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0 &&
        (mode & 0xf000) == (binary ? 0x8000 : 0x4000) && (mode & (int)UnixFileMode.OtherExecute) != 0;
}
