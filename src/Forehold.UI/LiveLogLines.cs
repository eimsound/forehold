using Forehold.Diagnostics;
using Fuju.LogView;

namespace Forehold.Desktop;

// Each approved source has one reader. Never publish a partial line.
internal sealed class LiveLogLines(Instance attempt, Action<Channel, string, int> emit)
{
    readonly Line?[] channels = new Line[3];

    internal void Push(LogEntry entry, int epoch)
    {
        if (entry.Source != attempt || entry.Gap != null || entry.Text == null || !Enum.IsDefined(entry.Channel))
            throw new InvalidDataException();
        int index = (int)entry.Channel;
        (channels[index] ??= new(entry.Channel, emit)).Push(entry.Text, epoch);
    }

    internal void Finish()
    {
        foreach (var line in channels) line?.Finish();
    }

    sealed class Line(Channel channel, Action<Channel, string, int> emit)
    {
        readonly System.Text.StringBuilder buffer = new();
        int epoch;
        bool overflow;

        internal void Push(string text, int current)
        {
            foreach (char c in text)
            {
                if (buffer.Length == 0) epoch = current;
                if (c == '\n') Flush(true);
                else if (buffer.Length < 65536) buffer.Append(c);
                else overflow = true;
            }
        }

        internal void Finish()
        {
            if (buffer.Length != 0) Flush(false);
        }

        void Flush(bool newline)
        {
            if (newline && buffer.Length > 0 && buffer[^1] == '\r') buffer.Length--;
            if (overflow) buffer.Append(" … ").Append(Words.LogsTruncated);
            emit(channel, buffer.ToString(), epoch);
            buffer.Clear();
            overflow = false;
        }
    }
}

internal sealed class LiveLogRing : ILogSource
{
    readonly string?[] lines = new string[DockTail.MaxLines];
    long next = 1;
    int chars;
    public int Count { get; private set; }
    internal long Evicted => next - Count - 1;
    public long KeyAt(int index) => (uint)index < Count ? next - Count + index : throw new ArgumentOutOfRangeException();
    public string GetText(long key) => key >= next - Count && key < next
        ? lines[key % lines.Length]! : throw new ArgumentOutOfRangeException();

    void Remove()
    {
        long slot = (next - Count) % lines.Length;
        chars -= lines[slot]!.Length + 1;
        lines[slot] = null;
        Count--;
    }

    internal void Append(string line)
    {
        if (line.Length >= DockTail.MaxChars) throw new InvalidDataException();
        while (Count == lines.Length || chars + line.Length >= DockTail.MaxChars) Remove();
        chars += line.Length + 1;
        lines[next++ % lines.Length] = line;
        Count++;
    }

    internal void CatchUp(LiveLogRing producer)
    {
        long first = producer.next - producer.Count;
        while (Count > 0 && next - Count < first) Remove();
        next = Math.Max(next, first);
        while (next < producer.next) Append(producer.GetText(next));
    }

    internal void Clear()
    {
        Array.Clear(lines);
        Count = chars = 0;
    }
}
