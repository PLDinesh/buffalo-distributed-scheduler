namespace Scheduler.Shared.Logging;

public sealed record RetentionCleanupResult(int DeletedByAge, int DeletedBySize, long RemainingBytes);

public static class LogRetentionEnforcer
{
    public static RetentionCleanupResult Enforce(
        string logsDirectory,
        int maxDays = 7,
        long maxTotalBytes = 10L * 1024 * 1024 * 1024,
        DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(logsDirectory) || !Directory.Exists(logsDirectory))
        {
            return new RetentionCleanupResult(0, 0, 0);
        }

        var now = utcNowOverride ?? DateTime.UtcNow;
        var cutoff = now.AddDays(-Math.Max(1, maxDays));
        var deletedByAge = 0;
        var deletedBySize = 0;

        var files = new DirectoryInfo(logsDirectory)
            .EnumerateFiles("*.log*", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f.LastWriteTimeUtc)
            .ToList();

        var remaining = new List<FileInfo>();
        foreach (var file in files)
        {
            if (file.LastWriteTimeUtc < cutoff)
            {
                try
                {
                    file.Delete();
                    deletedByAge++;
                    continue;
                }
                catch
                {
                    // File may be locked by active logger
                }
            }

            remaining.Add(file);
        }

        var totalBytes = remaining.Sum(f => f.Length);
        var idx = 0;
        while (totalBytes > maxTotalBytes && idx < remaining.Count)
        {
            var oldest = remaining[idx++];
            var len = oldest.Length;
            try
            {
                oldest.Delete();
                totalBytes -= len;
                deletedBySize++;
            }
            catch
            {
                // Skip locked file and continue pruning
            }
        }

        return new RetentionCleanupResult(deletedByAge, deletedBySize, Math.Max(0, totalBytes));
    }
}
