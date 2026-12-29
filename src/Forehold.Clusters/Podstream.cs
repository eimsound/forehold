namespace Forehold.Clusters;

internal enum PodStreamMode
{
    NoStream = 0, Follow = 1, Sh = 2, Bash = 3
}

internal sealed class PodStreamSize
{
    public uint Columns { get; set; }
    public uint Rows { get; set; }

    public PodStreamSize Clone() => (PodStreamSize)MemberwiseClone();
}

internal sealed class PodStreamOpen
{
    public string Namespace { get; set; } = "";
    public string Name { get; set; } = "";
    public string Uid { get; set; } = "";
    public string Container { get; set; } = "";
    int? restarts;
    public int Restarts { get => restarts ?? default; set => restarts = value; }
    public bool HasRestarts => restarts.HasValue;
    public void ClearRestarts() => restarts = null;
    public string RuntimeId { get; set; } = "";
    public PodStreamMode Mode { get; set; }
    public PodStreamSize? Size { get; set; }

    public PodStreamOpen Clone()
    {
        var copy = (PodStreamOpen)MemberwiseClone();
        copy.Size = Size?.Clone();
        return copy;
    }
}

internal sealed class PodStreamFrame
{
    public ReadOnlyMemory<byte> Data { get; set; }
    public State End { get; set; }
    int? exitCode;
    public int ExitCode { get => exitCode ?? default; set => exitCode = value; }
    public bool HasExitCode => exitCode.HasValue;
    public void ClearExitCode() => exitCode = null;
    public byte Channel { get; set; }
    public string Diagnostic { get; set; } = "";

    public PodStreamFrame Clone()
    {
        var copy = (PodStreamFrame)MemberwiseClone();
        copy.Data = Data.ToArray();
        return copy;
    }
}
