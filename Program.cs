using System.Diagnostics;
using System.Security.Principal;
using System.Windows;

namespace FastFind;

static class Program
{
    #region Entry point

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--selftest")) return SelfTest();

        // Raw MFT access needs admin: relaunch elevated instead of forcing a manifest (keeps --selftest runnable).
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
        {
            try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" }); } catch { }
            return 0;
        }

        // 단일 인스턴스: 이미 (트레이에) 떠 있으면 그 창을 다시 열고 끝낸다
        using var mutex = new Mutex(true, @"Local\FastFind.Single", out bool first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting(@"Local\FastFind.Show").Set(); } catch { }
            return 0;
        }
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\FastFind.Show");
        var app = new Application();
        Theme.Init();
        var win = new MainWindow();
        new Thread(() => { while (show.WaitOne()) app.Dispatcher.BeginInvoke(Tray.Show); }) { IsBackground = true }.Start();
        if (args.Contains("--tray"))   // Windows 시작 시 자동 실행: 창 없이 트레이로만 시작
        {
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;   // 창이 한 번도 안 뜬 채로도 종료 규칙이 꼬이지 않게
            app.MainWindow = win;
            app.Run();
        }
        else app.Run(win);
        return 0;
    }

    #endregion

    #region Self test

    /// <summary>`FastFind.exe --selftest`: 관리자 권한/실제 디스크 없이 메모리 상의 가짜 볼륨으로 검색 로직을 검증한다. 통과 0, 실패 1.</summary>
    static int SelfTest()
    {
        const ulong Root = 5;
        var v = new Volume('X');
        v.Add(100, Root, 0x10, "Docs");
        v.Add(101, 100, 0, "Report Final.TXT");
        v.Add(102, Root, 0, "other.txt");
        for (ulong i = 0; i < 300_000; i++) v.Add(1000 + i, Root, 0, i % 50_000 == 7 ? $"needle{i}.bin" : $"file{i}.dat");
        var ct = CancellationToken.None;
        bool ok = v.Search(["report", "txt"], ct).Length == 1                       // AND terms, case-insensitive
            && v.Search(["needle"], ct).Length == 6                                 // parallel chunks lose nothing
            && v.Search([], ct).Length == v.Count;
        var d = v.Describe(v.Search(["report"], ct)[0]);
        ok &= d == ("Report Final.TXT", @"X:\Docs", false);
        int F(string q, SearchOptions o) => v.Find(Query.Parse(q, o), ct).Length;   // 고급 검색 헬퍼
        var plain = new SearchOptions(false, false, false, false, FilterKind.All);
        ok &= F(@"^report.*\.txt$", plain with { UseRegex = true }) == 1            // 정규식
            && F("report", plain with { MatchCase = true }) == 0 && F("Report", plain with { MatchCase = true }) == 1
            && F("report|other", plain) == 2                                        // OR
            && F("txt !report", plain) == 1                                         // NOT
            && F("*.txt", plain) == 2 && F("ext:txt", plain) == 2                   // 와일드카드, 확장자
            && F("docs report", plain with { MatchPath = true }) == 1               // 경로 매칭
            && F("", plain with { Filter = FilterKind.Folder }) == 1
            && F("report", plain with { WholeWord = true }) == 1 && F("repo", plain with { WholeWord = true }) == 0;
        v.Add(101, 100, 0, "renamed.doc"); v.Remove(102);                           // journal-style updates
        ok &= v.Search(["report"], ct).Length == 0 && v.Search(["renamed"], ct).Length == 1 && v.Search(["other"], ct).Length == 0;
        v.Add(103, Root, 0, "abab.bin");
        ok &= v.Search(["ab"], ct).Length == 1;                                     // two hits in one name = one result
        for (int i = 0; i < 2_000_000; i++) v.Add(104, Root, 0, $"churn{i}.tmp");   // forces compaction of dead names
        ok &= v.Search(["churn"], ct).Length == 1 && v.Search(["abab"], ct).Length == 1
            && v.Describe(v.Search(["abab"], ct)[0]).Name == "abab.bin";
        return ok ? 0 : 1;
    }

    #endregion
}
