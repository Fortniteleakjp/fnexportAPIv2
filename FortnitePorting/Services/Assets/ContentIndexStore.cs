using System.Buffers;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Text;
using Newtonsoft.Json;

namespace FortnitePorting.Services;

public sealed class ContentIndexInfo
{
    public required string Version { get; init; }
    public required string GameVersion { get; init; }
    public string? PreviousVersion { get; init; }
    public DateTime CreatedAt { get; init; }
    public int FileCount { get; init; }
    public int StringCount { get; init; }
    public int AddedCount { get; init; }
    public int ModifiedCount { get; init; }
    /// <summary>Files the provider had mounted when this index was built (more mounted later means re-index).</summary>
    public int MountedFileCount { get; init; }
    [JsonIgnore] public string FilePath { get; set; } = "";
}

/// <summary>
/// One build's index. Only the file table (paths, fingerprints, statuses) lives on the managed heap;
/// the bulk of the index is memory-mapped from files unpacked next to the .idx file, so it neither
/// counts against the GC heap limit nor needs RAM of its own: the OS keeps it in its page cache and
/// can drop pages under memory pressure. The unpacked files are:
/// <list type="bullet">
///   <item><c>text</c>: every distinct string, sorted ordinally, as UTF-8, each followed by a 0 byte, so a
///         substring search is a vectorized IndexOf over the whole text, not a call per string;</item>
///   <item><c>tpos</c>: for each string id, the offset of its first byte in <c>text</c> (int64);</item>
///   <item><c>post</c>: for each string, the files that contain it (varint count + varint deltas);</item>
///   <item><c>ppos</c>: for each string id, the offset of its posting list in <c>post</c> (int64).</item>
/// </list>
/// The .idx file (gzip) stays the canonical form, written by <see cref="ContentIndexWriter"/>; the
/// unpacked directory is rebuilt from it whenever it is missing or belongs to an older .idx.
/// </summary>
public sealed unsafe class ContentIndex
{
    internal const string Magic = "FLJPSIX2";
    internal const string OldMagic = "FLJPSIX1";

    public ContentIndexInfo Info { get; }
    public string[] Paths { get; }
    public ulong[] Fingerprints { get; }
    public byte[] Statuses { get; }
    public int StringCount { get; }

    private readonly MappedFile _textFile, _tposFile, _postFile, _pposFile;
    private readonly byte* _text;
    private readonly long _textLength;
    private readonly long* _tpos;
    private readonly byte* _post;
    private readonly long* _ppos;

    private ContentIndex(ContentIndexInfo info, string[] paths, ulong[] fingerprints, byte[] statuses, string dir)
    {
        Info = info;
        Paths = paths;
        Fingerprints = fingerprints;
        Statuses = statuses;
        _textFile = new MappedFile(Path.Combine(dir, "text"));
        _tposFile = new MappedFile(Path.Combine(dir, "tpos"));
        _postFile = new MappedFile(Path.Combine(dir, "post"));
        _pposFile = new MappedFile(Path.Combine(dir, "ppos"));
        _text = _textFile.Pointer;
        _textLength = _textFile.Length;
        _tpos = (long*)_tposFile.Pointer;
        _post = _postFile.Pointer;
        _ppos = (long*)_pposFile.Pointer;
        StringCount = (int)(_tposFile.Length / sizeof(long));
        if (_pposFile.Length / sizeof(long) != StringCount)
            throw new InvalidDataException("unpacked search index is inconsistent");
    }

    // The mapped pointers are only valid while this object (which owns the mappings) is alive: every
    // method that uses them ends with GC.KeepAlive(this), so the finalizer cannot unmap mid-call.

    // ------------------------------------------------------------------ reading

    private ReadOnlySpan<byte> Utf8At(int id)
    {
        var start = _tpos[id];
        var end = id + 1 < StringCount ? _tpos[id + 1] : _textLength;
        return new ReadOnlySpan<byte>(_text + start, (int)(end - start - 1)); // without the 0 byte
    }

    public string GetString(int id)
    {
        var s = Encoding.UTF8.GetString(Utf8At(id));
        GC.KeepAlive(this);
        return s;
    }

