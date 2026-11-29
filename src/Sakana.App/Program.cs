using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Velopack;

namespace Sakana.App;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Let Velopack process install / update / uninstall hooks before WinUI 3 initializes.
        // In Debug, Portable ZIP, and MSIX builds this returns immediately as a no-op.
        VelopackApp.Build().Run();

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Microsoft.UI.Xaml.Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }
}
