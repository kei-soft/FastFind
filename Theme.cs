using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace FastFind;

/// <summary>라이트/다크 테마. 색은 응용 프로그램 리소스(DynamicResource)로 두고 바꿔 끼우며, 기본 컨트롤(메뉴·콤보 등)은 WPF Fluent 테마에 맡긴다.</summary>
static class Theme
{
    static readonly string File = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastFind", "settings.json");
    record Settings(bool Dark);

    public static bool Dark { get; private set; }

    /// <summary>XAML이 참조하는 브러시 키 → (라이트, 다크).</summary>
    static readonly Dictionary<string, (string Light, string Dark)> Palette = new()
    {
        ["App"] = ("#F5F7FB", "#0B1220"),        // 창 배경
        ["Panel"] = ("#FFFFFF", "#111827"),      // 목록·메뉴·상태 바
        ["Alt"] = ("#F3F6FC", "#162033"),        // 줄무늬
        ["Hover"] = ("#EAF1FE", "#1E293B"),
        ["Line"] = ("#E2E8F0", "#263244"),       // 구분선
        ["Text"] = ("#0F172A", "#E5E7EB"),
        ["Sub"] = ("#64748B", "#94A3B8"),        // 상태 바 글자
        ["Head"] = ("#475569", "#CBD5E1"),       // 칼럼 헤더 글자
        ["Grip"] = ("#CBD5E1", "#475569"),       // 칼럼 크기 조절 표시
        ["Accent"] = ("#2563EB", "#60A5FA"),
        ["AccentSoft"] = ("#DBEAFE", "#1E3A5F"),  // 선택 항목
    };

    /// <summary>Application 생성 직후, 첫 창을 만들기 전에 호출.</summary>
    public static void Init()
    {
        try { Dark = JsonSerializer.Deserialize<Settings>(System.IO.File.ReadAllText(File))?.Dark ?? false; } catch { }
        Apply();
    }

    public static ThemeMode Mode => Dark ? ThemeMode.Dark : ThemeMode.None;

    public static void Set(bool dark)
    {
        Dark = dark;
        try { Directory.CreateDirectory(Path.GetDirectoryName(File)!); System.IO.File.WriteAllText(File, JsonSerializer.Serialize(new Settings(dark))); } catch { }
        Apply();
    }

    static void Apply()
    {
        var app = Application.Current;
        foreach (var (k, c) in Palette)
            app.Resources[k] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(Dark ? c.Dark : c.Light));
        app.ThemeMode = Mode;
        foreach (Window w in app.Windows) w.ThemeMode = Mode;
    }
}