    /// <summary>The files that contain string <paramref name="id"/>, ascending.</summary>
    public int[] Files(int id)
    {
        var off = _ppos[id];
        var count = ReadVarint(_post, ref off);
        var result = new int[count];
        var file = 0;
        for (var k = 0; k < count; k++)
        {
            file += ReadVarint(_post, ref off);
            result[k] = file;
        }
        GC.KeepAlive(this);
        return result;
    }

    /// <summary>Sets hit[f] for every file f that contains string <paramref name="id"/>.</summary>
    public void MarkFiles(int id, bool[] hit)
    {
        var off = _ppos[id];
        var count = ReadVarint(_post, ref off);
        var file = 0;
        for (var k = 0; k < count; k++)
        {
            file += ReadVarint(_post, ref off);
            hit[file] = true;
        }
        GC.KeepAlive(this);
    }

    private static int ReadVarint(byte* buf, ref long off)
    {
        int value = 0, shift = 0;
        byte b;
        do
        {
            b = buf[off++];
            value |= (b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        return value;
    }

    // ------------------------------------------------------------------ searching

    /// <summary>Ids (ascending) of the strings that match <paramref name="q"/>.</summary>
    public int[] FindStrings(string q, string match, bool caseSensitive)
    {
        if (match is "exact" or "prefix" && caseSensitive)
            return FindSorted(q, match == "prefix");

        var hits = FindContaining(q, caseSensitive);
        if (match == "contains") return hits;
        var cmp = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return hits.Where(id =>
        {
            var s = GetString(id);
            return match == "exact" ? s.Equals(q, cmp) : s.StartsWith(q, cmp);
        }).ToArray();
    }

    /// <summary>Exact and prefix matches on the sorted table: a binary search.</summary>
    private int[] FindSorted(string q, bool prefix)
    {
        int lo = 0, hi = StringCount;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (string.CompareOrdinal(GetString(mid), q) < 0) lo = mid + 1; else hi = mid;
        }
        var result = new List<int>();
        for (var i = lo; i < StringCount; i++)
        {
            var s = GetString(i);
            if (prefix ? !s.StartsWith(q, StringComparison.Ordinal) : !s.Equals(q, StringComparison.Ordinal)) break;
            result.Add(i);
        }
        return result.ToArray();
    }

    private const int SliceSize = 8 * 1024 * 1024;

    /// <summary>
    /// Substring search over the text, in parallel slices that end on string boundaries.
    /// Case-sensitive (or a needle without letters): a vectorized IndexOf of the UTF-8 needle.
    /// Case-insensitive ASCII needle: a vectorized IndexOfAny of the needle's rarest character in both
    /// cases, then an ASCII case-insensitive compare. Case-insensitive non-ASCII needle: per string.
    /// </summary>
    private int[] FindContaining(string q, bool caseSensitive)
    {
        var needle = Encoding.UTF8.GetBytes(q);
        var ascii = Ascii.IsValid(needle);
        var hasLetters = q.Any(char.IsLetter);
        var mode = caseSensitive || !hasLetters ? 0 : ascii ? 1 : 2;

        var anchor = 0;
        byte anchorLower = 0, anchorUpper = 0;
        if (mode == 1)
        {
            anchor = PickAnchor(q);
            anchorLower = (byte)char.ToLowerInvariant(q[anchor]);
            anchorUpper = (byte)char.ToUpperInvariant(q[anchor]);
        }

        byte[] anchorBytes1 = [], anchorBytes2 = [];
        if (mode == 2)
        {
            // The needle's least common character, preferring non-ASCII letters (rarer in the index).
            var pick = 0;
            for (var i = 0; i < q.Length; i++)
                if (q[i] > 0x7F && char.IsLetter(q[i]) && !char.IsSurrogate(q[i])) { pick = i; break; }
            var c = q[pick];
            if (char.IsSurrogate(c)) { mode = 0; } // no case folding for supplementary characters
            anchorBytes1 = Encoding.UTF8.GetBytes(char.ToLowerInvariant(c).ToString());
            anchorBytes2 = Encoding.UTF8.GetBytes(char.ToUpperInvariant(c).ToString());
        }

        var slices = new List<(long Start, int Length)>();
        long start = 0;
        while (start < _textLength)
        {
            var end = Math.Min(_textLength, start + SliceSize);
            if (end < _textLength)
            {
                var rest = new ReadOnlySpan<byte>(_text + end, (int)Math.Min(_textLength - end, int.MaxValue));
                var sep = rest.IndexOf((byte)0);
                end = sep < 0 ? _textLength : end + sep + 1;
            }
            slices.Add((start, (int)(end - start)));
            start = end;
        }

        var perSlice = new List<int>?[slices.Count];
        Parallel.For(0, slices.Count, s =>
        {
            var (sliceStart, sliceLength) = slices[s];
            var span = new ReadOnlySpan<byte>(_text + sliceStart, sliceLength);
            var found = new List<int>();
            var at = 0;

            switch (mode)
            {
                case 0:
                    while (at < span.Length)
                    {
                        var i = span[at..].IndexOf(needle);
                        if (i < 0) break;
                        at = Hit(span, at + i, sliceStart, found);
                    }
                    break;
                case 1:
                    while (at < span.Length)
                    {
                        var i = anchorLower == anchorUpper
                            ? span[at..].IndexOf(anchorLower)
                            : span[at..].IndexOfAny(anchorLower, anchorUpper);
                        if (i < 0) break;
                        var candidate = at + i - anchor;
                        if (candidate >= 0 && candidate + needle.Length <= span.Length &&
                            Ascii.EqualsIgnoreCase(span.Slice(candidate, needle.Length), needle))
                            at = Hit(span, candidate, sliceStart, found);
                        else
                            at += i + 1;
                    }
                    break;
                default:
                    // Only strings that contain one of the needle's characters (in either case) can match:
                    // find those with a vectorized search for its UTF-8 bytes, then compare the whole string.
                    var chars = ArrayPool<char>.Shared.Rent(1024);
                    try
                    {
                        long next1 = -1, next2 = -1;
                        while (at < span.Length)
                        {
                            if (next1 < at) { var i1 = span[at..].IndexOf(anchorBytes1); next1 = i1 < 0 ? long.MaxValue : at + i1; }
                            if (next2 < at) { var i2 = span[at..].IndexOf(anchorBytes2); next2 = i2 < 0 ? long.MaxValue : at + i2; }
                            var pos = Math.Min(next1, next2);
                            if (pos == long.MaxValue) break;
                            var strStart = span[..(int)pos].LastIndexOf((byte)0) + 1;
                            var len = span[strStart..].IndexOf((byte)0);
                            if (len < 0) len = span.Length - strStart;
                            if (chars.Length < len)
                            {
                                ArrayPool<char>.Shared.Return(chars);
                                chars = ArrayPool<char>.Shared.Rent(len);
                            }
                            var n2 = Encoding.UTF8.GetChars(span.Slice(strStart, len), chars);
                            if (chars.AsSpan(0, n2).Contains(q.AsSpan(), StringComparison.OrdinalIgnoreCase))
                                found.Add(IdAt(sliceStart + strStart));
                            at = strStart + len + 1;
                        }
                    }
                    finally { ArrayPool<char>.Shared.Return(chars); }
                    break;
            }
            perSlice[s] = found.Count > 0 ? found : null;
        });

        var total = 0;
        foreach (var f in perSlice) total += f?.Count ?? 0;
        var result = new int[total];
        var n = 0;
        foreach (var f in perSlice)
            if (f != null) { f.CopyTo(result, n); n += f.Count; }
        GC.KeepAlive(this);
        return result; // slices are in text order, which is id order
    }

    /// <summary>Records the string matched at <paramref name="relative"/> and returns where to continue: after its end.</summary>
    private int Hit(ReadOnlySpan<byte> span, int relative, long sliceStart, List<int> found)
    {
        found.Add(IdAt(sliceStart + relative));
        var sep = span[relative..].IndexOf((byte)0);
        return sep < 0 ? span.Length : relative + sep + 1;
    }

    /// <summary>The id of the string that covers byte <paramref name="offset"/> of the text.</summary>
    private int IdAt(long offset)
    {
        var i = new ReadOnlySpan<long>(_tpos, StringCount).BinarySearch(offset);
        return i >= 0 ? i : ~i - 1;
    }

    // Rarest letters first (English letter frequency), so the anchor scan stops as seldom as possible.
    private const string LetterRarity = "qjzxkvbpgwyfmculdhrsnioate";

    private static int PickAnchor(string q)
    {
        var best = 0;
        var bestRank = int.MaxValue;
        for (var i = 0; i < q.Length; i++)
        {
            var ch = char.ToLowerInvariant(q[i]);
            var rank = ch is >= 'a' and <= 'z' ? 10 + LetterRarity.IndexOf(ch) : 0; // non-letters: one byte to find
            if (rank < bestRank) { best = i; bestRank = rank; }
        }
        return best;
    }

    // ------------------------------------------------------------------ persistence

    public static ContentIndexInfo ReadInfo(string path)
    {
        using var fs = File.OpenRead(path);
        using var r = new BinaryReader(fs, Encoding.UTF8);
        return ReadHeader(r, path);
    }

    internal static ContentIndexInfo ReadHeader(BinaryReader r, string path)
    {
        var magic = Encoding.ASCII.GetString(r.ReadBytes(8));
        if (magic == OldMagic) throw new OldIndexFormatException();
        if (magic != Magic) throw new InvalidDataException("not a search index");
        var info = JsonConvert.DeserializeObject<ContentIndexInfo>(r.ReadString()) ?? throw new InvalidDataException("bad header");
        info.FilePath = path;
        return info;
    }

    private static BinaryReader OpenBody(string path, out ContentIndexInfo info)
    {
        var fs = File.OpenRead(path);
        using (var hr = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true)) info = ReadHeader(hr, path);
        return new BinaryReader(new BufferedStream(new GZipStream(fs, CompressionMode.Decompress), 1 << 20), Encoding.UTF8);
    }

