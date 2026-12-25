using System.Windows;
using Velopack;

namespace MusicPlayerNative;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Velopack 安裝/更新/解除安裝 hook：必須最先行，唔係安裝時會開錯視窗。
        VelopackApp.Build().Run();
        base.OnStartup(e);
    }
}
