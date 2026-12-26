// ES6 module for Blazor JS interop - SEI HUD mounting and control
export function initializeSeiHud(containerElement, speedUnit) {
    // Mount the HUD using the global SeiHud from sei-hud.js
    const hud = window.SeiHud.mount({ videoEl: containerElement, useMph: speedUnit === "mph" });

    return {
        updateTelemetry: hud.update,
        unmount: hud.unmount
    };
}
