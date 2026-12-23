using System.Security.Cryptography;

namespace MyNote.Services;

public enum ModelFileStatus
{
    Passed,
    Missing,
    SizeMismatch,
    HashMismatch
}

public sealed record ModelFileCheckResult(
    ModelFileSpec Spec,
    ModelFileStatus Status,
    long? ActualSize,
    string? ActualSha256)
{
    public string LocalFileName => Spec.LocalFileName;
    public bool IsPassed => Status == ModelFileStatus.Passed;

    public string StatusText => Status switch
    {
        ModelFileStatus.Passed => "校验通过",
        ModelFileStatus.Missing => "缺失",
        ModelFileStatus.SizeMismatch => $"大小不符（期望 {Spec.ExpectedSize} 字节，实际 {ActualSize?.ToString() ?? "未知"} 字节）",
        ModelFileStatus.HashMismatch => "SHA-256 哈希不符",
        _ => Status.ToString()
    };
}

public sealed record ModelIntegrityReport(IReadOnlyList<ModelFileCheckResult> Results)
{
    public bool IsComplete => Results.All(r => r.IsPassed);

    public IReadOnlyList<ModelFileCheckResult> InvalidFiles => Results.Where(r => !r.IsPassed).ToList();
}

public static class ModelIntegrityChecker
{
    public static async Task<ModelIntegrityReport> CheckAsync(
        string modelDirectory,
        ModelManifest? manifest = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        manifest ??= ModelManifest.BgeSmallZhV15;

        return await Task.Run(async () =>
        {
            var results = new List<ModelFileCheckResult>(manifest.Files.Count);
            foreach (ModelFileSpec spec in manifest.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = Path.Combine(modelDirectory, spec.LocalFileName);
                results.Add(await CheckFileAsync(path, spec, cancellationToken).ConfigureAwait(false));
            }

            return new ModelIntegrityReport(results);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ModelFileCheckResult> CheckFileAsync(
        string path,
        ModelFileSpec spec,
        CancellationToken cancellationToken)
    {
        FileInfo info = new(path);
        if (!info.Exists)
        {
            return new ModelFileCheckResult(spec, ModelFileStatus.Missing, null, null);
        }

        long actualSize = info.Length;
        if (actualSize != spec.ExpectedSize)
        {
            return new ModelFileCheckResult(spec, ModelFileStatus.SizeMismatch, actualSize, null);
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            bufferSize: 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        string hex = Convert.ToHexString(hash);
        bool ok = hex.Equals(spec.Sha256, StringComparison.OrdinalIgnoreCase);
        return new ModelFileCheckResult(
            spec,
            ok ? ModelFileStatus.Passed : ModelFileStatus.HashMismatch,
            actualSize,
            hex.ToLowerInvariant());
    }

    internal static async Task<string> ComputeSha256HexAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            bufferSize: 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
