using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaHub.Scan;

/// <summary>Un fichier audio illisible : le message est celui que la fiche de la piste garde.</summary>
public sealed class AudioError(string message) : Exception(message);

/// <summary>Ce que l'en-tête d'un .flac ou l'étiquette d'un .mp3 contient : des tags sous leurs noms Vorbis, des images, une durée.</summary>
public sealed class AudioTags
{
    public List<(string Name, string Value)> Comments { get; } = [];
    public int Pictures { get; set; }
    public double? Duration { get; set; }

    /// <summary>Les valeurs d'une clé, sans distinction de casse.</summary>
    public List<string> Values(string key)
    {
        string wanted = key.ToUpperInvariant();

        return [.. Comments.Where(x => x.Name.ToUpperInvariant() == wanted).Select(x => x.Value)];
    }

    public string First(string key) => Values(key).FirstOrDefault(string.Empty);

    /// <summary>Les tags d'une piste, du lecteur de son format (.mp3, sinon .flac).</summary>
    public static AudioTags Read(string path) => Folder.Suffix(Path.GetFileName(path)).ToLowerInvariant() == ".mp3" ? Mp3.Read(path) : Flac.Read(path);

    internal static readonly Encoding Ascii = Encoding.GetEncoding("us-ascii", EncoderFallback.ReplacementFallback, new DecoderReplacementFallback("�"));
}

/// <summary>Lecture de l'en-tête d'un .flac : « fLaC », puis des blocs « type + taille + contenu », les tags dans VORBIS_COMMENT, les images dans PICTURE.</summary>
internal static class Flac
{
    private const int StreamInfo = 0, Padding = 1, VorbisComment = 4, Picture = 6;

    public static AudioTags Read(string path)
    {
        List<(int Kind, byte[] Body)> blocks = [];

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] head = ReadSome(file, 4);

            if (!head.AsSpan().SequenceEqual("fLaC"u8))
                throw new AudioError("ce n'est pas un fichier FLAC" + (head.AsSpan().StartsWith("ID3"u8) ? " (une étiquette ID3 le précède)" : string.Empty));

            while (true)
            {
                byte[] header = ReadSome(file, 4);

                if (header.Length < 4)
                    throw new AudioError("en-tête de bloc tronqué");

                bool last = (header[0] & 0x80) != 0;
                int kind = header[0] & 0x7F;
                int size = (header[1] << 16) | (header[2] << 8) | header[3];

                if (kind == Padding)
                {
                    file.Seek(size, SeekOrigin.Current);
                }
                else
                {
                    byte[] body = ReadSome(file, size);

                    if (body.Length < size)
                        throw new AudioError("bloc de métadonnées tronqué");

                    blocks.Add((kind, body));
                }

                if (last)
                    break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new AudioError($"lecture impossible : {e.Message}");
        }

        if (blocks.Count == 0 || blocks[0].Kind != StreamInfo)
            throw new AudioError("STREAMINFO absent en tête du fichier");

        var tags = new AudioTags();
        (long rate, long samples) = ParseStreamInfo(blocks[0].Body);

        foreach ((int kind, byte[] body) in blocks)
            if (kind == VorbisComment)
            {
                tags.Comments.Clear();
                tags.Comments.AddRange(ParseComments(body));
            }
            else if (kind == Picture)
            {
                ParsePicture(body);
                tags.Pictures++;
            }

        tags.Duration = rate != 0 && samples != 0 ? (double)samples / rate : null;

