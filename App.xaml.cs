using System.Runtime.InteropServices;
using System.Windows;
using Velopack;

namespace MusicPlayerNative;

public partial class App : Application
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

    protected override void OnStartup(StartupEventArgs e)
    {
        // Velopack 安裝/更新/解除安裝 hook：必須最先行，唔係安裝時會開錯視窗。
        VelopackApp.Build().Run();
        // 明確 AUMID：俾 Windows 一個穩定程式身份，SMTC 媒體工作階段
        // 先會正確註冊同被系統選中做目前媒體 session（背景媒體鍵靠佢，
        // 唔靠視窗焦點；冇 AUMID 嗰陣 session 身份唔穩，背景派唔到鍵，
        // 只剩 WM_APPCOMMAND 喺前景視窗先收到）。
        try { SetCurrentProcessExplicitAppUserModelID("ark1k.MusicPlayerNative"); }
        catch { /* 設定失敗唔阻啟動 */ }
        base.OnStartup(e);
    }
}
