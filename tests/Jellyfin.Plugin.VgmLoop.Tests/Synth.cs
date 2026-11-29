using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.VgmLoop.Tests;

/// <summary>
/// Builds minimal but structurally valid FLAC / Ogg / MP3 / Matroska byte streams for parser tests. No real audio frames.
/// </summary>
internal static class Synth
{
    public static byte[] Comments(IEnumerable<string> entries, string vendor = "synth")
    {
        var list = entries.ToList();
        using var ms = new MemoryStream();
        WriteLe32(ms, (uint)Encoding.UTF8.GetByteCount(vendor));
        ms.Write(Encoding.UTF8.GetBytes(vendor));
        WriteLe32(ms, (uint)list.Count);
        foreach (var e in list)
        {
            var b = Encoding.UTF8.GetBytes(e);
            WriteLe32(ms, (uint)b.Length);
            ms.Write(b);
        }

        return ms.ToArray();
    }

    public static byte[] Id3(int bodySize, bool footer = false)
    {
        var tag = new byte[10 + bodySize + (footer ? 10 : 0)];
        "ID3"u8.CopyTo(tag);
        tag[3] = footer ? (byte)4 : (byte)3;
        tag[5] = footer ? (byte)0x10 : (byte)0;
        tag[6] = (byte)((bodySize >> 21) & 0x7f);
        tag[7] = (byte)((bodySize >> 14) & 0x7f);
        tag[8] = (byte)((bodySize >> 7) & 0x7f);
        tag[9] = (byte)(bodySize & 0x7f);
        return tag;
    }

    public static byte[] Flac(int rate, int channels, int bits, long total, IEnumerable<string> tags, int pictureBytes = 0, byte[]? prefix = null)
    {
        using var ms = new MemoryStream();
        if (prefix is not null)
        {
            ms.Write(prefix);
        }

        ms.Write("fLaC"u8);
        var si = new byte[34];
        si[10] = (byte)(rate >> 12);
        si[11] = (byte)(rate >> 4);
        si[12] = (byte)(((rate & 0xf) << 4) | ((channels - 1) << 1) | ((bits - 1) >> 4));
        si[13] = (byte)((((bits - 1) & 0xf) << 4) | (int)((total >> 32) & 0xf));
        BinaryPrimitives.WriteUInt32BigEndian(si.AsSpan(14), (uint)(total & 0xffffffff));
        Block(ms, 0, si, last: false);
        if (pictureBytes > 0)
        {
            Block(ms, 6, new byte[pictureBytes], last: false);
        }

        Block(ms, 1, new byte[16], last: false); // padding
        Block(ms, 4, Comments(tags), last: true);
        ms.Write(new byte[] { 0xff, 0xf8, 0x00, 0x00 }); // start of a fake frame
        return ms.ToArray();
    }