        return tags;
    }

    internal static byte[] ReadSome(Stream file, long count)
    {
        using var copy = new MemoryStream();
        byte[] buffer = new byte[(int)Math.Clamp(count, 1, 1 << 22)];

        while (copy.Length < count)
        {
            int read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, count - copy.Length));

            if (read == 0)
                break;

            copy.Write(buffer, 0, read);
        }

        return copy.ToArray();
    }

    private static uint Little(byte[] body, long at) => at >= 0 && at + 4 <= body.Length ? BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan((int)at, 4)) : throw new AudioError("bloc de métadonnées tronqué");

    private static uint Big(byte[] body, long at) => at >= 0 && at + 4 <= body.Length ? BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan((int)at, 4)) : throw new AudioError("bloc de métadonnées tronqué");

    private static List<(string, string)> ParseComments(byte[] body)
    {
        long length = Little(body, 0);
        long position = 4 + length;
        long count = Little(body, position);
        position += 4;
        List<(string, string)> comments = [];

        for (long i = 0; i < count; i++)
        {
            length = Little(body, position);
            position += 4;

            if (position + length > body.Length)
                throw new AudioError("commentaire Vorbis déborde de son bloc");

            string line = Encoding.UTF8.GetString(body, (int)position, (int)length);
            position += length;
            int equal = line.IndexOf('=');

            if (equal >= 0)
                comments.Add((line[..equal], line[(equal + 1)..]));
        }

        return comments;
    }

    private static void ParsePicture(byte[] body)
    {
        Big(body, 0);
        long length = Big(body, 4);
        long position = 8 + length;
        length = Big(body, position);
        position += 4 + length;

        for (int i = 0; i < 5; i++)
            length = Big(body, position + 4 * i);

        position += 20;

        if (position + length > body.Length)
            throw new AudioError("image déborde de son bloc");
    }

    private static (long Rate, long Samples) ParseStreamInfo(byte[] body)
    {
        if (body.Length < 18)
            return (0, 0);

        long rate = (body[10] << 12) | (body[11] << 4) | (body[12] >> 4);
        long samples = ((long)(body[13] & 0x0F) << 32) | BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(14, 4));

        return (rate, samples);
    }
}

/// <summary>Lecture de l'étiquette ID3v2 (2.2, 2.3, 2.4) d'un .mp3, et de sa durée : l'en-tête Xing ou VBRI de la première trame, sinon la taille sur le débit.</summary>
internal static partial class Mp3
{
    private const int ScanBytes = 65536;
    private static readonly byte[] MusicBrainzOwner = "http://musicbrainz.org"u8.ToArray();

    private static readonly Dictionary<string, string> KeysByFrame = new()
    {
        ["TIT2"] = "TITLE", ["TPE1"] = "ARTIST", ["TSOP"] = "ARTISTSORT", ["TALB"] = "ALBUM", ["TPE2"] = "ALBUMARTIST", ["TSO2"] = "ALBUMARTISTSORT", ["TCON"] = "GENRE", ["TPUB"] = "LABEL", ["TMED"] = "MEDIA", ["TLAN"] = "LANGUAGE",
        ["TSST"] = "DISCSUBTITLE", ["TCMP"] = "COMPILATION", ["TDRC"] = "DATE", ["TDOR"] = "ORIGINALDATE"
    };

    private static readonly Dictionary<string, string> KeysByDescription = new()
    {
        ["MUSICBRAINZ ALBUM ID"] = "MUSICBRAINZ_ALBUMID", ["MUSICBRAINZ RELEASE GROUP ID"] = "MUSICBRAINZ_RELEASEGROUPID", ["MUSICBRAINZ ALBUM ARTIST ID"] = "MUSICBRAINZ_ALBUMARTISTID", ["MUSICBRAINZ ARTIST ID"] = "MUSICBRAINZ_ARTISTID",
        ["MUSICBRAINZ RELEASE TRACK ID"] = "MUSICBRAINZ_RELEASETRACKID", ["MUSICBRAINZ ALBUM TYPE"] = "RELEASETYPE", ["MUSICBRAINZ ALBUM STATUS"] = "RELEASESTATUS", ["MUSICBRAINZ ALBUM RELEASE COUNTRY"] = "RELEASECOUNTRY",
        ["BARCODE"] = "BARCODE", ["CATALOGNUMBER"] = "CATALOGNUMBER", ["ORIGINALYEAR"] = "ORIGINALYEAR"
    };

    private static readonly Dictionary<string, (string Number, string[] Totals)> NumberFrames = new() { ["TRCK"] = ("TRACKNUMBER", ["TRACKTOTAL", "TOTALTRACKS"]), ["TPOS"] = ("DISCNUMBER", ["DISCTOTAL", "TOTALDISCS"]) };
    private static readonly HashSet<string> Obsolete = ["RVAD", "EQUA", "TRDA", "TSIZ"];

