using System.Threading;
using System.Windows.Forms;

namespace Anything.Preview.UI;

internal static class Menus
{
    /// <summary>
    /// Disposes of a menu made for one showing when it has closed and the command chosen has run. That waits in the thread's queue
    /// and not in the menu's: a menu whose window went first has no window of its own any more, and BeginInvoke would end the app.
    /// </summary>
    public static void DisposeOnceClosed(this ContextMenuStrip menu) =>
        menu.Closed += (_, _) => SynchronizationContext.Current!.Post(_ => menu.Dispose(), null);
}