    /// <summary>Reads only the file table (path -> fingerprint), without the strings.</summary>
    public static Dictionary<string, ulong> LoadFileTable(string path)
    {
        using var r = OpenBody(path, out _);
        var n = r.ReadInt32();
        var table = new Dictionary<string, ulong>(n, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < n; i++)
        {
            var p = r.ReadString();
            table[p] = r.ReadUInt64();
            r.ReadByte();
        }
        return table;
    }

    /// <summary>The directory the strings of <paramref name="indexPath"/> are unpacked to; its name follows
    /// the .idx file's size and time, so a rewritten .idx never reuses (or overwrites) an older unpacking.</summary>
    public static string UnpackedDir(string indexPath)
    {
        var fi = new FileInfo(indexPath);
        return $"{indexPath}.{fi.Length:x}-{fi.LastWriteTimeUtc.Ticks:x}.d";
    }

    /// <summary>Deletes the unpacked directories of <paramref name="indexPath"/> other than <paramref name="keep"/>
    /// (all of them when keep is null). Safe while an old one is still mapped on Linux; best effort elsewhere.</summary>
    public static void DeleteUnpacked(string indexPath, string? keep = null)
    {
        var dir = Path.GetDirectoryName(indexPath);
        if (dir == null || !Directory.Exists(dir)) return;
        foreach (var d in Directory.EnumerateDirectories(dir, Path.GetFileName(indexPath) + ".*.d"))
        {
            if (keep != null && string.Equals(Path.GetFullPath(d), Path.GetFullPath(keep), StringComparison.Ordinal)) continue;
            try { Directory.Delete(d, recursive: true); } catch { /* best effort: still mapped (Windows) */ }
        }
    }

