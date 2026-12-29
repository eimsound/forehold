using Fuju.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Forehold.Desktop;

internal static class AvatarImage
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    internal const int Edge = 128;

    internal static async Task<byte[]> Read(Stream input, CancellationToken token)
    {
        long limit = input.CanSeek ? input.Length : MaxBytes;
        if (limit is <= 0 or > MaxBytes) throw new InvalidDataException();
        // Read one extra byte to reject growth after the length check.
        var bytes = new byte[limit + 1];
        var count = await input.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        if (count == 0 || count > limit) throw new InvalidDataException();
        return bytes[..count];
    }

    static void Check(int width, int height)
    {
        if (width is < 1 or > 4096 || height is < 1 or > 4096 || width * height > 4_194_304)
            throw new InvalidDataException();
    }

    // A platform (particularly a browser) can decode even for ReadInfo. Bound the
    // actual frame first, independently of extension, MIME and requested output size.
    internal static void Inspect(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 12 or > MaxBytes) throw new InvalidDataException();
        if (PngDecoder.IsPng(bytes))
        {
            bytes = bytes[8..];
            if (bytes.Length < 25 || ReadUInt32BigEndian(bytes) != 13 || !bytes[4..8].SequenceEqual("IHDR"u8))
                throw new InvalidDataException();
            Check(ReadInt32BigEndian(bytes[8..]), ReadInt32BigEndian(bytes[12..]));
            bytes = bytes[25..];
            while (bytes.Length >= 12)
            {
                int n = ReadInt32BigEndian(bytes);
                var chunk = bytes[4..8];
                if (n < 0 || n > bytes.Length - 12 || chunk.SequenceEqual("IHDR"u8) || chunk.SequenceEqual("acTL"u8)
                    || chunk.SequenceEqual("fcTL"u8) || chunk.SequenceEqual("fdAT"u8)) throw new InvalidDataException();
                if (chunk.SequenceEqual("IEND"u8) && n == 0 && bytes.Length == 12) return;
                bytes = bytes[(12 + n)..];
            }
        }
        else if (bytes is [255, 216, 255, ..])
        {
            bytes = bytes[2..];
            bool frame = false;
            while (bytes.Length >= 4 && bytes[0] == 255)
            {
                if (bytes[1] == 255) { bytes = bytes[1..]; continue; }
                var marker = bytes[1];
                int n = ReadUInt16BigEndian(bytes[2..]);
                if (n < 2 || n > bytes.Length - 2) throw new InvalidDataException();
                if (marker == 0xda && frame) return;
                if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
                {
                    if (frame || n < 8 || marker > 0xc2) throw new InvalidDataException();
                    Check(ReadUInt16BigEndian(bytes[7..]), ReadUInt16BigEndian(bytes[5..]));
                    frame = true;
                }
                bytes = bytes[(2 + n)..];
            }
        }
        else if (bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8) &&
            ReadInt32LittleEndian(bytes[4..]) == bytes.Length - 8)
        {
            bytes = bytes[12..];
            int width = 0, height = 0;
            bool frame = false;
            while (bytes.Length >= 8)
            {
                int n = ReadInt32LittleEndian(bytes[4..]);
                if (n < 0 || n > bytes.Length - 8 || (n & 1) + n > bytes.Length - 8) throw new InvalidDataException();
                var chunk = bytes[..4];
                var data = bytes.Slice(8, n);
                if (chunk.SequenceEqual("ANIM"u8) || chunk.SequenceEqual("ANMF"u8)) throw new InvalidDataException();
                if (chunk.SequenceEqual("VP8X"u8))
                {
                    if (n != 10 || width != 0 || frame || (data[0] & 2) != 0) throw new InvalidDataException();
                    width = 1 + (ReadInt32LittleEndian(data[3..]) >>> 8);
                    height = 1 + (ReadInt32LittleEndian(data[6..]) >>> 8);
                    Check(width, height);
                }
                if (chunk.SequenceEqual("VP8 "u8) || chunk.SequenceEqual("VP8L"u8))
                {
                    if (frame) throw new InvalidDataException();
                    var (w, h) = chunk[3] switch
                    {
                        (byte)' ' when n >= 10 && data is [_, _, _, 157, 1, 42, ..] =>
                            (ReadUInt16LittleEndian(data[6..]) & 16383, ReadUInt16LittleEndian(data[8..]) & 16383),
                        (byte)'L' when n >= 5 && data[0] == 47 =>
                            (1 + (ReadUInt16LittleEndian(data[1..]) & 16383), 1 + ((ReadInt32LittleEndian(data[1..]) >> 14) & 16383)),
                        _ => throw new InvalidDataException()
                    };
                    Check(w, h);
                    if (width != 0 && (width != w || height != h)) throw new InvalidDataException();
                    frame = true;
                }
                bytes = bytes[(8 + n + (n & 1))..];
            }
            if (frame && bytes.IsEmpty) return;
        }
        throw new InvalidDataException();
    }

    internal static async Task<Avatar> Decode(byte[] bytes, IImageDecoder decoder, CancellationToken token)
    {
        Inspect(bytes);
        var info = await decoder.ReadInfoAsync(bytes, token);
        Check(info.Width, info.Height);
        if (info.IsAnimated) throw new InvalidDataException();
        var image = await decoder.DecodeAsync(bytes, new(Edge, Edge), token);
        Check(image.Width, image.Height);
        if (image.Frames.Length != 1) throw new InvalidDataException();
        int side = Math.Min(image.Width, image.Height);
        int start = ((image.Height - side) / 2 * image.Width + (image.Width - side) / 2) * 4;
        var square = new byte[side * side * 4];
        for (int y = 0; y < side; y++)
            image.Frames[0].Pixels.AsSpan(start + y * image.Width * 4, side * 4).CopyTo(square.AsSpan(y * side * 4));
        return new(Pixels: side <= Edge ? square : ImagePixels.Downsample(square, side, side, Edge, Edge));
    }
}
