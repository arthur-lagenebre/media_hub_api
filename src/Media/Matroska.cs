using System.Buffers.Binary;
using System.Text;

namespace MediaHub.Media;

/// <summary>Ce qu'une fiche demande à un .mkv, lu sans MKVToolNix : la jaquette (la pièce jointe dont le nom commence par « cover »), les tags et la durée. Seuls l'en-tête, les index et les éléments cherchés sont lus, jamais les clusters.</summary>
public static class Matroska
{
    private const long EbmlHeader = 0x1A45DFA3;
    private const long Segment = 0x18538067;
    private const long SeekHead = 0x114D9B74;
    private const long Cluster = 0x1F43B675;
    private const long Seek = 0x4DBB;
    private const long SeekId = 0x53AB;
    private const long SeekPosition = 0x53AC;
    private const long Attachments = 0x1941A469;
    private const long AttachedFile = 0x61A7;
    private const long FileName = 0x466E;
    private const long FileMime = 0x4660;
    private const long FileData = 0x465C;
    private const long Info = 0x1549A966;
    private const long Tags = 0x1254C367;
    private const long TimestampScale = 0x2AD7B1;
    private const long DurationId = 0x4489;
    private const long Tag = 0x7373;
    private const long Targets = 0x63C0;
    private const long TargetTypeValue = 0x68CA;
    private const long TagTrackUid = 0x63C5;
    private const long SimpleTag = 0x67C8;
    private const long TagName = 0x45A3;
    private const long TagString = 0x4487;
    private const long DefaultScale = 1_000_000;    // ns par unité de temps, quand Info ne le précise pas
    private const long MaxMetadata = 1 << 24;       // au-delà, une taille annoncée pour Info ou Tags est aberrante
    private const long UnknownSize = -1;
    private const int MaxHeader = 12;               // 4 octets d'identifiant + 8 de taille, au maximum
    private const long MaxIndex = 1 << 22;          // au-delà, la taille annoncée pour un index est aberrante
    private const long MaxAttachment = 1 << 25;     // 32 Mo : une jaquette en fait quelques centaines de Ko
    private const int Piece = 1 << 22;

    /// <summary>(octets, type) de la jaquette ; null s'il n'y en a pas ou si le fichier est illisible.</summary>
    public static (byte[] Data, string Mime)? Cover(string path)
    {
        byte[] block;

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            (long start, long end, bool fault) = SegmentOf(file);

            if (fault && start == 0)
                return null;

            if (!Locate(file, start, end, [Attachments]).TryGetValue(Attachments, out long position))
                return null;

            (long? ident, long? size, int header) = Header(file, position);

            if (ident != Attachments || size is not long length || length is < 0 or >= MaxAttachment)
                return null;

            file.Seek(position + header, SeekOrigin.Begin);
            block = ReadExactly(file, length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        foreach ((string name, string mime, byte[] data) in AttachedFiles(block))
            if (name.ToLowerInvariant().StartsWith("cover", StringComparison.Ordinal) && data.Length > 0)
                return (data, mime.Length > 0 ? mime : "image/jpeg");

        return null;
    }

    /// <summary>(valeur, longueur) de l'entier à taille variable posé à l'octet `at` ; une taille dont tous les bits valent 1 est inconnue. (null, 0) s'il ne se lit pas.</summary>
    private static (long? Value, int Length) Varint(ReadOnlySpan<byte> block, long at, bool keepMarker)
    {
        if (at < 0 || at >= block.Length || block[(int)at] == 0)
            return (null, 0);

        int length = 9 - (32 - int.LeadingZeroCount(block[(int)at]));

        if (at + length > block.Length)
            return (null, 0);

        ulong value = 0;

        for (int i = 0; i < length; i++)
            value = (value << 8) | block[(int)at + i];

        if (keepMarker)
            return ((long)value, length);

        ulong mask = (1UL << (7 * length)) - 1;
        value &= mask;

        return value == mask ? (UnknownSize, length) : ((long)value, length);
    }

    private static (long? Ident, long? Size, int Header) Header(FileStream file, long position)
    {
        if (file.Position != position)
            file.Seek(position, SeekOrigin.Begin);

        byte[] buffer = ReadExactly(file, MaxHeader);
        (long? ident, int length) = Varint(buffer, 0, true);

        if (ident is null)
            return (null, null, 0);

        (long? size, int next) = Varint(buffer, length, false);

        return size is null ? (ident, null, 0) : (ident, size, length + next);
    }

    /// <summary>(début du contenu du Segment, fin annoncée, défaut ?).</summary>
    private static (long Start, long End, bool Fault) SegmentOf(FileStream file)
    {
        (long? ident, long? size, int header) = Header(file, 0);

        if (ident != EbmlHeader || size is not long length || length < 0)
            return (0, 0, true);

        long position = header + length;
        (ident, size, header) = Header(file, position);

        if (ident != Segment)
            return (0, 0, true);

        long start = position + header;

        if (size is not long content)
            return (0, 0, true);

        if (content == UnknownSize)
            return (start, file.Length, false);

        return (start, start + content, start + content != file.Length);
    }

    /// <summary>(tags, durée en minutes) : les tags de niveau (cible, nom, valeur) dans l'ordre du fichier, hors ceux d'une piste, un SimpleTag fils nommé « PÈRE/FILS » ; (null, null) si le fichier est illisible, une liste vide s'il n'a pas de tags.</summary>
    public static (List<(long Level, string Name, string Value)>? Tags, double? Minutes) Metadata(string path)
    {
        byte[]? info;
        byte[]? tags;

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            (long start, long end, bool fault) = SegmentOf(file);

            if (fault && start == 0)
                return (null, null);

            Dictionary<long, long> where = Locate(file, start, end, [Info, Tags]);
            info = where.TryGetValue(Info, out long at) ? Content(file, at, Info) : null;
            tags = where.TryGetValue(Tags, out at) ? Content(file, at, Tags) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }

        return (tags is { Length: > 0 } ? ParseTags(tags) : [], info is { Length: > 0 } ? Minutes(info) : null);
    }

