namespace TeslaCamPlayer.BlazorHosted.Client.Helpers;

public static class ExportLinks
{
    /// <summary>Plays in the browser. The link itself is a download, which a phone puts away as a file.</summary>
    public static string Watch(string url) => url + (url.Contains('?') ? "&" : "?") + "watch=true";
}