    public static ContentIndex Load(string path)
    {
        var dir = UnpackedDir(path);
        using var r = OpenBody(path, out var info);
        var n = r.ReadInt32();
        var paths = new string[n];
        var fps = new ulong[n];
        var st = new byte[n];
        for (var i = 0; i < n; i++)
        {
            paths[i] = r.ReadString();
            fps[i] = r.ReadUInt64();
            st[i] = r.ReadByte();
        }

        if (!File.Exists(Path.Combine(dir, "ok")))
            Unpack(r, info, dir);
        DeleteUnpacked(path, keep: dir);
        return new ContentIndex(info, paths, fps, st, dir);
    }

    /// <summary>Streams the string records that follow the file table into the four files of <paramref name="dir"/>.</summary>
    private static void Unpack(BinaryReader r, ContentIndexInfo info, string dir)
    {
        var tmp = dir + ".tmp";
        if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        Directory.CreateDirectory(tmp);

        static FileStream Create(string path) => new(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        using (var text = Create(Path.Combine(tmp, "text")))
        using (var post = Create(Path.Combine(tmp, "post")))
        using (var tpos = new BinaryWriter(Create(Path.Combine(tmp, "tpos"))))
        using (var ppos = new BinaryWriter(Create(Path.Combine(tmp, "ppos"))))
        using (var postW = new BinaryWriter(post, Encoding.UTF8, leaveOpen: true))
        {
            var buf = new byte[1024];
            for (var id = 0; ; id++)
            {
                var len = r.Read7BitEncodedInt();
                if (len == 0) break;
                if (id >= info.StringCount) throw new InvalidDataException("more strings than the header says");
                if (buf.Length < len + 1) buf = new byte[len * 2 + 1];
                r.BaseStream.ReadExactly(buf, 0, len);
                buf[len] = 0;
                tpos.Write(text.Position);
                text.Write(buf, 0, len + 1);

                ppos.Write(post.Position); // BinaryWriter does not buffer: the stream's position is exact
                var count = r.Read7BitEncodedInt();
                postW.Write7BitEncodedInt(count);
                for (var k = 0; k < count; k++) postW.Write7BitEncodedInt(r.Read7BitEncodedInt());
            }
            postW.Flush();
            // A file of length 0 cannot be mapped.
            if (text.Length == 0) text.WriteByte(0);
            if (post.Length == 0) post.WriteByte(0);
        }
        File.WriteAllText(Path.Combine(tmp, "ok"), info.Version);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.Move(tmp, dir);
    }

    internal sealed class OldIndexFormatException() : IOException("search index in the old format");

    /// <summary>A read-only mapping of a whole file, unmapped when it is collected.</summary>
    private sealed class MappedFile
    {
        private readonly MemoryMappedFile? _mmf;
        private readonly MemoryMappedViewAccessor? _view;
        private static readonly byte[] Empty = new byte[8];
        private readonly System.Runtime.InteropServices.GCHandle _emptyPin;
        public byte* Pointer { get; }
        public long Length { get; }

        public MappedFile(string path)
        {
            Length = new FileInfo(path).Length;
            if (Length == 0)
            {
                // Mapping an empty file fails; an index without strings has empty position files.
                _emptyPin = System.Runtime.InteropServices.GCHandle.Alloc(Empty, System.Runtime.InteropServices.GCHandleType.Pinned);
                Pointer = (byte*)_emptyPin.AddrOfPinnedObject();
                return;
            }
            _mmf = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
            _view = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            byte* p = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            Pointer = p + _view.PointerOffset;
        }

        ~MappedFile()
        {
            try
            {
                if (_view != null)
                {
                    _view.SafeMemoryMappedViewHandle.ReleasePointer();
                    _view.Dispose();
                }
                _mmf?.Dispose();
                if (_emptyPin.IsAllocated) _emptyPin.Free();
            }
            catch { /* finalizer: nothing to report to */ }
        }
    }
}

/// <summary>A small growable byte buffer with varint writing.</summary>
internal sealed class GrowBuffer
{
    private byte[] _buf = new byte[256];
    public int Length { get; private set; }
    public ReadOnlySpan<byte> Span => _buf.AsSpan(0, Length);
    public void Clear() => Length = 0;

