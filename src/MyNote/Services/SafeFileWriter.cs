using System.Security.Cryptography;
using System.Text;
using MyNote.Infrastructure;

namespace MyNote.Services;

public static class SafeFileWriter
{
    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static async Task<string> ComputeFileSha256HexAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static async Task<byte[]> WriteUtf8NoBomAtomicAsync(string targetPath, string content, CancellationToken cancellationToken = default)
    {
        byte[] bytes = Utf8NoBom.GetBytes(content);
        string? directory = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("目标文件路径必须包含目录。", nameof(targetPath));
        }

        Directory.CreateDirectory(directory);
        string tempFile = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (FileStream fs = PosixFilePermissions.CreateOwnerOnlyFileStream(tempFile, FileMode.CreateNew))
            {
                await fs.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                fs.Flush(true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempFile, targetPath, overwrite: true);
            PosixFilePermissions.SetFileOwnerOnly(targetPath);
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch
            {
            }
        }

        return bytes;
    }

    public static string NormalizeUtf8TextForRead(string text)
        => text.Length > 0 && text[0] == '﻿' ? text[1..] : text;

    public static string DecodeUtf8Bytes(byte[] bytes)
    {
        string text = Encoding.UTF8.GetString(bytes);
        return text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
    }
}
