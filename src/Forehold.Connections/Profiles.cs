using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forehold.Connections;

public sealed record Profile
{
    public Guid Id { get; }
    public string LocalPath { get; }
    public string? Context { get; }

    public ProfileTarget? Target { get; }
    public string? Label { get; }
    // Accept the retired field in strict profile files, but never write it back.
    [JsonInclude, JsonPropertyName("Production"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool LegacyFlag { get => false; init { } }
    public string? PreferredNamespace { get; }

    public Profile(Guid id, string localPath, string? context = null)
        : this(id, localPath, context, null) { }

    [JsonConstructor]
    public Profile(Guid id, string localPath, string? context, ProfileTarget? target,
        string? label = null, string? preferredNamespace = null)
    {
        if (id == Guid.Empty || (target is null
            ? !ProfileTarget.Local(localPath) || context != null && !ProfileTarget.Text(context)
            : !target.Valid(localPath, context))
            || label != null && !ProfileTarget.Text(label)
            || preferredNamespace != null && !ProfileTarget.Text(preferredNamespace))
            throw new ArgumentException("Invalid profile reference.");
        Target = target;
        Label = label;
        PreferredNamespace = preferredNamespace;
        Id = id;
        LocalPath = localPath;
        Context = context;
    }

    public static Profile ForTarget(ProfileTarget target, string localPath = "", string? context = null,
        string? label = null, string? preferredNamespace = null)
        => new(Guid.NewGuid(), localPath, context, target ?? throw new ArgumentNullException(nameof(target)),
            label, preferredNamespace);

    public static Profile Create(string localPath, string? context = null)
        => new(Guid.NewGuid(), localPath, context);
}

[JsonSerializable(typeof(Profile[]))]
[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
internal partial class ProfileJson : JsonSerializerContext;

public sealed class ProfileStore(string file)
{
    private readonly string path = StorePath(file);

    private static string StorePath(string file)
    {
        var full = Path.GetFullPath(file);
        if (!ProfileTarget.Local(full)) throw new ArgumentException("Expected a local store path.");
        return full;
    }

    public Profile[] Load()
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Validate(JsonSerializer.Deserialize(stream, ProfileJson.Default.ProfileArray));
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    public void Save(IEnumerable<Profile> profiles)
    {
        var data = Validate(profiles.ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid();
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
                JsonSerializer.Serialize(stream, data, ProfileJson.Default.ProfileArray);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    public void Update(Profile replacement)
    {
        var profiles = Load();
        var index = Array.FindIndex(profiles, p => p.Id == replacement.Id);
        if (index < 0) throw new KeyNotFoundException("Unknown profile.");
        profiles[index] = replacement;
        Save(profiles);
    }

    public Profile[] ImportContexts(string localPath, IEnumerable<string> contexts)
    {
        if (!ProfileTarget.Local(localPath)) throw new ArgumentException("Invalid kubeconfig path.");
        var profiles = Load();
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fullPath = Path.GetFullPath(localPath);
        var seen = profiles.Where(p => p.Context != null && (p.Target is null or KubeconfigTarget)
                && Path.GetFullPath(p.LocalPath).Equals(fullPath, pathComparison))
            .Select(p => p.Context!).ToHashSet(StringComparer.Ordinal);
        var added = contexts.Where(seen.Add)
            .Select(context => Profile.ForTarget(new KubeconfigTarget(), localPath, context)).ToArray();
        if (added.Length != 0) Save(profiles.Concat(added));
        return added;
    }

    private static Profile[] Validate(Profile[]? data)
    {
        if (data is null || data.Any(p => p is null) || data.DistinctBy(p => p.Id).Count() != data.Length)
            throw new InvalidDataException("Invalid or duplicate profile.");
        return data;
    }
}
