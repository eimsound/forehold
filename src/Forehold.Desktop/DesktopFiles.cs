using Forehold.Connections;
using Forehold.Desktop.Cluster;
using Fuju.Theming;

namespace Forehold.Desktop;

internal sealed class DesktopFiles(string directory)
{
    internal const int MaxProfiles = 1024;
    readonly string profiles = Path.Combine(directory, "profiles.json");
    readonly string settings = Path.Combine(directory, "appearance");

    readonly string avatarPath = Path.Combine(directory, "avatars");
    volatile Avatars? avatars;
    internal Avatar AvatarFor(Guid id) => avatars?[id] ?? Avatar.Automatic;
    internal string? OriginalLabel(Profile p) => null;

    Avatars ReadAvatars(IEnumerable<Profile> all)
    {
        try { return Avatars.Load(avatarPath, all); }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentException or AvatarLimitException)
        {
            return new();
        }
    }

    public Profile[] Load()
    {
        if (File.Exists(profiles) && new FileInfo(profiles).Length > 8_000_000) throw new InvalidDataException();
        var all = new ProfileStore(profiles).Load();
        if (all.Length > MaxProfiles) throw new InvalidDataException();
        if (avatars == null)
        {
            try { avatars = ReadAvatars(all); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { avatars = new(); }
        }
        return all;
    }

    internal HashSet<string> KnownContexts(string path) => KnownContexts(Load(), path);

    static HashSet<string> KnownContexts(Profile[] all, string path)
    {
        var full = Path.GetFullPath(path);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return all.Where(p => p.Context != null && p.Target is null or KubeconfigTarget &&
            Path.GetFullPath(p.LocalPath).Equals(full, comparison)).Select(p => p.Context!).ToHashSet(StringComparer.Ordinal);
    }

    internal Task<Profile[]> ChangeAsync(Profile? previous, Profile? next, Avatar? avatar = null) =>
        Task.Run(() => Change(previous, next, avatar));

    internal Task<(Profile[] All, Profile[] Added)> ImportAsync(KubePreview preview, string[] names) =>
        Task.Run(() => Import(preview, names));

    internal (Profile[] All, Profile[] Added) Import(KubePreview preview, string[] names)
    {
        Directory.CreateDirectory(directory);
        using var gate = File.Open(profiles + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = Load();
        var seen = KnownContexts(current, preview.File);
        var delta = names.Where(seen.Add).ToArray();
        if (current.Length + delta.Length > MaxProfiles) throw new InvalidDataException();
        // Keep the resulting JSON within the same byte budget as Load, even for escaped Unicode paths.
        long size = File.Exists(profiles) ? new FileInfo(profiles).Length : 2;
        var pathBytes = System.Text.Json.JsonEncodedText.Encode(preview.File).EncodedUtf8Bytes.Length;
        foreach (var context in delta)
            size += 256 + pathBytes + System.Text.Json.JsonEncodedText.Encode(context).EncodedUtf8Bytes.Length;
        if (size > 8_000_000) throw new InvalidDataException();
        var added = preview.Import(new ProfileStore(profiles), names);
        return ([.. current, .. added], added);
    }

    public Profile[] Change(Profile? previous, Profile? replacement, Avatar? avatar = null)
    {
        // Serialize the read/compare/write across desktop instances.
        Directory.CreateDirectory(directory);
        using var gate = File.Open(profiles + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var all = Load().ToList();
        if (previous != null)
        {
            int index = all.IndexOf(previous);
            if (index < 0 || replacement != null && previous.Id != replacement.Id)
                throw new InvalidOperationException();
            if (replacement == null) all.RemoveAt(index);
            else all[index] = replacement;
        }
        else if (replacement != null) all.Add(replacement);
        if (all.Count > MaxProfiles) throw new InvalidDataException();
        // Escaped certificate paths can take substantially more space than their input.
        // Check the exact serialized size before replacing the last readable store.
        var staged = profiles + "." + Guid.NewGuid();
        try
        {
            new ProfileStore(staged).Save(all);
            if (new FileInfo(staged).Length > 8_000_000) throw new InvalidDataException();
            if (previous is { Target: KubeconfigTarget } && (avatar != null || replacement == null))
            {
                var updated = ReadAvatars(replacement == null ? all.Append(previous) : all);
                var old = updated[previous.Id];
                var choice = replacement == null ? Avatar.Automatic : avatar!;
                var expected = AvatarFor(previous.Id);
                if (replacement != null && (old.Icon != expected.Icon ||
                    !old.Pixels.AsSpan().SequenceEqual(expected.Pixels))) throw new InvalidOperationException();
                bool changed = old.Icon != choice.Icon || !old.Pixels.AsSpan().SequenceEqual(choice.Pixels);
                updated.Put(previous.Id, choice);
                if (changed) updated.Save(avatarPath);
                try { File.Move(staged, profiles, true); }
                catch
                {
                    if (changed)
                    {
                        updated.Put(previous.Id, old);
                        updated.Save(avatarPath);
                    }
                    throw;
                }
                avatars = updated;
            }
            else File.Move(staged, profiles, true);
        }
        finally { File.Delete(staged); }
        return [.. all];
    }

    public Appearance Preferences()
    {
        if (!File.Exists(settings) || new FileInfo(settings).Length > 4096) return new();
        var text = File.ReadAllText(settings);
        if (text.StartsWith('{')) return Appearance.Decode(text);
        var parts = text.Split('/');
        var language = parts.Length == 3 ? parts[2] switch
        {
            "zh-CN" => LanguageChoice.Chinese,
            "en" => LanguageChoice.English,
            _ => LanguageChoice.System
        } : LanguageChoice.System;
        return parts.Length is 2 or 3 && Enum.TryParse<ThemeMode>(parts[0], out var mode) && Enum.IsDefined(mode)
            ? new(mode, parts[1] == "compact", language) : new();
    }

    readonly string pages = Path.Combine(directory, "workspace-pages.json");
    internal string? ReadPages() => File.Exists(pages) && new FileInfo(pages).Length <= 1048576
        ? File.ReadAllText(pages) : null;
    internal void SavePages(string json) => Write(pages, json);
    public void Save(Appearance value) => Write(settings, value.Encode());

    void Write(string path, string content)
    {
        Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid();
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
