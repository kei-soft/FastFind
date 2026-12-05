using System.Text;
using System.Text.RegularExpressions;

namespace FastFind;

/// <summary>결과 필터 (Everything의 필터 드롭다운과 동일한 분류).</summary>
public enum FilterKind { All, Folder, File, Audio, Compressed, Document, Executable, Picture, Video }

/// <summary>검색 옵션 (Search 메뉴).</summary>
public sealed record SearchOptions(bool MatchCase, bool WholeWord, bool MatchPath, bool UseRegex, FilterKind Filter);

/// <summary>
/// 파싱된 검색식. 구문: 공백=AND, |=OR, !=NOT, "구문", * ? 와일드카드(이름 전체 일치),
/// ext:a;b file: folder: path: case: nocase: ww: regex: 함수. 정규식 모드에서는 입력 전체가 하나의 정규식.
/// </summary>
public sealed class Query
{
    public sealed class Term
    {
        public bool Not, Path, Case, Word;
        public int Dir;                  // 1 = 폴더만, 2 = 파일만
        public string Text = "";         // 평문 조각
        public Regex? Re;                // 정규식 / 와일드카드
        public HashSet<string>? Exts;    // 확장자 집합 (점 없음, 대소문자 무시)
    }

    public Term[][] Alts = [];           // OR 로 묶인 AND 그룹들
    public bool Fast;                    // 평문 AND 검색뿐이면 SIMD 경로 사용
    public string[] FastTerms = [];

    static readonly Dictionary<FilterKind, string> ExtText = new()
    {
        [FilterKind.Audio] = "aac ac3 aif aifc aiff au cda dts fla flac it m1a m2a m3u m4a mid midi mka mod mp2 mp3 mpa ogg opus ra rmi snd spc umx voc wav wma xm",
        [FilterKind.Compressed] = "7z ace arj bz2 cab gz gzip jar r00 r01 r02 r03 rar tar tgz z zip",
        [FilterKind.Document] = "c chm cpp csv cxx doc docm docx dot dotm dotx h hpp htm html hxx ini java lua mht mhtml odp ods odt pdf pps ppsm ppsx ppt pptm pptx potm potx rtf sldm sldx thmx txt vsd wpd wps wri xls xlsb xlsm xlsx xltm xltx xml",
        [FilterKind.Executable] = "bat cmd exe msi scr",
        [FilterKind.Picture] = "ani bmp gif ico jpe jpeg jpg pcx png psd tga tif tiff webp wmf",
        [FilterKind.Video] = "3g2 3gp 3gp2 3gpp amr asf avi bdmv bik d2v divx drc dsa dsm dss dsv flc fli flic flv ifo ivf m1v m2v m4b m4p m4v mkv mov mp2v mp4 mpe mpeg mpg mpv2 qt qtl rm rmvb rp rpm smk swf ts vob webm wmv",
    };

    /// <summary>잘못된 정규식이면 ArgumentException.</summary>
    public static Query Parse(string text, SearchOptions o)
    {
        var alts = new List<List<Term>>();
        if (o.UseRegex)
        {
            if (text.Length > 0) alts.Add([new Term { Re = Rx(text, o.MatchCase), Path = o.MatchPath }]);
        }
        else
        {
            var cur = new List<Term>();
            var sb = new StringBuilder();
            bool inQuote = false;
            void Flush()
            {
                if (sb.Length > 0)
                {
                    string tok = sb.ToString();
                    bool not = tok.Length > 1 && tok[0] == '!';
                    cur.Add(MakeTerm(not ? tok[1..] : tok, not, o));
                }
                sb.Clear();
            }
            foreach (char ch in text)
            {
                if (ch == '"') inQuote = !inQuote;
                else if (!inQuote && ch == ' ') Flush();
                else if (!inQuote && ch == '|') { Flush(); if (cur.Count > 0) { alts.Add(cur); cur = []; } }
                else sb.Append(ch);
            }
            Flush();
            if (cur.Count > 0) alts.Add(cur);
        }

        Term? ft = o.Filter switch
        {
            FilterKind.All => null,
            FilterKind.Folder => new Term { Dir = 1 },
            FilterKind.File => new Term { Dir = 2 },
            var k => new Term { Exts = ExtText[k].Split(' ').ToHashSet(StringComparer.OrdinalIgnoreCase) },
        };
        if (ft != null)
        {
            if (alts.Count == 0) alts.Add([]);
            foreach (var a in alts) a.Add(ft);
        }

        var q = new Query { Alts = alts.Select(a => a.ToArray()).ToArray() };
        q.Fast = q.Alts.Length <= 1 && q.Alts.All(a => a.All(t => !t.Not && t.Re == null && t.Exts == null && t.Dir == 0 && !t.Path && !t.Case && !t.Word));
        if (q.Fast && q.Alts.Length == 1) q.FastTerms = q.Alts[0].Select(t => t.Text.ToLowerInvariant()).ToArray();
        return q;
    }

    static Term MakeTerm(string tok, bool not, SearchOptions o)
    {
        var t = new Term { Not = not, Path = o.MatchPath, Case = o.MatchCase, Word = o.WholeWord };
        int c = tok.IndexOf(':');
        if (c > 0)
        {
            string arg = tok[(c + 1)..];
            switch (tok[..c].ToLowerInvariant())
            {
                case "ext": t.Exts = arg.ToLowerInvariant().Split(';', StringSplitOptions.RemoveEmptyEntries).Select(e => e.TrimStart('.')).ToHashSet(StringComparer.OrdinalIgnoreCase); return t;
                case "folder": t.Dir = 1; tok = arg; break;
                case "file": t.Dir = 2; tok = arg; break;
                case "path": t.Path = true; tok = arg; break;
                case "case": t.Case = true; tok = arg; break;
                case "nocase": t.Case = false; tok = arg; break;
                case "ww": case "wholeword": t.Word = true; tok = arg; break;
                case "regex": if (arg.Length > 0) t.Re = Rx(arg, t.Case); return t;
            }
        }
        if (tok.Contains('\\')) t.Path = true;   // 경로 구분자가 있으면 경로 전체에서 찾는다
        if (tok.IndexOfAny(['*', '?']) >= 0)
            t.Re = Rx("^" + Regex.Escape(tok).Replace("\\*", ".*").Replace("\\?", ".") + "$", t.Case);
        else t.Text = tok;
        return t;
    }

    // ponytail: Compiled 정규식은 생성 비용이 ms 단위. 입력 중 반복 생성이 거슬리면 캐시한다.
    static Regex Rx(string p, bool cs) =>
        new(p, RegexOptions.Compiled | RegexOptions.CultureInvariant | (cs ? RegexOptions.None : RegexOptions.IgnoreCase));
}
