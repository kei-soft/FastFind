using System.Collections;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastFind;

/// <summary>파일/폴더 1개. 이름은 직접 갖지 않고 Volume의 문자 풀에서 Off/Len으로 가리킨다.</summary>
struct Entry
{
    public ulong Frn, Parent;   // 자신/부모의 MFT 파일 참조 번호
    public int Off, Len;        // 이름 풀 안의 시작 위치와 길이
    public uint Attr;           // 파일 속성 (최상위 비트 = 삭제 표시)
}

/// <summary>One NTFS volume: names read straight from the MFT, kept in one lowercase char pool
/// so a search is a SIMD substring scan over contiguous memory, split across all cores.</summary>
public sealed unsafe class Volume
{
    #region Fields

    const uint Dead = 0x80000000, DirAttr = 0x10;
    const ulong Mask = 0x0000FFFFFFFFFFFF;   // low 48 bits = MFT record number (drop sequence)

    public readonly string Root;                                        // 예: "C:\"
    char[] lower = new char[1 << 22], orig = new char[1 << 22];         // 소문자 이름 풀(검색용) / 원본 이름 풀(표시용)
    int pool, count, deadChars;                                         // 풀 사용량 / 엔트리 수 / 풀 안의 죽은 문자 수
    Entry[] ents = new Entry[1 << 18];                                  // 엔트리 배열 (Off 오름차순)
    readonly Dictionary<ulong, int> map = new();                        // MFT 번호 -> ents 인덱스
    readonly ReaderWriterLockSlim rw = new();                           // 저널 갱신(쓰기) vs 검색/표시(읽기)
    SafeFileHandle? h;                                                  // 볼륨 핸들 (\\.\C:)

    public Volume(char letter) => Root = letter + ":\\";
    public int Count => count;

    #endregion

    #region Storage

    // caller holds the write lock, or the volume isn't published yet
    /// <summary>항목 추가/갱신. 같은 MFT 번호가 이미 있으면 이름·부모가 같을 때만 속성을 갱신하고, 아니면 기존 것을 죽이고 새로 넣는다.</summary>
    public void Add(ulong frn, ulong parent, uint attr, ReadOnlySpan<char> name)
    {
        ulong key = frn & Mask;
        if (map.TryGetValue(key, out int old))
        {
            ref Entry o = ref ents[old];
            if (o.Parent == parent && orig.AsSpan(o.Off, o.Len).SequenceEqual(name)) { o.Attr = attr; return; }
            o.Attr |= Dead; deadChars += o.Len;
        }
        int need = pool + name.Length + 1;
        if (need > lower.Length && deadChars > pool / 4) { Compact(); need = pool + name.Length + 1; }
        if (need > lower.Length)
        {
            int n = Math.Max(lower.Length * 2, need);
            Array.Resize(ref lower, n); Array.Resize(ref orig, n);
        }
        if (count == ents.Length) Array.Resize(ref ents, count * 2);
        name.CopyTo(orig.AsSpan(pool));
        name.ToLowerInvariant(lower.AsSpan(pool));
        orig[pool + name.Length] = lower[pool + name.Length] = '\0';
        ents[count] = new Entry { Frn = frn, Parent = parent, Off = pool, Len = name.Length, Attr = attr };
        map[key] = count++;
        pool = need;
    }

    /// <summary>삭제된 항목에 죽음 표시만 한다 (풀은 Compact에서 회수).</summary>
    public void Remove(ulong frn)
    {
        if (map.Remove(frn & Mask, out int i)) { ents[i].Attr |= Dead; deadChars += ents[i].Len; }
    }

    // Reclaim dead names. Entry indices stay stable (live ResultLists hold them); dead entries just shrink to Len 0.
    void Compact()
    {
        int w = 0;
        for (int i = 0; i < count; i++)
        {
            ref Entry e = ref ents[i];
            if ((e.Attr & Dead) != 0) { e.Off = w; e.Len = 0; continue; }
            Array.Copy(lower, e.Off, lower, w, e.Len + 1);
            Array.Copy(orig, e.Off, orig, w, e.Len + 1);
            e.Off = w; w += e.Len + 1;
        }
        pool = w; deadChars = 0;
    }

