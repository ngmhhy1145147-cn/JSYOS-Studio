using System.Security.Cryptography;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;
using JsyOs.Core.Services;
using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests;

[CollectionDefinition("SequentialHostState", DisableParallelization = true)]
public sealed class SequentialHostStateCollection;

internal sealed class TempTestScope : IDisposable
{
    public string RootDir { get; }
    public ILogService Log { get; }
    public IProcessRunner Runner { get; }

    public TempTestScope(string testName)
    {
        string safeName = string.Concat(testName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        RootDir = Path.Combine(AppPaths.RootDir, "_test_tmp", $"{safeName}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(RootDir);
        Log = new FileLogService(Path.Combine(RootDir, "logs"));
        Runner = new ProcessRunner(Log);
    }

    public string SubPath(params string[] parts)
    {
        string path = RootDir;
        foreach (string p in parts)
        {
            path = Path.Combine(path, p);
        }
        return path;
    }

    public static string ComputeSha256Hex(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public void Dispose()
    {
        if (!Directory.Exists(RootDir))
        {
            return;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Directory.Delete(RootDir, recursive: true);
                break;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }
}