    public void WriteVarint(int value)
    {
        if (_buf.Length - Length < 5) Array.Resize(ref _buf, _buf.Length * 2);
        var v = (uint)value;
        while (v >= 0x80)
        {
            _buf[Length++] = (byte)(v | 0x80);
            v >>= 7;
        }
        _buf[Length++] = (byte)v;
    }
}

/// <summary>
/// Building an index without holding it in memory. Each worker collects "string -> files" in a bounded
/// buffer and, when it is full, writes it sorted to a run file on disk. At the end every run (plus, for
/// files unchanged since the previous index, that index itself) is merged in one pass into the final
/// index file. Memory therefore stays at the workers' buffers, whatever the size of the build.
/// </summary>
internal sealed class ContentIndexWriter : IDisposable
{
    private readonly string _tempDir;
    private readonly long _bufferBytes;
    private readonly List<string> _runs = new();
    private readonly object _runsGate = new();
    private int _runCounter;

    public ContentIndexWriter(string tempDir, long bufferBytesPerWorker)
    {
        _tempDir = tempDir;
        _bufferBytes = bufferBytesPerWorker;
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        Directory.CreateDirectory(tempDir);
    }

    public int RunCount { get { lock (_runsGate) return _runs.Count; } }

    public Buffer NewBuffer() => new(this);

