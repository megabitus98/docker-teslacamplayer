using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.JSInterop;

namespace TeslaCamPlayer.BlazorHosted.Client.Helpers;

/// <summary>
/// For each type of argument that goes to JavaScript, System.Text.Json prepares all interfaces of that type, only to
/// find out that none of them says [JsonDerivedType]. A single int has 30 of them (INumber, IParsable, ...). Without a
/// JIT compiler, as on an iPhone at an http:// address, that is a quarter of a second before anything is shown.
/// </summary>
public sealed class InteropJson : DefaultJsonTypeInfoResolver
{
    /// <summary>Has to run before the first call to JavaScript that has arguments. Blazor offers its options only to subclasses of JSRuntime.</summary>
    public static void Apply(IJSRuntime runtime)
    {
        var property = typeof(JSRuntime).GetProperty("JsonSerializerOptions", BindingFlags.Instance | BindingFlags.NonPublic);
        if (property?.GetValue(runtime) is JsonSerializerOptions { IsReadOnly: false } options)
            options.TypeInfoResolver = new InteropJson();
    }

    public override JsonTypeInfo GetTypeInfo(Type type, JsonSerializerOptions options)
        => type is { IsInterface: true, Namespace: "System" or "System.Numerics" } ? null : base.GetTypeInfo(type, options);
}