    /// <summary>La position des éléments cherchés : parmi les premiers éléments du Segment, puis dans l'index SeekHead (et ceux qu'il désigne), jamais au-delà du premier Cluster.</summary>
    private static Dictionary<long, long> Locate(FileStream file, long start, long end, long[] wanted)
    {
        Dictionary<long, long> found = [];
        List<long> heads = [];
        long position = start;

        for (int i = 0; i < 8; i++)
        {
            (long? ident, long? size, int header) = Header(file, position);

            if (ident is not long id || id == Cluster || size is not long length || length < 0)
                break;

            if (wanted.Contains(id))
                found.TryAdd(id, position);
            else if (id == SeekHead)
                heads.Add(position);

            position += header + length;

            if (position >= end)
                break;
        }

        HashSet<long> seen = [];

        while (heads.Count > 0)
        {
            position = heads[0];
            heads.RemoveAt(0);

            if (!seen.Add(position))
                continue;

            (long? ident, long? size, int header) = Header(file, position);

            if (ident != SeekHead || size is not long length || length is <= 0 or >= MaxIndex)
                continue;

            file.Seek(position + header, SeekOrigin.Begin);

            foreach ((long target, long at) in SeekEntries(ReadExactly(file, length), start))
                if (wanted.Contains(target))
                    found.TryAdd(target, at);
                else if (target == SeekHead)
                    heads.Add(at);
        }

        return found;
    }

    /// <summary>Le contenu de l'élément attendu à cette position, ou null.</summary>
    private static byte[]? Content(FileStream file, long position, long expected)
    {
        (long? ident, long? size, int header) = Header(file, position);

        if (ident != expected || size is not long length || length is < 0 or >= MaxMetadata)
            return null;

        file.Seek(position + header, SeekOrigin.Begin);

        return ReadExactly(file, length);
    }

    private static double? Minutes(byte[] block)
    {
        long scale = DefaultScale;
        double? duration = null;

        foreach ((long ident, long start, long size) in Elements(block, 0, block.Length))
            if (ident == TimestampScale)
                scale = Unsigned(block, start, size, 8) is long found && found != 0 ? found : DefaultScale;
            else if (ident == DurationId)
                duration = size switch
                {
                    4 => BinaryPrimitives.ReadSingleBigEndian(block.AsSpan((int)start, 4)),
                    8 => BinaryPrimitives.ReadDoubleBigEndian(block.AsSpan((int)start, 8)),
                    _ => null
                };

        if (duration is not double value || value <= 0)
            return null;

        return value * scale / 60e9;
    }