    #endregion

    #region MFT / USN journal

    /// <summary>USN_RECORD_V2 묶음을 해석해 저장소에 반영한다. journal=true면 생성/이름변경/삭제 사유를 구분한다.</summary>
    void Apply(byte* p, byte* end, bool journal)
    {
        while (p + 60 <= end)
        {
            int len = *(int*)p;
            if (len <= 0) break;
            if (*(ushort*)(p + 4) == 2)   // USN_RECORD_V2
            {
                ulong frn = *(ulong*)(p + 8);
                if ((frn & Mask) >= 24)   // skip $MFT, $Bitmap... metafiles
                {
                    uint reason = *(uint*)(p + 40);
                    if (journal && (reason & 0x200) != 0) Remove(frn);
                    else if (!journal || (reason & 0x2100) != 0)   // create | rename-new
                        Add(frn, *(ulong*)(p + 16), *(uint*)(p + 52),
                            new ReadOnlySpan<char>(p + *(ushort*)(p + 58), *(ushort*)(p + 56) / 2));
                }
            }
            p += len;
        }
    }

    /// <summary>MFT 전체를 열거해 초기 인덱스를 만들고, 이어서 저널 감시 스레드를 시작한다. 관리자 권한 필요.</summary>
    public void Load()
    {
        h = CreateFile(@"\\.\" + Root[0] + ":", 0x80000000, 3, 0, 3, 0, 0);
        if (h.IsInvalid) throw new System.ComponentModel.Win32Exception();
        byte* jb = stackalloc byte[64];
        if (!DeviceIoControl(h, 0x900F4, null, 0, jb, 64, out _, 0)) throw new System.ComponentModel.Win32Exception();
        ulong id = *(ulong*)jb; long next = *(long*)(jb + 16);   // read before enumerating: replay covers the gap

        byte* buf = (byte*)NativeMemory.Alloc(1 << 20);
        try
        {
            byte* med = stackalloc byte[24];
            *(ulong*)med = 0; *(long*)(med + 8) = 0; *(long*)(med + 16) = next;
            while (DeviceIoControl(h, 0x900B3, med, 24, buf, 1 << 20, out int ret, 0))
            {
                *(ulong*)med = *(ulong*)buf;
                Apply(buf + 8, buf + ret, false);
            }
            if (Marshal.GetLastWin32Error() != 38) throw new System.ComponentModel.Win32Exception(); // 38 = EOF
        }
        finally { NativeMemory.Free(buf); }
        new Thread(() => Watch(id, next)) { IsBackground = true }.Start();
    }

    /// <summary>USN 저널을 블로킹으로 읽으며 변경을 실시간 반영한다.</summary>
    void Watch(ulong id, long next)
    {
        byte* buf = (byte*)NativeMemory.Alloc(1 << 18);
        byte* rd = stackalloc byte[40];
        while (true)
        {
            *(long*)rd = next; *(uint*)(rd + 8) = 0x3300; *(uint*)(rd + 12) = 0;
            *(long*)(rd + 16) = 0; *(long*)(rd + 24) = 1; *(ulong*)(rd + 32) = id;   // block until data
            if (!DeviceIoControl(h!, 0x900BB, rd, 40, buf, 1 << 18, out int ret, 0)) return; // ponytail: journal wrap/error stops live updates; rebuild by restart
            next = *(long*)buf;
            rw.EnterWriteLock();
            try { Apply(buf + 8, buf + ret, true); } finally { rw.ExitWriteLock(); }
        }
    }

    #endregion

    #region Query

    /// <summary>모든 검색어를 포함(AND, 대소문자 무시)하는 엔트리 인덱스들. 가장 긴 검색어로 풀을 병렬 SIMD 스캔한다.</summary>
    public int[] Search(string[] terms, CancellationToken ct)
    {
        rw.EnterReadLock();
        try
        {
            Entry[] ents = this.ents; char[] lower = this.lower; int count = this.count, n = pool;
            if (terms.Length == 0)
            {
                var all = new List<int>(count);
                for (int i = 0; i < count; i++) if ((ents[i].Attr & Dead) == 0) all.Add(i);
                return all.ToArray();
            }
            string primary = terms.MaxBy(t => t.Length)!;   // most selective term drives the scan
            int parts = n < 1 << 18 ? 1 : Environment.ProcessorCount * 4;
            var res = new List<int>[parts];
            Parallel.For(0, parts, new ParallelOptions { CancellationToken = ct }, p =>
            {
                int s = (int)((long)n * p / parts), e = (int)((long)n * (p + 1) / parts);
                var span = lower.AsSpan(s, Math.Min(n, e + primary.Length - 1) - s);   // overlap so boundary matches aren't lost
                var list = new List<int>();
                int pos = 0;
                while (pos < e - s)
                {
                    int k = span[pos..].IndexOf(primary.AsSpan());
                    if (k < 0 || s + pos + k >= e) break;
                    int abs = s + pos + k, lo = 0, hi = count - 1;
                    while (lo < hi) { int m = (lo + hi + 1) >> 1; if (ents[m].Off <= abs) lo = m; else hi = m - 1; }
                    Entry en = ents[lo];
                    if ((en.Attr & Dead) == 0)
                    {
                        var name = lower.AsSpan(en.Off, en.Len);
                        bool ok = en.Off + name.IndexOf(primary.AsSpan()) == abs;   // count a name only at its first hit: no dupes across chunk borders
                        foreach (var t in terms) if (name.IndexOf(t.AsSpan()) < 0) { ok = false; break; }
                        if (ok) list.Add(lo);
                    }
                    pos = en.Off + en.Len + 1 - s;   // jump to the next name
                }
                res[p] = list;
            });
            return res.SelectMany(l => l).ToArray();
        }
        finally { rw.ExitReadLock(); }
    }

    /// <summary>엔트리의 이름/폴더 경로/폴더 여부. 경로는 부모를 따라 올라가며 그때그때 만든다.</summary>
    public (string Name, string Dir, bool IsDir) Describe(int i)
    {
        rw.EnterReadLock();
        try
        {
            Entry e = ents[i];
            return (new string(orig, e.Off, e.Len), DirOf(e), (e.Attr & DirAttr) != 0);
        }
        finally { rw.ExitReadLock(); }
    }

    /// <summary>부모 체인을 따라 올라가 폴더 경로를 만든다 (락은 호출자가 잡는다).</summary>
    string DirOf(Entry e)
    {
        var parts = new List<string>();
        ulong p = e.Parent;
        while (parts.Count < 256 && map.TryGetValue(p & Mask, out int pi))
        {
            Entry pe = ents[pi];
            parts.Add(new string(orig, pe.Off, pe.Len));
            p = pe.Parent;
        }
        parts.Reverse();
        return Root + string.Join('\\', parts);
    }

    /// <summary>고급 검색(정규식, 대소문자, 단어, 경로, OR/NOT, 확장자/필터 등). 엔트리를 하나씩 검사하므로 평문 검색보다 느리다.</summary>
    public int[] Find(Query q, CancellationToken ct)
    {
        if (q.Fast) return Search(q.FastTerms, ct);
        rw.EnterReadLock();
        try
        {
            Entry[] ents = this.ents; int count = this.count;
            int parts = count < 1 << 14 ? 1 : Environment.ProcessorCount * 4;
            var res = new List<int>[parts];
            Parallel.For(0, parts, new ParallelOptions { CancellationToken = ct }, p =>
            {
                var list = new List<int>();
                int s = (int)((long)count * p / parts), e = (int)((long)count * (p + 1) / parts);
                for (int i = s; i < e; i++)
                    if ((ents[i].Attr & Dead) == 0 && Matches(q, i)) list.Add(i);
                res[p] = list;
            });
            return res.SelectMany(l => l).ToArray();
        }
        finally { rw.ExitReadLock(); }
    }

    bool Matches(Query q, int i)
    {
        if (q.Alts.Length == 0) return true;
        string? full = null;   // 전체 경로는 필요할 때만 한 번 만든다
        foreach (var alt in q.Alts)
        {
            bool all = true;
            foreach (var t in alt) if (!Test(t, i, ref full)) { all = false; break; }
            if (all) return true;
        }
        return false;
    }

    bool Test(Query.Term t, int i, ref string? full)
    {
        Entry e = ents[i];
        bool dir = (e.Attr & DirAttr) != 0, r;
        var name = orig.AsSpan(e.Off, e.Len);
        if (t.Exts != null)
        {
            int dot = name.LastIndexOf('.');
            r = !dir && dot >= 0 && t.Exts.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name[(dot + 1)..]);
        }
        else
        {
            r = (t.Dir != 1 || dir) && (t.Dir != 2 || !dir);
            if (r && (t.Re != null || t.Text.Length > 0))
            {
                ReadOnlySpan<char> hay = name;
                if (t.Path)
                {
                    string d = DirOf(e);
                    full ??= (d.EndsWith('\\') ? d : d + '\\') + new string(name);
                    hay = full;
                }
                r = t.Re != null ? t.Re.IsMatch(hay) : Contains(hay, t.Text, t.Case, t.Word);
            }
        }
        return r != t.Not;
    }

