using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace TeslaCamPlayer.BlazorHosted.Client.Components;

/// <summary>A part of a component that can also be drawn without the rest of it.</summary>
public sealed class RenderPart : ComponentBase
{
    [Parameter]
    public RenderFragment ChildContent { get; set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
        => builder.AddContent(0, ChildContent);

    public void Render()
        => StateHasChanged();
}