    private static readonly Dictionary<string, string> FramesV22 = new()
    {
        ["BUF"] = "RBUF", ["CNT"] = "PCNT", ["COM"] = "COMM", ["CRA"] = "AENC", ["ETC"] = "ETCO", ["EQU"] = "EQUA", ["GEO"] = "GEOB", ["IPL"] = "TIPL", ["LNK"] = "LINK", ["MCI"] = "MCDI", ["MLL"] = "MLLT", ["PIC"] = "APIC", ["POP"] = "POPM", ["REV"] = "RVRB", ["RVA"] = "RVAD",
        ["SLT"] = "SYLT", ["STC"] = "SYTC", ["TAL"] = "TALB", ["TBP"] = "TBPM", ["TCM"] = "TCOM", ["TCO"] = "TCON", ["TCR"] = "TCOP", ["TDA"] = "TDAT", ["TDY"] = "TDLY", ["TEN"] = "TENC", ["TFT"] = "TFLT", ["TIM"] = "TIME", ["TKE"] = "TKEY", ["TLA"] = "TLAN", ["TLE"] = "TLEN", ["TMT"] = "TMED",
        ["TOA"] = "TOPE", ["TOF"] = "TOFN", ["TOL"] = "TOLY", ["TOR"] = "TORY", ["TOT"] = "TOAL", ["TP1"] = "TPE1", ["TP2"] = "TPE2", ["TP3"] = "TPE3", ["TP4"] = "TPE4", ["TPA"] = "TPOS", ["TPB"] = "TPUB", ["TRC"] = "TSRC", ["TRD"] = "TRDA", ["TRK"] = "TRCK", ["TSI"] = "TSIZ", ["TSS"] = "TSSE",
        ["TT1"] = "TIT1", ["TT2"] = "TIT2", ["TT3"] = "TIT3", ["TXT"] = "TEXT", ["TXX"] = "TXXX", ["TYE"] = "TYER", ["UFI"] = "UFID", ["ULT"] = "USLT", ["WAF"] = "WOAF", ["WAR"] = "WOAR", ["WAS"] = "WOAS", ["WCM"] = "WCOM", ["WCP"] = "WCOP", ["WPB"] = "WPUB", ["WXX"] = "WXXX"
    };

    private static readonly Dictionary<string, string> ImageMimeV22 = new() { ["JPG"] = "image/jpeg", ["PNG"] = "image/png", ["GIF"] = "image/gif", ["BMP"] = "image/bmp" };