    static bool Contains(ReadOnlySpan<char> hay, string needle, bool cs, bool word)
    {
        var cmp = cs ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int from = 0;
        while (from <= hay.Length)
        {
            int k = hay[from..].IndexOf(needle, cmp);
            if (k < 0) return false;
            int a = from + k, b = a + needle.Length;
            if (!word || ((a == 0 || !char.IsLetterOrDigit(hay[a - 1])) && (b == hay.Length || !char.IsLetterOrDigit(hay[b])))) return true;
            from = a + 1;
        }
        return false;
    }

    #endregion

    #region Native

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint sec, uint disp, uint flags, nint tmpl);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, void* inBuf, int inSize, void* outBuf, int outSize, out int ret, nint ovl);

    #endregion
}

/// <summary>All volumes + a virtual (lazy) result list so 1M hits cost nothing until scrolled into view.</summary>
public static class Catalog
{
    static Volume[] vols = [];
    static int pending;
    static bool started;
    public static readonly List<string> Errors = [];
    public static bool Busy => pending > 0;
    public static long Total => vols.Sum(v => (long)v.Count);
    public static event Action? Changed;

    /// <summary>NTFS 드라이브마다 백그라운드로 인덱싱을 시작한다. 하나 끝날 때마다 Changed 발생.</summary>
    public static void Start()
    {
        if (started) return;   // 새 검색 창을 열어도 인덱스는 한 번만 만든다
        started = true;
        var drives = DriveInfo.GetDrives()
            .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady && d.DriveFormat == "NTFS").ToList();
        pending = drives.Count;
        foreach (var d in drives)
            Task.Run(() =>
            {
                try
                {
                    var v = new Volume(d.Name[0]);
                    v.Load();
                    lock (Errors) vols = [.. vols, v];
                }
                catch (Exception ex) { lock (Errors) Errors.Add($"{d.Name} {ex.Message}"); }
                Interlocked.Decrement(ref pending);
                Changed?.Invoke();
            });
    }

    /// <summary>공백으로 나눈 검색어로 모든 볼륨을 검색한다.</summary>
    /// <summary>쿼리를 해석(잘못된 정규식이면 ArgumentException)해 모든 볼륨에서 검색한다.</summary>
    public static ResultList Search(string q, SearchOptions o, CancellationToken ct)
    {
        var query = Query.Parse(q, o);
        var vs = vols;
        var hits = new int[vs.Length][];
        for (int i = 0; i < vs.Length; i++) hits[i] = vs[i].Find(query, ct);
        return new ResultList(vs, hits);
    }
}