    public static byte[] OpusHead(int channels, int preSkip, int inputRate)
    {
        var h = new byte[19];
        "OpusHead"u8.CopyTo(h);
        h[8] = 1;
        h[9] = (byte)channels;
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(10), (ushort)preSkip);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(12), (uint)inputRate);
        return h;
    }

    public static byte[] OpusTags(IEnumerable<string> tags) => [.. "OpusTags"u8.ToArray(), .. Comments(tags)];

    public static byte[] VorbisId(int channels, int rate)
    {
        var h = new byte[30];
        h[0] = 1;
        "vorbis"u8.CopyTo(h.AsSpan(1));
        h[11] = (byte)channels;
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(12), (uint)rate);
        h[29] = 1;
        return h;
    }

    public static byte[] VorbisComments(IEnumerable<string> tags, int extraPadding = 0)
    {
        byte[] body = [3, .. "vorbis"u8.ToArray(), .. Comments(tags)];
        return [.. body, 1, .. new byte[extraPadding]]; // framing bit (+ optional bulk)
    }

    /// <summary>
    /// Builds an Ogg stream: the header packets (each starting a new page, as muxers do), then
    /// <paramref name="audioPages"/> small audio pages ending at <paramref name="finalGranule"/>.
    /// </summary>
    public static byte[] Ogg(IReadOnlyList<byte[]> headerPackets, long finalGranule, uint serial = 0x1234, int audioPages = 3, int audioPageBytes = 1000)
    {
        using var ms = new MemoryStream();
        uint seq = 0;
        var first = true;
        foreach (var packet in headerPackets)
        {
            WritePacket(ms, packet, serial, ref seq, granule: 0, bos: first);
            first = false;
        }

        for (var i = 1; i <= audioPages; i++)
        {
            var granule = i == audioPages ? finalGranule : finalGranule * i / (audioPages + 1);
            WritePage(ms, [.. Laces(audioPageBytes)], new byte[audioPageBytes], serial, seq++, granule, bos: false, eos: i == audioPages, continued: false);
        }

        return ms.ToArray();
    }

    private static List<byte> Laces(int packetLength)
    {
        // A packet is 255-byte segments plus a final segment < 255 (0 when the length is a multiple of 255).
        var laces = new List<byte>();
        var left = packetLength;
        while (left >= 255)
        {
            laces.Add(255);
            left -= 255;
        }

        laces.Add((byte)left);
        return laces;
    }

    private static void WritePacket(MemoryStream ms, byte[] packet, uint serial, ref uint seq, long granule, bool bos)
    {
        var laces = Laces(packet.Length);
        var off = 0;
        for (var i = 0; i < laces.Count; i += 255)
        {
            var pageLaces = laces.Skip(i).Take(255).ToArray();
            var bodyLen = pageLaces.Sum(l => l);
            var endsPacket = pageLaces[^1] < 255;
            WritePage(ms, pageLaces, packet.AsSpan(off, bodyLen).ToArray(), serial, seq++, endsPacket ? granule : -1, bos && i == 0, eos: false, continued: i > 0);
            off += bodyLen;
        }
    }

    private static void WritePage(MemoryStream ms, byte[] laces, byte[] body, uint serial, uint seq, long granule, bool bos, bool eos, bool continued)
    {
        var h = new byte[27];
        "OggS"u8.CopyTo(h);
        h[5] = (byte)((continued ? 1 : 0) | (bos ? 2 : 0) | (eos ? 4 : 0));
        BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(6), granule);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(14), serial);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(18), seq);
        h[26] = (byte)laces.Length;
        ms.Write(h);
        ms.Write(laces);
        ms.Write(body);
    }

    private static void Block(MemoryStream ms, int type, byte[] body, bool last)
    {
        ms.WriteByte((byte)((last ? 0x80 : 0) | type));
        ms.WriteByte((byte)(body.Length >> 16));
        ms.WriteByte((byte)(body.Length >> 8));
        ms.WriteByte((byte)body.Length);
        ms.Write(body);
    }

    private static void WriteLe32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }

    /// <summary>
    /// An ID3v2.4 tag with UTF-8 text frames, followed by a few silent MPEG-1 Layer III frames. A frame id of the form
    /// <c>TXXX:NAME</c> writes a user-defined text frame with description NAME.
    /// </summary>
    public static byte[] Mp3WithId3Frames(params (string Id, string Text)[] frames)
    {
        using var body = new MemoryStream();
        foreach (var (id, text) in frames)
        {
            var desc = id.StartsWith("TXXX:", StringComparison.Ordinal) ? id[5..] + "\0" : string.Empty;
            var payload = new byte[] { 3 }.Concat(Encoding.UTF8.GetBytes(desc + text)).ToArray(); // 3 = UTF-8
            body.Write(Encoding.ASCII.GetBytes(id[..4]));
            body.Write(SyncSafe(payload.Length));
            body.Write(new byte[2]); // flags
            body.Write(payload);
        }

        using var ms = new MemoryStream();
        ms.Write("ID3"u8);
        ms.Write(new byte[] { 4, 0, 0 }); // v2.4.0, no flags
        ms.Write(SyncSafe((int)body.Length));
        body.WriteTo(ms);

        // 128 kbit/s, 44.1 kHz, no padding: 417-byte frames.
        for (var i = 0; i < 8; i++)
        {
            var frame = new byte[417];
            frame[0] = 0xff;
            frame[1] = 0xfb;
            frame[2] = 0x90;
            frame[3] = 0x64;
            ms.Write(frame);
        }

        return ms.ToArray();
    }

    /// <summary>
    /// A minimal Matroska audio file (one 16-bit PCM track, one cluster) with an album Tag (TargetTypeValue 50) and a
    /// track Tag (30), each holding the given simple tags.
    /// </summary>
    public static byte[] Mka((string Name, string Value)[] album, (string Name, string Value)[] track)
    {
        static byte[] El(uint id, params byte[][] body)
        {
            var payload = body.SelectMany(b => b).ToArray();
            var idBytes = BitConverter.GetBytes(id).Reverse().SkipWhile(b => b == 0).ToArray();
            var size = BitConverter.GetBytes((uint)payload.Length | (1UL << 56)).Reverse().ToArray(); // 8-byte size
            return [.. idBytes, .. size, .. payload];
        }

        static byte[] U(ulong v) => [(byte)v];
        static byte[] S(string s) => Encoding.UTF8.GetBytes(s);
        static byte[] Tag(int level, (string Name, string Value)[] tags)
            => El(0x7373, [El(0x63C0, El(0x68CA, U((ulong)level))), .. tags.Select(t => El(0x67C8, El(0x45A3, S(t.Name)), El(0x4487, S(t.Value))))]);

        var head = El(0x1A45DFA3, El(0x4282, S("matroska")), El(0x4287, U(4)), El(0x4285, U(2)));
        var info = El(0x1549A966, El(0x2AD7B1, [0x0F, 0x42, 0x40]));
        var audio = El(0xE1, El(0xB5, BitConverter.GetBytes(44100.0).Reverse().ToArray()), El(0x9F, U(2)), El(0x6264, U(16)));
        var tracks = El(0x1654AE6B, El(0xAE, El(0xD7, U(1)), El(0x73C5, U(1)), El(0x83, U(2)), El(0x86, S("A_PCM/INT/LIT")), audio));
        var cluster = El(0x1F43B675, El(0xE7, U(0)), El(0xA3, [0x81, 0, 0, 0x80, .. new byte[400]]));
        return [.. head, .. El(0x18538067, info, tracks, El(0x1254C367, Tag(50, album), Tag(30, track)), cluster)];
    }

    private static byte[] SyncSafe(int n)
        => [(byte)((n >> 21) & 0x7f), (byte)((n >> 14) & 0x7f), (byte)((n >> 7) & 0x7f), (byte)(n & 0x7f)];
}