    private static readonly Dictionary<(int, int), int[]> Bitrates = new()
    {
        [(1, 1)] = [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448, 0],
        [(1, 2)] = [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 0],
        [(1, 3)] = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0],
        [(2, 1)] = [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256, 0],
        [(2, 2)] = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0],
        [(2, 3)] = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0]
    };

    private static readonly Dictionary<int, int[]> SampleRates = new() { [1] = [44100, 48000, 32000], [2] = [22050, 24000, 16000], [3] = [11025, 12000, 8000] };

    private sealed record Frame(string Id, byte[] Body);

    public static AudioTags Read(string path)
    {
        int version = 0;
        List<Frame> frames = [];
        double? seconds;

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] head = Flac.ReadSome(file, 10);
            long offset = 0;

            if (head.AsSpan().StartsWith("ID3"u8))
            {
                if (head.Length < 6)
                    throw new AudioError("étiquette ID3 tronquée");

                version = head[3];

                if (version is not (2 or 3 or 4))
                    throw new AudioError($"ID3v2.{version} non pris en charge (seuls 2.2, 2.3 et 2.4)");

                int flags = head[5];
                long size = Syncsafe(head.AsSpan(6, Math.Max(0, Math.Min(4, head.Length - 6))));
                byte[] data = Flac.ReadSome(file, size);

                if (data.Length < size || head.Length < 10)
                    throw new AudioError("étiquette ID3 tronquée");

                offset = 10 + size + (version == 4 && (flags & 0x10) != 0 ? 10 : 0);

                if (version is 2 or 3 && (flags & 0x80) != 0)
                    data = Unsynchronise(data);

                if (version == 2 && (flags & 0x40) != 0)
                    throw new AudioError("ID3v2.2 compressé non pris en charge");

                if (version > 2 && (flags & 0x40) != 0)
                {
                    long skip = version == 3 ? BigEndian(data.AsSpan(0, Math.Min(4, data.Length))) + 4 : Syncsafe(data.AsSpan(0, Math.Min(4, data.Length)));
                    data = skip >= data.Length ? [] : data[(int)skip..];
                }

                frames = Frames(data, version);
            }

            seconds = Duration(file, offset, file.Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new AudioError($"lecture impossible : {e.Message}");
        }

        if (version == 0 && seconds is null)
            throw new AudioError("ce n'est pas un fichier MP3 (ni étiquette ID3, ni trame audio)");

        var tags = new AudioTags { Duration = seconds };
        Comments(frames, tags);

        return tags;
    }

    private static long Syncsafe(ReadOnlySpan<byte> data)
    {
        long value = 0;

        foreach (byte b in data)
            value = (value << 7) | (long)(b & 0x7F);

        return value;
    }

    private static long BigEndian(ReadOnlySpan<byte> data)
    {
        long value = 0;

        foreach (byte b in data)
            value = (value << 8) | b;

        return value;
    }

    private static byte[] Unsynchronise(byte[] data)
    {
        using var output = new MemoryStream(data.Length);

        for (int i = 0; i < data.Length; i++)
        {
            output.WriteByte(data[i]);

            if (data[i] == 0xFF && i + 1 < data.Length && data[i + 1] == 0x00)
                i++;
        }

        return output.ToArray();
    }

    private static List<Frame> Frames(byte[] data, int version)
    {
        List<Frame> frames = [];
        int position = 0;
        int header = version == 2 ? 6 : 10;

        while (position + header <= data.Length)
        {
            byte[] raw = data[position..(position + (version == 2 ? 3 : 4))];

            if (raw[0] == 0)
                break;

            string id = Encoding.Latin1.GetString(raw);

            if (!(version == 2 ? FrameIdV22() : FrameId()).IsMatch(id))
                throw new AudioError($"étiquette ID3 abîmée : trame '{id}' invalide");

            long size = version switch
            {
                2 => BigEndian(data.AsSpan(position + 3, 3)),
                3 => BigEndian(data.AsSpan(position + 4, 4)),
                _ => Syncsafe(data.AsSpan(position + 4, 4))
            };

            int start = position + header;
            byte[] body = data[start..(int)Math.Min(data.Length, start + size)];

            if (body.Length < size)
                throw new AudioError($"trame {id} déborde de l'étiquette");

            if (version == 2)
            {
                position += 6 + (int)size;

                if (FrameV22(id, body) is Frame old)
                    frames.Add(old);

                continue;
            }

            byte flag1 = data[position + 8];
            byte flag2 = data[position + 9];
            position += 10 + (int)size;

            if (Unwrap(id, body, version, flag1, flag2) is Frame frame)
                frames.Add(frame);
        }

        return frames;
    }

    private static Frame? FrameV22(string id, byte[] body)
    {
        if (!FramesV22.TryGetValue(id, out string? renamed) || Obsolete.Contains(renamed))
            return null;

        if (id == "PIC")
        {
            if (body.Length < 5 || !ImageMimeV22.TryGetValue(Encoding.Latin1.GetString(body, 1, 3).ToUpperInvariant(), out string? mime))
                return null;

            body = [body[0], .. Encoding.ASCII.GetBytes(mime), 0, .. body[4..]];
        }

        return new Frame(renamed, body);
    }

    private static Frame? Unwrap(string id, byte[] body, int version, byte flag1, byte flag2)
    {
        bool compressed, encrypted, unsynchronised;
        int skip;

        if (version == 3)
        {
            compressed = (flag2 & 0x80) != 0;
            encrypted = (flag2 & 0x40) != 0;
            unsynchronised = false;
            skip = (compressed ? 4 : 0) + (encrypted ? 1 : 0) + ((flag2 & 0x20) != 0 ? 1 : 0);
        }
        else
        {
            compressed = (flag2 & 0x08) != 0;
            encrypted = (flag2 & 0x04) != 0;
            unsynchronised = (flag2 & 0x02) != 0;
            skip = ((flag2 & 0x40) != 0 ? 1 : 0) + (encrypted ? 1 : 0) + ((flag2 & 0x01) != 0 ? 4 : 0);
        }

        byte[] payload = skip >= body.Length ? [] : body[skip..];

        if (encrypted || Obsolete.Contains(id))
            return null;

        if (unsynchronised)
            payload = Unsynchronise(payload);

        if (compressed)
        {
            try
            {
                using var input = new ZLibStream(new MemoryStream(payload), CompressionMode.Decompress);
                using var output = new MemoryStream();
                input.CopyTo(output);
                payload = output.ToArray();
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        return new Frame(id == "IPLS" ? "TIPL" : id, payload);
    }

    private static void Comments(List<Frame> frames, AudioTags tags)
    {
        Dictionary<string, string?> legacy = [];

        foreach (Frame frame in frames)
        {
            if (frame.Id == "APIC")
            {
                if (IsPicture(frame.Body))
                    tags.Pictures++;

                continue;
            }

            if (FrameComments(frame) is List<(string, string)> found)
                tags.Comments.AddRange(found);
            else if (frame.Id is "TYER" or "TDAT" or "TORY")
                legacy[frame.Id] = Texts(frame.Body).FirstOrDefault();
        }

        string? years = legacy.GetValueOrDefault("TYER");
        string? days = legacy.GetValueOrDefault("TDAT");
        string? original = legacy.GetValueOrDefault("TORY");
        List<(string, string)> dates = [];

        if (!string.IsNullOrEmpty(years) && !tags.Comments.Any(x => x.Name == "DATE"))
            dates.Add(("DATE", years + (!string.IsNullOrEmpty(days) && FourDigits().IsMatch(days) && FourDigits().IsMatch(years) ? $"-{days[2..]}-{days[..2]}" : string.Empty)));

        if (!string.IsNullOrEmpty(original) && !tags.Comments.Any(x => x.Name == "ORIGINALYEAR"))
            dates.Add(("ORIGINALYEAR", original));

        tags.Comments.AddRange(dates);
    }

    private static List<(string, string)>? FrameComments(Frame frame)
    {
        if (KeysByFrame.TryGetValue(frame.Id, out string? key))
            return [.. Texts(frame.Body).Select(x => (key, frame.Id == "TCON" && GenreReference().Match(x) is { Success: true } found ? found.Groups[1].Value : x))];

        if (NumberFrames.TryGetValue(frame.Id, out (string Number, string[] Totals) keys))
        {
            List<string> values = Texts(frame.Body);

            if (values.Count == 0)
                return [];

            int slash = values[0].IndexOf('/');
            string count = ScanText.Strip(slash < 0 ? values[0] : values[0][..slash]);
            string total = slash < 0 ? string.Empty : ScanText.Strip(values[0][(slash + 1)..]);
            List<(string, string)> numbers = count.Length > 0 ? [(keys.Number, count)] : [];

            return [.. numbers, .. total.Length > 0 ? keys.Totals.Select(x => (x, total)) : []];
        }

        if (frame.Id == "TXXX" && frame.Body.Length > 0)
        {
            (string description, byte[] rest) = Take(frame.Body[0], frame.Body[1..]);
            string name = KeysByDescription.GetValueOrDefault(description.ToUpperInvariant(), description);

            return [.. Texts([frame.Body[0], .. rest]).Select(x => (name, x))];
        }

        if (frame.Id == "UFID")
        {
            int zero = Array.IndexOf(frame.Body, (byte)0);
            byte[] owner = zero < 0 ? frame.Body : frame.Body[..zero];
            byte[] identifier = zero < 0 ? [] : frame.Body[(zero + 1)..];

            return owner.AsSpan().SequenceEqual(MusicBrainzOwner) && identifier.Length > 0 ? [("MUSICBRAINZ_TRACKID", AudioTags.Ascii.GetString(identifier))] : [];
        }

        return null;
    }

    private static bool IsPicture(byte[] body)
    {
        if (body.Length < 4)
            return false;

        int end = Array.IndexOf(body, (byte)0, 1);

        return end >= 0 && end + 1 < body.Length;
    }

    /// <summary>Les valeurs d'une trame de texte ; les vides sont écartées.</summary>
    private static List<string> Texts(byte[] body)
    {
        if (body.Length == 0)
            return [];

        int encoding = body[0];
        bool? little = null;
        List<string> values = [];

        foreach (byte[] part in Split(encoding, body[1..]))
        {
            (string text, little) = Decode(encoding, part, little);
            values.Add(text);
        }

        return [.. values.Where(x => x.Length > 0)];
    }

    private static List<byte[]> Split(int encoding, byte[] data)
    {
        List<byte[]> parts = [];
        int start = 0;

        if (encoding is not (1 or 2))
        {
            for (int i = 0; i < data.Length; i++)
                if (data[i] == 0)
                {
                    parts.Add(data[start..i]);
                    start = i + 1;
                }

            parts.Add(data[start..]);

            return parts;
        }

        for (int i = 0; i < data.Length - 1; i += 2)
            if (data[i] == 0 && data[i + 1] == 0)
            {
                parts.Add(data[start..i]);
                start = i + 2;
            }

        parts.Add(data[Math.Min(start, data.Length)..]);

        return parts;
    }

    private static (string Text, bool? Little) Decode(int encoding, byte[] data, bool? little)
    {
        switch (encoding)
        {
            case 1:
                if (data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
                    (little, data) = (true, data[2..]);
                else if (data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
                    (little, data) = (false, data[2..]);

                return ((little ?? true ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(data), little);
            case 2:
                return (Encoding.BigEndianUnicode.GetString(data), little);
            case 3:
                return (Encoding.UTF8.GetString(data), little);
            default:
                return (Encoding.Latin1.GetString(data), little);
        }
    }

    /// <summary>(texte avant le premier terminateur, reste).</summary>
    private static (string Text, byte[] Remainder) Take(int encoding, byte[] data)
    {
        int step = encoding is 1 or 2 ? 2 : 1;

        for (int i = 0; i + step <= data.Length; i += step)
            if (data[i] == 0 && (step == 1 || data[i + 1] == 0))
                return (Decode(encoding, data[..i], null).Text, data[(i + step)..]);

        return (Decode(encoding, data, null).Text, []);
    }

    private static (int Version, int Layer, int Bitrate, int Rate, int Padding, bool Mono, bool Crc)? FrameHeader(ReadOnlySpan<byte> head)
    {
        if (head.Length < 4 || head[0] != 0xFF || (head[1] & 0xE0) != 0xE0)
            return null;

        int versionBits = (head[1] >> 3) & 3;
        int layerBits = (head[1] >> 1) & 3;
        int bitrateIndex = head[2] >> 4;
        int rateIndex = (head[2] >> 2) & 3;

        if (versionBits == 1 || layerBits == 0 || bitrateIndex is 0 or 15 || rateIndex == 3)
            return null;

        int version = versionBits switch { 3 => 1, 2 => 2, _ => 3 };
        int layer = 4 - layerBits;
        int bitrate = Bitrates[(version == 1 ? 1 : 2, layer)][bitrateIndex];

        return (version, layer, bitrate, SampleRates[version][rateIndex], (head[2] >> 1) & 1, head[3] >> 6 == 3, (head[1] & 1) == 0);
    }

    private static int Samples(int version, int layer) => layer == 1 ? 384 : version == 1 || layer == 2 ? 1152 : 576;

    private static long FrameLength(int version, int layer, int bitrate, int rate, int padding) => layer == 1 ? (12L * bitrate * 1000 / rate + padding) * 4 : Samples(version, layer) / 8 * (long)bitrate * 1000 / rate + padding;

    private static double? Duration(FileStream file, long offset, long size)
    {
        file.Seek(offset, SeekOrigin.Begin);
        byte[] chunk = Flac.ReadSome(file, ScanBytes);

        for (int i = 0; i < chunk.Length - 4; i++)
        {
            if (FrameHeader(chunk.AsSpan(i, 4)) is not var (version, layer, bitrate, rate, padding, mono, crc))
                continue;

            long following = i + FrameLength(version, layer, bitrate, rate, padding);

            if (following + 2 <= chunk.Length && FrameHeader(chunk.AsSpan((int)following, (int)Math.Min(4, chunk.Length - following))) is null)
                continue;

            int sideInfo = version == 1 ? (mono ? 17 : 32) : (mono ? 9 : 17);
            int xing = i + 4 + (crc ? 2 : 0) + sideInfo;
            ReadOnlySpan<byte> tag = xing < chunk.Length ? chunk.AsSpan(xing, Math.Min(4, chunk.Length - xing)) : [];

            if ((tag.SequenceEqual("Xing"u8) || tag.SequenceEqual("Info"u8)) && chunk.Length >= xing + 12 && (chunk[xing + 7] & 1) != 0)
                return (double)(BinaryPrimitives.ReadUInt32BigEndian(chunk.AsSpan(xing + 8, 4)) * (long)Samples(version, layer)) / rate;

            if (i + 40 <= chunk.Length && chunk.AsSpan(i + 36, 4).SequenceEqual("VBRI"u8) && chunk.Length >= i + 54)
                return (double)(BinaryPrimitives.ReadUInt32BigEndian(chunk.AsSpan(i + 50, 4)) * (long)Samples(version, layer)) / rate;

            file.Seek(Math.Max(size - 128, 0), SeekOrigin.Begin);
            long end = Flac.ReadSome(file, 3).AsSpan().SequenceEqual("TAG"u8) ? size - 128 : size;

            return (double)((end - offset - i) * 8) / (bitrate * 1000L);
        }

        return null;
    }

    [GeneratedRegex("^[A-Z0-9]{4}$")]
    private static partial Regex FrameId();

    [GeneratedRegex("^[A-Z0-9]{3}$")]
    private static partial Regex FrameIdV22();

    [GeneratedRegex(@"^\((?:\d+|RX|CR)\)(.+)$")]
    private static partial Regex GenreReference();

    [GeneratedRegex(@"^\d{4}\z")]
    private static partial Regex FourDigits();
}