    private static List<(long, string, string)> ParseTags(byte[] block)
    {
        List<(long, string, string)> tags = [];

        foreach ((long ident, long start, long size) in Elements(block, 0, block.Length))
        {
            if (ident != Tag)
                continue;

            long level = 50;
            bool ofTrack = false;
            List<(string, string)> simples = [];

            foreach ((long sub, long at, long length) in Elements(block, start, start + size))
                if (sub == Targets)
                {
                    foreach ((long leaf, long position, long count) in Elements(block, at, at + length))
                        if (leaf == TargetTypeValue)
                            level = Unsigned(block, position, count, 8) is long found && found != 0 ? found : 50;
                        else if (leaf == TagTrackUid)
                            ofTrack = true;
                }
                else if (sub == SimpleTag)
                {
                    simples.AddRange(Simple(block, at, at + length, string.Empty));
                }

            if (!ofTrack)
                tags.AddRange(simples.Select(x => (level, x.Item1, x.Item2)));
        }

        return tags;
    }

    private static List<(string, string)> Simple(byte[] block, long start, long end, string parent)
    {
        string name = string.Empty;
        string value = string.Empty;
        List<(long, long)> children = [];

        foreach ((long leaf, long position, long count) in Elements(block, start, end))
            if (leaf == TagName)
                name = Text(block, position, count);
            else if (leaf == TagString)
                value = Text(block, position, count);
            else if (leaf == SimpleTag)
                children.Add((position, position + count));

        name = parent + name;
        List<(string, string)> found = [(name, value)];

        foreach ((long childStart, long childEnd) in children)
            found.AddRange(Simple(block, childStart, childEnd, name + "/"));

        return found;
    }

    /// <summary>(identifiant visé, position absolue) de chaque entrée de l'index.</summary>
    private static List<(long Target, long At)> SeekEntries(byte[] block, long start)
    {
        List<(long, long)> entries = [];

        foreach ((long ident, long content, long size) in Elements(block, 0, block.Length))
        {
            if (ident != Seek)
                continue;

            long? target = null;
            long? position = null;

            foreach ((long sub, long at, long length) in Elements(block, content, content + size))
                if (sub == SeekId)
                    target = Unsigned(block, at, length, 4);
                else if (sub == SeekPosition)
                    position = Unsigned(block, at, length, 8);

            if (target is not null && position is not null)
                entries.Add((target.Value, start + position.Value));
        }

        return entries;
    }

    private static List<(string Name, string Mime, byte[] Data)> AttachedFiles(byte[] block)
    {
        List<(string, string, byte[])> files = [];

        foreach ((long ident, long start, long size) in Elements(block, 0, block.Length))
        {
            if (ident != AttachedFile)
                continue;

            string name = string.Empty;
            string mime = string.Empty;
            byte[] data = [];

            foreach ((long sub, long at, long length) in Elements(block, start, start + size))
                if (sub == FileName)
                    name = Text(block, at, length);
                else if (sub == FileMime)
                    mime = Text(block, at, length);
                else if (sub == FileData)
                    data = block.AsSpan((int)at, (int)length).ToArray();

            files.Add((name, mime, data));
        }

        return files;
    }

    /// <summary>(identifiant, position du contenu, taille) entre `start` et `end` ; s'arrête dès que la chaîne ne se lit plus.</summary>
    private static List<(long Ident, long Content, long Size)> Elements(byte[] block, long start, long end)
    {
        List<(long, long, long)> found = [];
        long at = start;

        while (at < end)
        {
            (long? ident, int length) = Varint(block, at, true);

            if (ident is null)
                break;

            (long? size, int next) = Varint(block, at + length, false);

            if (size is not long count || count < 0 || at + length + next + count > end)
                break;

            long content = at + length + next;
            found.Add((ident.Value, content, count));
            at = content + count;
        }

        return found;
    }

    private static long? Unsigned(byte[] block, long at, long size, int maximum)
    {
        if (size <= 0 || size > maximum)
            return null;

        ulong value = 0;

        for (long i = 0; i < size; i++)
            value = (value << 8) | block[at + i];

        return (long)value;
    }

    private static string Text(byte[] block, long at, long size) => Encoding.UTF8.GetString(block, (int)at, (int)size).TrimEnd('\0');

    private static byte[] ReadExactly(FileStream file, long count)
    {
        using var copy = new MemoryStream();
        byte[] buffer = new byte[(int)Math.Min(Piece, Math.Max(count, 1))];

        while (copy.Length < count)
        {
            int read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, count - copy.Length));

            if (read == 0)
                break;

            copy.Write(buffer, 0, read);
        }

        return copy.ToArray();
    }
}
