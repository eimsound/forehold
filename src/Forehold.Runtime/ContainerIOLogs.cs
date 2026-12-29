using Forehold.Connections;
using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;

namespace Forehold.Runtime;

public enum LogStream { Stdout, Stderr, Combined }
public sealed record LogChunk(LogStream Channel, string Text)
{
    public override string ToString() => Channel.ToString();
}

public sealed partial class RuntimeClient
{
    public async IAsyncEnumerable<LogChunk> FollowLogsAsync(SessionLease lease, EnginePin pin,
        ContainerAttempt attempt, [EnumeratorCancellation] CancellationToken token = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(session, lease.Lifetime, token);
        var ct = stop.Token;
        HttpClient? transport = null;
        HttpResponseMessage? message = null;
        bool tty;
        Stream stream;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, prefix +
                $"containers/{ExactId(attempt.Id)}/logs?stdout=true&stderr=true&follow=true&tail=0");
            transport = StreamTransport(lease, pin);
            using var timeout = Deadline(ct);
            using var reader = await PinnedReader(lease, pin.SocketFingerprint, timeout.Token);
            if (reader.ApiVersion != ApiVersion || await reader.EngineIdentityAsync(timeout.Token) != pin.Identity)
                throw new UnauthorizedAccessException();
            tty = await reader.RunningAsync(attempt, timeout.Token);
            message = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            message.EnsureSuccessStatusCode();
            if (message.StatusCode != HttpStatusCode.OK) throw new InvalidDataException();
            stream = await message.Content.ReadAsStreamAsync(timeout.Token);
            if (await reader.RunningAsync(attempt, timeout.Token) != tty) throw new InvalidDataException();
        }
        catch (Exception e) { message?.Dispose(); transport?.Dispose(); throw Failure(e, ct); }

        using var dedicated = transport;
        using var owned = message;
        using var abort = ct.Register(message.Dispose);
        var frames = new LogReader(stream, tty, tty && !Native);
        while (true)
        {
            LogChunk? chunk;
            try { chunk = await frames.NextAsync(ct); }
            catch (Exception e) { throw Failure(e, ct); }
            lease.ThrowIfExpired();
            ct.ThrowIfCancellationRequested();
            if (chunk == null) yield break;
            yield return chunk;
        }
    }

    sealed class LogReader(Stream stream, bool tty, bool raw)
    {
        readonly byte[] buffer = new byte[8192], header = new byte[8];
        readonly char[] chars = new char[Encoding.UTF8.GetMaxCharCount(8192)], clean = new char[Encoding.UTF8.GetMaxCharCount(8192) + 1];
        readonly LogText output = new(), error = new();
        int remaining, flushed;
        bool stderr, eof;

        internal async ValueTask<LogChunk?> NextAsync(CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!raw && !eof && remaining == 0)
                {
                    if (await stream.ReadAsync(header.AsMemory(0, 1), ct) == 0) eof = true;
                    else
                    {
                        await stream.ReadExactlyAsync(header.AsMemory(1), ct);
                        remaining = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
                        if (header[0] is not (1 or 2) || (header[1] | header[2] | header[3]) != 0 ||
                            remaining is < 0 or > 16 * 1024 * 1024) throw new InvalidDataException();
                        stderr = !tty && header[0] == 2;
                        if (remaining == 0) continue;
                    }
                }
                int count = 0;
                if (!eof)
                {
                    var size = raw ? buffer.Length : Math.Min(buffer.Length, remaining);
                    count = await stream.ReadAsync(buffer.AsMemory(0, size), ct);
                    if (!raw && count == 0) throw new EndOfStreamException();
                    if (!raw) remaining -= count;
                    eof = count == 0;
                }
                if (eof)
                {
                    if (flushed == 2) return null;
                    stderr = flushed++ == 1;
                }
                var text = (stderr ? error : output).Decode(buffer.AsSpan(0, count), chars, clean, eof);
                if (text.Length > 0)
                    return new(tty ? LogStream.Combined : stderr ? LogStream.Stderr : LogStream.Stdout, text);
            }
        }
    }

    // Maintain independent UTF-8 and escape state across packet and frame boundaries.
    // Discard whole control strings, including OSC clipboard and hyperlink payloads.
    sealed class LogText
    {
        enum Escape { None, Esc, Csi, String, StringEsc, Intermediate }
        readonly Decoder decoder = Encoding.UTF8.GetDecoder();
        Escape mode;
        bool cr;

        internal string Decode(ReadOnlySpan<byte> bytes, char[] chars, char[] clean, bool flush)
        {
            var length = decoder.GetChars(bytes, chars, flush);
            int n = 0;
            foreach (char c in chars.AsSpan(0, length))
            {
                if (cr)
                {
                    if (c == '\n') clean[n++] = '\r';
                    cr = false;
                }
                if (mode is Escape.String or Escape.StringEsc)
                {
                    if (c is '\a' or '\u009c' || mode == Escape.StringEsc && c == '\\') mode = Escape.None;
                    else mode = c == '\e' ? Escape.StringEsc : Escape.String;
                    continue;
                }
                if (c == '\e') { mode = Escape.Esc; continue; }
                if (mode == Escape.Esc)
                {
                    mode = c switch
                    {
                        '[' => Escape.Csi,
                        ']' or 'P' or 'X' or '^' or '_' => Escape.String,
                        >= ' ' and <= '/' => Escape.Intermediate,
                        _ => Escape.None
                    };
                    continue;
                }
                if (mode is Escape.Csi or Escape.Intermediate)
                {
                    if (c >= (mode == Escape.Csi ? '@' : '0') && c <= '~') mode = Escape.None;
                    continue;
                }
                if (c == '\u009b') mode = Escape.Csi;
                else if (c is '\u0090' or '\u0098' or '\u009d' or '\u009e' or '\u009f') mode = Escape.String;
                else if (c == '\r') cr = true;
                else if (c is '\n' or '\t' || !char.IsControl(c) && c is not (>= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'))
                    clean[n++] = c;
            }
            return new string(clean, 0, n);
        }
    }
}
