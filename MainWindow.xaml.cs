using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;

namespace FastFind;

public partial class MainWindow : Window
{
    CancellationTokenSource? cts;   // 진행 중인 검색 (새 입력이 오면 취소)
    readonly Action changed;

    readonly bool isMain;   // 첫 창만 트레이로 숨는다 (New Search Window로 연 창은 그냥 닫힘)

    /// <summary>메인 창의 닫기(X)는 종료가 아니라 트레이로 숨기기.</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (isMain && !Tray.Quitting) { e.Cancel = true; Hide(); }
        base.OnClosing(e);
    }

    public MainWindow()
    {
        ThemeMode = Theme.Mode;   // 새 창도 현재 테마로
        InitializeComponent();
        if (!Tray.Active) { isMain = true; Tray.Init(this); }
        changed = () => Dispatcher.BeginInvoke(Search);   // 인덱싱이 진행될 때마다 재검색
        Catalog.Changed += changed;
        Closed += (_, _) => Catalog.Changed -= changed;
        Catalog.Start();

        foreach (var k in Enum.GetValues<FilterKind>())   // Search > Filter 메뉴
        {
            var mi = new MenuItem { Header = k.ToString(), Tag = k };
            mi.Click += (_, _) => F.SelectedItem = k;
            MFilter.Items.Add(mi);
        }
        F.ItemsSource = Enum.GetValues<FilterKind>();
        F.SelectedIndex = 0;

        L.AddHandler(GridViewColumnHeader.ClickEvent, new RoutedEventHandler(OnHeader));
        LoadBookmarks();
        Loaded += (_, _) => { Q.Focus(); Search(); };
    }

    #region Search

    void OnQuery(object s, EventArgs e) => Search();
    void OnOpt(object s, RoutedEventArgs e) => Search();

    SearchOptions Opts => new(MCase.IsChecked == true, MWord.IsChecked == true, MPath.IsChecked == true, MRegex.IsChecked == true,
        F.SelectedItem is FilterKind k ? k : FilterKind.All);

    /// <summary>현재 검색어/옵션/정렬로 백그라운드 검색 후 목록과 상태 바를 갱신한다.</summary>
    async void Search()
    {
        if (!IsLoaded) return;   // 생성자 중(Application.Run 전)에는 UI 동기화 컨텍스트가 없어 await 이후 크래시 → Loaded에서 첫 검색
        cts?.Cancel();
        var c = cts = new CancellationTokenSource();
        string q = Q.Text, col = sortCol; bool d = desc, capped = false;
        var opts = Opts;
        var sw = Stopwatch.StartNew();
        ResultList r;
        try
        {
            r = await Task.Run(() =>
            {
                var x = Catalog.Search(q, opts, c.Token);
                if (col == null) return x;
                var s = x.Sorted(col, d, c.Token);
                capped = s == null;   // 결과가 너무 많으면 정렬 생략
                return s ?? x;
            });
        }
        catch when (c.IsCancellationRequested) { return; }
        catch (ArgumentException ex) { Status.Text = "⚠ " + ex.Message; return; }   // 잘못된 정규식
        if (c.IsCancellationRequested) return;   // 더 새로운 검색이 있으면 결과 버림
        L.ItemsSource = r;
        string err = Catalog.Errors.Count > 0 ? "  ⚠ " + string.Join("; ", Catalog.Errors) : "";
        Status.Text = $"{r.Count:N0} objects ({sw.ElapsedMilliseconds} ms) of {Catalog.Total:N0}" + (Catalog.Busy ? "  — indexing…" : "")
            + (capped ? "  — too many results to sort" : "") + err;
    }

    #endregion

    #region Sorting

    string? sortCol; bool desc;   // 정렬 칼럼(바인딩 경로)과 방향
    static readonly Dictionary<string, string> Titles = new() { ["Name"] = "Name", ["Dir"] = "Path", ["Size"] = "Size", ["Modified"] = "Date Modified" };

    /// <summary>헤더 클릭: 같은 칼럼이면 방향 전환, 아니면 오름차순.</summary>
    void OnHeader(object s, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column.DisplayMemberBinding: Binding { Path.Path: var key } }) return;
        SetSort(key, sortCol == key && !desc);
    }

    /// <summary>View > Sort By 메뉴.</summary>
    void OnSortMenu(object s, RoutedEventArgs e)
    {
        string t = (string)((MenuItem)s).Tag;
        if (t == "asc") SetSort(sortCol ?? "Name", false);
        else if (t == "desc") SetSort(sortCol ?? "Name", true);
        else SetSort(t, desc);
    }

    void SetSort(string key, bool descending)
    {
        sortCol = key; desc = descending;
        foreach (var col in ((GridView)L.View).Columns)
        {
            string k = ((Binding)col.DisplayMemberBinding).Path.Path;
            col.Header = Titles[k] + (k == key ? (desc ? " ▼" : " ▲") : "");
        }
        Search();
    }

    #endregion

    #region Keyboard

    /// <summary>창 단위 단축키: 검색 옵션 토글, 새 창, 검색창 포커스, 확대/축소.</summary>
    void OnWinKey(object s, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        void Toggle(MenuItem m) { m.IsChecked = m.IsChecked != true; Search(); }
        switch (e.Key)
        {
            case Key.I: Toggle(MCase); break;
            case Key.B: Toggle(MWord); break;
            case Key.U: Toggle(MPath); break;
            case Key.R: Toggle(MRegex); break;
            case Key.N: OnNewWindow(s, e); break;
            case Key.F: Q.Focus(); Q.SelectAll(); break;
            case Key.OemPlus or Key.Add: Zoom(1); break;
            case Key.OemMinus or Key.Subtract: Zoom(-1); break;
            case Key.D0 or Key.NumPad0: Zoom(0); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>검색창에서 ↓ 키: 목록으로 포커스 이동.</summary>
    void OnQueryKey(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Down && L.Items.Count > 0) { L.Focus(); L.SelectedIndex = Math.Max(L.SelectedIndex, 0); e.Handled = true; }
    }

    void OnListKey(object s, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control), shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (e.Key)
        {
            case Key.Enter: OnOpen(s, e); break;
            case Key.F2: OnRename(s, e); break;
            case Key.Delete: OnDelete(s, e); break;
            case Key.C when ctrl && shift: OnCopy(s, e); break;
            case Key.C when ctrl: Put(false); break;
            case Key.X when ctrl: Put(true); break;
            case Key.System when e.SystemKey == Key.Enter: OnProps(s, e); break;   // Alt+Enter
            default: return;
        }
        e.Handled = true;
    }

    #endregion

    #region File menu

    Row? Sel => L.SelectedItem as Row;
    List<Row> Selected => L.SelectedItems.Cast<Row>().ToList();

    /// <summary>파일 작업 실행 후 잠시 뒤 재검색 (저널이 변경을 반영할 시간을 준다).</summary>
    void Try(Action a)
    {
        try { a(); } catch (Exception ex) { Status.Text = ex.Message; }
        Refresh();
    }

    async void Refresh() { await Task.Delay(500); Search(); }

    void OnNewWindow(object s, EventArgs e) => new MainWindow().Show();
    void OnClose(object s, RoutedEventArgs e) => Close();
    void OnExit(object s, RoutedEventArgs e) => Tray.Quit();

    /// <summary>선택 항목을 연결된 프로그램으로 연다 (더블클릭/Enter/메뉴).</summary>
    void OnOpen(object s, EventArgs e)
    {
        if (Sel is { } r)
            try { Process.Start(new ProcessStartInfo(r.Full) { UseShellExecute = true }); }
            catch (Exception ex) { Status.Text = ex.Message; }
    }

    void OnOpenPath(object s, RoutedEventArgs e)
    {
        if (Sel is { } r) Process.Start("explorer.exe", $"\"{r.Dir}\"");
    }

    /// <summary>탐색기에서 해당 파일이 선택된 상태로 폴더를 연다.</summary>
    void OnFolder(object s, RoutedEventArgs e)
    {
        if (Sel is { } r) Process.Start("explorer.exe", $"/select,\"{r.Full}\"");
    }

    void OnOpenWith(object s, RoutedEventArgs e)
    {
        if (Sel is { } r) Process.Start("rundll32.exe", $"shell32.dll,OpenAs_RunDLL \"{r.Full}\"");
    }

    void OnProps(object s, EventArgs e)
    {
        if (Sel is { } r)
            try { Process.Start(new ProcessStartInfo(r.Full) { UseShellExecute = true, Verb = "properties" }); }
            catch (Exception ex) { Status.Text = ex.Message; }
    }

    void OnRename(object s, EventArgs e)
    {
        if (Sel is not { } r) return;
        string? n = Ask("Rename", r.Name);
        if (string.IsNullOrWhiteSpace(n) || n == r.Name) return;
        Try(() =>
        {
            string to = Path.Combine(r.Dir, n);
            if (r.IsDir) Directory.Move(r.Full, to); else File.Move(r.Full, to);
        });
    }

    /// <summary>휴지통으로 삭제 (확인 대화상자는 셸이 띄운다).</summary>
    void OnDelete(object s, EventArgs e)
    {
        var sel = Selected;
        if (sel.Count == 0) return;
        Try(() =>
        {
            foreach (var r in sel)
                if (r.IsDir) FileSystem.DeleteDirectory(r.Full, UIOption.AllDialogs, RecycleOption.SendToRecycleBin);
                else FileSystem.DeleteFile(r.Full, UIOption.AllDialogs, RecycleOption.SendToRecycleBin);
        });
    }

    /// <summary>현재 결과를 CSV 또는 텍스트 파일로 저장.</summary>
    async void OnExport(object s, RoutedEventArgs e)
    {
        if (L.ItemsSource is not ResultList list) return;
        var dlg = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv|Text (*.txt)|*.txt", FileName = "FastFind" };
        if (dlg.ShowDialog(this) != true) return;
        bool csv = dlg.FilterIndex == 1; string file = dlg.FileName;
        Status.Text = "Exporting…";
        try
        {
            await Task.Run(() =>
            {
                static string Q(string v) => "\"" + v.Replace("\"", "\"\"") + "\"";
                using var w = new StreamWriter(file, false, new UTF8Encoding(true));
                if (csv) w.WriteLine("Name,Path,Size,Date Modified");
                for (int i = 0; i < list.Count; i++)
                {
                    var r = new Row(list, i);
                    w.WriteLine(csv ? $"{Q(r.Name)},{Q(r.Dir)},{Q(r.Size)},{Q(r.Modified)}" : r.Full);
                }
            });
            Status.Text = $"Exported {list.Count:N0} items to {file}";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    /// <summary>한 줄 입력 대화상자.</summary>
    string? Ask(string title, string initial)
    {
        var tb = new TextBox { Text = initial, Margin = new Thickness(12), MinWidth = 360 };
        var ok = new Button { Content = "OK", IsDefault = true, Width = 80, Margin = new Thickness(0, 0, 8, 12) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Width = 80, Margin = new Thickness(0, 0, 12, 12) };
        var w = new Window
        {
            Title = title, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Content = new StackPanel
            {
                Children = { tb, new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } } }
            },
        };
        ok.Click += (_, _) => w.DialogResult = true;
        w.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        return w.ShowDialog() == true ? tb.Text : null;
    }

    #endregion

    #region Edit menu

    /// <summary>선택 파일을 탐색기와 호환되는 형식으로 클립보드에 올린다 (잘라내기/복사).</summary>
    void Put(bool cut)
    {
        var sel = Selected;
        if (sel.Count == 0) return;
        var files = new StringCollection();
        files.AddRange(sel.Select(r => r.Full).ToArray());
        var d = new DataObject();
        d.SetFileDropList(files);
        d.SetData("Preferred DropEffect", new MemoryStream([(byte)(cut ? 2 : 1), 0, 0, 0]));
        Clipboard.SetDataObject(d, true);
    }

    void OnCut(object s, RoutedEventArgs e) => Put(true);
    void OnCopyFile(object s, RoutedEventArgs e) => Put(false);

    /// <summary>전체 경로를 클립보드에 복사.</summary>
    void OnCopy(object s, EventArgs e)
    {
        var sel = Selected;
        if (sel.Count > 0) Clipboard.SetText(string.Join("\r\n", sel.Select(r => r.Full)));
    }

    void OnCopyName(object s, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel.Count > 0) Clipboard.SetText(string.Join("\r\n", sel.Select(r => r.Name)));
    }

    void OnSelAll(object s, RoutedEventArgs e) { L.Focus(); L.SelectAll(); }

    void OnInvert(object s, RoutedEventArgs e)
    {
        var old = L.SelectedItems.Cast<Row>().Select(r => r.Index).ToHashSet();
        L.SelectedItems.Clear();
        foreach (Row r in L.Items) if (!old.Contains(r.Index)) L.SelectedItems.Add(r);   // ponytail: 수십만 건이면 느림
    }

    void OnCopyTo(object s, RoutedEventArgs e) => Transfer(false);
    void OnMoveTo(object s, RoutedEventArgs e) => Transfer(true);

    void Transfer(bool move)
    {
        var sel = Selected;
        var dlg = new OpenFolderDialog();
        if (sel.Count == 0 || dlg.ShowDialog(this) != true) return;
        Try(() =>
        {
            foreach (var r in sel)
            {
                string to = Path.Combine(dlg.FolderName, r.Name);
                if (r.IsDir) { if (move) FileSystem.MoveDirectory(r.Full, to, UIOption.AllDialogs); else FileSystem.CopyDirectory(r.Full, to, UIOption.AllDialogs); }
                else { if (move) FileSystem.MoveFile(r.Full, to, UIOption.AllDialogs); else FileSystem.CopyFile(r.Full, to, UIOption.AllDialogs); }
            }
        });
    }

    #endregion

    #region View menu

    void OnView(object s, RoutedEventArgs e)
    {
        F.Visibility = MFilterBar.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SB.Visibility = MStatusBar.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Topmost = MTop.IsChecked == true;
    }

    void Zoom(int d) => L.FontSize = d == 0 ? 13 : Math.Clamp(L.FontSize + d, 8, 32);
    void OnZoom(object s, RoutedEventArgs e) => Zoom(int.Parse((string)((MenuItem)s).Tag));

    void OnSize(object s, RoutedEventArgs e)
    {
        var p = ((string)((MenuItem)s).Tag).Split('x');
        WindowState = WindowState.Normal; Width = int.Parse(p[0]); Height = int.Parse(p[1]);
    }

    #endregion

    #region Search menu: filter

    /// <summary>Search > Filter 서브메뉴가 열릴 때 현재 선택에 체크 표시.</summary>
    void OnFilterOpened(object s, RoutedEventArgs e)
    {
        foreach (MenuItem mi in MFilter.Items) mi.IsChecked = Equals(mi.Tag, F.SelectedItem);
    }

    #endregion

    #region Bookmarks

    record Bookmark(string Name, string Query, SearchOptions Opts);

    static readonly string BookFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastFind", "bookmarks.json");
    List<Bookmark> marks = [];

    void LoadBookmarks()
    {
        try { marks = JsonSerializer.Deserialize<List<Bookmark>>(File.ReadAllText(BookFile)) ?? []; } catch { }
        RebuildBookmarks();
    }

    void SaveBookmarks()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(BookFile)!); File.WriteAllText(BookFile, JsonSerializer.Serialize(marks)); }
        catch (Exception ex) { Status.Text = ex.Message; }
        RebuildBookmarks();
    }

    /// <summary>메뉴의 고정 항목 3개(추가/삭제/구분선) 뒤를 북마크 목록으로 다시 채운다.</summary>
    void RebuildBookmarks()
    {
        while (MBook.Items.Count > 3) MBook.Items.RemoveAt(3);
        MBookRm.Items.Clear();
        foreach (var b in marks)
        {
            string h = b.Name.Replace("_", "__");   // 메뉴에서 _ 는 단축키 표시
            var go = new MenuItem { Header = h }; go.Click += (_, _) => ApplyBookmark(b); MBook.Items.Add(go);
            var rm = new MenuItem { Header = h }; rm.Click += (_, _) => { marks.Remove(b); SaveBookmarks(); }; MBookRm.Items.Add(rm);
        }
    }

    void ApplyBookmark(Bookmark b)
    {
        MCase.IsChecked = b.Opts.MatchCase; MWord.IsChecked = b.Opts.WholeWord;
        MPath.IsChecked = b.Opts.MatchPath; MRegex.IsChecked = b.Opts.UseRegex;
        F.SelectedItem = b.Opts.Filter;
        Q.Text = b.Query;
        Search();
    }

    void OnBookAdd(object s, RoutedEventArgs e)
    {
        string? n = Ask("Add to bookmarks", Q.Text);
        if (string.IsNullOrWhiteSpace(n)) return;
        marks.Add(new Bookmark(n, Q.Text, Opts));
        SaveBookmarks();
    }

    #endregion

    #region Tools & Help

    /// <summary>메뉴가 열릴 때 체크 상태를 현재 값으로 맞춘다 (다른 창에서 바꿨을 수 있음, 예약 작업 조회는 Tools를 열 때만).</summary>
    void OnMenuOpened(object s, RoutedEventArgs e)
    {
        MDark.IsChecked = Theme.Dark;
        if (e.OriginalSource == MTools) MAuto.IsChecked = Startup.Enabled;
    }

    void OnDark(object s, RoutedEventArgs e) => Theme.Set(MDark.IsChecked == true);

    /// <summary>Windows 시작 시 자동 실행 켜기/끄기.</summary>
    void OnAuto(object s, RoutedEventArgs e)
    {
        try { Startup.Set(MAuto.IsChecked == true); }
        catch (Exception ex) { MAuto.IsChecked = Startup.Enabled; Status.Text = ex.Message; }
    }

    /// <summary>인덱스를 처음부터 다시 만들기 위해 앱을 재시작한다.</summary>
    void OnRebuild(object s, RoutedEventArgs e)
    {
        // 단일 인스턴스 뮤텍스 때문에 현재 프로세스가 끝난 뒤에 새로 띄운다
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & \"{Environment.ProcessPath}\"") { CreateNoWindow = true, UseShellExecute = false });
        Tray.Quit();
    }

    void OnSyntax(object s, RoutedEventArgs e) => MessageBox.Show(this,
        "space        AND\n|            OR\n!             NOT\n\"a b\"        exact phrase\n* ?           wildcards (match whole name)\n" +
        "ext:a;b       extension\nfile: folder:  files / folders only\npath:         match path for this term\n" +
        "case: nocase: ww:   per-term case / whole word\nregex:        per-term regular expression\n\n" +
        "Search > Enable Regex treats the whole input as one regular expression.\nA term containing \\ is matched against the full path.",
        "Search Syntax");

    void OnAbout(object s, RoutedEventArgs e) => MessageBox.Show(this, "FastFind\nNTFS MFT / USN journal file search.", "About FastFind");

    #endregion
}
