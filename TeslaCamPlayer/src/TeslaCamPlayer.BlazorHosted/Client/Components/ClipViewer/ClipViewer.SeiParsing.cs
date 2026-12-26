using Microsoft.JSInterop;
using System.Threading.Tasks;

namespace TeslaCamPlayer.BlazorHosted.Client.Components;

public partial class ClipViewer
{
    private SeiHud _seiHudRef;
    private SeiMinimap _seiMinimapRef;
    private bool _showSeiHud = true;
    private bool _showMinimap = true;
    private bool _seiMetadataAvailable = false;

    [JSInvokable]
    public void OnTelemetryAvailable(bool available)
    {
        _seiMetadataAvailable = available;
        StateHasChanged();
    }

    // The player feeds both overlays directly, in the same frame as the video it reads the time from.
    private Task ConnectHudAsync()
        => CallPlayerAsync("setHud", _seiHudRef?.Instance, _showSeiHud);

    private Task ConnectMinimapAsync()
        => CallPlayerAsync("setMinimap", _seiMinimapRef?.Instance, _showMinimap);

    private Task ToggleSeiHud()
        => OnSeiHudVisibilityChanged(!_showSeiHud);

    private Task OnSeiHudVisibilityChanged(bool visible)
    {
        _showSeiHud = visible;
        return ConnectHudAsync();
    }

    private Task ToggleMinimap()
    {
        _showMinimap = !_showMinimap;
        return ConnectMinimapAsync();
    }
}
