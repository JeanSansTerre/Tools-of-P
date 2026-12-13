using System.Windows;
using ToolsOfP.Updates;

namespace ToolsOfP;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        Updater.CleanUpOldExe();
        base.OnStartup(e);
    }
}
