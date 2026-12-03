using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Composition;
using ICompositionSupportsSystemBackdrop = Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop;

namespace FolderRewind.Views;

internal sealed partial class MiniWindowTransparentBackdrop : SystemBackdrop
{
    private Compositor? _compositor;
    private CompositionColorBrush? _brush;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        DispatcherQueue.GetForCurrentThread().EnsureSystemDispatcherQueue();

        _compositor = new Compositor();
        try
        {
            _brush = _compositor.CreateColorBrush(Colors.Transparent);
            connectedTarget.SystemBackdrop = _brush;
        }
        catch
        {
            ReleaseCompositionResources();
            throw;
        }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        try
        {
            disconnectedTarget.SystemBackdrop = null;
        }
        finally
        {
            ReleaseCompositionResources();
            base.OnTargetDisconnected(disconnectedTarget);
        }
    }

    private void ReleaseCompositionResources()
    {
        _brush?.Dispose();
        _brush = null;
        _compositor?.Dispose();
        _compositor = null;
    }
}