    /// <summary>One worker's strings since its last flush.</summary>
    public sealed class Buffer
    {
        private readonly ContentIndexWriter _owner;
        private Dictionary<string, List<int>> _map = new(StringComparer.Ordinal);
        private long _bytes;

        internal Buffer(ContentIndexWriter owner) { _owner = owner; }

        /// <summary>Records that file <paramref name="file"/> contains every string in <paramref name="strings"/>.
        /// A worker hands its files in ascending order, so each list stays sorted.</summary>
        public void Add(int file, IEnumerable<string> strings)
        {
            foreach (var s in strings)
            {
                if (_map.TryGetValue(s, out var list))
                {
                    list.Add(file);
                    _bytes += 4;
                }
                else
                {
                    _map[s] = new List<int>(1) { file };
                    _bytes += 2L * s.Length + 96; // string + entry + list object, roughly
                }
            }
            if (_bytes >= _owner._bufferBytes) Flush();
        }

        public void Flush()
        {
            if (_map.Count == 0) return;
            var keys = _map.Keys.ToArray();
            Array.Sort(keys, string.CompareOrdinal);

            var path = Path.Combine(_owner._tempDir, $"run{Interlocked.Increment(ref _owner._runCounter):D5}.bin");
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
            using (var w = new BinaryWriter(fs, Encoding.UTF8))
            {
                var bytes = new byte[256];
                foreach (var key in keys)
                {
                    var n = Encoding.UTF8.GetByteCount(key);
                    if (bytes.Length < n) bytes = new byte[n * 2];
                    Encoding.UTF8.GetBytes(key, bytes);
                    w.Write7BitEncodedInt(n);
                    w.Write(bytes, 0, n);
                    var files = _map[key];
                    w.Write7BitEncodedInt(files.Count);
                    var last = 0;
                    foreach (var f in files) { w.Write7BitEncodedInt(f - last); last = f; }
                }
                w.Write7BitEncodedInt(0);
            }
            lock (_owner._runsGate) _owner._runs.Add(path);
            _map = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            _bytes = 0;
        }
    }

