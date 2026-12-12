namespace FractalMemory.Core.Infrastructure.Files;

internal static class RepositoryLock
{
    internal static async Task<FileStream> AcquireAsync(string storage, string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            RepositoryPathGuard.EnsureContainedPath(storage, path);
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 100) { await Task.Delay(50, ct); }
        }
    }
}