public sealed class ResultList : IList
{
    readonly Volume[] vs; readonly int[][] hits; readonly int[] start;
    int[]? perm;   // display position -> unsorted position; null = unsorted
    public ResultList(Volume[] vs, int[][] hits)
    {
        this.vs = vs; this.hits = hits;
        start = new int[vs.Length + 1];
        for (int i = 0; i < vs.Length; i++) start[i + 1] = start[i] + hits[i].Length;
    }
    public int Count => start[^1];

    const int SortCap = 300_000;   // ponytail: sorting describes (and for size/date, stats) every row; above this we skip. Cache keys if it matters.
    /// <summary>Sorted view by "Name"/"Dir"/"Size"/"Modified", or null if there are too many rows.</summary>
    public ResultList? Sorted(string col, bool desc, CancellationToken ct)
    {
        int n = Count;
        if (n > SortCap) return null;
        var order = new int[n];
        for (int i = 0; i < n; i++) order[i] = i;
        var po = new ParallelOptions { CancellationToken = ct };
        if (col is "Name" or "Dir")
        {
            var keys = new string[n];
            Parallel.For(0, n, po, i => { var d = Describe(i); keys[i] = col == "Name" ? d.Name : d.Dir + '\\' + d.Name; });
            Array.Sort(keys, order, StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            var keys = new long[n];
            Parallel.For(0, n, po, i => { var r = new Row(this, i); r.Stat(); keys[i] = col == "Size" ? r.Bytes : r.Time.Ticks; });
            Array.Sort(keys, order);
        }
        if (desc) Array.Reverse(order);
        return new ResultList(vs, hits) { perm = perm == null ? order : order.Select(j => perm[j]).ToArray() };
    }

    public (string Name, string Dir, bool IsDir) Describe(int index)
    {
        if (perm != null) index = perm[index];
        int v = 0;
        while (index >= start[v + 1]) v++;
        return vs[v].Describe(hits[v][index - start[v]]);
    }
    #region IList (읽기 전용 가상 목록: 필요한 인덱스만 Row로 만든다)

    public object? this[int index] { get => new Row(this, index); set => throw new NotSupportedException(); }
    public int IndexOf(object? value) => value is Row r && r.Src == this ? r.Index : -1;
    public bool Contains(object? value) => IndexOf(value) >= 0;
    public IEnumerator GetEnumerator() { for (int i = 0; i < Count; i++) yield return this[i]; }
    public void CopyTo(Array array, int index) { for (int i = 0; i < Count; i++) array.SetValue(this[i], index + i); }
    public bool IsReadOnly => true;
    public bool IsFixedSize => true;
    public bool IsSynchronized => false;
    public object SyncRoot => this;
    public int Add(object? value) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, object? value) => throw new NotSupportedException();
    public void Remove(object? value) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();

