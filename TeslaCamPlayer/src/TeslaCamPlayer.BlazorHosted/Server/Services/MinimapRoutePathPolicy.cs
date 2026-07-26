using TeslaCamPlayer.BlazorHosted.Server.Helpers;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public static class MinimapRoutePathPolicy
{
    public static bool IsAllowed(
        string clipsRootPath,
        string candidatePath,
        Func<string, bool> isDecryptedCachePath)
    {
        if (string.IsNullOrWhiteSpace(clipsRootPath) ||
            string.IsNullOrWhiteSpace(candidatePath) ||
            isDecryptedCachePath == null)
        {
            return false;
        }

        try
        {
            var rootFullPath = PathSafety.EnsureTrailingSeparator(Path.GetFullPath(clipsRootPath));
            var candidateFullPath = Path.GetFullPath(candidatePath);
            return PathSafety.IsUnder(rootFullPath, candidateFullPath) ||
                   isDecryptedCachePath(candidateFullPath);
        }
        catch
        {
            return false;
        }
    }
}
