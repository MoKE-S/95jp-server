namespace DfoServer.Game.Settings;

internal static class AtomicFileReplace
{
    const int MaxRetries = 15;
    const int RetryDelayMilliseconds = 15;

    internal static void Move(string temporary, string target)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temporary, target, overwrite: true);
                return;
            }
            catch (Exception error) when (attempt < MaxRetries && OperatingSystem.IsWindows() &&
                !Directory.Exists(target) && (error is UnauthorizedAccessException ||
                    error is IOException io && (io.HResult & 0xffff) is 5 or 32))
            {
                Thread.Sleep(RetryDelayMilliseconds);
            }
        }
    }
}