    #endregion
}

/// <summary>목록 한 줄. 이름/경로는 생성 시, 크기/수정일은 처음 요청될 때 읽는다.</summary>
public sealed class Row
{
    public readonly ResultList Src; public readonly int Index;
    public string Name { get; }
    public string Dir { get; }
    public bool IsDir { get; }
    public string Full => Dir.EndsWith('\\') ? Dir + Name : Dir + '\\' + Name;
    string size = "", mod = ""; bool stat;
    public long Bytes = -1; public DateTime Time;   // sort keys, valid after Stat()

    public Row(ResultList src, int index) { Src = src; Index = index; (Name, Dir, IsDir) = src.Describe(index); }

    internal void Stat()   // size/date aren't in the MFT listing: stat only rows that get drawn (or sorted)
    {
        if (stat) return; stat = true;
        try
        {
            FileSystemInfo fi = IsDir ? new DirectoryInfo(Full) : new FileInfo(Full);
            if (!fi.Exists) return;
            Time = fi.LastWriteTime;
            mod = Time.ToString("yyyy-MM-dd HH:mm");
            if (fi is FileInfo f) { Bytes = f.Length; size = ((f.Length + 1023) / 1024).ToString("N0") + " KB"; }
        }
        catch { }
    }
    public string Size { get { Stat(); return size; } }
    public string Modified { get { Stat(); return mod; } }
    public override bool Equals(object? o) => o is Row r && r.Src == Src && r.Index == Index;
    public override int GetHashCode() => Index;
}