    /// <summary>
    /// Merges every run, and the strings of the unchanged files from <paramref name="previous"/>
    /// (<paramref name="previousToNew"/> maps its file ids to this build's, -1 for files not reused),
    /// into the index file at <paramref name="path"/>. Returns the number of distinct strings.
    /// </summary>
    public int WriteIndex(string path, Func<int, ContentIndexInfo> makeInfo, string[] paths, ulong[] fingerprints, byte[] statuses,
        ContentIndex? previous, int[]? previousToNew, CancellationToken ct)
    {
        var bodyPath = Path.Combine(_tempDir, "body.gz");
        var count = 0;
        using (var fs = new FileStream(bodyPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        using (var w = new BinaryWriter(new BufferedStream(gz, 1 << 20), Encoding.UTF8))
        {
            w.Write(paths.Length);
            for (var i = 0; i < paths.Length; i++)
            {
                w.Write(paths[i]);
                w.Write(fingerprints[i]);
                w.Write(statuses[i]);
            }

            var sources = new List<IRun>();
            lock (_runsGate) foreach (var run in _runs) sources.Add(new FileRun(run));
            if (previous != null && previousToNew != null) sources.Add(new PreviousIndexRun(previous, previousToNew));

            var queue = new PriorityQueue<IRun, string>(StringComparer.Ordinal);
            foreach (var s in sources)
                if (s.MoveNext()) queue.Enqueue(s, s.Current);

            var files = new List<int>();
            var bytes = new byte[256];
            while (queue.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var first = queue.Dequeue();
                var key = first.Current;
                files.Clear();
                files.AddRange(first.Files);
                var sources2 = 1;
                if (first.MoveNext()) queue.Enqueue(first, first.Current);
                while (queue.TryPeek(out var other, out var otherKey) && string.Equals(otherKey, key, StringComparison.Ordinal))
                {
                    queue.Dequeue();
                    files.AddRange(other.Files);
                    sources2++;
                    if (other.MoveNext()) queue.Enqueue(other, other.Current);
                }
                if (sources2 > 1) files.Sort();

                var n = Encoding.UTF8.GetByteCount(key);
                if (bytes.Length < n) bytes = new byte[n * 2];
                Encoding.UTF8.GetBytes(key, bytes);
                w.Write7BitEncodedInt(n);
                w.Write(bytes, 0, n);
                w.Write7BitEncodedInt(files.Count);
                var last = 0;
                foreach (var f in files) { w.Write7BitEncodedInt(f - last); last = f; }
                count++;
            }
            w.Write7BitEncodedInt(0);
            foreach (var s in sources) s.Dispose();
        }

        // Header (with the final counts) + body.
        var info = makeInfo(count);
        var tmp = path + ".tmp";
        using (var outFs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            using (var hw = new BinaryWriter(outFs, Encoding.UTF8, leaveOpen: true))
            {
                hw.Write(Encoding.ASCII.GetBytes(ContentIndex.Magic));
                hw.Write(JsonConvert.SerializeObject(info));
            }
            using var body = File.OpenRead(bodyPath);
            body.CopyTo(outFs, 1 << 20);
        }
        File.Move(tmp, path, overwrite: true);
        return count;
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    private interface IRun : IDisposable
    {
        string Current { get; }
        List<int> Files { get; }
        bool MoveNext();
    }

    private sealed class FileRun : IRun
    {
        private readonly BinaryReader _r;
        private byte[] _bytes = new byte[256];
        public string Current { get; private set; } = "";
        public List<int> Files { get; } = new();

        public FileRun(string path)
        {
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
                FileOptions.SequentialScan | FileOptions.DeleteOnClose);
            _r = new BinaryReader(fs, Encoding.UTF8);
        }

        public bool MoveNext()
        {
            var n = _r.Read7BitEncodedInt();
            if (n == 0) return false;
            if (_bytes.Length < n) _bytes = new byte[n * 2];
            _r.BaseStream.ReadExactly(_bytes, 0, n);
            Current = Encoding.UTF8.GetString(_bytes, 0, n);
            Files.Clear();
            var count = _r.Read7BitEncodedInt();
            var f = 0;
            for (var k = 0; k < count; k++) { f += _r.Read7BitEncodedInt(); Files.Add(f); }
            return true;
        }

        public void Dispose() => _r.Dispose();
    }

    /// <summary>The previous index's strings, limited to (and renumbered for) the files reused unchanged.</summary>
    private sealed class PreviousIndexRun(ContentIndex index, int[] previousToNew) : IRun
    {
        private int _id = -1;
        public string Current { get; private set; } = "";
        public List<int> Files { get; } = new();

        public bool MoveNext()
        {
            while (++_id < index.StringCount)
            {
                Files.Clear();
                foreach (var f in index.Files(_id))
                {
                    var mapped = previousToNew[f];
                    if (mapped >= 0) Files.Add(mapped);
                }
                if (Files.Count == 0) continue;
                Current = index.GetString(_id);
                return true;
            }
            return false;
        }

        public void Dispose() { }
    }
}
