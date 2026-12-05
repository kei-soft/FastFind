using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace FastFind;

/// <summary>Windows 로그온 시 자동 실행. 앱이 관리자 권한을 요구하므로 Run 키 대신 "최고 권한" 예약 작업을 쓴다 (UAC 창 없이 트레이로 시작).</summary>
static class Startup
{
    const string Task = "FastFind";

    public static bool Enabled => Schtasks($"/Query /TN {Task}") == 0;

    public static void Set(bool on)
    {
        if (!on) { Schtasks($"/Delete /TN {Task} /F"); return; }
        string user = SecurityElement.Escape(WindowsIdentity.GetCurrent().Name)!;
        // 노트북에서도 배터리로 시작/유지되고, 3일 뒤 강제 종료되지 않도록 기본값을 바꾼 XML을 쓴다
        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(Environment.ProcessPath!)}</Command><Arguments>--tray</Arguments></Exec></Actions>
            </Task>
            """;
        string tmp = Path.Combine(Path.GetTempPath(), "fastfind-task.xml");
        try
        {
            File.WriteAllText(tmp, xml, Encoding.Unicode);
            if (Schtasks($"/Create /TN {Task} /XML \"{tmp}\" /F") != 0) throw new InvalidOperationException("예약 작업을 만들지 못했습니다.");
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    static int Schtasks(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("schtasks.exe", args)
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }
}
